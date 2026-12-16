using System.Globalization;
using System.Text;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>Local evidence for a Linux workspace. Cluster metadata stays on the executor.</summary>
public sealed record DbSocketInfo(DbServerInfo Server, string Cluster, IReadOnlyDictionary<string, string> Identities,
    bool TooMany);

public sealed partial class ProcessDbClient
{
    // One fixed query per socket. Hex names preserve spaces and non-ASCII names and cannot inject a record.
    private const string PostgresInventory = """
        SET search_path = pg_catalog;
        SELECT 'v', encode(convert_to(current_setting('server_version'),'UTF8'),'hex'),
               current_setting('port'), system_identifier::text
          FROM pg_control_system() WHERE inet_client_addr() IS NULL;
        SELECT 'd', encode(convert_to(datname::text,'UTF8'),'hex'), oid::text FROM pg_database
          WHERE datallowconn AND NOT datistemplate AND datname <> 'postgres'
          ORDER BY oid LIMIT 129;
        """;

    private const string MySqlInventory = """
        SELECT 'v', HEX(VERSION()), @@port, @@server_id, @@lower_case_table_names, HEX(@@datadir);
        SHOW GLOBAL VARIABLES WHERE Variable_name = 'server_uuid';
        SELECT 'd', HEX(CONVERT(SCHEMA_NAME USING utf8mb4)) FROM information_schema.SCHEMATA
          WHERE SCHEMA_NAME NOT IN ('information_schema','performance_schema','sys','mysql')
          ORDER BY SCHEMA_NAME LIMIT 129;
        """;

    private void CheckSocket()
    {
        if (!OperatingSystem.IsLinux() || CustosEdition.IsLegacy || account is not null || !DbEngines.IsSqlDump(_server.Engine)
            || local is not { SocketOnly: true, Socket: { Length: > 1 } socket }
            || !socket.StartsWith('/') || socket.Contains(',') || socket.Any(char.IsControl)
            || local.RunAs is not null && local.RunUser is null || _server.Host != "localhost"
            || _server.CredentialId is not null || _server.Port is not (>= 1 and <= 65535))
        {
            throw new DbException(Messages.DbOutputInvalid);
        }
    }

    private ProcessDump LaunchSocket(string tool, List<string> args, CancellationToken token)
    {
        CheckSocket();
        // Clear inherited PGHOSTADDR/PGSERVICE, login files and injected tool options. Rebuild the
        // environment once more after PAM/runuser, which otherwise supplies the peer's home directory.
        var clean = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin", ["LC_ALL"] = "C", ["HOME"] = "/dev/null",
            ["PGPASSFILE"] = "/dev/null/custos", ["PGCONNECT_TIMEOUT"] = "5", ["PGCLIENTENCODING"] = "UTF8",
            ["MYSQL_TEST_LOGIN_FILE"] = "/dev/null/custos",
        };
        return local is { RunAs: { } user, RunUser: { } runuser }
            ? ProcessDump.Start(runuser, ["-u", user, "--", "/usr/bin/env", "-i",
                .. clean.Select(kv => kv.Key + "=" + kv.Value), tool, .. args], clean, null, token, isolated: true)
            : ProcessDump.Start(tool, args, clean, null, token, isolated: true);
    }

    /// <summary>Probe a trusted, explicitly selected Unix socket. Never run pg_dumpall or list grants.</summary>
    public DbSocketInfo InspectSocket(CancellationToken cancellationToken)
    {
        CheckSocket();
        List<string> args = IsPostgres
            ? [.. PostgresConnection("postgres"), "-X", "-A", "-q", "-t", "-F", "\t", "-v", "ON_ERROR_STOP=1",
                "-c", PostgresInventory]
            : [.. MySqlConnection(), "--connect-timeout=5", "--batch", "--skip-column-names", "--local-infile=0",
                "--skip-reconnect", "-e", MySqlInventory];
        using var process = LaunchSocket(QueryTool(), args, cancellationToken);
        var bytes = new byte[128 * 1024];
        int offset = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = process.Output.Read(bytes.AsSpan(offset));
            if (read == 0)
            {
                break;
            }
            offset += read;
            if (offset >= bytes.Length)
            {
                throw new DbException(Messages.DbOutputInvalid);
            }
        }
        var result = process.WaitForExit();
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Code != 0)
        {
            throw new DbException(Messages.DbNoVisible);
        }
        return ReadSocketInventory(Encoding.ASCII.GetString(bytes, 0, offset), IsPostgres, Port);
    }

    internal static DbSocketInfo ReadSocketInventory(string output, bool postgres, int port)
    {
        static DbException Invalid() => new(Messages.DbOutputInvalid);
        static bool Number(string value) => ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number.ToString(CultureInfo.InvariantCulture) == value;
        static string Decode(string hex)
        {
            try
            {
                return new UTF8Encoding(false, true).GetString(Convert.FromHexString(hex));
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
            {
                throw Invalid();
            }
        }

        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length is 0 or > 131)
        {
            throw Invalid();
        }
        string[] header = lines[0].Split('\t');
        if (header.Length != (postgres ? 4 : 6) || header[0] != "v" || !Number(header[3])
            || !int.TryParse(header[2], NumberStyles.None, CultureInfo.InvariantCulture, out int actualPort)
            || actualPort != port && (postgres || actualPort != 0)
            || postgres && header[3] == "0" || !postgres && header[4] is not ("0" or "1" or "2"))
        {
            throw Invalid();
        }
        string cluster = header[3];
        string version = Decode(header[1]);
        string? data = postgres ? null : Decode(header[5]);
        var names = new List<string>();
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var objectIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 1; i < lines.Length; i++)
        {
            string[] row = lines[i].Split('\t');
            if (!postgres && i == 1 && row is ["server_uuid", var serverUuid] && Guid.TryParseExact(serverUuid, "D", out _))
            {
                cluster += "/" + serverUuid;
                continue;
            }
            if (row.Length != (postgres ? 3 : 2) || row[0] != "d")
            {
                throw Invalid();
            }
            string name = Decode(row[1]);
            if (postgres && (!Number(row[2]) || row[2] == "0" || !objectIds.Add(row[2]) || !ids.TryAdd(name, row[2])))
            {
                throw Invalid();
            }
            names.Add(name);
        }
        return new DbSocketInfo(new DbServerInfo(version, names, data) { CaseSensitiveNames = postgres || header[4] == "0" },
            cluster, ids, names.Count > 128);
    }
}
