using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

public sealed class AgentDatabaseTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _temp = new();
    private readonly AgentDatabase _database;

    public AgentDatabaseTests()
    {
        _database = new AgentDatabase(_temp.Combine("db", "custos.db"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    [Fact]
    public void A_full_run_becomes_the_base_and_later_runs_keep_it()
    {
        string first = _temp.Combine("a.txt"), second = _temp.Combine("b.txt");
        _database.CommitRun("task", new CommittedRun("run-1", BackupTypes.Full, "Set 1", Start), [new(first, new FileStamp(1, 10)), new(second, new FileStamp(2, 20))]);
        _database.CommitRun("task", new CommittedRun("run-2", BackupTypes.Incremental, "Set 2", Start.AddDays(1), SourceMounts: "volumes"), [new(first, new FileStamp(3, 30))]);

        var state = _database.GetBackupState("task");
        Assert.Equal("run-1", state.FullRunId);
        Assert.Equal("Set 1", state.FullSetName);
        Assert.Equal("volumes", state.SourceMounts);
        Assert.Equal(Start, state.FullAt);
        Assert.Equal(1, state.RunsSinceFull);

        var last = _database.LoadFileState("task", baseFull: false);
        Assert.Equal(first, Assert.Single(last).Key);
        Assert.Equal(new FileStamp(3, 30), last[first]);
        bool caseInsensitiveSourceNames = !CustosEdition.IsMac && !CustosEdition.IsLinux;
        Assert.Equal(caseInsensitiveSourceNames, last.ContainsKey(_temp.Combine("A.TXT")));

        var full = _database.LoadFileState("task", baseFull: true);
        Assert.Equal(2, full.Count);
        Assert.Equal(new FileStamp(2, 20), full[second]);
    }

    [Fact]
    public void Forgetting_a_task_clears_its_state()
    {
        _database.CommitRun("task", new CommittedRun("run-1", BackupTypes.Full, "Set 1", Start), [new(@"D:\a.txt", new FileStamp(1, 10))]);
        _database.SetLastSlot("task", Start);

        _database.ForgetTask("task");

        Assert.Equal(TaskBackupState.Empty, _database.GetBackupState("task"));
        Assert.Empty(_database.LoadFileState("task", baseFull: true));
        Assert.Null(_database.GetLastSlot("task"));
    }

    [Fact]
    public void The_last_slot_is_kept_apart_from_the_backup_state()
    {
        _database.SetLastSlot("task", Start);
        _database.CommitRun("task", new CommittedRun("run-1", BackupTypes.Full, "Set 1", Start), []);
        _database.SetLastSlot("task", Start.AddHours(1));

        Assert.Equal(Start.AddHours(1), _database.GetLastSlot("task"));
        Assert.Equal("run-1", _database.GetBackupState("task").FullRunId);
    }

    [Fact]
    public void Queue_state_stays_local_and_a_failed_replacement_preserves_the_original()
    {
        var task = new TaskDefinition { Revision = 2, Name = "Private schedule" };
        var slot = ScheduledRun.For(task, RunTriggers.Schedule, Start, Start);
        var queue = new PendingRuns();
        var original = new QueuedRun
        {
            TaskId = task.Id, Trigger = slot.Trigger, ScheduledFor = Start, QueuedAt = Start, PendingSlot = slot,
        };
        Assert.True(queue.TryEnqueue(original, _ => _database.QueueScheduledRun(slot)));
        var replacement = new QueuedRun { TaskId = task.Id, Trigger = RunTriggers.Manual, ImportStamp = 1 };
        Assert.Throws<IOException>(() => queue.TryEnqueue(replacement, _ => throw new IOException("unavailable")));
        Assert.Same(original, queue.Find(task.Id));
        Assert.Equal(slot, Assert.Single(_database.PendingScheduledRuns()));
        var snapshot = new AgentSnapshot { Queue = queue.Snapshot(_ => 0) };
        string wire = JsonSerializer.Serialize(snapshot, IpcJsonContext.Default.AgentSnapshot);
        Assert.DoesNotContain("pending_slot", wire, StringComparison.Ordinal);
        Assert.DoesNotContain(slot.TaskBinding, wire, StringComparison.Ordinal);
        Assert.DoesNotContain(task.Name, wire, StringComparison.Ordinal);
    }

    [Fact]
    public void Upgrading_v12_keeps_consumed_slots_without_inventing_pending_runs()
    {
        var task = new TaskDefinition { Revision = 4 };
        string path = _temp.Combine("db", "custos.db");
        _database.SetLastSlot(task.Id, Start);
        _database.SaveRun(Record("before", task.Id, Start, RunStatuses.Success));
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE scheduled_runs; PRAGMA user_version=12;";
            command.ExecuteNonQuery();
        }

        var upgraded = new AgentDatabase(path);
        Assert.Equal(Start, upgraded.GetLastSlot(task.Id));
        Assert.Empty(upgraded.PendingScheduledRuns());
        Assert.Equal("before", Assert.Single(upgraded.GetHistory(task.Id, 10)).RunId);
        Assert.False(upgraded.QueueScheduledRun(ScheduledRun.For(task, RunTriggers.Schedule, Start, Start)));
        Assert.True(upgraded.QueueScheduledRun(ScheduledRun.For(task, RunTriggers.Schedule, Start.AddMonths(1), Start.AddMonths(1))));
    }

    [Fact]
    public void Queued_slot_and_start_rollback_together_on_failed_writes()
    {
        var task = new TaskDefinition { Revision = 4 };
        var slot = ScheduledRun.For(task, RunTriggers.Schedule, Start, Start.AddTicks(27));
        var record = Record("first", task.Id, Start, null);
        string path = _temp.Combine("db", "custos.db");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_queue BEFORE INSERT ON scheduled_runs BEGIN SELECT RAISE(ABORT,'no space'); END;
            CREATE TRIGGER reject_start BEFORE INSERT ON runs BEGIN SELECT RAISE(ABORT,'no space'); END;
            """;
        command.ExecuteNonQuery();
        _database.SetLastSlot(task.Id, Start.AddMonths(-1));
        Assert.Throws<SqliteException>(() => _database.QueueScheduledRun(slot));
        Assert.Equal(Start.AddMonths(-1), _database.GetLastSlot(task.Id));
        Assert.Empty(_database.PendingScheduledRuns());
        command.CommandText = "DROP TRIGGER reject_queue";
        command.ExecuteNonQuery();

        Assert.True(_database.QueueScheduledRun(slot));
        Assert.False(_database.QueueScheduledRun(slot));
        Assert.Equal(Start, _database.GetLastSlot(task.Id));
        Assert.Throws<SqliteException>(() => _database.StartScheduledRun(slot, record, task));
        var restart = new AgentDatabase(path);
        Assert.Equal(slot, Assert.Single(restart.PendingScheduledRuns()));
        Assert.Empty(restart.GetHistory(task.Id, 10));
        command.CommandText = "DROP TRIGGER reject_start";
        command.ExecuteNonQuery();
        Assert.True(restart.StartScheduledRun(slot, record, task));
        Assert.False(restart.StartScheduledRun(slot, Record("again", task.Id, Start, null), task));
        var afterCrash = new AgentDatabase(path);
        Assert.Equal(1, afterCrash.CloseInterruptedRuns("interrupted"));
        Assert.Empty(afterCrash.PendingScheduledRuns());
        Assert.Equal(RunStatuses.Aborted, Assert.Single(afterCrash.GetHistory(task.Id, 10)).Status);
        Assert.False(afterCrash.QueueScheduledRun(slot));
    }

    [Fact]
    public void Scheduled_run_cannot_authorize_another_revision_or_replacement()
    {
        var task = new TaskDefinition { Revision = 2, WorkspaceDatabaseId = TaskDefinition.NewId() };
        var slot = ScheduledRun.For(task, RunTriggers.CatchUp, Start, Start.AddHours(1));
        Assert.True(_database.QueueScheduledRun(slot));
        var record = Record("old", task.Id, Start, null);
        record.Trigger = RunTriggers.CatchUp;
        var edited = task.Clone();
        edited.Revision++;
        Assert.False(_database.StartScheduledRun(slot, record, edited));
        edited.Revision--;
        edited.WorkspaceDatabaseId = TaskDefinition.NewId();
        Assert.False(_database.StartScheduledRun(slot, record, edited));
        Assert.Empty(_database.GetHistory(task.Id, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScheduledRun.For(task, RunTriggers.Manual, Start, Start));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScheduledRun.For(task, RunTriggers.Remote, Start, Start));
        _database.ForgetTask(task.Id);
        Assert.Empty(_database.PendingScheduledRuns());
    }

    [Fact]
    public void Expired_slot_survives_restart_as_refused_and_cannot_consume_a_replacement()
    {
        var task = new TaskDefinition { Revision = 1 };
        var slot = ScheduledRun.For(task, RunTriggers.Schedule, Start, Start);
        Assert.True(_database.QueueScheduledRun(slot));
        _database.MarkScheduledRunExpired(slot);
        _database.MarkScheduledRunExpired(slot);
        string path = _temp.Combine("db", "custos.db");
        var restart = new AgentDatabase(path);
        var expired = Assert.Single(restart.PendingScheduledRuns());
        Assert.Equal(slot with { Expired = true }, expired);
        Assert.False(restart.QueueScheduledRun(expired));
        var record = Record("refused", task.Id, Start, null);
        Assert.False(restart.StartScheduledRun(expired, record, task));
        Assert.False(restart.StartScheduledRun(slot, record, task)); // The runner still has the pre-expiry object.
        Assert.Empty(restart.GetHistory(task.Id, 1));

        // A service from before the expiry fix reads the binding literally on a package rollback.
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT task_binding FROM scheduled_runs";
            var oldReader = slot with { TaskBinding = Assert.IsType<string>(command.ExecuteScalar()) };
            Assert.False(oldReader.Matches(task));
        }

        var next = ScheduledRun.For(task, RunTriggers.Schedule, Start.AddMonths(1), Start.AddMonths(1));
        Assert.True(restart.QueueScheduledRun(next));
        restart.MarkScheduledRunExpired(slot);
        restart.CancelScheduledRun(expired);
        Assert.Equal(next, Assert.Single(restart.PendingScheduledRuns()));
        Assert.True(restart.StartScheduledRun(next, Record("next", task.Id, next.ScheduledFor, null), task));
        Assert.Empty(restart.PendingScheduledRuns());
    }

    [Fact]
    public void Cancellation_does_not_rewind_the_cursor_or_cancel_a_newer_request()
    {
        var task = new TaskDefinition { Revision = 1 };
        var slot = ScheduledRun.For(task, RunTriggers.Schedule, Start, Start);
        var other = ScheduledRun.For(new TaskDefinition { Revision = 1 }, RunTriggers.Schedule, Start, Start);
        var next = ScheduledRun.For(task, RunTriggers.Schedule, Start.AddDays(1), Start.AddDays(1));
        Assert.True(_database.QueueScheduledRun(slot));
        Assert.True(_database.QueueScheduledRun(other));
        _database.CancelScheduledRun(slot);
        Assert.False(_database.QueueScheduledRun(slot));
        Assert.False(_database.StartScheduledRun(slot, Record("first", task.Id, Start, null), task));
        Assert.True(_database.QueueScheduledRun(next));
        _database.CancelScheduledRun(slot);
        var restart = new AgentDatabase(_temp.Combine("db", "custos.db"));
        Assert.Equal([other, next], restart.PendingScheduledRuns());
        restart.CancelAllScheduledRuns();
        Assert.Empty(_database.PendingScheduledRuns());
        Assert.Equal(next.ScheduledFor, _database.GetLastSlot(task.Id));
    }

    [Fact]
    public void History_keeps_runs_newest_first()
    {
        var full = Record("run-1", "task", Start, RunStatuses.Success);
        full.SourceVolumeBytes = 13;
        _database.SaveRun(full);
        _database.SaveRun(Record("run-2", "task", Start.AddDays(1), RunStatuses.Error));
        _database.SaveRun(Record("run-3", "other", Start, RunStatuses.Warning));

        var history = _database.GetHistory("task", 10);
        Assert.Equal(["run-2", "run-1"], history.Select(r => r.RunId));
        var destination = Assert.Single(history[0].Destinations);
        Assert.Equal("dest", destination.DestinationId);
        Assert.Equal(RunStatuses.Error, destination.Status);

        Assert.Equal("run-2", _database.GetLastRuns()["task"].RunId);
        Assert.Equal("run-1", _database.GetLastSuccessfulRuns()["task"].RunId);
        Assert.Equal(13, history[1].SourceVolumeBytes);
        Assert.Null(history[0].SourceVolumeBytes);
        Assert.Equal("run-3", _database.GetLastSuccessfulRuns()["other"].RunId);
    }

    [Fact]
    public void Application_history_binds_both_writes_to_the_plan_and_breaks_same_second_ties()
    {
        var task = new TaskDefinition { Revision = 2, Application = new("wordpress", new string('A', 64)) };
        var other = new TaskDefinition { Revision = 2, Application = task.Application };
        var first = Record(TaskDefinition.NewId(), task.Id, Start, RunStatuses.Success);
        var next = Record(TaskDefinition.NewId(), task.Id, Start.AddMilliseconds(10), null);
        _database.SaveRun(first, "protected", task);
        _database.SaveRun(next, applicationTask: task);
        _database.SaveRun(Record(TaskDefinition.NewId(), other.Id, Start, RunStatuses.Error), applicationTask: other);

        var attempts = _database.GetLastApplicationAttempts([other, task]);
        Assert.Equal(2, attempts.Count);
        Assert.Equal(new ApplicationAttempt(Guid.Parse(next.RunId), Start, ApplicationAttempt.Running), attempts[task.Id]);
        Assert.Equal(RunStatuses.Error, attempts[other.Id].Status);
        Assert.Equal(next.RunId, _database.GetHistory(task.Id, 2)[0].RunId);
        Assert.Equal(next.RunId, _database.GetLastRuns()[task.Id].RunId);
        Assert.Equal(first.RunId, _database.GetLastSuccessfulRuns()[task.Id].RunId);

        Assert.Equal(1, _database.CloseInterruptedRuns("interrupted"));
        Assert.Equal(RunStatuses.Aborted, _database.GetLastApplicationAttempts([task])[task.Id].Status);
        Assert.Equal("protected", _database.GetApplicationReceipts(task.Id, first.RunId).ProtectedReceipts);
        var retry = Record(TaskDefinition.NewId(), task.Id, Start.AddSeconds(1), null);
        _database.SaveRun(retry, applicationTask: task);
        retry.Status = RunStatuses.Warning;
        retry.FinishedAt = Start.AddMinutes(2);
        _database.SaveRun(retry, "new receipt", task);
        Assert.Equal(new ApplicationAttempt(Guid.Parse(retry.RunId), retry.StartedAt, RunStatuses.Warning),
            _database.GetLastApplicationAttempts([task])[task.Id]);

        var replacement = task.Clone();
        replacement.Revision++;
        Assert.Empty(_database.GetLastApplicationAttempts([replacement]));
        replacement.Revision = task.Revision;
        replacement.Application = new("wordpress", new string('B', 64));
        Assert.Empty(_database.GetLastApplicationAttempts([replacement]));
        _database.DeleteRunsBefore(Start.AddDays(1));
        Assert.Empty(_database.GetLastApplicationAttempts([task]));
    }

    [Fact]
    public void A_v10_history_preserves_receipts_without_guessing_an_attempt_or_using_an_older_result()
    {
        string path = _temp.Combine("db", "custos.db");
        var task = new TaskDefinition { Revision = 1, Application = new("dovecot", new string('A', 64)) };
        var previous = Record(TaskDefinition.NewId(), task.Id, Start, RunStatuses.Success);
        _database.SaveRun(previous, "preview receipt");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE runs DROP COLUMN application_binding; PRAGMA user_version=10;";
            command.ExecuteNonQuery();
        }
        var upgraded = new AgentDatabase(path);
        Assert.Equal("preview receipt", upgraded.GetApplicationReceipts(task.Id, previous.RunId).ProtectedReceipts);
        Assert.Empty(upgraded.GetLastApplicationAttempts([task]));
        var known = Record(TaskDefinition.NewId(), task.Id, Start.AddMinutes(1), RunStatuses.Success);
        upgraded.SaveRun(known, applicationTask: task);
        Assert.Equal(Guid.Parse(known.RunId), upgraded.GetLastApplicationAttempts([task])[task.Id].RunId);
        // Corrupt new rows and rows written after a downgrade must not expose older results as current.
        upgraded.SaveRun(Record(TaskDefinition.NewId(), task.Id, Start.AddMinutes(2), "/private/path"), applicationTask: task);
        Assert.Empty(upgraded.GetLastApplicationAttempts([task]));
        upgraded.SaveRun(Record(TaskDefinition.NewId(), task.Id, Start.AddMinutes(3), RunStatuses.Error));
        Assert.Empty(upgraded.GetLastApplicationAttempts([task]));
    }

    [Fact]
    public void History_comes_a_page_at_a_time_and_can_show_only_problems()
    {
        _database.SaveRun(Record("run-1", "task", Start, RunStatuses.Success));
        _database.SaveRun(Record("run-2", "task", Start.AddHours(1), RunStatuses.Warning));
        _database.SaveRun(Record("run-3", "task", Start.AddHours(2), RunStatuses.Success));
        _database.SaveRun(Record("run-4", "task", Start.AddHours(3), RunStatuses.Error));
        _database.SaveRun(Record("run-5", "task", Start.AddHours(4), RunStatuses.Aborted));
        _database.SaveRun(Record("run-6", "task", Start.AddHours(5), null));

        var first = _database.GetHistory("task", 2);
        Assert.Equal(["run-6", "run-5"], first.Select(r => r.RunId));
        var next = _database.GetHistory("task", 2, first[^1].StartedAt);
        Assert.Equal(["run-4", "run-3"], next.Select(r => r.RunId));
        Assert.Equal(["run-1"], _database.GetHistory("task", 2, Start.AddHours(1)).Select(r => r.RunId));

        // The run in progress has no result yet: it is not a problem.
        Assert.Equal(["run-5", "run-4", "run-2"], _database.GetHistory("task", 10, problemsOnly: true).Select(r => r.RunId));
        Assert.Equal(["run-2"], _database.GetHistory("task", 10, Start.AddHours(3), problemsOnly: true).Select(r => r.RunId));
    }

    [Fact]
    public void Runs_left_open_by_a_crash_are_closed_as_aborted()
    {
        _database.SaveRun(Record("run-1", "task", Start, null));

        Assert.Equal(1, _database.CloseInterruptedRuns("power loss"));

        var run = Assert.Single(_database.GetHistory("task", 10));
        Assert.Equal(RunStatuses.Aborted, run.Status);
        Assert.Equal("power loss", run.ErrorMessage);
        Assert.Equal(0, _database.CloseInterruptedRuns("again"));
    }

    [Fact]
    public void Old_history_is_deleted()
    {
        _database.SaveRun(Record("run-1", "task", Start, RunStatuses.Success));
        _database.SaveRun(Record("run-2", "task", Start.AddDays(40), RunStatuses.Success));

        Assert.Equal(1, _database.DeleteRunsBefore(Start.AddDays(30)));
        Assert.Equal(["run-2"], _database.GetHistory("task", 10).Select(r => r.RunId));
    }

    [Fact]
    public void Opening_an_existing_database_keeps_its_data()
    {
        _database.SetLastSlot("task", Start);

        var again = new AgentDatabase(_temp.Combine("db", "custos.db"));

        Assert.Equal(Start, again.GetLastSlot("task"));
    }

    [Fact]
    public void A_run_keeps_its_database_dumps()
    {
        var record = Record("run-1", "task", Start, RunStatuses.Error);
        record.Databases = [new DatabaseResult { Engine = DbEngines.MySql, Name = "shop", Bytes = 2048, Ok = true }, new DatabaseResult { Engine = DbEngines.MySql, Name = "blog", Ok = false, Error = "cut off" }];
        _database.SaveRun(record);

        var run = Assert.Single(_database.GetHistory("task", 10));

        Assert.Equal(["shop", "blog"], run.Databases.Select(d => d.Name));
        Assert.Equal(2048, run.Databases[0].Bytes);
        Assert.False(run.Databases[1].Ok);
        Assert.Equal("cut off", run.Databases[1].Error);
    }

    [Fact]
    public void A_database_of_stage_2_gets_the_column_of_the_dumps()
    {
        string path = _temp.Combine("old", "custos.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE runs (run_id TEXT PRIMARY KEY, task_id TEXT NOT NULL, task_name TEXT NOT NULL, backup_type TEXT NOT NULL,
                    trigger TEXT NOT NULL, scheduled_for TEXT, requested_by TEXT, started_at TEXT NOT NULL, finished_at TEXT, status TEXT,
                    source_files INTEGER NOT NULL DEFAULT 0, source_bytes INTEGER NOT NULL DEFAULT 0, files_processed INTEGER NOT NULL DEFAULT 0,
                    bytes_written INTEGER NOT NULL DEFAULT 0, errors INTEGER NOT NULL DEFAULT 0, warnings INTEGER NOT NULL DEFAULT 0,
                    error_message TEXT, set_name TEXT, destinations TEXT);
                INSERT INTO runs (run_id, task_id, task_name, backup_type, trigger, started_at, status)
                    VALUES ('old-run', 'task', 'Docs', 'full', 'manual', '2026-10-01T10:00:00.0000000+00:00', 'success');
                PRAGMA user_version = 2;
                """;
            create.ExecuteNonQuery();
        }

        var database = new AgentDatabase(path);
        var record = Record("new-run", "task", Start, RunStatuses.Success);
        record.Databases = [new DatabaseResult { Engine = DbEngines.PostgreSql, Name = "crm", Bytes = 10, Ok = true }];
        database.SaveRun(record);

        var history = database.GetHistory("task", 10);
        Assert.Equal(["new-run", "old-run"], history.Select(r => r.RunId));
        Assert.Equal("crm", Assert.Single(history[0].Databases).Name);
        Assert.Empty(history[1].Databases);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void Upgrading_173_preserves_the_base_and_does_not_assign_a_legacy_check_to_a_new_run(int schema)
    {
        string file = _temp.Combine("sample.txt");
        _database.CommitRun("task", new CommittedRun("base", BackupTypes.Full, "Set", Start), [new(file, new FileStamp(3, 5))]);
        _database.SetLastSlot("task", Start);
        _database.AddReport("agent/inventory", [1, 2, 3]);
        _database.SaveSetChecks("task", [new SetCheck("disk", "Set", true)], Start);
        string path = _temp.Combine("db", "custos.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE task_state DROP COLUMN source_mounts;
                ALTER TABLE set_checks DROP COLUMN run_id;
                """;
            command.ExecuteNonQuery();
            command.CommandText = schema == 7 ? "PRAGMA user_version = 7;" : "PRAGMA user_version = 8;";
            command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        var db = new AgentDatabase(path);
        Assert.Null(db.GetBackupState("task").SourceMounts);
        Assert.Null(Assert.Single(db.GetSetChecks("task").Values).RunId);
        db.CommitRun("task", new CommittedRun("next", BackupTypes.Incremental, "Set 2", Start.AddDays(1), SourceMounts: "{}"), []);
        db.SaveSetChecks("task", [new SetCheck("disk", "Set", false, "base")], Start.AddDays(1));
        db.SaveSetChecks("task", [new SetCheck("disk", "Set", true, "stale")], Start);
        SqliteConnection.ClearAllPools();
        var reopened = new AgentDatabase(path);
        var check = Assert.Single(reopened.GetSetChecks("task").Values);
        Assert.False(check.Ok);
        Assert.Equal("base", check.RunId);
        Assert.Equal(Start, reopened.GetLastSlot("task"));
        Assert.Equal(1, reopened.CountReports());
        Assert.Equal(new FileStamp(3, 5), reopened.LoadFileState("task", baseFull: true)[file]);
        Assert.Equal("base", reopened.GetBackupState("task").FullRunId);
        Assert.Equal("next", reopened.GetBackupState("task").LastRunId);
        Assert.Equal("{}", reopened.GetBackupState("task").SourceMounts);
    }

    [Fact]
    public void Upgrading_the_preview_keeps_history_and_distinguishes_the_full_source_volume()
    {
        var old = Record("preview", "task", Start, RunStatuses.Success);
        old.SourceBytes = 100;
        _database.SaveRun(old);
        string path = _temp.Combine("db", "custos.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE runs DROP COLUMN source_volume_bytes;
                UPDATE runs SET planned_input_bytes = 12 WHERE run_id = 'preview';
                PRAGMA user_version = 6;
                """;
            command.ExecuteNonQuery();
        }

        // A new service process opens the preview database with a fresh connection after installation.
        SqliteConnection.ClearAllPools();
        var upgraded = new AgentDatabase(path);
        var previous = Assert.Single(upgraded.GetHistory("task", 10));
        Assert.Equal(100, previous.SourceBytes);
        Assert.Null(previous.SourceVolumeBytes);
        previous.SourceVolumeBytes = 117;
        upgraded.SaveRun(previous);
        Assert.Equal(117, Assert.Single(upgraded.GetHistory("task", 10)).SourceVolumeBytes);
    }

    private static RunRecord Record(string runId, string taskId, DateTimeOffset startedAt, string? status) => new()
    {
        RunId = runId,
        TaskId = taskId,
        TaskName = "Docs",
        BackupType = BackupTypes.Full,
        Trigger = RunTriggers.Schedule,
        ScheduledFor = startedAt,
        StartedAt = startedAt,
        FinishedAt = status is null ? null : startedAt.AddMinutes(5),
        Status = status,
        FilesProcessed = 10,
        BytesWritten = 1000,
        SetName = "Set",
        Destinations = [new DestinationResult { DestinationId = "dest", Status = status == RunStatuses.Error ? RunStatuses.Error : RunStatuses.Success }],
    };
}
