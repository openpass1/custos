using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Custos.Core.Databases;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Service.Platform;

/// <summary>
/// The database servers of a Linux server (section 6.2): «Find» lists running server candidates with
/// the port they listen on (from ss), and the folder of their client programs; a task reaches a server of this computer
/// without a password the way a script of root does (<see cref="LocalAccess"/>).
/// </summary>
internal static partial class DbFinder
{
    /// <summary>Where the sockets of MySQL and MariaDB usually are: Debian and Ubuntu, then RHEL and its kin.</summary>
    private static readonly string[] MySqlSockets =
        ["/run/mysqld/mysqld.sock", "/var/run/mysqld/mysqld.sock", "/var/lib/mysql/mysql.sock", "/run/mariadb/mariadb.sock", "/tmp/mysql.sock"];

    /// <summary>Where PostgreSQL keeps its sockets.</summary>
    private static readonly string[] PostgresSocketFolders = ["/run/postgresql", "/var/run/postgresql", "/tmp"];

    internal static IReadOnlyList<string> OracleRoots { get; } = ["/opt/oracle/product", "/usr/lib/oracle"];

    public static DbFindResult Find(CancellationToken cancellationToken = default)
    {
        var result = new DbFindResult();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var listening = Listening();
        foreach (var (name, engine) in DbServerFinder.ServerProcesses)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var port = DbServerFinder.Listener(engine, listening[process.Id]);
                    if (port is null && !DbEngines.IsMySqlFamily(engine))
                    {
                        continue;
                    }

                    string? folder = ToolFolder(engine);
                    var described = folder is null ? null : DbServerFinder.Describe(folder, engine);
                    int actualPort = port?.Port ?? DbEngines.DefaultPort(engine);
                    string host = port?.Host ?? "localhost";
                    if (!seen.Add(engine + "|" + host + "|" + actualPort))
                    {
                        continue;
                    }

                    result.Servers.Add(new DbCandidate
                    {
                        Engine = described?.Engine ?? engine,
                        BinDir = folder ?? "/usr/bin",
                        Version = described?.Version,
                        Host = host,
                        Port = actualPort,
                        Running = true,
                    });
                }
            }
        }

        var installations = new List<DbBinFolder>();
        foreach (var engine in DbEngines.LocalEngines.Where(e => DbEngines.IsBinary(e) && e != DbEngines.Sqlite))
        {
            if (ToolFolder(engine) is { } folder)
            {
                installations.Add(new DbBinFolder(engine, folder, null));
            }
        }

        // Oracle products and Instant Client may live outside the system's search path.
        foreach (var root in OracleRoots.Where(Directory.Exists))
        {
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string home in Directory.EnumerateDirectories(root, "*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string bin = Path.Combine(home, "bin");
                    if (DbTools.DumpTool(bin, DbEngines.Oracle) is not null)
                    {
                        installations.Add(new DbBinFolder(DbEngines.Oracle, bin, null));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Inaccessible or removed since the existence check.
            }
        }

        DbServerFinder.AddInstallations(result, installations);
        return result;
    }

    /// <summary>
    /// The folder of the client programs of an engine: where the system finds pg_dump or mysqldump (/usr/bin, with
    /// the wrapper of Debian that picks the newest PostgreSQL), else the newest /usr/pgsql-N/bin (packages of
    /// PostgreSQL for RHEL) or /usr/lib/postgresql/N/bin.
    /// </summary>
    public static string? ToolFolder(string engine) => ToolFolder(engine, File.Exists,
        static (parent, pattern) => Directory.Exists(parent) ? Directory.EnumerateDirectories(parent, pattern) : []);

    internal static string? ToolFolder(string engine, Func<string, bool> exists, Func<string, string, IEnumerable<string>> directories)
    {
        string[] names = engine switch
        {
            DbEngines.PostgreSql => ["pg_dump"],
            DbEngines.MariaDb => ["mariadb-dump", "mysqldump"],
            DbEngines.MySql => ["mysqldump", "mariadb-dump"],
            DbEngines.SqlServer => ["sqlcmd", "/opt/mssql-tools18/bin/sqlcmd", "/opt/mssql-tools/bin/sqlcmd"],
            DbEngines.MongoDb => ["mongodump"],
            DbEngines.Firebird => ["gbak", "/opt/firebird/bin/gbak"],
            DbEngines.Oracle => ["sqlplus"],
            _ => [],
        };
        foreach (string name in names)
        {
            if (Tool.Find(name, exists) is { } path)
            {
                return Path.GetDirectoryName(path);
            }
        }

        if (engine != DbEngines.PostgreSql)
        {
            return null;
        }

        var versioned = new List<(int Version, string Folder)>();
        foreach (var (parent, pattern) in new[] { ("/usr", "pgsql-*"), ("/usr/lib/postgresql", "*") })
        {
            foreach (string folder in directories(parent, pattern))
            {
                string bin = Path.Combine(folder, "bin");
                string number = Path.GetFileName(folder).Replace("pgsql-", string.Empty, StringComparison.Ordinal);
                if (exists(Path.Combine(bin, "pg_dump")) && int.TryParse(number.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int version))
                {
                    versioned.Add((version, bin));
                }
            }
        }

        return versioned.Count == 0 ? null : versioned.MaxBy(v => v.Version).Folder;
    }

    /// <summary>
    /// MySQL and MariaDB on their default port use socket authentication as root. A non-standard port identifies a
    /// different endpoint and must go over TCP. PostgreSQL has a separate socket name per port (peer authentication).
    /// </summary>
    public static DbLocalAccess? LocalAccess(TaskDatabaseServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!DbEngines.IsSqlDump(server.Engine) || !IsThisComputer(server.Host))
        {
            return null;
        }

        if (server.Engine != DbEngines.PostgreSql)
        {
            return server.Port is null || server.Port == DbEngines.DefaultPort(server.Engine)
                ? new DbLocalAccess(MySqlSockets.FirstOrDefault(File.Exists))
                : null;
        }

        int port = server.Port ?? DbEngines.DefaultPort(server.Engine);
        string socketName = ".s.PGSQL." + port.ToString(CultureInfo.InvariantCulture);
        string? folder = PostgresSocketFolders.FirstOrDefault(f => File.Exists(Path.Combine(f, socketName)));
        bool asPostgres = Native.IsRoot && Native.Account("postgres") is not null && Tool.Find("runuser") is not null;
        return new DbLocalAccess(folder ?? "/var/run/postgresql", asPostgres ? "postgres" : null, asPostgres ? Tool.Find("runuser") : null);
    }

    /// <summary>"localhost", "127.0.0.1", "::1" or nothing.</summary>
    internal static bool IsThisComputer(string? host) =>
        string.IsNullOrWhiteSpace(host) || host.Trim().Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.Trim() is "127.0.0.1" or "::1" or "[::1]";

    /// <summary>The listening TCP sockets of each process, from <c>ss -ltnpH</c>.</summary>
    private static ILookup<int, (string Host, int Port)> Listening()
    {
        var result = new List<(int Pid, string Host, int Port)>();
        var (code, _) = Tool.Run("ss", ["-l", "-t", "-n", "-p", "-H"], out string output, TimeSpan.FromSeconds(20));
        foreach (string line in code == 0 ? output.Split('\n') : Array.Empty<string>())
        {
            // "LISTEN 0 151 127.0.0.1:3306 0.0.0.0:* users:(("mysqld",pid=812,fd=23))"
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 6)
            {
                continue;
            }

            var address = Address().Match(fields[3]);
            if (!address.Success || !int.TryParse(address.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            {
                continue;
            }

            string host = address.Groups[1].Value.Trim('[', ']');
            host = host is "*" or "0.0.0.0" or "::" ? "127.0.0.1" : host.Split('%')[0];
            foreach (Match pid in ProcessId().Matches(line))
            {
                int id = int.Parse(pid.Groups[1].Value, CultureInfo.InvariantCulture);
                result.Add((id, host, port));
            }
        }

        return result.ToLookup(s => s.Pid, s => (s.Host, s.Port));
    }

    [GeneratedRegex(@"^(.+):(\d+)$")]
    private static partial Regex Address();

    [GeneratedRegex(@"pid=(\d+)")]
    private static partial Regex ProcessId();
}
