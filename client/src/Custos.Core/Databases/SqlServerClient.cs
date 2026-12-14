#if !CUSTOS_LEGACY
using System.Globalization;
using System.Text;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>Full copy-only user database backups, independent of the existing differential base.</summary>
internal sealed class SqlServerClient(TaskDatabaseServer server, DbAccount? account) : IDbClient
{
    private const string Tool = "sqlcmd";
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    public DbServerInfo Inspect(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ServerExport.StagingFolder(server);
        // Keep unavailable user databases in the plan: if one is offline it must fail at backup.
        const string query = """
            SET NOCOUNT ON;
            SELECT 'V:' + CONVERT(varchar(128), SERVERPROPERTY('ProductVersion'));
            SELECT 'D:' + CONVERT(varchar(512), CONVERT(varbinary(256), name), 2)
            FROM sys.databases WHERE database_id > 4 AND source_database_id IS NULL ORDER BY name;
            SELECT 'CUSTOS_DONE';
            GO
            """;
        return ServerExport.ReadInventory(Run(query, query: true, cancellationToken), Tool, Utf16);
    }

    public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(database) || database.Length > 128 || database.Contains('\0', StringComparison.Ordinal))
        {
            throw new DbException(Messages.DbNativeBadName);
        }

        return NativeDb.Stage(ServerExport.StagingFolder(server), ".bak", path =>
        {
            // Bind names as data. sqlcmd parses meta-commands (including GO) before SQL Server
            // parses string literals. Never interpolate plain text, even within quotes.
            string script = $"""
                SET NOCOUNT ON;
                DECLARE @db sysname = CONVERT(nvarchar(128), 0x{Convert.ToHexString(Utf16.GetBytes(database))});
                DECLARE @file nvarchar(max) = CONVERT(nvarchar(max), 0x{Convert.ToHexString(Utf16.GetBytes(path))});
                IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id > 4 AND source_database_id IS NULL
                    AND CONVERT(varbinary(256),name) = CONVERT(varbinary(256),@db))
                    THROW 50000, 'Database unavailable', 1;
                BACKUP DATABASE @db TO DISK = @file WITH COPY_ONLY, CHECKSUM;
                RESTORE VERIFYONLY FROM DISK = @file WITH CHECKSUM;
                SELECT 'CUSTOS_DONE';
                GO
                """;
            ServerExport.Confirm(Run(script, query: false, cancellationToken), Tool);
        }, cancellationToken);
    }

    private string Run(string script, bool query, CancellationToken token)
    {
        var (host, port) = ServerExport.Endpoint(server);
        List<string> arguments =
        [
            "-S", string.Create(CultureInfo.InvariantCulture, $"tcp:{host},{port}"), "-d", "master",
            "-b", "-x", "-l", "15", "-h", "-1", "-W", "-w", "4096",
        ];
        Dictionary<string, string>? env = null;
        if (account is null)
        {
            arguments.Add("-E");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(account.User) || account.User.StartsWith('-') || account.User.Any(char.IsControl)
                || string.IsNullOrEmpty(account.Password) || account.Password.Contains('\0', StringComparison.Ordinal))
            {
                throw new DbException(Messages.DbAccountMissing);
            }

            arguments.Add("-U");
            arguments.Add(account.User);
            env = new() { ["SQLCMDPASSWORD"] = account.Password };
        }

        return NativeDb.Run(server, Tool, arguments, token, script + "\n", env, query);
    }
}
#endif
