#if !CUSTOS_LEGACY
using System.Text;
using Custos.Core.Model;

namespace Custos.Core.Databases;

public sealed partial class ProcessDbClient
{
    /// <summary>
    /// Check the selected Nextcloud release and its storage layout against a single saved TCP source.
    /// Neither the site path nor a value from config.php is ever part of a SQL statement.
    /// No client output (including connection diagnostics) is returned to the caller.
    /// </summary>
    public bool CheckNextcloudStorage(string dataDirectory, string release, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Bind the schema to the verified distribution. Only fixed SQL fragments enter the query.
        string? migration = release switch
        {
            "32.0.5" => " AND (SELECT MAX(version) FROM oc_migrations WHERE app = 'core') = '33000Date20251209123503';",
            "32.0.15" => " AND (SELECT MAX(version) FROM oc_migrations WHERE app = 'core') = '34000Date20260318095645';",
            _ => null,
        };
        if (migration is null || !DbEngines.IsSqlDump(_server.Engine) || _server.AllDatabases || _server.Exclude is not { Count: 0 }
            || _server.Include is not [{ Length: > 0 and <= 64 } name] || IsPostgres && name.Length > 63
            || name.StartsWith('-')
            || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            || DbTools.SystemDatabases(_server.Engine).Contains(name, StringComparer.OrdinalIgnoreCase)
            || IsPostgres && name.Equals("postgres", StringComparison.OrdinalIgnoreCase)
            || local is not null || string.IsNullOrWhiteSpace(_server.CredentialId) || string.IsNullOrWhiteSpace(account?.User)
            || string.IsNullOrEmpty(_server.Host) || Host.Length == 0 || Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || !Host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':') || Port is < 1 or > 65535
            || string.IsNullOrEmpty(dataDirectory) || !dataDirectory.StartsWith('/') || dataDirectory.Length is 1 or > 4096
            || dataDirectory.Contains("//", StringComparison.Ordinal) || dataDirectory.Any(char.IsControl)
            || dataDirectory.Split('/').Any(c => c is "." or ".."))
        {
            return false;
        }

        try
        {
            string tool = QueryTool();
            // Check the schema before touching application tables. Refuse views, foreign tables,
            // partial schemas and remnants of external mounts even after disabling the app.
            if (!Matches(IsPostgres ? NextcloudPgSchema : NextcloudMySqlSchema, "1"))
            {
                return false;
            }

            string expected = "local::" + dataDirectory.TrimEnd('/') + "/";
            string hex = Convert.ToHexString(Encoding.UTF8.GetBytes(expected));
            return Matches((IsPostgres ? NextcloudPgStorage : NextcloudMySqlStorage) + migration, hex);

            bool Matches(string query, string expectedRow)
            {
                List<string> args = IsPostgres
                    ? [.. PostgresConnection(name), "-X", "-A", "-t", "-q", "-v", "ON_ERROR_STOP=1", "-c", query]
                    : ["--no-defaults", .. MySqlConnection(), $"--connect-timeout={ConnectTimeoutSeconds}",
                        "--batch", "--skip-column-names", "--skip-reconnect", "--local-infile=0", $"--database={name}", "-e", query];
                string result = Query(tool, args, token);
                token.ThrowIfCancellationRequested();
                return result.Equals(expectedRow + "\n", StringComparison.OrdinalIgnoreCase)
                    || result.Equals(expectedRow + "\r\n", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
    }

    // Both clients close the read-only transaction on disconnect. The fixed prefix and
    // migration identifiers are for the installation tested by the Nextcloud restore lab.
    private const string NextcloudPgBegin = """
        BEGIN READ ONLY;
        SET LOCAL search_path = pg_catalog, public, pg_temp;
        SET LOCAL row_security = off;
        """;
    private const string NextcloudMySqlBegin = "START TRANSACTION READ ONLY;";
    private const string NextcloudTables = """
        ('oc_appconfig','oc_migrations','oc_users','oc_storages','oc_storages_credentials',
         'oc_mounts','oc_filecache','oc_share','oc_share_external')
        """;
    private const string NextcloudExcludedTables = """
        (LEFT(table_name, 3) <> 'oc_' OR table_name IN ('oc_external_mounts','oc_external_config'))
        """;
    private const string NextcloudPgSchema = $"""
        {NextcloudPgBegin}
        SELECT 1 WHERE
          (SELECT COUNT(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
           WHERE n.nspname = 'public' AND c.relname IN {NextcloudTables}
             AND c.relkind = 'r' AND c.relpersistence = 'p' AND NOT c.relhassubclass AND NOT c.relrowsecurity) = 9
          AND NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND {NextcloudExcludedTables});
        """;
    private const string NextcloudMySqlSchema = $"""
        {NextcloudMySqlBegin}
        SELECT 1 WHERE
          (SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE()
           AND table_name IN {NextcloudTables} AND table_type = 'BASE TABLE' AND engine = 'InnoDB') = 9
          AND NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND {NextcloudExcludedTables});
        """;

    // AppManager treats a group list as enabled. Only an explicit 'no' is disabled.
    // Opt in the distribution's stock apps only. In particular files_external, encryption,
    // end_to_end_encryption and third-party storage providers cannot pass this list.
    private const string NextcloudStorage = """
        FROM oc_storages s
        WHERE s.id LIKE 'local::/%'
          AND (SELECT COUNT(*) FROM oc_storages WHERE id LIKE 'local::/%') = 1
          AND EXISTS (SELECT 1 FROM oc_migrations WHERE app = 'core' AND version = '33000Date20251209123503')
          AND EXISTS (SELECT 1 FROM oc_migrations WHERE app = 'core' AND version = '32000Date20250806110519')
          AND EXISTS (SELECT 1 FROM oc_appconfig WHERE appid = 'files' AND configkey = 'enabled' AND configvalue = 'yes')
          AND NOT EXISTS (SELECT 1 FROM oc_appconfig WHERE appid = 'core' AND configkey = 'encryption_enabled'
                          AND (configvalue IS NULL OR configvalue <> 'no'))
          AND NOT EXISTS (SELECT 1 FROM oc_appconfig WHERE configkey = 'enabled'
                          AND (configvalue IS NULL OR configvalue <> 'no')
                          AND appid NOT IN (
                            'activity','app_api','bruteforcesettings','circles','cloud_federation_api','comments',
                            'contactsinteraction','dashboard','dav','federatedfilesharing','federation','files',
                            'files_downloadlimit','files_pdfviewer','files_reminders','files_sharing','files_trashbin',
                            'files_versions','firstrunwizard','logreader','lookup_server_connector','nextcloud_announcements',
                            'notifications','oauth2','password_policy','photos','privacy','profile','provisioning_api',
                            'recommendations','related_resources','serverinfo','settings','sharebymail','support',
                            'survey_client','systemtags','text','theming','twofactor_backupcodes','updatenotification',
                            'user_status','viewer','weather_status','webhook_listeners','workflowengine'))
          AND NOT EXISTS (SELECT 1 FROM oc_storages_credentials)
          AND NOT EXISTS (SELECT 1 FROM oc_share_external)
          AND NOT EXISTS (SELECT 1 FROM oc_share WHERE share_type IS NULL OR share_type NOT IN (0,1,2,3))
          AND EXISTS (SELECT 1 FROM oc_storages WHERE id LIKE 'home::_%')
          AND NOT EXISTS (SELECT 1 FROM oc_storages st WHERE st.id IS NULL OR st.available IS NULL OR st.available <> 1
                          OR (st.id NOT LIKE 'local::/%' AND NOT EXISTS
                              (SELECT 1 FROM oc_users u WHERE st.id = CONCAT('home::', u.uid))))
          AND NOT EXISTS (SELECT 1 FROM oc_mounts m LEFT JOIN oc_storages st ON st.numeric_id = m.storage_id
                          WHERE st.numeric_id IS NULL OR LOWER(m.mount_provider_class) LIKE '%external%')
          AND EXISTS (SELECT 1 FROM oc_filecache)
          AND NOT EXISTS (SELECT 1 FROM oc_filecache f LEFT JOIN oc_storages st ON st.numeric_id = f.storage
                          WHERE st.numeric_id IS NULL OR f.encrypted IS NULL OR f.encrypted <> 0
                             OR f.unencrypted_size IS NULL OR f.unencrypted_size <> 0)
        """;
    private const string NextcloudPgStorage = $"""
        {NextcloudPgBegin}
        SELECT encode(convert_to(s.id, 'UTF8'), 'hex') {NextcloudStorage}
        """;
    private const string NextcloudMySqlStorage = $"""
        {NextcloudMySqlBegin}
        SELECT HEX(s.id) {NextcloudStorage}
        """;
}
#endif
