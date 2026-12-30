using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Json;
using Custos.Core.Model;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Storage;

/// <summary>A pending slot, never a saved authorization. The current task and permissions must still be checked.</summary>
public sealed record ScheduledRun(string TaskId, string Trigger, DateTimeOffset ScheduledFor, DateTimeOffset QueuedAt, string TaskBinding)
{
    public bool Expired { get; init; }

    // Revision alone may be reused after deletion. ImportStamp is only valid in the current process.
    // Bind the normalized saved task, including its revision and local approval references, without storing its contents.
    public static ScheduledRun For(TaskDefinition task, string trigger, DateTimeOffset scheduledFor, DateTimeOffset queuedAt)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (trigger is not (RunTriggers.Schedule or RunTriggers.CatchUp))
        {
            throw new ArgumentOutOfRangeException(nameof(trigger));
        }
        return new(task.Id, trigger, scheduledFor, queuedAt, Binding(task));
    }

    public bool Matches(TaskDefinition task) => task is { Enabled: true } && task.Id == TaskId && Binding(task) == TaskBinding;

    private static string Binding(TaskDefinition task) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(task, ConfigJsonContext.Default.TaskDefinition)));
}

public sealed partial class AgentDatabase
{
    // A live binding is hexadecimal. Tagging the exact binding preserves its identity for cleanup
    // and makes older services reject the slot on a package rollback, even after a clock correction.
    private const string ExpiredBinding = "expired:";

    /// <summary>A slot must not be consumed without the corresponding recoverable queue entry.</summary>
    public bool QueueScheduledRun(ScheduledRun pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (pending.Expired)
        {
            return false;
        }
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var slot = Command(connection, """
            INSERT INTO task_state (task_id, last_slot) VALUES ($task, $slot)
            ON CONFLICT(task_id) DO UPDATE SET last_slot = $slot
            WHERE last_slot IS NULL OR last_slot < $slot
            """, transaction);
        slot.Parameters.AddWithValue("$task", pending.TaskId);
        slot.Parameters.AddWithValue("$slot", UtcTimeConverter.ToText(pending.ScheduledFor));
        if (slot.ExecuteNonQuery() != 1)
        {
            return false;
        }
        using var insert = Command(connection, """
            INSERT OR REPLACE INTO scheduled_runs (task_id, trigger, scheduled_for, queued_ticks, task_binding)
            VALUES ($task, $trigger, $slot, $queued, $binding)
            """, transaction);
        BindScheduledRun(insert, pending);
        insert.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    public List<ScheduledRun> PendingScheduledRuns()
    {
        using var connection = Open();
        using var select = Command(connection, """
            SELECT task_id, trigger, scheduled_for, queued_ticks, task_binding FROM scheduled_runs ORDER BY seq
            """);
        using var reader = select.ExecuteReader();
        var result = new List<ScheduledRun>();
        while (reader.Read())
        {
            string binding = reader.GetString(4);
            bool expired = binding.StartsWith(ExpiredBinding, StringComparison.Ordinal);
            result.Add(new ScheduledRun(reader.GetString(0), reader.GetString(1), ParseTime(reader.GetString(2)),
                new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero), expired ? binding[ExpiredBinding.Length..] : binding)
                { Expired = expired });
        }
        return result;
    }

    // Commit the refusal independently. A failed DELETE must not bring the slot back to life after restart.
    public void MarkScheduledRunExpired(ScheduledRun pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (pending.Expired)
        {
            return;
        }
        using var connection = Open();
        using var command = Command(connection, """
            UPDATE scheduled_runs SET task_binding = $expired WHERE task_id = $task AND trigger = $trigger
                AND scheduled_for = $slot AND queued_ticks = $queued AND task_binding = $binding
            """);
        BindScheduledRun(command, pending);
        command.Parameters.AddWithValue("$expired", ExpiredBinding + pending.TaskBinding);
        command.ExecuteNonQuery();
    }

    public void CancelScheduledRun(ScheduledRun pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        using var connection = Open();
        DeleteScheduledRun(connection, null, pending);
    }

    public void CancelAllScheduledRuns()
    {
        using var connection = Open();
        using var command = Command(connection, "DELETE FROM scheduled_runs");
        command.ExecuteNonQuery();
    }

    /// <summary>Either restart can retry the slot, or there is a start record. A crash must never leave both.</summary>
    public bool StartScheduledRun(ScheduledRun pending, RunRecord run, TaskDefinition task)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(run);
        if (pending.Expired || pending.TaskId != run.TaskId || pending.ScheduledFor != run.ScheduledFor || pending.Trigger != run.Trigger
            || !pending.Matches(task))
        {
            return false;
        }

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (!DeleteScheduledRun(connection, transaction, pending, starting: true))
        {
            return false;
        }
        SaveRun(connection, transaction, run, null, task);
        transaction.Commit();
        return true;
    }

    private static bool DeleteScheduledRun(SqliteConnection connection, SqliteTransaction? transaction, ScheduledRun pending, bool starting = false)
    {
        using var command = Command(connection, """
            DELETE FROM scheduled_runs WHERE task_id = $task AND trigger = $trigger AND scheduled_for = $slot
                AND queued_ticks = $queued AND (task_binding = $binding OR task_binding = $expired)
            """, transaction);
        BindScheduledRun(command, pending);
        command.Parameters.AddWithValue("$expired", starting ? DBNull.Value : ExpiredBinding + pending.TaskBinding);
        return command.ExecuteNonQuery() == 1;
    }

    private static void BindScheduledRun(SqliteCommand command, ScheduledRun pending)
    {
        command.Parameters.AddWithValue("$task", pending.TaskId);
        command.Parameters.AddWithValue("$trigger", pending.Trigger);
        command.Parameters.AddWithValue("$slot", UtcTimeConverter.ToText(pending.ScheduledFor));
        command.Parameters.AddWithValue("$queued", pending.QueuedAt.UtcDateTime.Ticks);
        command.Parameters.AddWithValue("$binding", pending.TaskBinding);
    }
}
