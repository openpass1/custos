using System.Globalization;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Service.Platform;

internal sealed partial class WorkspaceDatabaseCatalog
{
    private IEnumerable<Candidate> Candidates(TaskDatabaseServer? filter, CancellationToken token)
    {
        int count = 0;
        foreach (var endpoint in _endpoints(token))
        {
            token.ThrowIfCancellationRequested();
            if (++count > 32)
            {
                throw new WorkspaceDatabaseException("too_many");
            }
            if (filter is not null && (endpoint.Port != filter.Port || endpoint.Postgres != (filter.Engine == DbEngines.PostgreSql)))
            {
                continue;
            }

            Candidate result;
            try
            {
                result = Guard(TimeSpan.FromSeconds(8), deadline => Probe(endpoint, deadline), "access_denied", token);
            }
            catch (WorkspaceDatabaseException problem)
            {
                // A failed probe can explain the unavailable row. Its id cannot authorize a future healthy server.
                string id = Identity(endpoint, endpoint.Engine, "unverified");
                result = new Candidate(new WorkspaceDatabaseInstance(id, endpoint.Engine, endpoint.Port, "?", false)
                {
                    Code = problem.Code,
                });
            }
            yield return result;
        }
    }

    private static string Identity(WorkspaceDatabaseEndpoint endpoint, string engine, string cluster) =>
        WorkspaceFiles.Hash(string.Create(CultureInfo.InvariantCulture,
            $"workspace-db-1\0{engine}\0{endpoint.Port}\0{endpoint.Owner}\0{endpoint.SocketFile}\0{cluster}"));

    private static Candidate Probe(WorkspaceDatabaseEndpoint endpoint, CancellationToken token)
    {
        if (endpoint.BinDir is null)
        {
            throw new WorkspaceDatabaseException("tools_missing");
        }
        using var socket = Native.open(endpoint.SocketFile, Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
        if (socket.IsInvalid || Native.Stat(socket) is not { } st || st.Uid != endpoint.Owner || (st.Mode & 0xf000) != 0xc000)
        {
            throw new WorkspaceDatabaseException("unavailable");
        }
        // Only local discovery builds the invocation. In particular never launch a path from the saved task.
        var request = new TaskDatabaseServer
        {
            Engine = endpoint.Engine, Port = endpoint.Port, Host = "localhost", BinDir = endpoint.BinDir, AllDatabases = false,
        };
        var client = new ProcessDbClient(request, null, local: endpoint.Access);
        var evidence = client.InspectSocket(token);
        using var current = Native.open(endpoint.SocketFile, Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
        if (current.IsInvalid || Native.ChangeStamp(socket) != Native.ChangeStamp(current))
        {
            throw new WorkspaceDatabaseException("stale_source");
        }
        var actual = evidence.Server;
        string engine = endpoint.Postgres ? DbEngines.PostgreSql
            : actual.Version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) ? DbEngines.MariaDb : DbEngines.MySql;
        string cluster = evidence.Cluster;
        if (!endpoint.Postgres)
        {
            cluster += "\0" + LocalSchemaIdentity(actual.DataDir, endpoint.Owner);
        }
        string id = Identity(endpoint, engine, cluster);
        string version = NumericVersion(actual.Version);
        var instance = new WorkspaceDatabaseInstance(id, engine, endpoint.Port, version, !evidence.TooMany);
        if (evidence.TooMany)
        {
            return new Candidate(instance with { Code = "too_many" });
        }

        string[] names = [.. actual.Databases.Where(n => WorkspaceDatabasePolicy.IsDatabaseName(engine, n))
            .Order(StringComparer.Ordinal)];
        if (names.Distinct(DbTools.NameComparer(engine, actual.CaseSensitiveNames)).Count() != names.Length
            || endpoint.Postgres && names.Any(name => !evidence.Identities.ContainsKey(name)))
        {
            throw new WorkspaceDatabaseException("unsupported");
        }
        var server = new TaskDatabaseServer
        {
            Id = Guid.ParseExact(id[..32], "N").ToString("D"),
            WorkspaceInstanceId = id, Host = "localhost", Port = endpoint.Port,
            Engine = engine, BinDir = endpoint.BinDir, AllDatabases = false,
        };
        var inspection = new WorkspaceDatabaseInspection(instance, server, names)
        {
            Identities = evidence.Identities,
        };
        return new Candidate(instance, Inspection: inspection, Client: client);
    }

    internal static string NumericVersion(string reported)
    {
        if (reported.StartsWith("5.5.5-", StringComparison.Ordinal) && reported.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
        {
            reported = reported[6..];
        }
        int end = 0;
        while (end < reported.Length && (char.IsAsciiDigit(reported[end]) || reported[end] == '.'))
        {
            end++;
        }
        return end is > 0 and <= 32 && Version.TryParse(reported[..end], out var version) ? version.ToString() : "?";
    }

    // MariaDB does not always have a server UUID. Bind the server id and socket to its actual
    // system schema as well. A server reply never supplies a file to read, execute or restore.
    private static string LocalSchemaIdentity(string? reported, uint owner)
    {
        if (string.IsNullOrEmpty(reported) || !Path.IsPathFullyQualified(reported) || reported.Length > 4096
            || reported.Any(char.IsControl) || Path.GetFullPath(reported) != reported)
        {
            throw new WorkspaceDatabaseException("unsupported");
        }
        string path = Path.TrimEndingDirectorySeparator(reported);
        var mounts = MountTable.Read();
        if (path.Length < 2 || path.Count(c => c == '/') > 64)
        {
            throw new WorkspaceDatabaseException("unsupported");
        }
        var current = Native.open("/", Native.DirectoryPathFlags);
        try
        {
            string walked = "/";
            foreach (string part in path[1..].Split('/').Append("mysql"))
            {
                walked = Path.Combine(walked, part);
                if (!DbFinder.OnLocalDisk(walked, mounts))
                {
                    throw new WorkspaceDatabaseException("unsupported");
                }
                var next = Native.openat(current, part, Native.DirectoryPathFlags);
                current.Dispose();
                current = next;
                if (current.IsInvalid || Native.Stat(current) is not { } stat || stat.Uid != 0 && stat.Uid != owner)
                {
                    throw new WorkspaceDatabaseException("unsupported");
                }
            }
            if (Native.Stat(current) is not { } schema || schema.Uid != owner || mounts.Of(walked) is not { } mount)
            {
                throw new WorkspaceDatabaseException("unsupported");
            }
            return string.Create(CultureInfo.InvariantCulture, $"{mount.Source}\0{mount.Root}\0{walked}\0{Native.ChangeStamp(current).Inode}");
        }
        finally
        {
            current.Dispose();
        }
    }
}
