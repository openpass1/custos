#if !CUSTOS_LEGACY
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Storage;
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
        Assert.False(writer.ReportedMixedSet);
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
                Assert.Contains(Messages.MixedCaptureResult, File.ReadAllText(Path.Combine(restored, "db", "README.txt")), StringComparison.Ordinal);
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

    [Theory]
    [InlineData(ArchiveFormats.None, BackupTypes.Incremental, false)]
    [InlineData(ArchiveFormats.None, BackupTypes.Differential, false)]
    [InlineData(ArchiveFormats.Zip, BackupTypes.Incremental, false)]
    [InlineData(ArchiveFormats.SevenZip, BackupTypes.Incremental, false)]
    [InlineData(ArchiveFormats.None, BackupTypes.Incremental, true)]
    [InlineData(ArchiveFormats.Zip, BackupTypes.Incremental, true)]
    [InlineData(ArchiveFormats.SevenZip, BackupTypes.Incremental, true)]
    public void Overlapping_sources_must_account_for_both_stored_paths_before_publication(string format, string type, bool failSecondCopy)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        using var lab = new OverlapLab(format, type);
        lab.Task.Sources.Add(lab.Standalone);
        var (first, firstId) = lab.Run(0);
        Assert.Equal(RunStatuses.Success, first.Status);
        Sql(lab.Database, "UPDATE files SET content='bravo';");
        if (failSecondCopy)
        {
            lab.WriteFile("bravo");
        }
        else
        {
            // The folder entry matches the parent. Replace the file before selecting the standalone entry.
            lab.Platform.OnSecondOpen = () => lab.WriteFile("bravo");
        }

        var (mixed, _) = lab.Run(1, progress =>
        {
            // Arm only after selection and pre-hashing. 7z can read files before the dump.
            if (failSecondCopy && progress.Phase == BackupPhases.Copy)
            {
                lab.Platform.OnSecondOpen ??= () => throw new IOException("Second copy unavailable.");
            }
        });
        Assert.True(lab.Platform.Triggered);
        Assert.Equal(type, mixed.BackupType);
        Assert.Equal(RunStatuses.Error, mixed.Status);
        Assert.Equal(Messages.MixedSourceChanged, mixed.ErrorMessage);
        Assert.Equal(firstId, lab.Store.GetBackupState(lab.Task.Id).LastRunId);
        Assert.All(lab.Task.Destinations, d => Assert.Equal(firstId, Assert.Single(lab.Sets(d)).Header.RunId));

        var (quiet, quietId) = lab.Run(2);
        Assert.Equal(RunStatuses.Success, quiet.Status);
        Assert.Equal(type, quiet.BackupType);
        // A differential inherits from the initial full set, an increment from the last successful run.
        string inheritedContent = type == BackupTypes.Differential ? "alpha" : "bravo";
        if (type == BackupTypes.Differential)
        {
            lab.WriteFile("alpha");
            Sql(lab.Database, "UPDATE files SET content='alpha';");
        }
        var (inherited, inheritedId) = lab.Run(3);
        Assert.Equal(RunStatuses.Success, inherited.Status);
        Assert.Equal(type, inherited.BackupType);
        lab.Offline();
        foreach (var destination in lab.Task.Destinations)
        {
            var sets = lab.Sets(destination);
            Assert.Equal(3, sets.Count);
            foreach (var (id, content) in new[] { (firstId, "alpha"), (quietId, "bravo"), (inheritedId, inheritedContent) })
            {
                var set = Assert.Single(sets, s => s.Header.RunId == id);
                var entries = SetCatalog.ReadManifest(set, lab.Access).Files.Where(f => !f.IsDirectory).ToList();
                Assert.Equal(2, entries.Count);
                Assert.All(entries, f => Assert.Equal(id != inheritedId, f.InSet));
                if (format == ArchiveFormats.None)
                {
                    Assert.Equal(id == inheritedId ? 0 : 2, set.Header.SetFileCount);
                }
                lab.CheckRecovery(destination, sets, set, content);
            }
        }
    }

    [Theory]
    [InlineData(ArchiveFormats.None, BackupTypes.Incremental, false)]
    [InlineData(ArchiveFormats.None, BackupTypes.Differential, true)]
    [InlineData(ArchiveFormats.Zip, BackupTypes.Incremental, true)]
    [InlineData(ArchiveFormats.SevenZip, BackupTypes.Incremental, false)]
    public void A_new_name_for_an_existing_input_cannot_be_inherited_from_a_set_without_that_name(string format, string type, bool filtered)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        using var lab = new OverlapLab(format, type);
        lab.Temp.WriteFile("Docs/unrelated.bin", "unchanged", DateTime.UtcNow);
        if (filtered)
        {
            // Explicit files bypass folder filters, so the first set has only the standalone name.
            lab.Task.Sources.Add(lab.Standalone);
            lab.Task.Filters.Exclude = ["*.txt"];
        }
        Assert.Equal(RunStatuses.Success, lab.Run(0).Result.Status);
        if (filtered)
        {
            lab.Task.Filters.Exclude.Clear();
        }
        else
        {
            lab.Task.Sources.Add(lab.Standalone);
        }
        var (changed, id) = lab.Run(1);
        Assert.Equal(RunStatuses.Success, changed.Status);
        Assert.Equal(type, changed.BackupType);
        lab.Offline();
        foreach (var destination in lab.Task.Destinations)
        {
            var sets = lab.Sets(destination);
            var set = Assert.Single(sets, s => s.Header.RunId == id);
            var files = SetCatalog.ReadManifest(set, lab.Access).Files;
            Assert.False(Assert.Single(files, f => f.Path.EndsWith("unrelated.bin", StringComparison.Ordinal)).InSet);
            string restored = lab.CheckRecovery(destination, sets, set, "alpha");
            Assert.Equal("unchanged", File.ReadAllText(Path.Combine(restored, "Docs", "unrelated.bin")));
        }
    }

    [Theory]
    [InlineData(ArchiveFormats.None, false)]
    [InlineData(ArchiveFormats.None, true)]
    [InlineData(ArchiveFormats.Zip, false)]
    [InlineData(ArchiveFormats.SevenZip, false)]
    public void File_only_overlaps_cannot_mix_inheritance_and_copy(string format, bool trailingSeparators)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        using var lab = new OverlapLab(format);
        lab.Task.DbServers.Clear();
        lab.Task.Sources.Add(lab.Standalone);
        if (trailingSeparators)
        {
            lab.Task.Sources[0].Path += new string(Path.DirectorySeparatorChar, 3);
        }
        var (first, firstId) = lab.Run(0);
        Assert.Equal(RunStatuses.Success, first.Status);
        lab.Platform.OnSecondOpen = () => lab.WriteFile("bravo");
        Assert.Equal(RunStatuses.Error, lab.Run(1).Result.Status);
        Assert.True(lab.Platform.Triggered);
        Assert.Equal(firstId, lab.Store.GetBackupState(lab.Task.Id).LastRunId);
        Assert.All(lab.Task.Destinations, d => Assert.Equal(firstId, Assert.Single(lab.Sets(d)).Header.RunId));
        var (retry, id) = lab.Run(2);
        Assert.Equal(RunStatuses.Success, retry.Status);
        lab.Offline();
        foreach (var destination in lab.Task.Destinations)
        {
            var sets = lab.Sets(destination);
            lab.CheckRecovery(destination, sets, Assert.Single(sets, s => s.Header.RunId == id), "bravo");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_successful_copy_cannot_mask_another_failed_or_changed_copy_in_a_folder(bool fail)
    {
        using var lab = new OverlapLab();
        lab.Task.DbServers.Clear();
        lab.Task.Sources.Add(lab.Standalone);
        lab.Platform.OnSecondOpen = fail
            ? () => throw new IOException("Second copy unavailable.")
            : () => lab.WriteFile("bravo");
        Assert.Equal(RunStatuses.Error, lab.Run(0).Result.Status);
        Assert.True(lab.Platform.Triggered);
        Assert.Null(lab.Store.GetBackupState(lab.Task.Id).LastRunId);
        Assert.All(lab.Task.Destinations, d => Assert.Empty(lab.Sets(d)));
    }

    [Theory]
    [InlineData(BackupTypes.Incremental)]
    [InlineData(BackupTypes.Differential)]
    public void Removing_only_the_standalone_name_creates_one_file_only_restore_point(string type)
    {
        using var lab = new OverlapLab(type: type);
        lab.Task.DbServers.Clear();
        lab.Task.Sources.Add(lab.Standalone);
        Assert.Equal(RunStatuses.Success, lab.Run(0).Result.Status);
        lab.Task.Sources.Remove(lab.Standalone);
        var (changed, id) = lab.Run(1);
        Assert.Equal(RunStatuses.Success, changed.Status);
        Assert.False(changed.NothingToDo);
        Assert.Equal(0, changed.FilesProcessed);
        Assert.True(lab.Run(2).Result.NothingToDo);
        lab.Offline();
        foreach (var destination in lab.Task.Destinations)
        {
            var sets = lab.Sets(destination);
            lab.CheckRecovery(destination, sets, Assert.Single(sets, s => s.Header.RunId == id), "alpha");
        }
    }

    [Fact]
    public void A_differential_tracks_filtered_aliases_even_when_source_names_and_counts_match()
    {
        using var lab = new OverlapLab(ArchiveFormats.Zip, BackupTypes.Differential);
        lab.Task.DbServers.Clear();
        lab.Temp.WriteFile("Docs/other.txt", "other", DateTime.UtcNow);
        lab.Task.Sources.Add(lab.Standalone);
        lab.Task.Sources.Add(new TaskSource { Kind = SourceKinds.File, Path = lab.Temp.Combine("Docs", "other.txt") });
        Assert.Equal(RunStatuses.Success, lab.Run(0).Result.Status);
        lab.Task.Filters.Exclude = ["record.txt"];
        Assert.False(lab.Run(1).Result.NothingToDo);
        lab.Task.Filters.Exclude = ["other.txt"];
        var (changed, id) = lab.Run(2);
        Assert.Equal(RunStatuses.Success, changed.Status);
        Assert.False(changed.NothingToDo);
        Assert.Equal(0, changed.FilesProcessed);
        Assert.True(lab.Run(3).Result.NothingToDo);
        lab.Offline();
        foreach (var destination in lab.Task.Destinations)
        {
            var sets = lab.Sets(destination);
            Assert.Equal(3, sets.Count);
            var restored = lab.CheckRecovery(destination, sets, Assert.Single(sets, s => s.Header.RunId == id), "alpha");
            Assert.Equal("other", File.ReadAllText(Path.Combine(restored, "other.txt")));
            Assert.False(File.Exists(Path.Combine(restored, "Docs", "other.txt")));
        }
    }

    [Fact]
    public void A_previous_increment_can_list_an_inherited_name_that_the_full_set_never_stored()
    {
        using var lab = new OverlapLab();
        Assert.Equal(RunStatuses.Success, lab.Run(0).Result.Status);
        var (prior, priorId) = lab.Run(1);
        Assert.Equal(RunStatuses.Success, prior.Status);
        lab.Task.Sources.Add(lab.Standalone);
        foreach (var destination in lab.Task.Destinations)
        {
            // Simulate an older incremental writer that relied only on the original-path index.
            var set = Assert.Single(lab.Sets(destination), s => s.Header.RunId == priorId);
            var (header, files) = SetCatalog.ReadManifest(set, lab.Access);
            var record = Assert.Single(files, f => !f.IsDirectory);
            Assert.False(record.InSet);
            header.Sources.Add(new ManifestSource { Id = lab.Standalone.Id, Path = lab.Standalone.Path, Target = "record.txt" });
            header.FileCount++;
            files.Add(record with { Path = "record.txt" });
            using var output = File.Create(Path.Combine(set.Location, SetManifest.FileName));
            SetManifest.Write(output, header, files);
        }
        var (retry, id) = lab.Run(2);
        Assert.Equal(RunStatuses.Success, retry.Status);
        Assert.Equal(BackupTypes.Incremental, retry.BackupType);
        lab.Offline();
        foreach (var destination in lab.Task.Destinations)
        {
            var sets = lab.Sets(destination);
            lab.CheckRecovery(destination, sets, Assert.Single(sets, s => s.Header.RunId == id), "alpha");
        }
    }

    [Fact]
    public void A_flattened_folder_cannot_overwrite_a_second_entry_with_the_same_stored_name()
    {
        using var lab = new OverlapLab();
        lab.Task.Sources.Add(lab.Standalone);
        lab.Task.Layout.KeepTopDir = false;
        Assert.Equal(RunStatuses.Error, lab.Run(0).Result.Status);
        Assert.Null(lab.Store.GetBackupState(lab.Task.Id).LastRunId);
        Assert.All(lab.Task.Destinations, d => Assert.Empty(lab.Sets(d)));
    }

    private sealed class OverlapLab : IDisposable
    {
        private readonly DateTimeOffset _start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        private readonly TestLog _log = new();
        internal TempFolder Temp { get; } = new();
        internal string Database => Temp.Combine("index.db");
        internal AgentDatabase Store { get; }
        internal TaskDefinition Task { get; }
        internal TaskSource Standalone { get; }
        internal OverlappingSource Platform { get; }
        internal ArchiveAccess Access { get; }

        internal OverlapLab(string format = ArchiveFormats.None, string type = BackupTypes.Incremental)
        {
            WriteFile("alpha");
            Sql(Database, "CREATE TABLE files(content TEXT); INSERT INTO files VALUES('alpha');");
            Store = new AgentDatabase(Temp.Combine("agent.db"));
            Standalone = new TaskSource { Kind = SourceKinds.File, Path = Temp.Combine("Docs", "record.txt") };
            Platform = new OverlappingSource(Standalone.Path);
            Access = new ArchiveAccess(Platform.Archives, null);
            Task = new TaskDefinition
            {
                Name = "Docs", BackupType = type,
                Sources = [new TaskSource { Path = Temp.Combine("Docs") }],
                DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = Database }],
                Destinations = [new TaskDestination { Path = Temp.Combine("One") }, new TaskDestination { Path = Temp.Combine("Two") }],
                Vss = new VssOptions { Enabled = false }, Archive = new ArchiveOptions { Format = format },
                Copy = new CopyOptions { ReadRetries = 0 },
            };
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Temp.Dispose();
        }

        internal void WriteFile(string text) => Temp.WriteFile("Docs/record.txt", text, _start.UtcDateTime);
        internal List<StoredSet> Sets(TaskDestination destination) => SetCatalog.Scan(destination.Path, Task.Id, Access);

        internal (BackupResult Result, string RunId) Run(int day, Action<BackupProgress>? onProgress = null)
        {
            using var pause = new PauseGate();
            string id = TaskDefinition.NewId();
            var result = new BackupEngine(Platform, Store, _log, onProgress).Run(new BackupRequest
            {
                Task = Task, Trigger = RunTriggers.Manual, StartedAt = _start.AddDays(day),
                TimeZone = TimeZoneInfo.Utc, RunId = id,
            }, pause, TestContext.Current.CancellationToken);
            return (result, id);
        }

        internal void Offline()
        {
            Directory.Move(Temp.Combine("Docs"), Temp.Combine("Offline"));
            File.Move(Database, Temp.Combine("Offline", "index.db"));
        }

        internal string CheckRecovery(TaskDestination destination, List<StoredSet> sets, StoredSet set, string content)
        {
            string restored = Temp.Combine(destination.Id, set.Header.RunId);
            var result = new RestoreEngine(_log).Run(new RestoreRequest
            {
                Sets = sets, Set = set, TargetFolder = restored, Access = Access,
            }, TestContext.Current.CancellationToken);
            Assert.Equal(RunStatuses.Success, result.Status);
            Assert.Equal(content, File.ReadAllText(Path.Combine(restored, "Docs", "record.txt")));
            if (Task.Sources.Contains(Standalone))
            {
                Assert.Equal(content, File.ReadAllText(Path.Combine(restored, "record.txt")));
            }
            else
            {
                Assert.False(File.Exists(Path.Combine(restored, "record.txt")));
            }
            if (Task.DbServers.Count != 0)
            {
                Assert.Equal(content, Sql(Path.Combine(restored, "db", "sqlite", "index.sqlite"), "SELECT content FROM files"));
            }
            return restored;
        }
    }

    private sealed class OverlappingSource(string source) : LocalBackupPlatform
    {
        private int _opens;
        internal Action? OnSecondOpen { get; set; }
        internal bool Triggered => _opens >= 2;

        public override FileStream OpenSourceFile(string path, int bufferSize)
        {
            if (path == source && OnSecondOpen is { } change && ++_opens == 2)
            {
                change();
            }
            return base.OpenSourceFile(path, bufferSize);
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
        internal bool ReportedMixedSet { get; private set; }

        public void Write(RunLogLevel level, string message)
        {
            ReportedMixedSet |= message == Messages.MixedCaptureResult;
            if (!Changed && message.StartsWith(Messages.DumpWritten.Split('{')[0], StringComparison.Ordinal))
            {
                Changed = true;
                change();
            }
        }
    }
}
#endif
