using System.Formats.Tar;
using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;
using Custos.Core.Storage;

namespace Custos.Core.Tests;

public sealed partial class SnapshotSessionTests
{
    // Exercise the same history and redacted finish report as the service. In particular,
    // a verified set on one drive must not turn a failed run into a successful one.
    private void CheckFailureReport(BackupRequest request, BackupResult result)
    {
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.True(result.Errors > 0);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains(_log.Lines, line => line.Level == RunLogLevel.Error);
        var db = Assert.IsType<AgentDatabase>(_store);
        db.SaveRun(new RunRecord
        {
            RunId = request.RunId, TaskId = _task.Id, TaskName = _task.Name, Trigger = request.Trigger,
            StartedAt = request.StartedAt, FinishedAt = request.StartedAt.AddMinutes(1), BackupType = result.BackupType,
            Status = result.Status, Errors = result.Errors, ErrorMessage = result.ErrorMessage, SetName = result.SetName,
            Destinations = result.Destinations, Verify = result.Verify.ToRecord(), Remote = result.Remote,
        });
        var saved = Assert.Single(db.GetHistory(_task.Id, 1));
        Assert.Equal(request.RunId, saved.RunId);
        Assert.Equal(result.Destinations.Select(d => (d.DestinationId, d.Status, d.SetName, d.Error)),
            saved.Destinations.Select(d => (d.DestinationId, d.Status, d.SetName, d.Error)));
        Assert.Equal(result.Verify.ToRecord()?.SetsChecked, saved.Verify?.SetsChecked);
        var report = RunReports.FinishHelper(saved, result);
        Assert.Equal(RunStatuses.Error, report.Status);
        Assert.Equal(result.ErrorMessage, report.ErrorMessage);
        Assert.Equal(result.Errors, report.Errors);
        Assert.Equal(result.Verify.Performed, report.Verify.Performed);
        Assert.Equal(saved.Verify?.SetsChecked ?? 0, report.Verify.SetsChecked);
        Assert.Empty(report.Destinations);
        Assert.Null(report.LogTail);
        Assert.Null(report.LogGzB64);
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void Transfer_lost_after_the_tar_leaves_both_previous_copies_restorable(string format)
    {
        string db = _temp.Combine("db", "agent.db");
        _store = new AgentDatabase(db);
        _task.Archive.Format = format;
        _task.Destinations.Add(new TaskDestination { Path = _temp.Combine("second") });
        var grant = Approve();
        _peer.Bytes = Frame(_id);
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        string? previous = _store.GetBackupState(_task.Id).LastRunId;

        _peer.Bytes = Frame(_id)[..^1];
        var failed = Run(grant, completed: CheckFailureReport);
        Assert.Equal(Messages.SnapshotUnconfirmed, failed.ErrorMessage);
        Assert.Contains(Messages.SnapshotUnconfirmed, Log(), StringComparison.Ordinal);
        Assert.Empty(failed.Verify.Checks);
        Assert.All(failed.Destinations, d => Assert.Equal(RunStatuses.Error, d.Status));
        _store = new AgentDatabase(db);
        Assert.Equal(previous, _store.GetBackupState(_task.Id).LastRunId);
        foreach (var target in _task.Destinations)
        {
            Assert.Single(Directory.GetFileSystemEntries(target.Path));
            var set = Assert.Single(LocalSets(target.Path));
            Assert.Equal(previous, set.Header.RunId);
            RestoreMarker(set);
        }
        _peer.Bytes = Frame(_id);
        var retry = Run(grant);
        Assert.True(retry.Status == RunStatuses.Success, Log());
        Assert.Equal(2, retry.Verify.Checks.Count);
        Assert.Equal(1, retry.Verify.ToRecord()!.SetsChecked); // One set name, checked on both media.
        Assert.All(_task.Destinations, target => Assert.Equal(2, LocalSets(target.Path).Count));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("manifest")]
    [InlineData("tar")]
    public void A_good_first_drive_cannot_hide_a_conflicting_last_receipt_on_the_second(string conflict)
    {
        string db = _temp.Combine("db", "agent.db");
        _store = new AgentDatabase(db);
        _task.Archive.Format = conflict is "manifest" or "tar" ? ArchiveFormats.None : ArchiveFormats.Zip;
        string second = _temp.Combine("second");
        _task.Destinations.Add(new TaskDestination { Path = second });
        var grant = Approve();
        _peer.Bytes = Frame(_id);
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        var original = Assert.Single(LocalSets(second));
        int connections = _peer.Connections;
        string path = conflict switch
        {
            "manifest" => Path.Combine(original.Location, SetManifest.FileName),
            "tar" => Path.Combine(original.Location, BackupEngine.RemoteTarName),
            _ => original.Location,
        };
        string parked = _temp.Combine("preserved");
        File.Move(path, parked);
        if (conflict == "manifest")
        {
            string text = File.ReadAllText(parked);
            string hash = SetManifest.ToHex(SHA256.HashData("marker"u8));
            Assert.Contains(hash, text, StringComparison.Ordinal);
            File.WriteAllText(path, text.Replace(hash, new string('0', 64), StringComparison.Ordinal));
        }
        else if (conflict == "duplicate")
        {
            File.Copy(parked, Path.Combine(second, "duplicate.zip"));
            File.Copy(parked, path);
        }

        _store = new AgentDatabase(db);
        var failed = Run(grant, completed: CheckFailureReport);
        Assert.Equal(Messages.SnapshotHistory, failed.ErrorMessage);
        Assert.Contains(Messages.SnapshotHistory, Log(), StringComparison.Ordinal);
        Assert.Equal(connections, _peer.Connections);
        Assert.Empty(failed.Verify.Checks);
        Assert.Equal(original.Header.RunId, _store.GetBackupState(_task.Id).LastRunId);
        RestoreMarker(Assert.Single(Sets()));
        if (conflict == "missing")
        {
            _task.Comment = "unrelated edit";
            Assert.Equal(Messages.SnapshotHistory, Run(Approve()).ErrorMessage);
            Assert.Equal(connections, _peer.Connections);
            _task.Comment = "";
        }

        if (conflict == "duplicate")
        {
            File.Move(Path.Combine(second, "duplicate.zip"), _temp.Combine("extra.zip"));
        }
        File.Copy(parked, path, overwrite: true);
        RestoreMarker(Assert.Single(LocalSets(second)));
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
    }

    [Theory]
    [InlineData("name")]
    [InlineData("order")]
    [InlineData("engine")]
    [InlineData("sqlite")]
    public void Previous_database_selection_must_match_the_grant_even_if_the_dump_count_is_unchanged(string change)
    {
        _task.Archive.Format = ArchiveFormats.None;
        var grant = change == "sqlite" ? SqliteGrant() : Combined();
        if (change == "sqlite")
        {
            _peer.Bytes = [.. SqliteFrame(grant, 0, SqliteFile(17)), .. SqliteFrame(grant, 1, SqliteFile(18)), .. Frame(_id, sqlite: true)];
        }
        else
        {
            SetReplies(grant, Folders());
        }
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        var set = Assert.Single(Sets());
        int connections = _peer.Connections;
        var (header, files) = SetCatalog.ReadManifest(set, null);
        var databases = header.Databases;
        switch (change)
        {
            case "name":
                File.Move(Path.Combine(set.Location, databases[0].File!), Path.Combine(set.Location, "db", "mariadb", "other.sql"));
                databases[0].Name = "other";
                databases[0].File = "db/mariadb/other.sql";
                break;
            case "order":
                databases.Reverse();
                break;
            case "engine":
                Directory.Move(Path.Combine(set.Location, "db", "mariadb"), Path.Combine(set.Location, "db", "mysql"));
                foreach (var db in databases)
                {
                    db.Engine = DbEngines.MySql;
                    db.File = db.File!.Replace("mariadb", "mysql", StringComparison.Ordinal);
                }
                break;
            case "sqlite":
                // The same stem and ordinal still point at the same image in the backup.
                databases[0].Name = "/srv/site/Проект A/private.sqlite";
                break;
        }
        using (var stream = File.Create(Path.Combine(set.Location, SetManifest.FileName)))
        {
            SetManifest.Write(stream, header, files);
        }
        // The modified set is internally coherent. Only the local grant distinguishes it.
        Assert.NotNull(SnapshotReplay.ForStored(header, header, files));
        Assert.All(databases, db => Assert.True(File.Exists(Path.Combine(set.Location, db.File!))));
        Assert.Equal(Messages.SnapshotHistory, Run(grant).ErrorMessage);
        Assert.Equal(connections, _peer.Connections);
        Assert.Equal(set.Header.RunId, _store.GetBackupState(_task.Id).LastRunId);
        Assert.Single(Sets());
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void Offline_drive_keeps_the_old_baseline_and_a_replacement_must_have_the_same_generation(string format)
    {
        _task.Archive.Format = format;
        string second = _temp.Combine("second");
        _task.Destinations.Add(new TaskDestination { Path = second });
        var grant = Approve();
        _peer.Bytes = Frame(_id);
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        var previous = Assert.Single(Sets());
        string offline = _temp.Combine("offline");
        Directory.Move(second, offline);
        File.WriteAllText(second, "destination unavailable");
        var partial = Run(grant);
        Assert.Equal(RunStatuses.Error, partial.Status);
        Assert.Equal([RunStatuses.Success, RunStatuses.Error], partial.Destinations.Select(d => d.Status));
        Assert.Equal(previous.Header.RunId, _store.GetBackupState(_task.Id).LastRunId);
        Assert.Equal(2, Sets().Count);
        var saved = Assert.Single(LocalSets(offline));
        RestoreMarker(saved);

        string replacement = _temp.Combine("replacement");
        _task.Destinations[1].Path = replacement;
        Assert.Equal(Messages.SnapshotRequired, Run(grant).ErrorMessage);
        Assert.Equal(Messages.SnapshotHistory, Run(Approve()).ErrorMessage);
        string path = Path.Combine(replacement, Path.GetFileName(saved.Location));
        if (format == ArchiveFormats.Zip)
        {
            File.Copy(saved.Location, path);
        }
        else
        {
            Directory.Move(saved.Location, path);
        }
        var retry = Run(Approve());
        Assert.True(retry.Status == RunStatuses.Success, Log());
        Assert.Contains(LocalSets(replacement), s => s.Header.RunId == _store.GetBackupState(_task.Id).LastRunId);
        RestoreMarker(previous);
    }

    [Theory]
    [InlineData(ArchiveFormats.None, false)]
    [InlineData(ArchiveFormats.Zip, false)]
    [InlineData(ArchiveFormats.None, true)]
    [InlineData(ArchiveFormats.Zip, true)]
    public void Restart_after_only_one_destination_was_published_preserves_the_local_baseline(string format, bool hasPrevious)
    {
        string db = _temp.Combine("db", "agent.db");
        _store = new AgentDatabase(db);
        _task.Archive.Format = format;
        string second = _temp.Combine("second");
        _task.Destinations.Add(new TaskDestination { Kind = DestinationKinds.Local, Path = second });
        var grant = Approve();
        _peer.Bytes = Frame(_id);
        if (hasPrevious)
        {
            Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        }
        string? baseline = _store.GetBackupState(_task.Id).LastRunId;
        Assert.Equal(hasPrevious, baseline is not null);

        // All preflight checks pass. Only after the first real rename does the next medium fill up.
        _platform.FreeSpaceForPath = path => path == second && Sets().Any(s => s.Header.RunId != baseline) ? 0 : long.MaxValue;
        var result = Run(grant, completed: CheckFailureReport);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(Messages.HelperDestinationFull, result.ErrorMessage);
        Assert.Equal([RunStatuses.Success, RunStatuses.Error], result.Destinations.Select(d => d.Status));
        var partial = Assert.Single(Sets(), s => s.Header.RunId != baseline);
        Assert.Equal(partial.Header.RunId, Assert.Single(result.Verify.Checks).RunId);
        Assert.Equal(hasPrevious ? 1 : 0, Directory.GetFileSystemEntries(second).Length);

        _store = new AgentDatabase(db);
        Assert.Equal(baseline, _store.GetBackupState(_task.Id).LastRunId);
        _platform.FreeSpaceForPath = null;
        if (!hasPrevious)
        {
            // With no committed history this cannot be distinguished from losing the local DB.
            // Do not infer consent from a destination, even if the transfer itself was complete.
            int connections = _peer.Connections;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.Equal(Messages.SnapshotMissingReceipt, Run(grant, completed: CheckFailureReport).ErrorMessage);
                Assert.Null(_store.GetBackupState(_task.Id).LastRunId);
                Assert.Equal(partial.Header.RunId, Assert.Single(Sets()).Header.RunId);
                Assert.Empty(Directory.GetFileSystemEntries(second));
            }
            Assert.Equal(connections, _peer.Connections);
            RestoreMarker(partial);

            // Explicit operator action in this fixture only. Preserve the orphan outside the
            // task's destinations, then establish a fresh full baseline on both media.
            string parked = Directory.CreateDirectory(_temp.Combine("preserved")).FullName;
            string path = Path.Combine(parked, Path.GetFileName(partial.Location));
            if (format == ArchiveFormats.Zip)
            {
                File.Move(partial.Location, path);
            }
            else
            {
                Directory.Move(partial.Location, path);
            }
            Assert.Equal(partial.Header.RunId, Assert.Single(LocalSets(parked)).Header.RunId);
        }

        var retry = Run(grant);
        Assert.True(retry.Status == RunStatuses.Success, Log());
        Assert.All(retry.Destinations, d => Assert.Equal(RunStatuses.Success, d.Status));
        string? current = new AgentDatabase(db).GetBackupState(_task.Id).LastRunId;
        Assert.NotEqual(baseline, current);
        Assert.NotEqual(partial.Header.RunId, current);
        Assert.Contains(Sets(), s => s.Header.RunId == current);
        Assert.Contains(LocalSets(second), s => s.Header.RunId == current);
        if (hasPrevious)
        {
            Assert.Contains(Sets(), s => s.Header.RunId == partial.Header.RunId);
            RestoreMarker(Assert.Single(LocalSets(second), s => s.Header.RunId == baseline));
        }
        else
        {
            RestoreMarker(Assert.Single(LocalSets(_temp.Combine("preserved"))));
        }
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void Real_ENOSPC_preserves_the_previous_snapshot_and_allows_retry(string format)
    {
        string? lab = Environment.GetEnvironmentVariable("CUSTOS_HELPER_VOLUME_LAB");
        Assert.SkipUnless(OperatingSystem.IsLinux() && !string.IsNullOrEmpty(lab), "Requires a dedicated small, empty tmpfs in a private mount namespace.");
        var disk = IsolatedVolume(lab!);
        string root = Directory.CreateDirectory(Path.Combine(disk.Name, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string destination = Path.Combine(root, "sets");
            _store = new AgentDatabase(_temp.Combine("db", "agent.db"));
            _task.Destinations[0].Path = destination;
            _task.Archive.Format = format;
            var grant = Approve();
            _peer.Bytes = Frame(_id);
            _platform.FreeSpaceForPath = _ => disk.AvailableFreeSpace;
            Assert.True(Run(grant).Status == RunStatuses.Success, Log());
            var original = Assert.Single(LocalSets(destination));
            string[] before = Directory.GetFileSystemEntries(destination, "*", SearchOption.AllDirectories);

            // Occupy the real disk after preflight but before the stream is flushed. Never
            // attempt more than 16 MiB and one extra page, even if the mount were to change.
            using (var filler = new FileStream(Path.Combine(root, "filler"), FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                _peer.OnStart = _ =>
                {
                    var block = new byte[4096];
                    var error = Assert.Throws<IOException>(() =>
                    {
                        for (long offset = 0; offset <= 16 * Reserve; offset += block.Length)
                        {
                            filler.Write(block);
                        }
                    });
                    Assert.Equal(28, error.HResult); // ENOSPC, not a permission or transport failure.
                    Assert.Equal(0, disk.AvailableFreeSpace);
                };
                var failed = Run(grant, completed: CheckFailureReport);
                Assert.True(failed.OutOfSpace, Log());
                Assert.Equal(RunStatuses.Error, failed.Status);
                Assert.Equal(Messages.HelperDestinationFull, failed.ErrorMessage);
                Assert.Empty(failed.Verify.Checks);
                Assert.Equal(original.Header.RunId, _store.GetBackupState(_task.Id).LastRunId);
                Assert.Equal(before.Order(), Directory.GetFileSystemEntries(destination, "*", SearchOption.AllDirectories).Order());
            }
            _peer.OnStart = null;
            Assert.True(Run(grant).Status == RunStatuses.Success, Log());
            var sets = LocalSets(destination);
            Assert.Equal(2, sets.Count);
            RestoreMarker(Assert.Single(sets, s => s.Header.RunId == original.Header.RunId));
        }
        finally
        {
            SetCatalog.DeleteSetFolder(root);
        }
    }

    private static DriveInfo IsolatedVolume(string path)
    {
        Assert.True(Path.IsPathFullyQualified(path));
        var fields = Assert.Single(File.ReadLines("/proc/self/mountinfo").Select(line => line.Split(' ')),
            parts => parts[4] == path);
        int separator = Array.IndexOf(fields, "-");
        Assert.Equal("/", fields[3]);
        Assert.Equal("tmpfs", fields[separator + 1]);
        Assert.Equal("tmpfs", fields[separator + 2]);
        string[] options = fields[5].Split(',');
        Assert.Contains("rw", options);
        Assert.Contains("nodev", options);
        Assert.Contains("nosuid", options);
        Assert.Contains("noexec", options);
        var disk = Assert.Single(DriveInfo.GetDrives(), d => Path.TrimEndingDirectorySeparator(d.Name) == path);
        Assert.InRange(disk.TotalSize, 4L * Reserve, 16L * Reserve);
        Assert.Empty(Directory.GetFileSystemEntries(path));
        return disk;
    }

    private List<StoredSet> LocalSets(string path) =>
        SetCatalog.Scan(path, _task.Id, new ArchiveAccess(_platform.Archives, null));

    private void RestoreMarker(StoredSet set)
    {
        string folder = _temp.Combine(Guid.NewGuid().ToString("N"));
        var restore = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Sets = [set], Set = set, TargetFolder = folder, Access = new ArchiveAccess(_platform.Archives, null),
        }, TestContext.Current.CancellationToken);
        Assert.True(restore.Status == RunStatuses.Success, Log());
        using var tar = File.OpenRead(Path.Combine(folder, "site.tar"));
        using var reader = new TarReader(tar);
        Assert.Equal(TarEntryType.Directory, reader.GetNextEntry()!.EntryType);
        var entry = reader.GetNextEntry()!;
        Assert.Equal("site/record", entry.Name);
        using var content = new StreamReader(entry.DataStream!);
        Assert.Equal("marker", content.ReadToEnd());
    }
}
