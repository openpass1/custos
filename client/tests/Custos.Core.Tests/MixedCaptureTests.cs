#if !CUSTOS_LEGACY
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

public sealed class MixedCaptureTests
{
    [Theory]
    [InlineData(ArchiveFormats.None, false, false)]
    [InlineData(ArchiveFormats.None, false, true)]
    [InlineData(ArchiveFormats.None, true, false)]
    [InlineData(ArchiveFormats.Zip, false, false)]
    [InlineData(ArchiveFormats.SevenZip, false, false)]
    public void Files_changed_during_a_database_export_cannot_displace_the_last_usable_set(string format, bool add, bool incremental)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        using var temp = new TempFolder();
        var platform = new TestPlatform();
        var store = new MemoryFileStateStore();
        var log = new TestLog();
        var access = new ArchiveAccess(platform.Archives, null);
        var start = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        string database = temp.Combine("index.db");
        temp.WriteFile("Data/a.txt", "alpha", start.UtcDateTime);
        if (!OperatingSystem.IsWindows() && add)
        {
            File.CreateSymbolicLink(temp.Combine("Data/linked.txt"), "a.txt");
        }
        Sql(database, "CREATE TABLE files(content TEXT); INSERT INTO files VALUES('alpha');");
        var task = new TaskDefinition
        {
            Name = "Docs", BackupType = incremental ? BackupTypes.Incremental : BackupTypes.Full,
            Sources = [new TaskSource { Path = temp.Combine("Data") }],
            DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = database }],
            Destinations = [new TaskDestination { Path = temp.Combine("One") }, new TaskDestination { Path = temp.Combine("Two") }],
            Vss = new VssOptions { Enabled = false }, Archive = new ArchiveOptions { Format = format },
            Verify = new VerifyOptions { EveryRuns = 1 },
        };
        var (first, firstId) = Run(0, log);
        Assert.Equal(RunStatuses.Success, first.Status);
        var writer = new AfterDump(() =>
        {
            Sql(database, "UPDATE files SET content='bravo';");
            temp.WriteFile(add ? "Data/new.txt" : "Data/a.txt", "bravo", start.UtcDateTime);
        });
        var (mixed, _) = Run(1, writer);
        Assert.True(writer.Changed);
        Assert.Equal(RunStatuses.Error, mixed.Status);
        Assert.Equal(Messages.MixedSourceChanged, mixed.ErrorMessage);
        Assert.All(task.Destinations, d => Assert.Equal(firstId, Assert.Single(SetCatalog.Scan(d.Path, task.Id, access)).Header.RunId));

        temp.WriteFile("Data/a.txt", "bravo", start.UtcDateTime);
        var (quiet, quietId) = Run(2, log);
        Assert.Equal(RunStatuses.Success, quiet.Status);
        Directory.Move(temp.Combine("Data"), temp.Combine("Offline"));
        File.Move(database, temp.Combine("Offline", "index.db"));
        foreach (var destination in task.Destinations)
        {
            var sets = SetCatalog.Scan(destination.Path, task.Id, access);
            Assert.Equal(2, sets.Count);
            foreach (var (id, content) in new[] { (firstId, "alpha"), (quietId, "bravo") })
            {
                string restored = temp.Combine(destination.Id, id);
                var result = new RestoreEngine(log).Run(new RestoreRequest
                {
                    Sets = sets, Set = Assert.Single(sets, s => s.Header.RunId == id),
                    TargetFolder = restored, Access = access,
                }, TestContext.Current.CancellationToken);
                Assert.Equal(RunStatuses.Success, result.Status);
                Assert.Equal(content, File.ReadAllText(Path.Combine(restored, "Data", "a.txt")));
                if (!OperatingSystem.IsWindows() && add)
                {
                    Assert.Equal(content, File.ReadAllText(Path.Combine(restored, "Data", "linked.txt")));
                }
                Assert.Equal(content, Sql(Path.Combine(restored, "db", "sqlite", "index.sqlite"), "SELECT content FROM files"));
            }
        }

        (BackupResult Result, string RunId) Run(int day, IRunLog output)
        {
            using var pause = new PauseGate();
            var id = TaskDefinition.NewId();
            var result = new BackupEngine(platform, store, output).Run(new BackupRequest
            {
                Task = task, Trigger = RunTriggers.Manual, StartedAt = start.AddDays(day),
                TimeZone = TimeZoneInfo.Utc, RunId = id,
            }, pause, TestContext.Current.CancellationToken);
            return (result, id);
        }
    }

    [Fact]
    public void A_source_remounted_during_the_final_tree_check_cannot_publish_a_mixed_set()
    {
        using var temp = new TempFolder();
        string database = temp.Combine("index.db");
        Sql(database, "CREATE TABLE files(content TEXT);");
        var now = DateTimeOffset.UtcNow;
        temp.WriteFile("Data/a.txt", "alpha", now.UtcDateTime);
        var task = new TaskDefinition
        {
            Name = "Docs", BackupType = BackupTypes.Full,
            Sources = [new TaskSource { Path = temp.Combine("Data") }],
            DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = database }],
            Destinations = [new TaskDestination { Path = temp.Combine("One") }],
            Vss = new VssOptions { Enabled = false },
        };
        bool dumped = false;
        int readsAfterDump = 0;
        var platform = new TestPlatform
        {
            SourceVolumes = path => [new SourceMount(path, "data", dumped && ++readsAfterDump > 1 ? "new" : "old")],
        };
        var writer = new AfterDump(() => dumped = true);
        using var pause = new PauseGate();
        var result = new BackupEngine(platform, new MemoryFileStateStore(), writer).Run(new BackupRequest
        {
            Task = task, Trigger = RunTriggers.Manual, StartedAt = now, TimeZone = TimeZoneInfo.Utc, RunId = TaskDefinition.NewId(),
        }, pause, TestContext.Current.CancellationToken);
        Assert.True(dumped);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(SetCatalog.Scan(task.Destinations[0].Path, task.Id, new ArchiveAccess(platform.Archives, null)));
    }

    private static object? Sql(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private sealed class AfterDump(Action change) : IRunLog
    {
        internal bool Changed { get; private set; }

        public void Write(RunLogLevel level, string message)
        {
            if (!Changed && message.StartsWith(Messages.DumpWritten.Split('{')[0], StringComparison.Ordinal))
            {
                Changed = true;
                change();
            }
        }
    }
}
#endif
