using System.Globalization;
using System.Text;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Linux.Analysis;

/// <summary>Local candidates only. Never run a client, read command lines or guess a port from the engine.</summary>
internal static class DatabaseDiscovery
{
    private static readonly Dictionary<string, string> ServerNames =
        DbServerFinder.ServerProcesses.ToDictionary(item => item.Process, item => item.Engine, StringComparer.Ordinal);

    private readonly record struct EngineProcess(string Engine, string? Role = null);

    internal static DatabaseInventory Read(string proc, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engines = new Dictionary<int, EngineProcess>();
        var candidates = new List<DatabaseCandidate>();
        bool incomplete = false;
        try
        {
            FindEngines(proc, engines, ref incomplete, token);
            var agent = ProcessNamespaces.Read(Path.Combine(proc, "self"));
            var networks = new ListenerTables(proc, agent.Network, token);
            var oracleProcesses = new HashSet<ProcessNamespaces>();
            int remainingDescriptors = 65536;
            foreach (var (pid, process) in engines.OrderBy(e => e.Key))
            {
                token.ThrowIfCancellationRequested();
                if (candidates.Count >= 64)
                {
                    incomplete = true;
                    break;
                }

                string dir = Path.Combine(proc, pid.ToString(CultureInfo.InvariantCulture));
                if (SkipProcess(dir, process.Engine, engines, ref incomplete))
                {
                    continue;
                }

                var scope = ProcessNamespaces.Read(dir);
                // Some Oracle installations use "oracle" for every worker. Report one hint per
                // namespace pair. Never infer a SID, an instance count or a port from these names.
                if (process.Role == "process" && !oracleProcesses.Add(scope))
                {
                    continue;
                }

                var candidate = process.Role is "pmon" or "process"
                    ? new DatabaseCandidate(process.Engine, pid, [], [], "unknown")
                    : InspectProcess(dir, pid, process.Engine, networks.For(dir, scope.Network), ref remainingDescriptors, token);
                if (candidate is null)
                {
                    continue;
                }

                // Avoid publishing a host endpoint if the process moved namespaces during the scan.
                if (ProcessNamespaces.Read(dir) != scope)
                {
                    scope = default;
                    candidate = new DatabaseCandidate(process.Engine, pid, [], [], "unknown");
                }

                candidate = candidate with
                {
                    Role = process.Role,
                    NetworkScope = ProcessNamespaces.Scope(scope.Network, agent.Network),
                    MountScope = ProcessNamespaces.Scope(scope.Mount, agent.Mount),
                    ContainerRuntime = ProcessNamespaces.RuntimeHint(dir),
                };
                candidates.Add(candidate);
                incomplete |= candidate.Endpoints == "unknown" || candidate.NetworkScope == "unknown" || candidate.MountScope == "unknown";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            incomplete = true;
        }

        string state = candidates.Count == 0
            ? incomplete ? "unknown" : "not_found"
            : incomplete ? "partial" : "found";
        return new(state, [.. candidates]);
    }

    private static void FindEngines(string proc, Dictionary<int, EngineProcess> engines, ref bool incomplete, CancellationToken token)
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
                string name = File.ReadAllText(Path.Combine(dir, "comm")).TrimEnd('\n');
                if (name == "tnslsnr")
                {
                    engines.Add(pid, new(DbEngines.Oracle, "listener"));
                }
                else if (name == "oracle")
                {
                    engines.Add(pid, new(DbEngines.Oracle, "process"));
                }
                else if (name.StartsWith("ora_pmon_", StringComparison.Ordinal) && name.Length > "ora_pmon_".Length)
                {
                    engines.Add(pid, new(DbEngines.Oracle, "pmon"));
                }
                else if (ServerNames.TryGetValue(name == "postmaster" ? "postgres" : name, out string? engine))
                {
                    engines.Add(pid, new(engine));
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

    private static bool SkipProcess(string dir, string engine, Dictionary<int, EngineProcess> engines, ref bool incomplete)
    {
        try
        {
            foreach (string line in File.ReadLines(Path.Combine(dir, "status")))
            {
                if (line.StartsWith("State:", StringComparison.Ordinal))
                {
                    // PID 1 in a container may leave terminated children in /proc indefinitely.
                    var state = line.AsSpan(6).TrimStart();
                    if (state is ['Z' or 'X' or 'x', ..])
                    {
                        return true;
                    }
                    if (engine != DbEngines.PostgreSql)
                    {
                        return false;
                    }
                }
                else if (line.StartsWith("PPid:", StringComparison.Ordinal)
                    && int.TryParse(line.AsSpan(5), CultureInfo.InvariantCulture, out int ppid))
                {
                    // PostgreSQL workers have the same comm as the parent server.
                    return engine == DbEngines.PostgreSql && engines.GetValueOrDefault(ppid).Engine == DbEngines.PostgreSql;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Inaccessible status does not prove that the process is dead.
        }

        incomplete = true;
        return false;
    }

    private static DatabaseCandidate? InspectProcess(string dir, int pid, string engine, ListenerTable table,
        ref int remainingDescriptors, CancellationToken token)
    {
        if (table.Incomplete && table.Sockets.Count == 0)
        {
            return new(engine, pid, [], [], "unknown");
        }

        var ports = new SortedSet<int>();
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        bool partial = table.Incomplete;
        try
        {
            int count = 0;
            foreach (string fd in Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd")))
            {
                token.ThrowIfCancellationRequested();
                if (++count > 8192 || remainingDescriptors-- <= 0 || ports.Count + paths.Count >= 32)
                {
                    partial = true;
                    break;
                }

                string? target;
                try
                {
                    target = new FileInfo(fd).LinkTarget;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    partial = true;
                    continue;
                }
                if (target is null)
                {
                    partial = true;
                }
                else if (target.StartsWith("socket:[", StringComparison.Ordinal) && target.EndsWith(']')
                    && ulong.TryParse(target.AsSpan(8, target.Length - 9), NumberStyles.None, CultureInfo.InvariantCulture, out ulong inode)
                    && table.Sockets.TryGetValue(inode, out var socket))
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

        // SQL Server's launcher and Firebird's per-session workers share the server name.
        // Count only listeners when the inspection was complete.
        if (engine is DbEngines.SqlServer or DbEngines.Firebird && !partial && ports.Count + paths.Count == 0)
        {
            return null;
        }

        return new(engine, pid, [.. ports], [.. paths],
            partial || ports.Count + paths.Count == 0 ? "unknown" : "found");
    }

    private sealed class ListenerTable
    {
        internal Dictionary<ulong, (int Port, string? Path)> Sockets { get; } = [];
        internal bool Incomplete { get; set; }
    }

    /// <summary>Socket tables are namespace-wide. Read once per observed network and then
    /// intersect with each process's own file descriptors. Never enter a namespace.</summary>
    private sealed class ListenerTables(string proc, ulong? agentNetwork, CancellationToken token)
    {
        private readonly Dictionary<ulong, ListenerTable> _tables = [];
        // Bound additional work across all isolated networks. Reserve one full scan for the agent.
        private int _remainingForeignScans = 16;
        private int _remainingForeignRows = 3 * 65536;

        internal ListenerTable For(string dir, ulong? network)
        {
            if (network is null)
            {
                return new ListenerTable { Incomplete = true };
            }

            if (_tables.TryGetValue(network.Value, out var cached))
            {
                return cached;
            }

            bool foreign = network != agentNetwork;
            if (foreign && (_remainingForeignScans-- <= 0 || _remainingForeignRows <= 0))
            {
                return new ListenerTable { Incomplete = true };
            }

            string root = foreign ? dir : proc;
            var table = new ListenerTable();
            foreach (string kind in new[] { "tcp", "tcp6", "unix" })
            {
                try
                {
                    int rows = 0;
                    foreach (string line in File.ReadLines(Path.Combine(root, "net", kind)).Skip(1))
                    {
                        token.ThrowIfCancellationRequested();
                        if (++rows > 65536 || (foreign && _remainingForeignRows-- <= 0))
                        {
                            table.Incomplete = true;
                            break;
                        }

                        AddSocket(table, line, kind == "unix");
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    table.Incomplete = true;
                }
            }

            if (foreign && ProcessNamespaces.Read(dir).Network != network)
            {
                return new ListenerTable { Incomplete = true };
            }

            // An inaccessible PID can share its network with another, readable PID.
            if (!foreign || !table.Incomplete)
            {
                _tables.Add(network.Value, table);
            }

            return table;
        }

        private static void AddSocket(ListenerTable table, string line, bool unix)
        {
            var fields = line.Split(' ', unix ? 8 : 11, StringSplitOptions.RemoveEmptyEntries);
            if (unix)
            {
                // Linux sockaddr_un.sun_path is at most 108 bytes. Reject abstract, truncated
                // and control-bearing names rather than manufacturing a path on the agent.
                if (fields.Length == 8 && fields[3] == "00010000" && fields[4] == "0001"
                    && fields[7].StartsWith('/') && Encoding.UTF8.GetByteCount(fields[7]) <= 108
                    && !fields[7].Any(c => c == '\uFFFD' || char.GetUnicodeCategory(c) is UnicodeCategory.Control
                        or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                    && ulong.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out ulong inode) && inode != 0)
                {
                    table.Sockets[inode] = (0, fields[7]);
                }
            }
            else if (fields.Length >= 10 && fields[3] == "0A" && fields[1].LastIndexOf(':') is > 0 and var colon
                && int.TryParse(fields[1].AsSpan(colon + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int port)
                && port is > 0 and <= 65535
                && ulong.TryParse(fields[9], NumberStyles.None, CultureInfo.InvariantCulture, out ulong tcpInode) && tcpInode != 0)
            {
                table.Sockets[tcpInode] = (port, null);
            }
        }
    }
}
