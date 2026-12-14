#if !CUSTOS_LEGACY
using System.Globalization;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>A Firebird server has no general database catalog. Connect to exactly one server-side alias or path.</summary>
internal sealed class FirebirdClient(TaskDatabaseServer server, DbAccount? account) : IDbClient
{
    public DbServerInfo Inspect(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (address, name) = Database();
        var env = Credentials();
        NativeDb.RequireTools(server);
        string tool = File.Exists(Path.Combine(server.BinDir, DbTools.ExeName("isql-fb"))) ? "isql-fb" : "isql";
        const string query = "set heading off;\nselect rdb$get_context('SYSTEM', 'ENGINE_VERSION') from rdb$database;\nquit;\n";
        string version = NativeDb.Run(server, tool, ["-q", "-b", address], cancellationToken, query, env, query: true).Trim();
        if (!Version.TryParse(version, out _))
        {
            throw new DbException(Messages.Format(Messages.DbNativeBadResponse, DbTools.ExeName(tool)));
        }

        return new DbServerInfo(version, [name], null) { CaseSensitiveNames = true };
    }

    public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (address, name) = Database();
        if (!string.Equals(database, name, StringComparison.Ordinal))
        {
            throw new DbException(Messages.DbFirebirdSource);
        }

        var env = Credentials();
        return NativeDb.Stage(null, ".fbk", path =>
        {
            NativeDb.Run(server, "gbak", ["-b", address, path], cancellationToken, env: env);
            // A plain gbak file starts with rec_burp, att_backup_format and its four-byte value.
            using var file = File.OpenRead(path);
            if (file.Length < 8 || file.ReadByte() != 0 || file.ReadByte() != 2 || file.ReadByte() != 4)
            {
                throw new DbException(Messages.DbFirebirdBackupInvalid);
            }
        }, cancellationToken);
    }

    private Dictionary<string, string> Credentials()
    {
        if (account is null || string.IsNullOrWhiteSpace(account.User) || account.User.Any(char.IsControl)
            || string.IsNullOrEmpty(account.Password) || account.Password.Contains('\0', StringComparison.Ordinal))
        {
            throw new DbException(Messages.DbAccountMissing);
        }

        // libfbclient reads these for both utilities. The arguments and SQL text contain no credentials.
        return new() { ["ISC_USER"] = account.User, ["ISC_PASSWORD"] = account.Password };
    }

    private (string Address, string Name) Database()
    {
        string host = NativeDb.Host(server);
        if (host.Contains(':', StringComparison.Ordinal))
        {
            host = $"[{host}]";
        }

        // A server can run a different OS. Validate both path syntaxes and keep the original for gbak.
        string? path = server.DatabasePath;
        if (string.IsNullOrWhiteSpace(path) || path != path.Trim() || path.Any(char.IsControl))
        {
            throw new DbException(Messages.DbFirebirdSource);
        }

        string normalized = path.Replace('\\', '/');
        bool drive = normalized.Length >= 3 && char.IsAsciiLetter(normalized[0]) && normalized[1..3] == ":/";
        if (!drive && !normalized.StartsWith('/') && normalized.Contains('/', StringComparison.Ordinal)
            || normalized.StartsWith("//", StringComparison.Ordinal)
            || normalized.AsSpan(drive ? 2 : 0).Contains(':')
            || normalized.Split('/').Any(s => s is "." or "..")
            || normalized.EndsWith('/'))
        {
            throw new DbException(Messages.DbFirebirdSource);
        }

        int port = server.Port ?? DbEngines.DefaultPort(DbEngines.Firebird);
        return (string.Create(CultureInfo.InvariantCulture, $"{host}/{port}:{path}"), normalized[(normalized.LastIndexOf('/') + 1)..]);
    }
}
#endif
