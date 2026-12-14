using System.Globalization;
using Custos.Core.Model;

namespace Custos.Linux.Analysis;

/// <summary>Local candidates only. Never run a client, read command lines or guess a port from the engine.</summary>
internal static class DatabaseDiscovery
{
    internal static DatabaseInventory Read(string proc, CancellationToken token)
    {
        var engines = new Dictionary<int, string>();
        var candidates = new List<DatabaseCandidate>();
        bool incomplete = false;
        try
        {
            FindEngines(proc, engines, ref incomplete, token);
            var sockets = new Dictionary<string, (int Port, string? Path)>(StringComparer.Ordinal);
            bool listenersIncomplete = false;
            if (engines.Count > 0)
            {
                ReadListeners(proc, sockets, ref listenersIncomplete, token);
                incomplete |= listenersIncomplete;
            }

            foreach (var (pid, engine) in engines.OrderBy(e => e.Key))
            {
                token.ThrowIfCancellationRequested();
                if (candidates.Count >= 64)
                {
                    incomplete = true;
                    break;
                }

                var candidate = InspectProcess(proc, pid, engine, engines, sockets, listenersIncomplete, token);
                if (candidate is not null)
                {
                    candidates.Add(candidate);
                    incomplete |= candidate.Endpoints == "unknown";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            incomplete = true;
        }

        return new(incomplete ? "unknown" : candidates.Count == 0 ? "not_found" : "found", [.. candidates]);
    }

    private static void FindEngines(string proc, Dictionary<int, string> engines, ref bool incomplete, CancellationToken token)
    {
        int processes = 0;
        foreach (string dir in Directory.EnumerateDirectories(proc))
        {
            token.ThrowIfCancellationRequested();
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
            {
                continue;
            }

            if (++processes > 8192)
            {
                incomplete = true;
                break;
            }

            try
            {
                string? engine = File.ReadAllText(Path.Combine(dir, "comm")).TrimEnd('\n') switch
                {
                    "mysqld" => DbEngines.MySql,
                    "mariadbd" => DbEngines.MariaDb,
                    "postgres" or "postmaster" => DbEngines.PostgreSql,
                    _ => null,
                };
                if (engine is not null)
                {
                    engines.Add(pid, engine);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // A process exited between listing /proc and reading comm.
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                incomplete = true;
            }
        }
    }

    private static void ReadListeners(string proc, Dictionary<string, (int Port, string? Path)> sockets,
        ref bool incomplete, CancellationToken token)
    {
        // Restrict matches to listeners owned by these processes in the agent's network namespace.
        foreach (string kind in new[] { "tcp", "tcp6", "unix" })
        {
            try
            {
                int rows = 0;
                foreach (string line in File.ReadLines(Path.Combine(proc, "net", kind)).Skip(1))
                {
                    token.ThrowIfCancellationRequested();
                    if (++rows > 65536)
                    {
                        incomplete = true;
                        break;
                    }

                    var fields = line.Split(' ', kind == "unix" ? 8 : 11, StringSplitOptions.RemoveEmptyEntries);
                    if (kind == "unix")
                    {
                        if (fields.Length == 8 && fields[3] == "00010000" && fields[4] == "0001"
                            && fields[7].StartsWith('/') && !fields[7].Any(char.IsControl))
                        {
                            sockets[fields[6]] = (0, fields[7]);
                        }
                    }
                    else if (fields.Length >= 10 && fields[3] == "0A" && fields[1].LastIndexOf(':') is > 0 and var colon
                        && int.TryParse(fields[1].AsSpan(colon + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int port)
                        && port is > 0 and <= 65535)
                    {
                        sockets[fields[9]] = (port, null);
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                incomplete = true;
            }
        }
    }

    private static DatabaseCandidate? InspectProcess(string proc, int pid, string engine,
        Dictionary<int, string> engines, Dictionary<string, (int Port, string? Path)> sockets, bool partial, CancellationToken token)
    {
        var ports = new SortedSet<int>();
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        string dir = Path.Combine(proc, pid.ToString(CultureInfo.InvariantCulture));
        try
        {
            if (engine == DbEngines.PostgreSql)
            {
                // PostgreSQL workers have the same comm as the parent server.
                string? parent = File.ReadLines(Path.Combine(dir, "status")).FirstOrDefault(s => s.StartsWith("PPid:", StringComparison.Ordinal));
                if (parent is null || !int.TryParse(parent.AsSpan(5), CultureInfo.InvariantCulture, out int ppid))
                {
                    partial = true;
                }
                else if (engines.GetValueOrDefault(ppid) == engine)
                {
                    return null;
                }
            }

            int count = 0;
            foreach (string fd in Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd")))
            {
                token.ThrowIfCancellationRequested();
                if (++count > 8192 || ports.Count + paths.Count >= 32)
                {
                    partial = true;
                    break;
                }

                string? target = new FileInfo(fd).LinkTarget;
                if (target is null)
                {
                    partial = true;
                }
                else if (target.StartsWith("socket:[", StringComparison.Ordinal) && target.EndsWith(']')
                    && sockets.TryGetValue(target[8..^1], out var socket))
                {
                    if (socket.Path is not null)
                    {
                        paths.Add(socket.Path);
                    }
                    else
                    {
                        ports.Add(socket.Port);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            partial = true;
        }

        return new(engine, pid, [.. ports], [.. paths],
            partial || ports.Count + paths.Count == 0 ? "unknown" : "found");
    }
}
