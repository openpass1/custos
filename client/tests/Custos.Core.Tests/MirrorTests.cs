using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Text;

namespace Custos.Core.Tests;

/// <summary>Mirror (section 6.1): the destination is kept the same as the sources, exact or safe.</summary>
public sealed class MirrorTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Modified = new(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private readonly MemoryFileStateStore _store = new();
    private readonly TestLog _log = new();
    private readonly string _source;
    private readonly string _mirror;

    public MirrorTests()
    {
        _source = _temp.Combine("Data");
        _mirror = _temp.Combine("Mirror");
        _temp.WriteFile("Data/a.txt", "alpha", Modified);
        _temp.WriteFile("Data/sub/b.txt", "beta", Modified);
        Directory.CreateDirectory(_temp.Combine("Data", "empty"));
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void An_exact_mirror_copies_what_changed_and_deletes_what_is_gone()
    {
        var task = NewTask(MirrorModes.Exact, _mirror);

        var first = Run(task, Start);
        Assert.Equal(RunStatuses.Success, first.Status);
        Assert.Equal(BackupTypes.Mirror, first.BackupType);
        Assert.Equal(2, first.FilesProcessed);
        Assert.Equal("alpha", File.ReadAllText(Mirrored("a.txt")));
        Assert.True(Directory.Exists(Mirrored("empty")));
        var (header, files) = ReadManifest();
        Assert.Equal(BackupTypes.Mirror, header.BackupType);
        Assert.Null(header.ParentFullRunId);
        Assert.Equal(2, header.SetFileCount);
        Assert.All(files, f => Assert.True(f.InSet && f.Sha256 is not null));

        // Nothing changed: nothing is copied.
        var second = Run(task, Start.AddHours(1));
        Assert.Equal(RunStatuses.Success, second.Status);
        Assert.Equal(0, second.FilesProcessed);
        Assert.All(ReadManifest().Files, f => Assert.NotNull(f.Sha256));

        _temp.WriteFile("Data/a.txt", "alpha 2", Modified.AddHours(1));
        Directory.Delete(_temp.Combine("Data", "sub"), recursive: true);
        _temp.WriteFile("Data/c.txt", "gamma", Modified);
        var third = Run(task, Start.AddHours(2));

        Assert.Equal(RunStatuses.Success, third.Status);
        Assert.Equal(2, third.FilesProcessed);
        Assert.Equal("alpha 2", File.ReadAllText(Mirrored("a.txt")));
        Assert.Equal("gamma", File.ReadAllText(Mirrored("c.txt")));
        Assert.False(File.Exists(Mirrored("sub", "b.txt")));
        Assert.False(Directory.Exists(Mirrored("sub")));
        Assert.False(Directory.Exists(Path.Combine(_mirror, BackupEngine.MirrorBinName)));
        Assert.Equal(["Data/a.txt", "Data/c.txt"], ReadManifest().Files.Select(f => f.Path.Replace('\\', '/')).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Files_the_mirror_did_not_put_there_stay()
    {
        _temp.WriteFile("Mirror/Data/foreign.txt", "not ours", Modified);
        _temp.WriteFile("Mirror/notes.txt", "not ours either", Modified);
        var task = NewTask(MirrorModes.Exact, _mirror);

        Run(task, Start);
        File.Delete(_temp.Combine("Data", "a.txt"));
        var second = Run(task, Start.AddHours(1));

        Assert.Equal(RunStatuses.Success, second.Status);
        Assert.False(File.Exists(Mirrored("a.txt")));
        Assert.True(File.Exists(Mirrored("foreign.txt")));
        Assert.True(File.Exists(Path.Combine(_mirror, "notes.txt")));
    }

    [Fact]
    public void A_file_already_in_the_mirror_is_not_copied_again()
    {
        _temp.WriteFile("Mirror/Data/a.txt", "alpha", Modified.AddSeconds(1));
        var task = NewTask(MirrorModes.Exact, _mirror);

        var result = Run(task, Start);

        // Within the 2 seconds FAT allows and confirmed by comparing both files.
        Assert.Equal(1, result.FilesProcessed);
        var a = ReadManifest().Files.Single(f => f.Path.EndsWith("a.txt", StringComparison.Ordinal));
        Assert.True(a.InSet);
        Assert.Equal(SetManifest.ToHex(System.Security.Cryptography.SHA256.HashData("alpha"u8)), a.Sha256);
    }

    [Fact]
    public void Each_destination_gets_only_what_it_lacks()
    {
        string second = _temp.Combine("Mirror2");
        _temp.WriteFile("Mirror2/Data/a.txt", "alpha", Modified);
        _temp.WriteFile("Mirror2/Data/sub/b.txt", "beta", Modified);
        var task = NewTask(MirrorModes.Exact, _mirror, second);

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal(9, result.Destinations[0].Bytes);
        Assert.Equal(0, result.Destinations[1].Bytes);
        Assert.Equal("beta", File.ReadAllText(Mirrored("sub", "b.txt")));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(30, false)]
    [InlineData(100000, true)]
    public void A_safe_mirror_keeps_replaced_and_deleted_files(int days, bool keepOldBin)
    {
        var task = NewTask(MirrorModes.Safe, _mirror);
        task.Retention.SafeMirrorDays = days;
        Assert.Equal(days == 0, TaskDescriber.Retention(task) == Messages.DescMirrorSafeAll);
        Run(task, Start);
        string oldBin = Path.Combine(_mirror, BackupEngine.MirrorBinName, "2026-09-01 10-00");
        string youngBin = Path.Combine(_mirror, BackupEngine.MirrorBinName, "2026-10-20 10-00");
        Directory.CreateDirectory(oldBin);
        Directory.CreateDirectory(youngBin);

        _temp.WriteFile("Data/a.txt", "alpha 2", Modified.AddHours(1));
        File.Delete(_temp.Combine("Data", "sub", "b.txt"));
        var second = Run(task, Start.AddHours(2));

        Assert.Equal(RunStatuses.Success, second.Status);
        string bin = Path.Combine(_mirror, BackupEngine.MirrorBinName, "2026-11-01 12-00");
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(bin, "Data", "a.txt")));
        Assert.Equal("beta", File.ReadAllText(Path.Combine(bin, "Data", "sub", "b.txt")));
        Assert.Equal("alpha 2", File.ReadAllText(Mirrored("a.txt")));
        Assert.False(File.Exists(Mirrored("sub", "b.txt")));
        // The folder is still in the source (empty now), so it stays in the mirror.
        Assert.True(Directory.Exists(Mirrored("sub")));
        Assert.Equal(keepOldBin, Directory.Exists(oldBin));
        Assert.True(Directory.Exists(youngBin));

        // The bin is not part of the mirror: it is neither listed nor deleted.
        Assert.DoesNotContain(ReadManifest().Files, f => f.Path.Contains(BackupEngine.MirrorBinName, StringComparison.Ordinal));
        Run(task, Start.AddHours(3));
        Assert.True(Directory.Exists(bin));
    }

    [Theory]
    [InlineData(MirrorModes.Exact)]
    [InlineData(MirrorModes.Safe)]
    public void One_incompatible_target_keeps_its_previous_mirror_while_other_targets_continue(string mode)
    {
        string second = _temp.Combine("Other");
        var task = NewTask(mode, _mirror, second);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string manifest = Path.Combine(_mirror, SetManifest.FileName);
        byte[] before = File.ReadAllBytes(manifest);

        _temp.WriteFile("Data/a.txt", "changed", Modified.AddHours(1));
        File.Delete(_temp.Combine("Data", "sub", "b.txt"));
        string name = new string('я', 30) + ".pdf";
        _temp.WriteFile("Data/" + name, "long name", Modified);
        var nas = new MirrorDestinationLimits(_mirror, new FilePathLimits(MaxComponentUtf8: 48));
        var result = Run(task, Start.AddHours(1), nas);

        Assert.Equal(RunStatuses.Error, result.Destinations[0].Status);
        Assert.Contains(name, result.Destinations[0].Error, StringComparison.Ordinal);
        Assert.Equal("alpha", File.ReadAllText(Mirrored("a.txt")));
        Assert.Equal("beta", File.ReadAllText(Mirrored("sub", "b.txt")));
        Assert.False(File.Exists(Mirrored(name)));
        Assert.False(Directory.Exists(Path.Combine(_mirror, BackupEngine.MirrorBinName)));
        Assert.Equal(before, File.ReadAllBytes(manifest));

        Assert.Equal(RunStatuses.Success, result.Destinations[1].Status);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(second, "Data", "a.txt")));
        Assert.Equal("long name", File.ReadAllText(Path.Combine(second, "Data", name)));
        Assert.False(File.Exists(Path.Combine(second, "Data", "sub", "b.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_safe_mirror_checks_the_full_numbered_bin_path_before_replacing_or_removing_a_file(bool replace)
    {
        var task = NewTask(MirrorModes.Safe, _mirror);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string manifest = Path.Combine(_mirror, SetManifest.FileName);
        byte[] before = File.ReadAllBytes(manifest);
        string bin = Path.Combine(_mirror, BackupEngine.MirrorBinName, "2026-11-01 11-00");
        Directory.CreateDirectory(bin);
        string binEntry = Path.Combine("Data", "sub", "b.txt");
        int limit = Path.Combine(bin, binEntry).Length;
        var nas = new MirrorDestinationLimits(_mirror, new FilePathLimits(MaxPathUtf16: limit));

        _temp.WriteFile("Data/a.txt", "would replace first", Modified.AddHours(1));
        if (replace)
        {
            _temp.WriteFile("Data/sub/b.txt", "replacement", Modified.AddHours(1));
        }
        else
        {
            File.Delete(_temp.Combine("Data", "sub", "b.txt"));
        }

        var result = Run(task, Start.AddHours(1), nas);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains("11-00 (2)", result.Destinations[0].Error, StringComparison.Ordinal);
        Assert.Equal("alpha", File.ReadAllText(Mirrored("a.txt")));
        Assert.Equal("beta", File.ReadAllText(Mirrored("sub", "b.txt")));
        Assert.False(Directory.Exists(bin + " (2)"));
        Assert.Equal(before, File.ReadAllBytes(manifest));
    }

    [Fact]
    public void Missing_source_leaves_even_the_readable_sources_in_the_previous_mirror_untouched()
    {
        var task = NewTask(MirrorModes.Exact, _mirror);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        task.Sources.Add(new TaskSource { Path = _temp.Combine("Unavailable") });
        _temp.WriteFile("Data/a.txt", "changed", Modified.AddHours(1));
        File.Delete(_temp.Combine("Data", "sub", "b.txt"));

        var result = Run(task, Start.AddHours(1), new MirrorDestinationLimits(_mirror, new FilePathLimits()));

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal("alpha", File.ReadAllText(Mirrored("a.txt")));
        Assert.Equal("beta", File.ReadAllText(Mirrored("sub", "b.txt")));
    }

    [Theory]
    [InlineData(MirrorModes.Exact)]
    [InlineData(MirrorModes.Safe)]
    public void A_destination_io_error_preserves_files_awaiting_deletion_and_the_previous_manifest(string mode)
    {
        var task = NewTask(mode, _mirror);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string manifest = Path.Combine(_mirror, SetManifest.FileName);
        byte[] before = File.ReadAllBytes(manifest);

        File.Delete(_temp.Combine("Data", "a.txt"));
        _temp.WriteFile("Data/new.txt", "payload", Modified);
        // A pre-existing directory at the final name lets the temporary file open but the commit must fail.
        Directory.CreateDirectory(Mirrored("new.txt"));
        var result = Run(task, Start.AddHours(1), new MirrorDestinationLimits(_mirror, new FilePathLimits()));

        Assert.Equal(RunStatuses.Error, result.Destinations[0].Status);
        Assert.Equal("alpha", File.ReadAllText(Mirrored("a.txt")));
        Assert.True(Directory.Exists(Mirrored("new.txt")));
        Assert.False(Directory.Exists(Path.Combine(_mirror, BackupEngine.MirrorBinName)));
        Assert.Equal(before, File.ReadAllBytes(manifest));
        Assert.Empty(Directory.GetFiles(Mirrored(), "*" + BackupEngine.TempSuffix));
    }

    [Fact]
    public void A_file_that_vanishes_after_the_scan_blocks_mirror_cleanup()
    {
        var task = NewTask(MirrorModes.Exact, _mirror);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string manifest = Path.Combine(_mirror, SetManifest.FileName);
        byte[] before = File.ReadAllBytes(manifest);
        File.Delete(_temp.Combine("Data", "a.txt"));
        string live = _temp.WriteFile("Data/sub/b.txt", "new", Modified.AddHours(1));
        var nas = new MirrorDestinationLimits(_mirror, new FilePathLimits(), () => File.Delete(live));

        var result = Run(task, Start.AddHours(1), nas);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal("alpha", File.ReadAllText(Mirrored("a.txt")));
        Assert.Equal("beta", File.ReadAllText(Mirrored("sub", "b.txt")));
        Assert.Equal(before, File.ReadAllBytes(manifest));
    }

    [Fact]
    public void A_bin_taken_after_the_scan_cannot_overwrite_another_writers_copy()
    {
        var task = NewTask(MirrorModes.Safe, _mirror);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string bin = Path.Combine(_mirror, BackupEngine.MirrorBinName, "2026-11-01 11-00");
        string foreign = Path.Combine(bin, "Data", "sub", "b.txt");
        var nas = new MirrorDestinationLimits(_mirror, new FilePathLimits(MaxPathUtf16: foreign.Length));
        _temp.WriteFile("Data/sub/b.txt", "would replace", Modified.AddHours(1));
        File.Delete(_temp.Combine("Data", "a.txt"));

        var result = Run(task, Start.AddHours(1), nas, progress =>
        {
            if (progress.Phase == BackupPhases.Copy && !File.Exists(foreign))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
                File.WriteAllText(foreign, "other writer");
            }
        });

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal("other writer", File.ReadAllText(foreign));
        Assert.Equal("alpha", File.ReadAllText(Mirrored("a.txt")));
        Assert.Equal("beta", File.ReadAllText(Mirrored("sub", "b.txt")));
        Assert.False(Directory.Exists(bin + " (2)"));
    }

    [Fact]
    public void A_mirror_cannot_be_an_archive_or_lie_inside_a_source()
    {
        var archive = NewTask(MirrorModes.Exact, _mirror);
        archive.Archive.Format = ArchiveFormats.Zip;
        Assert.Equal(RunStatuses.Error, Run(archive, Start).Status);

        var inside = NewTask(MirrorModes.Exact, _temp.Combine("Data", "Mirror"));
        var result = Run(inside, Start);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.False(Directory.Exists(_temp.Combine("Data", "Mirror")));
    }

    [Theory]
    [InlineData(MirrorModes.Exact)]
    [InlineData(MirrorModes.Safe)]
    public void A_mirror_cannot_authorize_deletion_or_overwrite_of_its_own_source_file(string mode)
    {
        var task = NewTask(mode, _source);
        task.Sources = [new TaskSource { Kind = SourceKinds.File, Path = _temp.Combine("Data", "a.txt") }];

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal("alpha", File.ReadAllText(_temp.Combine("Data", "a.txt")));
        Assert.Equal("beta", File.ReadAllText(_temp.Combine("Data", "sub", "b.txt")));
        Assert.False(File.Exists(Path.Combine(_source, SetManifest.FileName)));
    }

    [Fact]
    public void A_flattened_mirror_cannot_replace_the_users_file_with_its_own_manifest()
    {
        var task = NewTask(MirrorModes.Exact, _mirror);
        task.Layout.KeepTopDir = false;
        string original = _temp.WriteFile("Data/" + SetManifest.FileName, "user contents", Modified);
        string held = _temp.WriteFile("Mirror/saved.txt", "older", Modified);

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal("user contents", File.ReadAllText(original));
        Assert.Equal("older", File.ReadAllText(held));
        Assert.False(File.Exists(Path.Combine(_mirror, SetManifest.FileName)));
        Assert.False(File.Exists(Path.Combine(_mirror, "a.txt")));
    }

    [Fact]
    public void A_new_mirror_below_a_link_cannot_write_into_its_source()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating a directory symlink needs special privileges on Windows.");
        string alias = _temp.Combine("alias");
        Directory.CreateSymbolicLink(alias, _source);
        var task = NewTask(MirrorModes.Safe, Path.Combine(alias, "new", "nested"));

        Assert.Equal(RunStatuses.Error, Run(task, Start).Status);
        Assert.False(Directory.Exists(_temp.Combine("Data", "new")));
        Assert.Equal("alpha", File.ReadAllText(_temp.Combine("Data", "a.txt")));
    }

    [Fact]
    public void Retention_never_touches_a_mirror_and_the_mirror_can_be_restored()
    {
        var task = NewTask(MirrorModes.Exact, _mirror);
        task.Layout.SeparateFolders = true;
        task.Retention = new RetentionOptions { Mode = RetentionModes.Count, KeepFull = 1 };
        Run(task, Start);
        Run(task, Start.AddDays(1));

        var sets = SetCatalog.Scan(_mirror, task.Id, mirror: true);
        var set = Assert.Single(sets);
        Assert.Equal(_mirror, set.Location);
        Assert.Empty(SetCatalog.Scan(_mirror, task.Id));

        string target = _temp.Combine("Restored");
        var restored = new RestoreEngine(_log).Run(
            new RestoreRequest { Sets = sets, Set = set, TargetFolder = target, Access = new ArchiveAccess(_platform.Archives, null) },
            TestContext.Current.CancellationToken);

        Assert.Equal(RunStatuses.Success, restored.Status);
        Assert.Equal(2, restored.FilesRestored);
        Assert.Equal("beta", File.ReadAllText(Path.Combine(target, "Data", "sub", "b.txt")));
    }

    private string Mirrored(params string[] parts) => Path.Combine([_mirror, "Data", .. parts]);

    private (SetManifestHeader Header, List<ManifestFile> Files) ReadManifest()
    {
        string path = Path.Combine(_mirror, SetManifest.FileName);
        using var headerStream = File.OpenRead(path);
        var header = SetManifest.ReadHeader(headerStream);
        using var filesStream = File.OpenRead(path);
        return (header, SetManifest.ReadFiles(filesStream));
    }

    [Theory]
    [InlineData(MirrorModes.Exact)]
    [InlineData(MirrorModes.Safe)]
    public void Losing_a_nested_volume_without_losing_the_folder_does_not_empty_the_mirror(string mode)
    {
        var task = NewTask(mode, _mirror);
        var root = new SourceMount(_source, "root");
        var nested = new SourceMount(_temp.Combine("Data", "sub"), "archive", "1");
        _platform.SourceVolumes = _ => [root, nested];
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string? committed = _store.GetBackupState(task.Id).LastRunId;
        File.Delete(_temp.Combine("Data", "sub", "b.txt"));
        _platform.SourceVolumes = _ => [root];
        var lost = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Error, lost.Status);
        Assert.Contains(nested.Point, lost.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(committed, _store.GetBackupState(task.Id).LastRunId);
        Assert.Equal("beta", File.ReadAllText(Mirrored("sub", "b.txt")));

        _platform.SourceVolumes = _ => [root, nested with { Identity = "another" }];
        Assert.Equal(RunStatuses.Error, Run(task, Start.AddDays(2)).Status);
        Assert.Equal("beta", File.ReadAllText(Mirrored("sub", "b.txt")));

        _platform.SourceVolumes = _ => [root, nested with { Session = "2" }];
        _temp.WriteFile("Data/sub/b.txt", "beta", Modified);
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(3)).Status);
    }

    private TaskDefinition NewTask(string mode, params string[] destinations) => new()
    {
        Name = "Docs",
        BackupType = BackupTypes.Mirror,
        MirrorMode = mode,
        Sources = [new TaskSource { Path = _source }],
        Destinations = [.. destinations.Select(d => new TaskDestination { Kind = DestinationKinds.Local, Path = d })],
        Vss = new VssOptions { Enabled = false },
        Copy = new CopyOptions { ReadRetries = 0 },
    };

    private sealed class MirrorDestinationLimits(string limitedRoot, FilePathLimits limits, Action? afterScan = null) : LocalBackupPlatform
    {
        public override FilePathLimits? GetFilePathLimits(LocalStore store, CancellationToken cancellationToken)
        {
            if (store.Root != limitedRoot)
            {
                return null;
            }

            afterScan?.Invoke();
            return limits;
        }
    }

    private BackupResult Run(TaskDefinition task, DateTimeOffset startedAt, IBackupPlatform? platform = null, Action<BackupProgress>? progress = null)
    {
        var engine = new BackupEngine(platform ?? _platform, _store, _log, progress);
        using var gate = new PauseGate();
        return engine.Run(new BackupRequest
        {
            Task = task,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual,
            StartedAt = startedAt,
            TimeZone = TimeZoneInfo.Utc,
            LogEveryFile = true,
        }, gate, TestContext.Current.CancellationToken);
    }
}
