using System.Globalization;
using System.Text.Json;
using Custos.Core.Monitor;
using Custos.Service.Platform;
using Microsoft.Data.Sqlite;

namespace Custos.Service.Agent;

/// <summary>
/// A reservation is durable before invoking the operation. A crash between an effect and
/// the second commit leaves an indeterminate outcome, never permission to replay the effect.
/// The journal lives in the service's private database folder, separate from the report queue.
/// </summary>
internal sealed class WorkspaceJournal(string file)
{
    private bool TrustedStorage()
    {
        if (Native.Stat(Path.GetDirectoryName(file)!) is not { } folder || folder.Uid != Native.geteuid()
            || (folder.Mode & 0xf012) != 0x4000)
        {
            return false;
        }
        foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
        {
            if (Native.Stat(file + suffix) is { } item && (item.Uid != folder.Uid || (item.Mode & 0xf012) != 0x8000))
            {
                return false;
            }
        }
        return true;
    }

    internal async Task<CommandOutcome> RunAsync(MonitorCommand command, Func<Task<CommandOutcome>> run)
    {
        if (command.ExpiresAt is not { } expires || expires <= DateTimeOffset.UtcNow)
        {
            return CommandOutcome.WorkspaceError("expired");
        }

        if (!TrustedStorage())
        {
            return CommandOutcome.WorkspaceError("unavailable", CommandStatuses.Failed);
        }

        string digest = WorkspaceFiles.Hash(string.Create(CultureInfo.InvariantCulture,
            $"{command.Kind}\0{expires.UtcTicks}\0{command.Payload.GetRawText()}"));
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Pooling = false, Cache = SqliteCacheMode.Private, DefaultTimeout = 5,
        }.ToString());
        db.Open();
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var query = db.CreateCommand();
        query.CommandText = """
            PRAGMA synchronous=FULL;
            PRAGMA secure_delete=ON;
            CREATE TABLE IF NOT EXISTS operations (
                id TEXT PRIMARY KEY, digest TEXT NOT NULL, expires INTEGER NOT NULL, result BLOB
            );
            """;
        query.ExecuteNonQuery();

        query.Parameters.AddWithValue("$id", command.Id);
        query.Parameters.AddWithValue("$digest", digest);
        query.Parameters.AddWithValue("$expires", expires.ToUnixTimeSeconds());

        using (var transaction = db.BeginTransaction())
        {
            query.Transaction = transaction;
            query.CommandText = """
                DELETE FROM operations WHERE expires < unixepoch() - 86400;
                UPDATE operations SET result = NULL WHERE result IS NOT NULL AND expires < unixepoch();
                """;
            query.ExecuteNonQuery();
            query.CommandText = """
                INSERT OR IGNORE INTO operations (id, digest, expires)
                    SELECT $id, $digest, $expires WHERE (SELECT count(*) FROM operations) < 4096;
                """;
            if (query.ExecuteNonQuery() != 1)
            {
                query.CommandText = "SELECT digest, result FROM operations WHERE id = $id";
                using var reader = query.ExecuteReader();
                if (!reader.Read())
                {
                    return CommandOutcome.WorkspaceError("unavailable", CommandStatuses.Failed);
                }
                if (reader.GetString(0) != digest)
                {
                    return CommandOutcome.WorkspaceError("conflict");
                }
                if (reader.IsDBNull(1))
                {
                    return CommandOutcome.WorkspaceError("unknown", CommandStatuses.Failed);
                }

                var prior = JsonSerializer.Deserialize(reader.GetFieldValue<byte[]>(1), MonitorJsonContext.Default.CommandResultBody)
                    ?? throw new JsonException();
                return new CommandOutcome(prior.Status, null) { Workspace = prior.Workspace };
            }
            transaction.Commit();
        }

        // Do not keep a transaction open during a check or while waiting for the remote helper.
        var outcome = await run().ConfigureAwait(false);
        var body = new CommandResultBody { Status = outcome.Status, Workspace = outcome.Workspace };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body, MonitorJsonContext.Default.CommandResultBody);
        if (bytes.Length > 48 * 1024)
        {
            outcome = CommandOutcome.WorkspaceError("internal_error", CommandStatuses.Failed);
            body = new CommandResultBody { Status = outcome.Status, Workspace = outcome.Workspace };
            bytes = JsonSerializer.SerializeToUtf8Bytes(body, MonitorJsonContext.Default.CommandResultBody);
        }
        query.Transaction = null;
        query.CommandText = "UPDATE operations SET result = $result WHERE id = $id AND digest = $digest AND result IS NULL";
        query.Parameters.AddWithValue("$result", bytes);
        return query.ExecuteNonQuery() == 1 ? outcome : CommandOutcome.WorkspaceError("unknown", CommandStatuses.Failed);
    }
}
