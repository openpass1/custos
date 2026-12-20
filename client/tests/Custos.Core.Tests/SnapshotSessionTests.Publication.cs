using System.Formats.Tar;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Storage;

namespace Custos.Core.Tests;

public sealed partial class SnapshotSessionTests
{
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
        var result = Run(grant);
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
                Assert.Equal(Messages.SnapshotMissingReceipt, Run(grant).ErrorMessage);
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
                var failed = Run(grant);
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
