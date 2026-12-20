using System.Globalization;
using System.Text;

namespace Custos.Core.Databases;

/// <summary>Fixed local probes and a bounded reply shared by the Linux agent and the standalone SSH helper.</summary>
internal sealed record SocketInventory(string Version, List<string> Databases, string? DataDir, bool CaseSensitiveNames,
    string Cluster, IReadOnlyDictionary<string, string> Identities)
{
    internal const int ByteLimit = 128 * 1024;
    internal bool TooMany => Databases.Count > 128;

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

    internal static string[] QueryArguments(bool postgres) => postgres
        ? ["-X", "-A", "-q", "-t", "-F", "\t", "-v", "ON_ERROR_STOP=1", "-c", PostgresInventory]
        : ["--connect-timeout=5", "--batch", "--skip-column-names", "--local-infile=0", "--skip-reconnect", "-e", MySqlInventory];

    internal static Dictionary<string, string?> CleanEnvironment() => new(StringComparer.Ordinal)
    {
        ["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin", ["LC_ALL"] = "C", ["HOME"] = "/dev/null",
        ["PGPASSFILE"] = "/dev/null/custos", ["PGCONNECT_TIMEOUT"] = "5", ["PGCLIENTENCODING"] = "UTF8",
        ["MYSQL_TEST_LOGIN_FILE"] = "/dev/null/custos",
    };

    internal static SocketInventory Parse(string output, bool postgres, int port)
    {
        static InvalidDataException Invalid() => new();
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
        return new SocketInventory(version, names, data, postgres || header[4] == "0", cluster, ids);
    }
}
