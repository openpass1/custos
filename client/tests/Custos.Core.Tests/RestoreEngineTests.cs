using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Tests;

/// <summary>Restore to a date (section 6.11), from plain sets and from archives.</summary>
public sealed class RestoreEngineTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Modified = new(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private readonly MemoryFileStateStore _store = new();
    private readonly TestLog _log = new();
    private readonly string _source;
    private readonly string _backup;

    public RestoreEngineTests()
    {
        _source = _temp.Combine("Data");
        _backup = _temp.Combine("Backup");
        _temp.WriteFile("Data/a.txt", "alpha", Modified);
        _temp.WriteFile("Data/sub/b.txt", "beta", Modified);
    }

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Each_date_comes_back_as_it_was(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        var task = MakeChain(format);
        var sets = Scan(task);
        Assert.Equal(3, sets.Count);

        // The second incremental: a changed, c added, b deleted.
        string latest = _temp.Combine("Latest");
        var result = Restore(sets, sets[2], latest);
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal("alpha 2", Read(latest, "Data", "a.txt"));
        Assert.Equal("gamma", Read(latest, "Data", "c.txt"));
        Assert.False(File.Exists(Path.Combine(latest, "Data", "sub", "b.txt")));
        Assert.Equal(Modified.AddHours(1), File.GetLastWriteTimeUtc(Path.Combine(latest, "Data", "a.txt")));

        // The full copy: the first state.
        string first = _temp.Combine("First");
        Restore(sets, sets[0], first);
        Assert.Equal("alpha", Read(first, "Data", "a.txt"));
        Assert.Equal("beta", Read(first, "Data", "sub", "b.txt"));
        Assert.False(File.Exists(Path.Combine(first, "Data", "c.txt")));

        // The first incremental: a changed, b still there.
        string middle = _temp.Combine("Middle");
        var counts = Restore(sets, sets[1], middle);
        Assert.Equal("alpha 2", Read(middle, "Data", "a.txt"));
        Assert.Equal("beta", Read(middle, "Data", "sub", "b.txt"));
        Assert.Equal(2, counts.FilesRestored);
        Assert.Empty(Directory.GetFiles(middle, "*" + BackupEngine.TempSuffix, SearchOption.AllDirectories));
    }

    [Fact]
    public void Existing_files_are_skipped_replaced_or_replaced_when_older()
    {
        var task = MakeChain(ArchiveFormats.Zip);
        var sets = Scan(task);
        string target = _temp.Combine("Target");
        string a = _temp.WriteFile("Target/Data/a.txt", "newer local", Modified.AddDays(10));
        string c = _temp.WriteFile("Target/Data/c.txt", "older local", Modified.AddDays(-10));

        Assert.Throws<InvalidDataException>(() => Restore(sets, sets[2], target, (RestoreExisting)99));
        Assert.Equal("newer local", File.ReadAllText(a));

        var skip = Restore(sets, sets[2], target, RestoreExisting.Skip);
        Assert.Equal(RunStatuses.Success, skip.Status);
        Assert.Equal(0, skip.FilesRestored);
        Assert.Equal(0, skip.Warnings);
        Assert.Equal(2, skip.FilesSkipped);
        Assert.Contains((RunLogLevel.Info, Messages.RestoreSkippedCheck), _log.Lines);
        Assert.Equal("newer local", File.ReadAllText(a));

        var older = Restore(sets, sets[2], target, RestoreExisting.OverwriteOlder);
        Assert.Equal("newer local", File.ReadAllText(a));
        Assert.Equal("gamma", File.ReadAllText(c));
        Assert.Equal(1, older.FilesSkipped);

        _log.Lines.Clear();
        Restore(sets, sets[2], target, RestoreExisting.Overwrite);
        Assert.DoesNotContain(_log.Lines, line => line.Message == Messages.RestoreSkippedCheck);
        Assert.Equal("alpha 2", File.ReadAllText(a));
    }

    [Fact]
    public void Files_go_back_to_their_source_by_default()
    {
        var task = MakeChain(ArchiveFormats.None);
        var sets = Scan(task);
        Directory.Delete(_source, recursive: true);

        var result = Restore(sets, sets[2], null);

        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal("alpha 2", File.ReadAllText(Path.Combine(_source, "a.txt")));
        Assert.Equal("gamma", File.ReadAllText(Path.Combine(_source, "c.txt")));
    }

    [Fact]
    public void A_damaged_file_is_not_restored_and_says_so()
    {
        var task = MakeChain(ArchiveFormats.None);
        var sets = Scan(task);
        File.WriteAllText(Path.Combine(sets[2].Location, "Data", "c.txt"), "tampered");

        var result = Restore(sets, sets[2], _temp.Combine("Target"));

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(1, result.FilesFailed);
        Assert.False(File.Exists(_temp.Combine("Target", "Data", "c.txt")));
        Assert.True(File.Exists(_temp.Combine("Target", "Data", "a.txt")));
    }

    [Theory]
    [InlineData(ArchiveFormats.None, "alpha 2")]
    [InlineData(ArchiveFormats.Zip, "alpha 2")]
    [InlineData(ArchiveFormats.SevenZip, "alpha 2")]
    [InlineData(ArchiveFormats.None, "bravo")]
    [InlineData(ArchiveFormats.Zip, "bravo")]
    [InlineData(ArchiveFormats.SevenZip, "bravo")]
    public void Missing_middle_increment_must_not_silently_restore_stale_data(string format, string expected)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string control = _temp.Combine("ControlBackup");
        var task = NewTask(format);
        task.Destinations.Add(new TaskDestination { Kind = DestinationKinds.Local, Path = control });

        // Both destinations receive the same three successful runs. The only copy of
        // the selected a.txt is in the middle increment. "bravo" has the size of "alpha".
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _temp.WriteFile("Data/a.txt", expected, Modified.AddHours(1));
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(1)).Status);
        _temp.WriteFile("Data/c.txt", "gamma", Modified.AddHours(2));
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(2)).Status);
        var sets = Scan(task);
        Assert.Equal(3, sets.Count);
        Assert.Equal(BackupTypes.Full, sets[0].Header.BackupType);
        Assert.Equal(BackupTypes.Incremental, sets[1].Header.BackupType);
        Assert.Equal(BackupTypes.Incremental, sets[2].Header.BackupType);

        // Move only the middle set out of the first temporary destination and rescan.
        var missing = sets[1];
        if (missing.Storage == SetStorage.Folder)
        {
            Directory.Move(missing.Location, _temp.Combine("Aside"));
        }
        else
        {
            File.Move(Assert.Single(missing.Parts), _temp.Combine("Aside.archive"));
        }

        // The same point in the other destination must still work.
        var intact = SetCatalog.Scan(control, task.Id, new ArchiveAccess(_platform.Archives, null));
        Assert.Equal(3, intact.Count);
        Assert.Equal(sets[2].Header.RunId, intact[2].Header.RunId);
        string healthy = _temp.Combine("Healthy");
        Assert.Equal(RunStatuses.Success, Restore(intact, intact[2], healthy).Status);
        Assert.Equal(expected, Read(healthy, "Data", "a.txt"));
        Assert.Equal("gamma", Read(healthy, "Data", "c.txt"));

        var remaining = Scan(task);
        Assert.Equal(2, remaining.Count);
        Assert.Equal(sets[2].Header.RunId, remaining[1].Header.RunId);
        string target = _temp.Combine("Broken");
        Assert.Equal(missing.Header.RunId, remaining[1].Header.PreviousRunId);
        Assert.Empty(SetCatalog.ChainProblems(intact));
        Assert.Contains(remaining[1], SetCatalog.ChainProblems(remaining).Keys);
        var failure = Assert.Throws<InvalidDataException>(() => Restore(remaining, remaining[1], target));
        Assert.Contains(missing.Header.RunId, failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(target));

        // Even with no new files, the next run must repair the break before resuming incremental work.
        var repair = Run(task, Start.AddDays(3));
        Assert.Equal(BackupTypes.Full, repair.BackupType);
        Assert.Equal(RunStatuses.Success, repair.Status);
        var repaired = Scan(task);
        Assert.Equal(RunStatuses.Success, Restore(repaired, repaired[^1], target).Status);
        Assert.Equal(expected, Read(target, "Data", "a.txt"));
    }

    [Fact]
    public void A_file_only_manifest_without_a_status_still_restores_as_before()
    {
        var task = NewTask(ArchiveFormats.None);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string path = Path.Combine(Assert.Single(Scan(task)).Location, SetManifest.FileName);
        var old = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(old.Remove("status"));
        File.WriteAllText(path, old.ToJsonString());

        var sets = Scan(task);
        var set = Assert.Single(sets);
        Assert.False(SetCatalog.IsIncomplete(set.Header));
        string target = _temp.Combine("Legacy");
        var restored = Restore(sets, set, target);
        Assert.False(restored.SourceIncomplete);
        Assert.Equal(RunStatuses.Success, restored.Status);
        Assert.Equal("alpha", Read(target, "Data", "a.txt"));
    }

    [Fact]
    public void An_old_manifest_cannot_substitute_an_earlier_version_even_if_the_size_matches()
    {
        var task = NewTask(ArchiveFormats.None);
        Run(task, Start);
        _temp.WriteFile("Data/a.txt", "bravo", Modified.AddHours(1));
        Run(task, Start.AddDays(1));
        _temp.WriteFile("Data/c.txt", "gamma", Modified.AddHours(2));
        Run(task, Start.AddDays(2));
        var sets = Scan(task);
        foreach (var set in sets.Skip(1))
        {
            var (header, files) = SetCatalog.ReadManifest(set, null);
            header.PreviousRunId = null;
            using var output = File.Create(Path.Combine(set.Location, SetManifest.FileName));
            // Legacy sets had neither a previous run ID nor hashes for inherited files.
            SetManifest.Write(output, header, files.Select(f => f.InSet ? f : f with { Sha256 = null }));
        }
        sets = Scan(task);
        string healthy = _temp.Combine("Legacy");
        Assert.Equal(RunStatuses.Warning, Restore(sets, sets[2], healthy).Status);
        Assert.Equal("bravo", Read(healthy, "Data", "a.txt"));
        string target = _temp.Combine("Recovered");
        var result = Restore([sets[0], sets[2]], sets[2], target);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.True(result.SourceIncomplete);
        Assert.Equal(1, result.FilesFailed);
        Assert.False(File.Exists(Path.Combine(target, "Data", "a.txt")));
        Assert.Equal("gamma", Read(target, "Data", "c.txt"));
        Assert.Equal(BackupTypes.Full, Run(task, Start.AddDays(3)).BackupType);
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void A_deletion_alone_makes_a_recoverable_point(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        var task = NewTask(format);
        Run(task, Start);
        File.Delete(_temp.Combine("Data", "a.txt"));
        Assert.False(Run(task, Start.AddDays(1)).NothingToDo);
        Assert.True(Run(task, Start.AddDays(2)).NothingToDo);
        var sets = Scan(task);
        Assert.Equal(2, sets.Count);
        string target = _temp.Combine("Recovered");
        Assert.Equal(RunStatuses.Success, Restore(sets, sets[1], target).Status);
        Assert.False(File.Exists(Path.Combine(target, "Data", "a.txt")));
        Assert.Equal("beta", Read(target, "Data", "sub", "b.txt"));
    }

    [Fact]
    public void A_restore_without_its_full_set_is_refused()
    {
        var task = MakeChain(ArchiveFormats.None);
        var sets = Scan(task);

        Assert.Throws<InvalidDataException>(() => Restore([sets[1], sets[2]], sets[2], _temp.Combine("Target")));
    }

    [Fact]
    public void Files_packed_after_the_manifest_come_back_without_a_checksum()
    {
        // As 7-Zip does: custos-set.json is packed before Data\…, so it cannot hold their SHA-256 yet.
        _platform.ArchivesOverride = new NameSortingArchives(_platform.Archives);
        var task = MakeChain(ArchiveFormats.Zip);
        var sets = Scan(task);
        var (_, files) = SetCatalog.ReadManifest(sets[0], new ArchiveAccess(_platform.Archives, null));
        Assert.All(files, f =>
        {
            Assert.True(f.InSet);
            Assert.Null(f.Sha256);
        });

        string latest = _temp.Combine("Latest");
        var result = Restore(sets, sets[2], latest);

        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal("alpha 2", Read(latest, "Data", "a.txt"));
        Assert.Equal("gamma", Read(latest, "Data", "c.txt"));
        Assert.False(File.Exists(Path.Combine(latest, "Data", "sub", "b.txt")));
    }

    [Fact]
    public void A_file_gone_after_the_manifest_was_packed_comes_from_the_older_set()
    {
        var archives = new NameSortingArchives(_platform.Archives);
        _platform.ArchivesOverride = archives;
        var task = NewTask(ArchiveFormats.Zip);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _temp.WriteFile("Data/a.txt", "alpha 2", Modified.AddHours(1));
        archives.BeforeOpen = item =>
        {
            if (item.Path.EndsWith("a.txt", StringComparison.Ordinal))
            {
                File.Delete(_temp.Combine("Data", "a.txt"));
            }
        };
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(1)).Status);
        archives.BeforeOpen = null;
        var sets = Scan(task);
        Assert.Equal(2, sets.Count);

        string target = _temp.Combine("Target");
        var result = Restore(sets, sets[1], target);

        Assert.Equal(RunStatuses.Warning, result.Status);
        Assert.Equal(1, result.Warnings);
        Assert.True(result.SourceIncomplete);
        Assert.Equal("alpha", Read(target, "Data", "a.txt"));
        Assert.Equal("beta", Read(target, "Data", "sub", "b.txt"));
        string local = _temp.WriteFile("Protected/Data/a.txt", "keep", Modified.AddDays(-1));
        var protectedResult = Restore(sets, sets[1], _temp.Combine("Protected"), RestoreExisting.Overwrite);
        Assert.True(protectedResult.SourceIncomplete);
        Assert.Equal(1, protectedResult.FilesSkipped);
        Assert.Equal("keep", File.ReadAllText(local));
    }

    [Theory]
    [InlineData(@"Docs\a.txt", @"C:\Data\Docs\a.txt")]
    [InlineData(@"Docs\sub\b.txt", @"C:\Data\Docs\sub\b.txt")]
    [InlineData("report.xlsx", @"D:\Reports\report.xlsx")]
    [InlineData(@"..\evil.txt", null)]
    [InlineData(@"Other\x.txt", null)]
    public void Files_find_their_source_by_the_folder_they_lie_in(string stored, string? expected)
    {
        var header = new SetManifestHeader
        {
            Sources =
            [
                new ManifestSource { Path = @"C:\Data\Docs", Target = "Docs" },
                new ManifestSource { Path = @"D:\Reports\report.xlsx", Target = "report.xlsx" },
            ],
        };

        string? result = RestoreEngine.Destination(header, stored, null);

        Assert.Equal(expected?.Replace('\\', Path.DirectorySeparatorChar), result?.Replace('\\', Path.DirectorySeparatorChar));
    }

    /// <summary>Full, then incremental (a changed), then incremental (c added, b deleted).</summary>
    private TaskDefinition MakeChain(string format)
    {
        var task = NewTask(format);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _temp.WriteFile("Data/a.txt", "alpha 2", Modified.AddHours(1));
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(1)).Status);
        _temp.WriteFile("Data/c.txt", "gamma", Modified.AddHours(2));
        File.Delete(_temp.Combine("Data", "sub", "b.txt"));
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(2)).Status);
        return task;
    }

    private TaskDefinition NewTask(string format) => new()
    {
        Name = "Docs",
        BackupType = BackupTypes.Incremental,
        Sources = [new TaskSource { Path = _source }],
        Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = _backup }],
        Vss = new VssOptions { Enabled = false },
        Copy = new CopyOptions { ReadRetries = 0 },
        Archive = new ArchiveOptions { Format = format },
    };

    private List<StoredSet> Scan(TaskDefinition task) => SetCatalog.Scan(_backup, task.Id, new ArchiveAccess(_platform.Archives, null));

    private RestoreResult Restore(IReadOnlyList<StoredSet> sets, StoredSet set, string? target, RestoreExisting existing = RestoreExisting.Overwrite) =>
        new RestoreEngine(_log).Run(
            new RestoreRequest { Sets = sets, Set = set, TargetFolder = target, Existing = existing, Access = new ArchiveAccess(_platform.Archives, null) },
            TestContext.Current.CancellationToken);

    private BackupResult Run(TaskDefinition task, DateTimeOffset startedAt)
    {
        var engine = new BackupEngine(_platform, _store, _log);
        using var gate = new PauseGate();
        return engine.Run(new BackupRequest
        {
            Task = task,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual,
            StartedAt = startedAt,
            TimeZone = TimeZoneInfo.Utc,
        }, gate, TestContext.Current.CancellationToken);
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(parts));
}
