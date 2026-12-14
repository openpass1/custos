#if !CUSTOS_LEGACY
using Custos.Core.Model;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Custos.Core.Databases;

/// <summary>Take an online snapshot, including committed pages in the WAL. Never copy a live .db file by itself.</summary>
internal sealed class SqliteDbClient(TaskDatabaseServer server) : IDbClient
{
    public DbServerInfo Inspect(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string source = Source();
        try
        {
            using var connection = Open(source, SqliteOpenMode.ReadOnly);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA schema_version";
            _ = command.ExecuteScalar();
            return new DbServerInfo(connection.ServerVersion, [Path.GetFileName(source)], source);
        }
        catch (SqliteException ex)
        {
            throw Error(ex.SqliteErrorCode);
        }
    }

    private string Source()
    {
        string? path = server.DatabasePath;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)
            || path.Any(char.IsControl) || Path.GetFileName(path).Length > 255)
        {
            throw new DbException(Messages.DbSqliteSource);
        }

        // sqlite3_open_v2 also opens an empty file. Never report that as a successful backup.
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[16];
            input.ReadExactly(header);
            if (!header.SequenceEqual("SQLite format 3\0"u8))
            {
                throw new DbException(Messages.DbSqliteSource);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DbException(Messages.DbSqliteSource);
        }
        return path;
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 5,
        }.ToString());
        try
        {
            connection.Open();
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA trusted_schema = OFF;";
            pragma.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string source = Source();
        if (!string.Equals(database, Path.GetFileName(source), StringComparison.Ordinal))
        {
            throw new DbException(Messages.DbNativeBadName);
        }

        return NativeDb.Stage(null, ".sqlite", path =>
        {
            try
            {
                using var input = Open(source, SqliteOpenMode.ReadOnly);
                using var output = Open(path, SqliteOpenMode.ReadWriteCreate);
                // Keep a read transaction for a stable snapshot even under continuous writes.
                using var transaction = input.BeginTransaction(deferred: true);
                using (var backup = raw.sqlite3_backup_init(output.Handle!, "main", input.Handle!, "main"))
                {
                    if (backup.IsInvalid)
                    {
                        throw Error(raw.sqlite3_errcode(output.Handle!));
                    }
                    int status;
                    do
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        status = raw.sqlite3_backup_step(backup, 256);
                    }
                    while (status == raw.SQLITE_OK);
                    if (status != raw.SQLITE_DONE)
                    {
                        throw Error(status);
                    }
                }
                transaction.Commit();

                using var check = output.CreateCommand();
                check.CommandText = "PRAGMA quick_check(1)";
                using var registration = cancellationToken.Register(() => raw.sqlite3_interrupt(output.Handle!));
                if (!string.Equals(check.ExecuteScalar() as string, "ok", StringComparison.Ordinal))
                {
                    throw new DbException(Messages.DbOutputInvalid);
                }
            }
            catch (SqliteException ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw Error(ex.SqliteErrorCode);
            }
        }, cancellationToken);
    }

    private static DbException Error(int code) => new(Messages.Format(Messages.DbSqliteFailed, code));
}
#endif
