using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Custos.Service.Platform;

internal sealed class CarbonioDatabaseException() : IOException("Could not verify local Carbonio database paths.");

/// <summary>Finds persistent data on the local Carbonio Mailstore, LDAP and PostgreSQL host.</summary>
internal static class CarbonioDatabasePaths
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private const string MariaDbCommand = """
        SELECT 'datadir', @@datadir;
        SELECT 'mailstore', COUNT(*) FROM information_schema.tables
          WHERE table_schema = 'zimbra' AND table_name IN ('mailbox', 'volume');
        SELECT CONCAT('volume_', v.id),
          CONCAT(v.type, ':', IF(v.id IN (c.message_volume_id, c.secondary_message_volume_id, c.index_volume_id), 1, 0),
                 ':', HEX(CONVERT(v.path USING utf8mb4)))
          FROM zimbra.volume v CROSS JOIN zimbra.current_volumes c;
        SHOW GLOBAL VARIABLES WHERE Variable_name IN
          ('innodb_data_home_dir', 'innodb_log_group_home_dir', 'innodb_undo_directory', 'innodb_data_file_path',
           'aria_log_dir_path', 'log_bin_basename', 'log_bin_index', 'relay_log_basename', 'relay_log_index');
        """;

    private const string PostgresCommand = """
        SET search_path = pg_catalog;
        SELECT json_build_object(
          'system', (SELECT system_identifier::text FROM pg_control_system()),
          'port', current_setting('port')::integer,
          'valid', NOT pg_is_in_recovery() AND NOT EXISTS (SELECT 1 FROM pg_file_settings WHERE error IS NOT NULL)
            AND NOT EXISTS (SELECT 1 FROM pg_hba_file_rules WHERE error IS NOT NULL)
            AND NOT EXISTS (SELECT 1 FROM pg_database WHERE datname NOT IN ('template0','template1','postgres')
              AND (NOT datallowconn OR pg_get_userbyid(datdba) <> datname)),
          'databases', ARRAY(SELECT datname FROM pg_database WHERE datname NOT IN ('template0','template1','postgres')),
          'data', current_setting('data_directory'), 'config', current_setting('config_file'), 'files', ARRAY(
          SELECT current_setting('config_file')
          UNION SELECT current_setting('hba_file')
          UNION SELECT current_setting('ident_file')
          UNION SELECT sourcefile FROM pg_file_settings WHERE sourcefile IS NOT NULL
          UNION SELECT to_jsonb(rule)->>'file_name' FROM pg_hba_file_rules rule WHERE to_jsonb(rule)->>'file_name' IS NOT NULL
          UNION SELECT setting FROM pg_settings WHERE current_setting('ssl') = 'on' AND setting <> ''
            AND name IN ('ssl_cert_file', 'ssl_key_file', 'ssl_ca_file', 'ssl_crl_file', 'ssl_dh_params_file')
        ), 'crl_directory', CASE WHEN current_setting('ssl') = 'on' THEN current_setting('ssl_crl_dir', true) END);
        """;

    internal sealed record Layout(IReadOnlyList<string> MariaDb, IReadOnlyList<string> Ldap, IReadOnlyList<string> Postgres,
        string PostgresId, int PostgresPort, string[] Databases);

    internal static Layout Discover(IEnumerable<string> packages, IReadOnlyList<CarbonioVolume> volumes, CancellationToken token)
    {
        if (!Native.IsRoot)
        {
            throw new IOException("Root access is required to verify local Carbonio database paths.");
        }

        try
        {
            string mariaDb = CarbonioInventory.RunAsZextras("mysql",
                ["--protocol=socket", "--batch", "--raw", "--skip-column-names", "--execute", MariaDbCommand], token)
                ?? throw new IOException("Could not read persistent paths from the local Carbonio Mailstore MariaDB over its socket.");
            if (!MatchesMailstore(mariaDb, volumes))
            {
                throw new IOException("Could not verify the Carbonio Mailstore schema on the local MariaDB socket.");
            }

            var mariaPaths = ReadMariaDbPaths(mariaDb, token);
            var ldap = ReadLdapPaths("/opt/zextras/data/ldap/config", token);
            var cluster = FindPostgresCluster("/proc", token);
            string config = ReadPostgresConfiguration(cluster, token);
            var binding = CarbonioPostgresBinding.Verify(CarbonioPostgresBinding.ServiceDirectory, packages, cluster.Port,
                config, localMailstore: true);
            return new Layout(mariaPaths, ldap, ReadPostgresPaths(cluster.Data, config), binding.SystemId, cluster.Port,
                binding.Databases);
        }
        catch (CarbonioPostgresBindingException)
        {
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            throw new CarbonioDatabaseException();
        }
    }

    // The local socket belongs to the expected Mailstore only if it describes exactly the
    // volumes reported by the application, including inactive volumes. The vendor schema uses
    // types 1/2/10. Hex keeps arbitrary UTF-8 paths distinct from the SQL record delimiters.
    internal static bool MatchesMailstore(string output, IReadOnlyList<CarbonioVolume> volumes)
    {
        if (volumes.Count == 0 || !volumes.Any(v => v.Current && v.Type == "primaryMessage")
            || !volumes.Any(v => v.Current && v.Type == "index"))
        {
            return false;
        }

        string[] lines = output.Split('\n');
        var entries = lines.Where(line => line.StartsWith("volume_", StringComparison.Ordinal)).ToArray();
        if (!lines.Contains("mailstore\t2", StringComparer.Ordinal) || entries.Length != volumes.Count)
        {
            return false;
        }

        var remaining = entries.ToHashSet(StringComparer.Ordinal);
        foreach (var volume in volumes)
        {
            string type = volume.Type switch { "primaryMessage" => "1", "secondaryMessage" => "2", "index" => "10", _ => "" };
            string path = Convert.ToHexString(StrictUtf8.GetBytes(volume.Path));
            if (type.Length == 0 || !remaining.Remove(FormattableString.Invariant(
                $"volume_{volume.Id}\t{type}:{(volume.Current ? 1 : 0)}:{path}")))
            {
                return false;
            }
        }

        return remaining.Count == 0;
    }

    internal static IReadOnlyList<string> ReadMariaDbPaths(string output, CancellationToken token = default)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var rows = new StringReader(output);
        while (rows.ReadLine() is { } row)
        {
            if (row.Split('\t') is not [var name, var value] || !settings.TryAdd(name, value))
            {
                throw new IOException("Could not read Carbonio Mailstore MariaDB path settings.");
            }
        }

        const string component = "Carbonio Mailstore MariaDB";
        string data = DirectoryPath(settings.GetValueOrDefault("datadir", ""), component);
        ConfirmMariaDbLayout(data, settings, token);
        var paths = new HashSet<string>(StringComparer.Ordinal) { data };
        foreach (string key in new[] { "innodb_data_home_dir", "innodb_log_group_home_dir", "innodb_undo_directory", "aria_log_dir_path" })
        {
            if (settings.GetValueOrDefault(key) is { Length: > 0 } directory)
            {
                paths.Add(DirectoryPath(Path.Combine(data, directory), component));
            }
        }

        string home = Path.Combine(data, settings.GetValueOrDefault("innodb_data_home_dir", ""));
        foreach (string spec in settings.GetValueOrDefault("innodb_data_file_path", "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = spec.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                throw new IOException("Could not determine the Carbonio Mailstore InnoDB system tablespace files.");
            }

            paths.Add(FilePath(Path.Combine(home, spec[..colon]), component));
        }

        return paths.Order(StringComparer.Ordinal).ToArray();
    }

    private static void ConfirmMariaDbLayout(string data, Dictionary<string, string> settings, CancellationToken token)
    {
        string realData = Native.ResolvePath(data);
        foreach (string key in new[] { "log_bin_basename", "log_bin_index", "relay_log_basename", "relay_log_index" })
        {
            if (settings.GetValueOrDefault(key) is { Length: > 0 } value)
            {
                string path = Path.Combine(data, value);
                string directory = DirectoryPath(Path.GetDirectoryName(path) ?? "", "Carbonio MariaDB log");
                if ((!SnapshotPlan.Inside(directory, data) && !SnapshotPlan.Inside(directory, realData))
                    || !SnapshotPlan.Inside(Native.ResolvePath(directory), realData))
                {
                    throw new IOException($"Carbonio MariaDB log path '{path}' is outside its data directory.");
                }
            }
        }

        // MariaDB schema directories are immediately below datadir. Checking entry metadata avoids reading table data.
        foreach (var entry in new DirectoryInfo(data).EnumerateFileSystemInfos())
        {
            ConfirmEntry(entry);
            if (entry is DirectoryInfo schema)
            {
                foreach (var file in schema.EnumerateFileSystemInfos())
                {
                    ConfirmEntry(file);
                }
            }
        }

        void ConfirmEntry(FileSystemInfo entry)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Extension == ".isl")
            {
                throw new IOException($"Carbonio MariaDB uses an external InnoDB table: '{entry.FullName}'.");
            }

            if (entry.LinkTarget is not null)
            {
                string target = Native.ResolvePath(entry.FullName);
                if (target == entry.FullName || !SnapshotPlan.Inside(target, realData))
                {
                    throw new IOException($"Carbonio MariaDB data link '{entry.FullName}' has a missing or external target.");
                }
            }
        }
    }

    internal static IReadOnlyList<string> ReadLdapPaths(string config, CancellationToken token = default)
    {
        string configuration = DirectoryPath(config, "Carbonio LDAP configuration");
        var data = new HashSet<string>(StringComparer.Ordinal);
        string backends = DirectoryPath(Path.Combine(configuration, "cn=config"), "Carbonio LDAP configuration");
        foreach (string file in Directory.EnumerateFiles(backends, "olcDatabase=*.ldif"))
        {
            token.ThrowIfCancellationRequested();
            string content = CarbonioInventory.ReadFile(file, 1024 * 1024);
            foreach (string line in UnfoldLdif(content.ReplaceLineEndings("\n").Split('\n')))
            {
                const string key = "olcDbDirectory";
                if (!line.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string value = line[key.Length..];
                if (value.StartsWith("::", StringComparison.Ordinal))
                {
                    try
                    {
                        value = StrictUtf8.GetString(Convert.FromBase64String(value[2..]));
                    }
                    catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
                    {
                        throw new IOException("Could not decode an LDAP olcDbDirectory from the Carbonio configuration.", ex);
                    }
                }
                else if (value.StartsWith(':') && !value.StartsWith(":<", StringComparison.Ordinal))
                {
                    value = value[1..].TrimStart(' ');
                }
                else
                {
                    throw new IOException("Unsupported LDAP olcDbDirectory value in the Carbonio configuration.");
                }

                data.Add(DirectoryPath(value, "Carbonio LDAP database"));
            }
        }

        if (data.Count == 0)
        {
            throw new IOException("Could not confirm a local Carbonio LDAP database. No olcDbDirectory was found.");
        }

        data.Add(configuration);
        data.Add(backends);
        return data.Order(StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> UnfoldLdif(IEnumerable<string> lines)
    {
        string? logical = null;
        foreach (string line in lines)
        {
            if (line.StartsWith(' '))
            {
                if (string.IsNullOrEmpty(logical))
                {
                    throw new IOException("Unexpected continuation in the Carbonio LDAP configuration.");
                }

                if (logical.Length + line.Length > 16384)
                {
                    throw new IOException("An LDAP continuation exceeds the configuration limit.");
                }

                logical += line[1..];
                continue;
            }

            if (logical is not null)
            {
                yield return logical;
            }

            logical = line;
        }

        if (logical is not null)
        {
            yield return logical;
        }
    }

    internal sealed record PostgresCluster(string Process, string Data, int Port, string Socket, uint Uid);

    internal static PostgresCluster FindPostgresCluster(string proc, CancellationToken token = default)
    {
        var processes = new Dictionary<int, (int Parent, string Path, uint Uid)>();
        foreach (string process in Directory.EnumerateDirectories(proc))
        {
            token.ThrowIfCancellationRequested();
            if (!int.TryParse(Path.GetFileName(process), NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
            {
                continue;
            }

            try
            {
                if (File.ReadAllText(Path.Combine(process, "comm")).Trim() is not ("postgres" or "postmaster"))
                {
                    continue;
                }

                string[] status = File.ReadAllLines(Path.Combine(process, "status"));
                string parent = status.FirstOrDefault(line => line.StartsWith("PPid:", StringComparison.Ordinal)) ?? "PPid:";
                string uids = status.FirstOrDefault(line => line.StartsWith("Uid:", StringComparison.Ordinal)) ?? "Uid:";
                string[] users = uids[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (!int.TryParse(parent.AsSpan(5).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int ppid) || users.Length < 2
                    || !uint.TryParse(users[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint uid))
                {
                    throw new IOException("Could not identify the local PostgreSQL parent process.");
                }

                processes.Add(pid, (ppid, process, uid));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // A short-lived process left /proc while it was being inspected.
            }
        }

        PostgresCluster? cluster = null;
        foreach (var (pid, (parent, process, uid)) in processes)
        {
            if (processes.ContainsKey(parent))
            {
                continue;
            }

            if (cluster is not null)
            {
                throw new IOException("Several local PostgreSQL clusters are running. Could not select the one used by Carbonio.");
            }

            if (proc == "/proc" && (uid == 0 || Native.Account("postgres")?.Uid != uid))
            {
                throw new IOException("Could not verify the PostgreSQL process owner.");
            }

            string cwd = Path.Combine(process, "cwd");
            string path = DirectoryPath(new DirectoryInfo(cwd).LinkTarget ?? "", "PostgreSQL process data");
            string[] state = CarbonioInventory.ReadFile(Path.Combine(cwd, "postmaster.pid"), 16384).Split('\n');
            if (state.Length < 8 || state[0] != pid.ToString(CultureInfo.InvariantCulture) || state[7].Trim() != "ready"
                || !int.TryParse(state[3], NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535
                || !IsAbsolutePath(state[4]))
            {
                throw new IOException($"Could not confirm local PostgreSQL data and Unix socket for process {pid}.");
            }

            string data = DirectoryPath(state[1], "PostgreSQL data");
            if (Native.ResolvePath(data) != Native.ResolvePath(path))
            {
                throw new IOException($"Could not confirm the local PostgreSQL data directory for process {pid}.");
            }

            cluster = new PostgresCluster(process, data, port, state[4], uid);
        }

        return cluster ?? throw new IOException("No active local PostgreSQL cluster was found.");
    }

    private static string ReadPostgresConfiguration(PostgresCluster cluster, CancellationToken token)
    {
        var owner = Native.Account("postgres");
        if (owner is null || owner.Uid == 0 || cluster.Uid != owner.Uid || Native.Stat(Native.ResolvePath(cluster.Data))?.Uid != owner.Uid)
        {
            throw new IOException($"Could not identify the local Unix owner of PostgreSQL data at {cluster.Data}.");
        }

        string exe = Native.ResolvePath(Path.Combine(cluster.Process, "exe"));
        string bin = Path.GetDirectoryName(exe) ?? "";
        if (Path.GetFileName(exe) is not ("postgres" or "postmaster") || !IsPostgresBinDirectory(bin) || !IsSystemExecutable(exe))
        {
            throw new IOException("Could not verify the installed PostgreSQL server executable.");
        }

        // The socket queried by psql and the endpoint registered with Carbonio must both
        // belong to this exact server. A matching port in postmaster.pid alone is insufficient.
        string? network = new FileInfo(Path.Combine(cluster.Process, "ns/net")).LinkTarget;
        if (network is null || network != new FileInfo("/proc/self/ns/net").LinkTarget || !OwnsListeners(cluster, token))
        {
            throw new CarbonioPostgresBindingException();
        }

        string client = Path.Combine(bin, "psql");
        if (!File.Exists(client))
        {
            client = "/usr/bin/psql";
        }

        if (!IsSystemExecutable(client))
        {
            throw new IOException("The psql client is required to confirm the configuration of local PostgreSQL.");
        }

        return CarbonioInventory.ReadOutput("runuser",
            ["--user", owner.Name, "--", "/usr/bin/env", "-i", $"HOME={owner.Home}", "LC_ALL=C", client,
             "--no-psqlrc", "--no-password", "--quiet", "--tuples-only", "--no-align", "--set=ON_ERROR_STOP=1",
             "--host", cluster.Socket, "--port", cluster.Port.ToString(CultureInfo.InvariantCulture), "--username", owner.Name,
             "--dbname", "postgres", "--command", PostgresCommand], token)
            ?? throw new IOException($"Could not read local PostgreSQL settings over {cluster.Socket} on port {cluster.Port} as {owner.Name}.");
    }

    internal static bool OwnsListeners(PostgresCluster cluster, CancellationToken token)
    {
        var sockets = new HashSet<string>(StringComparer.Ordinal);
        foreach (string fd in Directory.EnumerateFileSystemEntries(Path.Combine(cluster.Process, "fd")))
        {
            token.ThrowIfCancellationRequested();
            if (new FileInfo(fd).LinkTarget is { } target && target.StartsWith("socket:[", StringComparison.Ordinal))
            {
                sockets.Add(target);
            }
        }

        string port = cluster.Port.ToString("X4", CultureInfo.InvariantCulture);
        string socket = Path.Combine(cluster.Socket, ".s.PGSQL." + cluster.Port.ToString(CultureInfo.InvariantCulture));
        bool tcp = false;
        foreach (string line in File.ReadLines(Path.Combine(cluster.Process, "net/tcp")))
        {
            token.ThrowIfCancellationRequested();
            string[] columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length > 9 && columns[3] == "0A" && (columns[1] == "0100007F:" + port || columns[1] == "00000000:" + port))
            {
                if (tcp || !sockets.Contains($"socket:[{columns[9]}]"))
                {
                    return false;
                }

                tcp = true;
            }
        }

        foreach (string line in File.ReadLines(Path.Combine(cluster.Process, "net/unix")))
        {
            token.ThrowIfCancellationRequested();
            string[] columns = line.Split((char[]?)null, 8, StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length == 8 && columns[3] == "00010000" && columns[7] == socket)
            {
                return tcp && sockets.Contains($"socket:[{columns[6]}]");
            }
        }

        return false;
    }

    internal static IReadOnlyList<string> ReadPostgresPaths(string data, string configuration)
    {
        const string component = "PostgreSQL";
        var paths = new HashSet<string>(StringComparer.Ordinal) { data, DirectoryPath(Path.Combine(data, "pg_wal"), component) };
        string tablespaces = DirectoryPath(Path.Combine(data, "pg_tblspc"), component);
        paths.Add(tablespaces);
        foreach (string tablespace in Directory.EnumerateFileSystemEntries(tablespaces))
        {
            paths.Add(DirectoryPath(tablespace, "PostgreSQL tablespace"));
        }

        try
        {
            using var json = JsonDocument.Parse(configuration);
            var root = json.RootElement;
            string connected = DirectoryPath(root.GetProperty("data").GetString() ?? "", component);
            if (Native.ResolvePath(connected) != Native.ResolvePath(data))
            {
                throw new IOException("The local PostgreSQL connection returned a different data directory from the running process.");
            }

            string config = FilePath(root.GetProperty("config").GetString() ?? "", "PostgreSQL configuration");
            paths.Add(config);
            string folder = Path.GetDirectoryName(config)!;
            string[] parts = folder.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts is ["etc", "postgresql", _, _])
            {
                paths.Add(folder);
            }

            string fragments = Path.Combine(folder, "conf.d");
            if (Directory.Exists(fragments))
            {
                paths.Add(DirectoryPath(fragments, "PostgreSQL configuration"));
            }

            foreach (var file in root.GetProperty("files").EnumerateArray())
            {
                // TLS configuration may name files relative to the data directory.
                paths.Add(FilePath(Path.Combine(data, file.GetString() ?? ""), "PostgreSQL configuration"));
            }

            if (root.GetProperty("crl_directory").GetString() is { Length: > 0 } directory)
            {
                string crl = DirectoryPath(Path.Combine(data, directory), "PostgreSQL certificate revocation");
                paths.Add(crl);
                foreach (var link in new DirectoryInfo(crl).EnumerateFiles().Where(file => file.LinkTarget is not null))
                {
                    paths.Add(FilePath(link.FullName, "PostgreSQL certificate revocation"));
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new IOException("Could not read local PostgreSQL configuration paths.", ex);
        }

        return paths.Order(StringComparer.Ordinal).ToArray();
    }

    private static bool IsPostgresBinDirectory(string path)
    {
        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string version = parts switch
        {
            ["usr", "bin"] => "0",
            ["usr", "lib", "postgresql", var debian, "bin"] => debian,
            ["usr", var pgdg, "bin"] when pgdg.StartsWith("pgsql-", StringComparison.Ordinal) => pgdg[6..],
            _ => "",
        };
        return int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    internal static bool IsSystemExecutable(string path)
    {
        string real = Native.ResolvePath(path);
        if (!File.Exists(real) || !Native.IsRegularFile(real))
        {
            return false;
        }

        // Check the installed executable as well as each directory that could replace it.
        for (string? item = real; item is not null; item = Path.GetDirectoryName(item))
        {
            if (Native.Stat(item) is not { Uid: 0, Mode: var mode } || (mode & 0x12) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAbsolutePath(string path) => Path.IsPathFullyQualified(path) && !path.Any(char.IsControl);

    private static string DirectoryPath(string path, string component) =>
        IsAbsolutePath(path) && Directory.Exists(path) && Native.ResolvePath(path) != "/" ? ArchivePath(path, component)
            : throw new IOException($"Could not verify the {component} directory '{path}'.");

    private static string FilePath(string path, string component)
    {
        try
        {
            if (IsAbsolutePath(path) && Native.IsRegularFile(path))
            {
                return ArchivePath(path, component);
            }
        }
        catch (FileNotFoundException ex)
        {
            throw new IOException($"Could not verify the {component} file '{path}'.", ex);
        }

        throw new IOException($"Could not verify the {component} file '{path}'.");
    }

    private static string ArchivePath(string path, string component)
    {
        // Keep the link itself. The archive planner verifies its target and includes both.
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Native.ResolvePath(full) == Native.ResolvePath(path) ? full
            : throw new IOException($"Could not confirm the archive path for {component} at '{path}'.");
    }
}
