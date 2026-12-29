using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

public sealed class RecoveryDatabaseTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly AgentDatabase _database;
    private string DatabasePath => _temp.Combine("db", "custos.db");

    public RecoveryDatabaseTests() => _database = new AgentDatabase(DatabasePath);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        return connection;
    }

    private static RecoveryReceipt Set(string run, string? previous = null, string destination = "disk") =>
        new("docs", run, destination, $"Files {run} {destination}", "folder", new string('a', 64), previous);

    private static RunRecord Run(RecoveryReceipt item, string type, int day = 0) => new()
    {
        TaskId = item.TaskId, RunId = item.RunId, TaskName = "Documents", BackupType = type,
        StartedAt = Start.AddDays(day), FinishedAt = Start.AddDays(day).AddMinutes(1),
        Trigger = RunTriggers.Manual, Status = RunStatuses.Success, SetName = "Common name",
        Destinations = [new() { DestinationId = item.DestinationId, SetName = item.SetName, Status = RunStatuses.Success }],
    };

    private void Save(RecoveryReceipt item, string type, int day = 0) =>
        _database.SaveRun(Run(item, type, day), recoveryReceipts: [item]);

    private RecoveryBundle? Bundle(RecoveryReceipt item) =>
        _database.GetRecoveryBundle(item.TaskId, item.RunId, item.DestinationId);

    [Fact]
    public void Published_targets_have_independent_chains_even_if_a_sibling_failed()
    {
        var full = Set("base");
        var second = Set("base", destination: "other") with { ManifestSha256 = new string('b', 64) };
        var firstRun = Run(full, BackupTypes.Full);
        firstRun.Destinations.Add(new() { DestinationId = "other", SetName = second.SetName, Status = RunStatuses.Success });
        _database.SaveRun(firstRun, recoveryReceipts: [second, full]);

        var increment = Set("child", "base");
        var failed = Set("child", "base", "other");
        var next = Run(increment, BackupTypes.Incremental, 1);
        next.Status = RunStatuses.Error;
        next.Destinations.Add(new() { DestinationId = "other", SetName = failed.SetName, Status = RunStatuses.Error });
        _database.SaveRun(next, recoveryReceipts: [increment, failed]);
        var last = Set("last", "child");
        Save(last, BackupTypes.Incremental, 2);
        var missing = Set("last2", "child", "other");
        Save(missing, BackupTypes.Incremental, 2);

        var reopened = new AgentDatabase(DatabasePath);
        var chain = reopened.GetRecoveryBundle("docs", "last", "disk");
        Assert.NotNull(chain);
        Assert.Equal(1, chain.Schema);
        Assert.Equal([full, increment, last], chain.Sets);
        Assert.Equal(second, Assert.Single(Bundle(second)!.Sets));
        Assert.Null(Bundle(failed));
        Assert.Null(Bundle(missing));
        Assert.Null(reopened.GetRecoveryBundle("other-task", "last", "disk"));
        Assert.Null(reopened.GetRecoveryBundle("docs", "last", "absent"));
        Assert.Null(reopened.GetApplicationReceipts("docs", "last").ProtectedReceipts);
        var history = new HistoryResult { Runs = reopened.GetHistory("docs", 20) };
        string json = JsonSerializer.Serialize(history, IpcJsonContext.Default.HistoryResult);
        Assert.DoesNotContain("recovery_receipts", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(full.ManifestSha256, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(second.ManifestSha256, json, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(reopened.GetReports(5));

        Assert.Equal(1, reopened.DeleteRunsBefore(Start.AddHours(1)));
        Assert.Null(Bundle(last));
        Assert.Null(Bundle(second));
    }

    [Fact]
    public void Differential_uses_the_named_full_and_cannot_bridge_a_missing_or_wrong_parent()
    {
        var full = Set("base") with { Storage = "zip" };
        var inc = Set("sibling", "base") with { Storage = "zip" };
        var diff = Set("selected", "base") with { Storage = "zip" };
        Save(full, BackupTypes.Full);
        Save(inc, BackupTypes.Incremental, 1);
        Save(diff, BackupTypes.Differential, 2);
        Assert.Equal([full, diff], Bundle(diff)!.Sets);
        var wrong = Set("diff", "sibling");
        Save(wrong, BackupTypes.Differential);
        Assert.Null(Bundle(wrong));
        var followsDiff = Set("inc", "selected");
        Save(followsDiff, BackupTypes.Incremental);
        Assert.Null(Bundle(followsDiff));
        var foreign = Set("foreign") with { TaskId = "another" };
        Save(foreign, BackupTypes.Full);
        var mixed = Set("mixed", "foreign");
        Save(mixed, BackupTypes.Incremental);
        Assert.Null(Bundle(mixed));
        _database.SaveRun(Run(inc, BackupTypes.Incremental, 1));
        Assert.Null(Bundle(inc));
        Assert.Equal([full, diff], Bundle(diff)!.Sets);
        _database.SaveRun(Run(full, BackupTypes.Full));
        Assert.Null(Bundle(diff));
    }

    [Fact]
    public void Incomplete_ambiguous_or_misbound_evidence_never_discards_run_history()
    {
        var first = Set("base");
        var run = Run(first, BackupTypes.Full);
        foreach (RecoveryReceipt[] bad in new RecoveryReceipt[][]
        {
            [first, first], [first with { TaskId = "foreign" }], [first with { RunId = "other" }],
            [first with { SetName = "different" }], [first with { ManifestSha256 = "bad" }],
            [first with { PreviousRunId = "another" }],
        })
        {
            _database.SaveRun(run, recoveryReceipts: bad);
            Assert.Null(Bundle(first));
            Assert.Equal(run.RunId, Assert.Single(_database.GetHistory("docs", 5)).RunId);
        }
        run.FinishedAt = null;
        run.Status = null;
        _database.SaveRun(run, recoveryReceipts: [first]);
        Assert.Equal(1, _database.CloseInterruptedRuns("power failure"));
        Assert.Null(Bundle(first));
        run.FinishedAt = Start.AddMinutes(2);
        run.Status = RunStatuses.Aborted;
        _database.SaveRun(run, recoveryReceipts: [first]);
        Assert.Null(Bundle(first));
        _database.SaveRun(Run(first, BackupTypes.Full), "separate application data", recoveryReceipts: [first]);
        Assert.Equal("separate application data", _database.GetApplicationReceipts("docs", "base").ProtectedReceipts);
        Assert.Null(Bundle(first));
    }

    [Fact]
    public void Cycles_and_damaged_columns_are_not_exported()
    {
        var a = Set("start", "end");
        var b = Set("end", "start");
        Save(a, BackupTypes.Incremental);
        Save(b, BackupTypes.Incremental);
        Assert.Null(Bundle(a));
        var full = Set("start");
        Save(full, BackupTypes.Full);
        Assert.Equal([full, b], Bundle(b)!.Sets);
        using var connection = Open();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT recovery_receipts FROM runs WHERE run_id = 'start'";
        string stored = Assert.IsType<string>(read.ExecuteScalar());
        foreach (string damaged in new[] { "{", "{}", "[null]", stored.Replace("start", "end", StringComparison.Ordinal),
            stored[..^1] + "," + stored[1..], stored + new string(' ', 512 * 1024) })
        {
            using var write = connection.CreateCommand();
            write.CommandText = "UPDATE runs SET recovery_receipts = $item WHERE run_id = 'start'";
            write.Parameters.AddWithValue("$item", damaged);
            write.ExecuteNonQuery();
            Assert.Null(Bundle(b));
        }
    }

    [Fact]
    public void The_longest_complete_chain_is_exported_but_a_longer_one_is_never_truncated()
    {
        Save(Set("r0"), BackupTypes.Full);
        Save(Set("r1", "r0"), BackupTypes.Incremental);
        // Generate the remaining history in one statement, keeping the already encoded row format.
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                WITH RECURSIVE seq(n) AS (SELECT 2 UNION ALL SELECT n+1 FROM seq WHERE n < $limit)
                INSERT INTO runs(run_id, task_id, task_name, backup_type, trigger, started_at, finished_at, status,
                    set_name, destinations, recovery_receipts)
                SELECT 'r'||n, task_id, task_name, backup_type, trigger, started_at, finished_at, status, set_name,
                    replace(destinations, 'r1', 'r'||n),
                    replace(replace(recovery_receipts, 'r1', 'r'||n), 'r0', 'r'||(n-1))
                FROM runs, seq WHERE run_id = 'r1'
                """;
            command.Parameters.AddWithValue("$limit", RecoveryFile.MaxSets);
            command.ExecuteNonQuery();
        }
        var chain = _database.GetRecoveryBundle("docs", "r511", "disk");
        Assert.NotNull(chain);
        Assert.Equal(RecoveryFile.MaxSets, chain.Sets.Count);
        Assert.Equal("r0", chain.Sets[0].RunId);
        Assert.Equal("r511", chain.Sets[^1].RunId);
        Assert.Null(_database.GetRecoveryBundle("docs", "r512", "disk"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Version_13_migrates_with_or_without_a_preview_column_and_preserves_existing_data(bool preview)
    {
        var old = Set("old");
        _database.SaveRun(Run(old, BackupTypes.Full), "protected");
        _database.SetLastSlot("docs", Start);
        _database.AddReport("agent/inventory", [1, 2]);
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = preview ? "PRAGMA user_version=13;"
                : "ALTER TABLE runs DROP COLUMN recovery_receipts; PRAGMA user_version=13;";
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        var upgraded = new AgentDatabase(DatabasePath);
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA user_version";
            Assert.Equal(14L, command.ExecuteScalar());
        }
        Assert.Equal(Start, upgraded.GetLastSlot("docs"));
        Assert.Equal("old", Assert.Single(upgraded.GetHistory("docs", 5)).RunId);
        Assert.Equal("protected", upgraded.GetApplicationReceipts("docs", "old").ProtectedReceipts);
        Assert.Null(upgraded.GetRecoveryBundle("docs", "old", "disk"));
        Assert.Equal("agent/inventory", Assert.Single(upgraded.GetReports(5)).Path);
        var next = Set("next") with { Storage = "7z" };
        upgraded.SaveRun(Run(next, BackupTypes.Full, 1), recoveryReceipts: [next]);
        Assert.Equal(next, Assert.Single(new AgentDatabase(DatabasePath).GetRecoveryBundle("docs", "next", "disk")!.Sets));
    }
}
