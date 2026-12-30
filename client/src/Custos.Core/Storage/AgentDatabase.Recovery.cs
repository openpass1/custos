using System.Text;
using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Model;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Storage;

public sealed partial class AgentDatabase
{
    // One row stores siblings for different destinations, not a chain. A run can fail overall while
    // publishing a valid set on one disk. A name collision can also give each disk a different set name.
    private const int MaxReceiptRowBytes = RecoveryFile.MaxBytes;

    private static string? RecoveryColumn(RunRecord run, IReadOnlyList<RecoveryReceipt>? receipts)
    {
        if (receipts is not { Count: > 0 } || run.FinishedAt is null
            || run.Status is not (RunStatuses.Success or RunStatuses.Warning or RunStatuses.Error))
        {
            return null;
        }

        var targets = new Dictionary<string, DestinationResult?>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in run.Destinations)
        {
            if (target?.DestinationId is { } id && !targets.TryAdd(id, target))
            {
                targets[id] = null;
            }
        }
        var unique = new Dictionary<string, RecoveryReceipt?>(StringComparer.OrdinalIgnoreCase);
        foreach (var receipt in receipts)
        {
            if (receipt?.DestinationId is { } id && !unique.TryAdd(id, receipt))
            {
                unique[id] = null;
            }
        }

        using var buffer = new MemoryStream();
        bool any = false;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var item in unique.Values)
            {
                if (item is null || item.RunId != run.RunId || item.TaskId != run.TaskId
                    || !HasExpectedParent(run.BackupType, item)
                    || targets.GetValueOrDefault(item.DestinationId) is not { Status: RunStatuses.Success } target
                    || target.DestinationId != item.DestinationId || item.SetName != target.SetName)
                {
                    continue;
                }
                try
                {
                    // Validation in WriteSet precedes the first byte of this object.
                    RecoveryFile.WriteSet(writer, item);
                }
                catch (InvalidDataException)
                {
                    // A legacy ID or an unsupported name must not prevent the run itself being saved.
                    continue;
                }
                any = true;
                if (writer.BytesCommitted + writer.BytesPending >= MaxReceiptRowBytes)
                {
                    return null;
                }
            }
            writer.WriteEndArray();
        }
        return any ? Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length) : null;
    }

    private static bool HasExpectedParent(string type, RecoveryReceipt item) => type switch
    {
        BackupTypes.Full => item.PreviousRunId is null,
        BackupTypes.Incremental or BackupTypes.Differential => item.PreviousRunId is not null,
        _ => false,
    };

    /// <summary>Read one destination's exact published lineage from a single local history snapshot.
    /// Missing, expired or ambiguous evidence cannot be replaced from a sibling destination or the media.</summary>
    public RecoveryBundle? GetRecoveryBundle(string taskId, string runId, string destinationId)
    {
        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(destinationId))
        {
            return null;
        }
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = Command(connection, """
            SELECT backup_type, recovery_receipts FROM runs
            WHERE task_id = $task AND run_id = $run AND finished_at IS NOT NULL AND status IN ('success', 'warning', 'error')
              AND application_binding IS NULL AND application_receipts IS NULL
              AND typeof(recovery_receipts) = 'text' AND length(CAST(recovery_receipts AS BLOB)) <= $limit
            """, transaction);
        command.Parameters.AddWithValue("$task", taskId);
        command.Parameters.AddWithValue("$limit", MaxReceiptRowBytes);
        var run = command.Parameters.Add("$run", SqliteType.Text);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sets = new List<RecoveryReceipt>();
        string? childType = null;
        try
        {
            while (sets.Count < RecoveryFile.MaxSets && seen.Add(runId))
            {
                run.Value = runId;
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                {
                    return null;
                }
                string type = reader.GetString(0);
                // A differential can only point to a full, an incremental to a full or an incremental.
                if (childType == BackupTypes.Differential && type != BackupTypes.Full
                    || childType == BackupTypes.Incremental && type == BackupTypes.Differential)
                {
                    return null;
                }
                var item = ReadTargetReceipt(reader.GetString(1), taskId, runId, destinationId);
                if (item is null || !HasExpectedParent(type, item))
                {
                    return null;
                }
                sets.Add(item);
                if (item.PreviousRunId is not { } previous)
                {
                    sets.Reverse();
                    var bundle = new RecoveryBundle(1, sets);
                    RecoveryFile.Validate(bundle);
                    return bundle;
                }
                childType = type;
                runId = previous;
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return null;
        }
    }

    private static RecoveryReceipt? ReadTargetReceipt(string text, string taskId, string runId, string destinationId)
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 2 });
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        RecoveryReceipt? found = null;
        foreach (var entry in document.RootElement.EnumerateArray())
        {
            var item = RecoveryFile.ReadSet(entry);
            if (item.TaskId != taskId || item.RunId != runId)
            {
                return null;
            }
            if (string.Equals(item.DestinationId, destinationId, StringComparison.OrdinalIgnoreCase))
            {
                if (found is not null || item.DestinationId != destinationId)
                {
                    return null;
                }
                found = item;
            }
        }
        return found;
    }
}
