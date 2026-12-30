using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

/// <summary>A size and timestamp match is only a candidate for inheritance.</summary>
public sealed class FileContentSelectionTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private readonly TestLog _log = new();
    private string Database => _temp.Combine("agent.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Both_dates_restore_the_matching_file_and_sqlite_version_from_either_destination(string format) =>
        CheckSqliteVersions(BackupTypes.Incremental, format, changeDuringBackup: false);

    [Theory]
    [InlineData(BackupTypes.Incremental, ArchiveFormats.None)]
    [InlineData(BackupTypes.Differential, ArchiveFormats.None)]
    [InlineData(BackupTypes.Incremental, ArchiveFormats.Zip)]
    [InlineData(BackupTypes.Differential, ArchiveFormats.SevenZip)]
    public void An_inherited_attachment_changed_before_sqlite_export_cannot_publish_a_mixed_pair(string type, string format) =>
        CheckSqliteVersions(type, format, changeDuringBackup: true);

    private void CheckSqliteVersions(string type, string format, bool changeDuringBackup)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        var task = NewTask(type);
        task.Archive.Format = format;
        task.Verify.EveryRuns = 1;
        string db = _temp.Combine("index.db");
        Sql(db, "CREATE TABLE docs(id INTEGER); INSERT INTO docs VALUES(1);");
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = db }];
        _temp.WriteFile("Data/same.txt", "same", Start.UtcDateTime);
        var first = Run(task, 0);
        Assert.Equal(RunStatuses.Success, first.Status);
        Assert.True(first.Verify.ToRecord()?.Ok);

        void UpdatePair()
        {
            string path = _temp.Combine("Data", "a.txt");
            var stamp = File.GetLastWriteTimeUtc(path);
            long size = new FileInfo(path).Length;
            Sql(db, "UPDATE docs SET id=2;");
            _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            Assert.Equal(size, new FileInfo(path).Length);
        }

        if (changeDuringBackup)
        {
            CheckRejectedExport(task, UpdatePair);
        }
        else
        {
            UpdatePair();
        }

        var second = Run(task, changeDuringBackup ? 2 : 1);
        Assert.Equal(type, second.BackupType);
        Assert.Equal(RunStatuses.Success, second.Status);
        Assert.Equal(2, second.FilesProcessed); // The changed attachment and the export.
        Assert.True(second.Verify.ToRecord()?.Ok);

        Directory.Move(_temp.Combine("Data"), _temp.Combine("Offline"));
        File.Move(db, _temp.Combine("Offline", "index.db"));
        var access = new ArchiveAccess(_platform.Archives, null);
        foreach (string name in new[] { "Backup", "Backup2" })
        {
            var sets = SetCatalog.Scan(_temp.Combine(name), null, access);
            Assert.Equal(2, sets.Count);
            foreach (var (run, content, version) in new[] { (first, "alpha", 1L), (second, "bravo", 2L) })
            {
                var set = Assert.Single(sets, s => s.Header.SetName == run.SetName);
                string target = _temp.Combine("Recovered", name, content);
                var restored = new RestoreEngine(_log).Run(
                    new RestoreRequest { Sets = sets, Set = set, TargetFolder = target, Access = access },
                    TestContext.Current.CancellationToken);
                Assert.Equal(RunStatuses.Success, restored.Status);
                Assert.Equal(content, File.ReadAllText(Path.Combine(target, "Data", "a.txt")));
                Assert.Equal("same", File.ReadAllText(Path.Combine(target, "Data", "same.txt")));
                Assert.Equal(version, Sql(Path.Combine(target, "db", "sqlite", "index.sqlite"), "SELECT id FROM docs"));
            }
        }
    }

    private void CheckRejectedExport(TaskDefinition task, Action updatePair)
    {
        var index = new AgentDatabase(Database);
        var before = index.GetBackupState(task.Id);
        var latest = index.LoadFileState(task.Id, baseFull: false);
        var baseline = index.LoadFileState(task.Id, baseFull: true);
        var entries = task.Destinations.ToDictionary(d => d.Id, d => Directory.GetFileSystemEntries(d.Path).Order().ToArray());
        Assert.NotNull(before.FullRunId);
        Assert.Equal(before.FullRunId, before.LastRunId);

        // The only planned write is the database. Replace the inherited file after selection,
        // before SQLite opens its snapshot, without changing the size or timestamp.
        long? planned = null;
        var mixed = Run(task, 1, progress: p =>
        {
            if (p.Phase == BackupPhases.Copy && planned is null)
            {
                planned = p.FilesTotal;
                updatePair();
            }
        });
        Assert.Equal(1L, planned);
        Assert.Equal(task.BackupType, mixed.BackupType);
        Assert.True(Assert.Single(mixed.Databases).Ok);
        Assert.Equal(1, mixed.FilesProcessed);
        Assert.Equal(RunStatuses.Error, mixed.Status);
        Assert.Equal(Messages.MixedSourceChanged, mixed.ErrorMessage);
        Assert.Empty(mixed.RecoveryReceipts);
        Assert.Equal(before, index.GetBackupState(task.Id));
        Assert.Equal(latest, index.LoadFileState(task.Id, baseFull: false));
        Assert.Equal(baseline, index.LoadFileState(task.Id, baseFull: true));
        var access = new ArchiveAccess(_platform.Archives, null);
        foreach (var destination in task.Destinations)
        {
            var result = Assert.Single(mixed.Destinations, d => d.DestinationId == destination.Id);
            Assert.Equal(RunStatuses.Error, result.Status);
            Assert.Null(result.SetName);
            Assert.Equal(entries[destination.Id], Directory.GetFileSystemEntries(destination.Path).Order().ToArray());
            Assert.Equal(before.FullRunId, Assert.Single(SetCatalog.Scan(destination.Path, task.Id, access)).Header.RunId);
        }
    }

    [Theory]
    [InlineData(BackupTypes.Incremental, ArchiveFormats.None)]
    [InlineData(BackupTypes.Differential, ArchiveFormats.None)]
    [InlineData(BackupTypes.Incremental, ArchiveFormats.Zip)]
    [InlineData(BackupTypes.Differential, ArchiveFormats.SevenZip)]
    public void Removing_the_top_folder_must_also_store_unchanged_files_at_their_new_paths(string type, string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        var task = NewTask(type);
        task.Archive.Format = format;
        _temp.WriteFile("Data/same.txt", "same", Start.UtcDateTime);
        var first = Run(task, 0);
        Assert.Equal(RunStatuses.Success, first.Status);

        task.Layout.KeepTopDir = false;
        _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
        var second = Run(task, 1);
        Assert.Equal(RunStatuses.Success, second.Status);
        Assert.Equal(type, second.BackupType);

        Directory.Move(_temp.Combine("Data"), _temp.Combine("Offline"));
        var access = new ArchiveAccess(_platform.Archives, null);
        foreach (var destination in task.Destinations)
        {
            var sets = SetCatalog.Scan(destination.Path, task.Id, access);
            Assert.Equal(2, sets.Count);
            foreach (var (run, content) in new[] { (first, "alpha"), (second, "bravo") })
            {
                var set = Assert.Single(sets, s => s.Header.SetName == run.SetName);
                string target = _temp.Combine("Recovered", destination.Id, content);
                var restored = new RestoreEngine(_log).Run(
                    new RestoreRequest { Sets = sets, Set = set, TargetFolder = target, Access = access },
                    TestContext.Current.CancellationToken);
                Assert.Equal(RunStatuses.Success, restored.Status);
                string folder = run == first ? Path.Combine(target, "Data") : target;
                Assert.Equal(content, File.ReadAllText(Path.Combine(folder, "a.txt")));
                Assert.Equal("same", File.ReadAllText(Path.Combine(folder, "same.txt")));
            }
        }
    }

    [Theory]
    [InlineData(BackupTypes.Incremental, false)]
    [InlineData(BackupTypes.Differential, false)]
    [InlineData(BackupTypes.Incremental, true)]
    [InlineData(BackupTypes.Differential, true)]
    public void Shared_folders_copy_unchanged_files_to_their_new_names_once(string type, bool overlap)
    {
        var task = NewTask(type);
        task.Layout.SeparateFolders = false;
        string same = _temp.WriteFile(overlap ? "Data/sub/same.txt" : "Data/same.txt", "same", Start.UtcDateTime);
        if (overlap)
        {
            task.Sources.Add(new TaskSource { Kind = SourceKinds.File, Path = same });
        }
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        task.Layout.KeepTopDir = false;
        if (!overlap)
        {
            _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
        }
        var moved = Run(task, 1);
        Assert.Equal(RunStatuses.Success, moved.Status);
        Assert.Equal(type, moved.BackupType);
        foreach (var destination in task.Destinations)
        {
            string root = destination.Path;
            Assert.Equal("same", File.ReadAllText(Path.Combine(overlap ? Path.Combine(root, "sub") : root, "same.txt")));
            Assert.Equal(overlap ? "alpha" : "bravo", File.ReadAllText(Path.Combine(root, "a.txt")));
            if (overlap)
            {
                Assert.Equal("same", File.ReadAllText(Path.Combine(root, "same.txt")));
            }
        }
        Assert.True(Run(task, 2).NothingToDo);
        _temp.WriteFile("Data/a.txt", "delta", Start.UtcDateTime);
        Assert.Equal(1, Run(task, 3).FilesProcessed);
        // A shared manifest may mark unchanged files as inherited on the last write.
        Assert.True(Run(task, 4).NothingToDo);
    }

    [Fact]
    public void An_older_layout_change_can_leave_an_unowned_name_across_several_increments()
    {
        var task = NewTask();
        _temp.WriteFile("Data/same.txt", "same", Start.UtcDateTime);
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
        Assert.Equal(RunStatuses.Success, Run(task, 1).Status);
        _temp.WriteFile("Data/a.txt", "delta", Start.UtcDateTime);
        Assert.Equal(RunStatuses.Success, Run(task, 2).Status);

        var access = new ArchiveAccess(_platform.Archives, null);
        task.Layout.KeepTopDir = false;
        foreach (var destination in task.Destinations)
        {
            // Recreate two old flattened increments. Both list same.txt as inherited,
            // but the only copy in the full set is still under Data/.
            var sets = SetCatalog.Scan(destination.Path, task.Id, access);
            foreach (var set in sets.Where(s => s.Header.BackupType == BackupTypes.Incremental))
            {
                var (header, files) = SetCatalog.ReadManifest(set, access);
                Assert.Single(header.Sources).Target = string.Empty;
                File.Move(Path.Combine(set.Location, "Data", "a.txt"), Path.Combine(set.Location, "a.txt"));
                using var output = File.Create(Path.Combine(set.Location, SetManifest.FileName));
                SetManifest.Write(output, header, files.Select(f => f with { Path = Path.GetFileName(f.Path) }));
            }
        }

        var repaired = Run(task, 3);
        Assert.Equal(RunStatuses.Success, repaired.Status);
        Assert.Equal(BackupTypes.Incremental, repaired.BackupType);
        Assert.Equal(1, repaired.FilesProcessed);
        Assert.True(Run(task, 4).NothingToDo);
        Directory.Move(_temp.Combine("Data"), _temp.Combine("Offline"));
        foreach (var destination in task.Destinations)
        {
            var sets = SetCatalog.Scan(destination.Path, task.Id, access);
            var set = Assert.Single(sets, s => s.Header.SetName == repaired.SetName);
            string target = _temp.Combine("Recovered", destination.Id);
            var restored = new RestoreEngine(_log).Run(
                new RestoreRequest { Sets = sets, Set = set, TargetFolder = target, Access = access },
                TestContext.Current.CancellationToken);
            Assert.Equal(RunStatuses.Success, restored.Status);
            Assert.Equal("delta", File.ReadAllText(Path.Combine(target, "a.txt")));
            Assert.Equal("same", File.ReadAllText(Path.Combine(target, "same.txt")));
        }
    }

    [Theory]
    [InlineData(BackupTypes.Incremental)]
    [InlineData(BackupTypes.Differential)]
    public void Reverting_a_layout_creates_a_restore_point_even_when_no_bytes_changed(string type)
    {
        var task = NewTask(type);
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        task.Layout.KeepTopDir = false;
        var flattened = Run(task, 1);
        Assert.Equal(1, flattened.FilesProcessed);
        task.Layout.KeepTopDir = true;
        var reverted = Run(task, 2);
        Assert.False(reverted.NothingToDo);
        Assert.Equal(type, reverted.BackupType);
        Assert.Equal(type == BackupTypes.Differential ? 0 : 1, reverted.FilesProcessed);
        Assert.True(Run(task, 3).NothingToDo);

        Directory.Move(_temp.Combine("Data"), _temp.Combine("Offline"));
        var access = new ArchiveAccess(_platform.Archives, null);
        foreach (var destination in task.Destinations)
        {
            var sets = SetCatalog.Scan(destination.Path, task.Id, access);
            Assert.Equal(3, sets.Count);
            var set = Assert.Single(sets, s => s.Header.SetName == reverted.SetName);
            string target = _temp.Combine("Recovered", destination.Id);
            var restored = new RestoreEngine(_log).Run(
                new RestoreRequest { Sets = sets, Set = set, TargetFolder = target, Access = access },
                TestContext.Current.CancellationToken);
            Assert.Equal(RunStatuses.Success, restored.Status);
            Assert.Equal("alpha", File.ReadAllText(Path.Combine(target, "Data", "a.txt")));
            Assert.False(File.Exists(Path.Combine(target, "a.txt")));
        }
    }

    [Theory]
    [InlineData(BackupTypes.Incremental)]
    [InlineData(BackupTypes.Differential)]
    public void Migrating_v11_keeps_the_chain_and_copies_files_until_the_reference_has_a_digest(string type)
    {
        var task = NewTask(type);
        var first = Run(task, 0);
        Assert.Equal(RunStatuses.Success, first.Status);
        string? full = new AgentDatabase(Database).GetBackupState(task.Id).FullRunId;
        SqliteConnection.ClearAllPools();
        Sql(Database, "ALTER TABLE file_state DROP COLUMN sha256; ALTER TABLE task_state DROP COLUMN shared_write; PRAGMA user_version=11;");
        var migrated = new AgentDatabase(Database);
        Assert.Null(Assert.Single(migrated.LoadFileState(task.Id, baseFull: false)).Value.Sha256);

        string path = _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
        var second = Run(task, 1);
        Assert.Equal(type, second.BackupType);
        Assert.Equal(RunStatuses.Success, second.Status);
        Assert.Equal(1, second.FilesProcessed);
        Assert.Equal(full, migrated.GetBackupState(task.Id).FullRunId);
        Assert.Equal(SetManifest.ToHex(SHA256.HashData("bravo"u8)), migrated.LoadFileState(task.Id, baseFull: false)[path].Sha256);
        // Only the index was downgraded. Recover from the media with no access to the source file.
        File.Move(path, _temp.Combine("offline.txt"));
        foreach (string name in new[] { "Backup", "Backup2" })
        {
            var sets = SetCatalog.Scan(_temp.Combine(name), task.Id);
            Assert.Equal(2, sets.Count);
            foreach (var (run, content) in new[] { (first, "alpha"), (second, "bravo") })
            {
                var set = Assert.Single(sets, s => s.Header.SetName == run.SetName);
                string destination = _temp.Combine("Recovered", name, content);
                var restored = new RestoreEngine(_log).Run(
                    new RestoreRequest { Sets = sets, Set = set, TargetFolder = destination, Access = new ArchiveAccess(_platform.Archives, null) },
                    TestContext.Current.CancellationToken);
                Assert.Equal(RunStatuses.Success, restored.Status);
                Assert.Equal(content, File.ReadAllText(Path.Combine(destination, "Data", "a.txt")));
            }
        }
        File.Move(_temp.Combine("offline.txt"), path);
        if (type == BackupTypes.Differential)
        {
            // The original full copy does not identify its file contents.
            Assert.Equal(1, Run(task, 2).FilesProcessed);
            task.ForceFull.EveryRuns = 1;
            Assert.Equal(BackupTypes.Full, Run(task, 3).BackupType);
            task.ForceFull.EveryRuns = 0;
        }
        Assert.True(Run(task, 4).NothingToDo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Differential_records_a_return_to_the_original_bytes_with_identical_metadata(bool separate)
    {
        var task = NewTask(BackupTypes.Differential);
        task.Layout.SeparateFolders = separate;
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
        Assert.Equal(1, Run(task, 1).FilesProcessed);
        _temp.WriteFile("Data/a.txt", "alpha", Start.UtcDateTime);
        var reverted = Run(task, 2);
        Assert.False(reverted.NothingToDo);
        Assert.Equal(RunStatuses.Success, reverted.Status);
        Assert.Equal(separate ? 0 : 1, reverted.FilesProcessed);
        if (!separate)
        {
            Assert.Equal("alpha", File.ReadAllText(_temp.Combine("Backup", "Data", "a.txt")));
        }
        Assert.True(Run(task, 3).NothingToDo);
    }

    [Theory]
    [InlineData(BackupTypes.Full)]
    [InlineData(BackupTypes.Mirror)]
    public void Shared_folders_compare_imported_files_then_reuse_the_committed_hash(string type)
    {
        var task = NewTask(type);
        task.Layout.SeparateFolders = false;
        string target = _temp.WriteFile("Backup/Data/a.txt", "older", Start.UtcDateTime);
        string second = _temp.WriteFile("Backup2/Data/a.txt", "alpha", Start.UtcDateTime);
        var reads = new List<string>();
        _platform.WrapStore = store => new GuardedStore(store) { Reading = reads.Add };
        var first = Run(task, 0);
        Assert.Equal(RunStatuses.Success, first.Status);
        Assert.Equal("alpha", File.ReadAllText(target));
        Assert.Equal(0, first.Destinations[1].Bytes);
        Assert.Contains(second, reads);
        reads.Clear();

        _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
        Assert.Equal(1, Run(task, 1).FilesProcessed);
        Assert.Equal("bravo", File.ReadAllText(target));
        Assert.Equal("bravo", File.ReadAllText(second));
        var unchanged = Run(task, 2);
        Assert.Equal(RunStatuses.Success, unchanged.Status);
        Assert.Equal(0, unchanged.FilesProcessed);
        Assert.DoesNotContain(target, reads);
        Assert.DoesNotContain(second, reads);
    }

    [Fact]
    public void A_mirror_without_reliable_timestamps_cannot_reuse_a_digest_based_on_size()
    {
        var task = NewTask(BackupTypes.Mirror);
        _platform.WrapStore = store => new GuardedStore(store) { ReportsTimes = false };
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        string target = _temp.WriteFile("Backup/Data/a.txt", "older", Start.AddDays(1).UtcDateTime);
        var next = Run(task, 1);
        Assert.Equal(RunStatuses.Success, next.Status);
        Assert.Equal(1, next.FilesProcessed);
        Assert.Equal("alpha", File.ReadAllText(target));
        Assert.Equal(0, next.Destinations[1].Bytes);
    }

    [Theory]
    [InlineData(BackupTypes.Full)]
    [InlineData(BackupTypes.Incremental)]
    [InlineData(BackupTypes.Differential)]
    [InlineData(BackupTypes.Mirror)]
    public void A_failed_manifest_write_invalidates_the_previous_digest_for_shared_files(string type)
    {
        var task = NewTask(type);
        task.Layout.SeparateFolders = false;
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        var db = new AgentDatabase(Database);
        string? committed = db.GetBackupState(task.Id).LastRunId;
        _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
        _platform.WrapStore = store => new GuardedStore(store)
        {
            Writing = path =>
            {
                if (Path.GetFileName(path) == SetManifest.FileName)
                {
                    throw new IOException("Interrupted after writing the payload.");
                }
            },
        };
        Assert.Equal(RunStatuses.Error, Run(task, 1).Status);
        Assert.Equal("bravo", File.ReadAllText(_temp.Combine("Backup", "Data", "a.txt")));
        Assert.Equal(committed, db.GetBackupState(task.Id).LastRunId);

        _platform.WrapStore = null;
        _temp.WriteFile("Data/a.txt", "alpha", Start.UtcDateTime);
        var repaired = Run(task, 2);
        Assert.Equal(RunStatuses.Success, repaired.Status);
        Assert.Equal(1, repaired.FilesProcessed);
        Assert.Equal("alpha", File.ReadAllText(_temp.Combine("Backup", "Data", "a.txt")));
        Assert.Equal("alpha", File.ReadAllText(_temp.Combine("Backup2", "Data", "a.txt")));
        Assert.Equal(0, Run(task, 3).FilesProcessed);
    }

    [Theory]
    [InlineData(BackupTypes.Full)]
    [InlineData(BackupTypes.Incremental)]
    [InlineData(BackupTypes.Differential)]
    [InlineData(BackupTypes.Mirror)]
    public void One_completed_destination_does_not_commit_a_shared_write_on_behalf_of_the_other(string type)
    {
        var task = NewTask(type);
        task.Layout.SeparateFolders = false;
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        string? committed = new AgentDatabase(Database).GetBackupState(task.Id).LastRunId;
        _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
        _platform.WrapStore = store => new GuardedStore(store)
        {
            Writing = path =>
            {
                if (Path.GetFileName(path) == SetManifest.FileName && store.Root == _temp.Combine("Backup2"))
                {
                    throw new IOException("Second manifest interrupted.");
                }
            },
        };
        var failed = Run(task, 1);
        Assert.Equal(RunStatuses.Error, failed.Status);
        Assert.Equal(RunStatuses.Success, failed.Destinations[0].Status);
        Assert.Equal(RunStatuses.Error, failed.Destinations[1].Status);
        var interrupted = new AgentDatabase(Database).GetBackupState(task.Id);
        Assert.Equal(committed, interrupted.LastRunId);
        Assert.True(interrupted.SharedWritePending);

        _platform.WrapStore = null;
        _temp.WriteFile("Data/a.txt", "alpha", Start.UtcDateTime);
        var repaired = Run(task, 2);
        Assert.Equal(RunStatuses.Success, repaired.Status);
        Assert.False(new AgentDatabase(Database).GetBackupState(task.Id).SharedWritePending);
        Assert.Equal("alpha", File.ReadAllText(_temp.Combine("Backup", "Data", "a.txt")));
        Assert.Equal("alpha", File.ReadAllText(_temp.Combine("Backup2", "Data", "a.txt")));
        Assert.Equal(0, Run(task, 3).FilesProcessed);
    }

    [Fact]
    public void A_mirror_cannot_commit_two_versions_if_a_source_changes_between_comparison_and_copy()
    {
        var task = NewTask(BackupTypes.Mirror);
        _temp.WriteFile("Backup2/Data/a.txt", "alpha", Start.UtcDateTime);
        var probe = new ReadProbe(size =>
        {
            if (size == 0)
            {
                _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
            }
        });
        Assert.Equal(RunStatuses.Error, Run(task, 0, probe).Status);
        Assert.Null(new AgentDatabase(Database).GetBackupState(task.Id).LastRunId);
        Assert.Equal("alpha", File.ReadAllText(_temp.Combine("Backup2", "Data", "a.txt")));
        Assert.False(File.Exists(_temp.Combine("Backup", "Data", "a.txt")));
    }

    [Fact]
    public void Cancelling_a_large_comparison_stops_between_blocks_without_committing_the_change()
    {
        var task = NewTask();
        string path = _temp.Combine("Data", "a.txt");
        const int length = 4 * 1024 * 1024 + 17;
        using (var stream = File.OpenWrite(path))
        {
            stream.SetLength(length);
        }
        File.SetLastWriteTimeUtc(path, Start.UtcDateTime);
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        string? committed = new AgentDatabase(Database).GetBackupState(task.Id).LastRunId;
        using (var stream = File.OpenWrite(path))
        {
            stream.Position = length - 1;
            stream.WriteByte(42);
        }
        File.SetLastWriteTimeUtc(path, Start.UtcDateTime);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int bytes = 0;
        var probe = new ReadProbe(size =>
        {
            bytes += size;
            cancel.Cancel();
        });
        Assert.Equal(RunStatuses.Aborted, Run(task, 1, probe, cancel.Token).Status);
        Assert.InRange(bytes, 1, length - 1);
        Assert.Equal(committed, new AgentDatabase(Database).GetBackupState(task.Id).LastRunId);

        var retry = Run(task, 2);
        Assert.Equal(1, retry.FilesProcessed);
        using var copy = File.OpenRead(_temp.Combine("Backup", retry.SetName!, "Data", "a.txt"));
        copy.Position = length - 1;
        Assert.Equal(42, copy.ReadByte());
    }

    [Fact]
    public void An_unreadable_candidate_cannot_be_reported_as_unchanged()
    {
        var task = NewTask();
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        var db = new AgentDatabase(Database);
        var previous = db.LoadFileState(task.Id, baseFull: false);
        _temp.WriteFile("Data/a.txt", "bravo", Start.UtcDateTime);
        var failed = Run(task, 1, new ReadProbe(_ => throw new IOException("Cannot read the source.")));
        Assert.False(failed.NothingToDo);
        Assert.NotEqual(RunStatuses.Success, failed.Status);
        Assert.Equal(previous, db.LoadFileState(task.Id, baseFull: false));
        Assert.Equal(1, Run(task, 2).FilesProcessed);
    }

    private TaskDefinition NewTask(string type = BackupTypes.Incremental)
    {
        _temp.WriteFile("Data/a.txt", "alpha", Start.UtcDateTime);
        return new TaskDefinition
        {
            Name = "Docs",
            BackupType = type,
            MirrorMode = type == BackupTypes.Mirror ? MirrorModes.Exact : null,
            Sources = [new TaskSource { Path = _temp.Combine("Data") }],
            Destinations = [
                new TaskDestination { Kind = DestinationKinds.Local, Path = _temp.Combine("Backup") },
                new TaskDestination { Kind = DestinationKinds.Local, Path = _temp.Combine("Backup2") },
            ],
            Vss = new VssOptions { Enabled = false },
            Copy = new CopyOptions { ReadRetries = 0 },
        };
    }

    private BackupResult Run(TaskDefinition task, int day, LocalBackupPlatform? platform = null, CancellationToken? stop = null,
        Action<BackupProgress>? progress = null)
    {
        var engine = new BackupEngine(platform ?? _platform, new AgentDatabase(Database), _log, progress);
        using var gate = new PauseGate();
        return engine.Run(new BackupRequest
        {
            Task = task,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual,
            StartedAt = Start.AddDays(day),
            TimeZone = TimeZoneInfo.Utc,
        }, gate, stop ?? TestContext.Current.CancellationToken);
    }

    private static object? Sql(string dbPath, string statement)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = statement;
        return cmd.ExecuteScalar();
    }

    private sealed class ReadProbe(Action<int> onRead) : LocalBackupPlatform
    {
        public override FileStream OpenSourceFile(string path, int bufferSize) => new ProbeFile(path, onRead);

        private sealed class ProbeFile(string path, Action<int> onRead)
            : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.SequentialScan)
        {
            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = base.Read(buffer, offset, count);
                onRead(read);
                return read;
            }
        }
    }
}
