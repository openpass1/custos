using System.Text;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class MappedFileBackupTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly MemoryFileStateStore _state = new();
    private readonly TestLog _log = new();
    private readonly TestPlatform _platform = new();
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Full_and_incremental_restore_the_original_tree_from_each_destination()
    {
        string nas = _temp.Combine("nas");
        string native = _temp.Combine("native");
        var task = Task(nas, native);
        var constrained = new FilePathLimits(MaxComponentUtf8: 64, MaxPathUtf8: Encoding.UTF8.GetByteCount(nas) + 115);
        Limits(nas, constrained);
        string prefix = new('я', 38);
        string unchanged = prefix + "1.txt";
        string changed = prefix + "2.txt";
        string deep = "first-directory/second-directory/third-directory/fourth-directory/fifth-directory/sixth-directory";
        _temp.WriteFile("source/" + unchanged, "original 1", Start.UtcDateTime);
        _temp.WriteFile("source/" + changed, "original 2", Start.UtcDateTime);
        _temp.WriteFile("source/" + deep + "/note", "nested", Start.UtcDateTime);
        Directory.CreateDirectory(_temp.Combine("source", prefix, "empty"));
        _temp.WriteFile("source/_custos-long/user-file", "user", Start.UtcDateTime);

        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        _temp.WriteFile("source/" + changed, "updated 2", Start.AddDays(1).UtcDateTime);
        var incremental = Run(task, 1);
        Assert.Equal(RunStatuses.Success, incremental.Status);
        Assert.Equal(BackupTypes.Incremental, incremental.BackupType);
        Assert.Equal(1, incremental.FilesProcessed);
        foreach (var destination in new[] { nas, native })
        {
            var sets = SetCatalog.Scan(destination, task.Id);
            var full = sets.Single(s => s.Header.BackupType == BackupTypes.Full);
            var entries = SetCatalog.ReadManifest(full, null).Files;
            var unchangedFile = entries.Single(f => f.Path == unchanged);
            Assert.Equal(destination == nas, unchangedFile.PhysicalPath is not null);
            Assert.Equal("original 1", File.ReadAllText(Path.Combine(full.Location, unchangedFile.PhysicalPath ?? unchanged)));
            if (destination == nas)
            {
                var nested = entries.Single(f => Path.GetFileName(f.Path) == "note");
                Assert.StartsWith("_custos-long-", nested.PhysicalPath, StringComparison.Ordinal);
            }
            var restored = _temp.Combine("restore-" + Path.GetFileName(destination));
            var restore = Restore(sets, restored);
            Assert.True(restore.Status == RunStatuses.Success, restore.ErrorMessage);
            Assert.Equal("original 1", File.ReadAllText(Path.Combine(restored, unchanged)));
            Assert.Equal("updated 2", File.ReadAllText(Path.Combine(restored, changed)));
            Assert.Equal("nested", File.ReadAllText(Path.Combine(restored, deep, "note")));
            Assert.Equal("user", File.ReadAllText(Path.Combine(restored, "_custos-long", "user-file")));
            Assert.True(Directory.Exists(Path.Combine(restored, prefix, "empty")));
        }
    }

    [Fact]
    public void An_alias_cannot_overwrite_a_real_filename_and_an_exact_255_byte_name_is_preserved()
    {
        var limits = new FilePathLimits(MaxComponentUtf8: 255);
        string root = _temp.Path;
        string name = new string('я', 130) + ".pdf";
        string firstAlias = FilePathMap.Preview(limits, root, name, false);
        string exact = new string('я', 125) + "a.pdf";
        Assert.Equal(255, Encoding.UTF8.GetByteCount(exact));
        var map = new FilePathMap(limits, root, true, [(name, false), (firstAlias, false), (exact, false)]);
        Assert.Equal(exact, map.Resolve(exact));
        Assert.Equal(firstAlias, map.Resolve(firstAlias));
        Assert.NotEqual(firstAlias, map.Resolve(name));
        Assert.InRange(Encoding.UTF8.GetByteCount(map.Resolve(name)), 1, 255);
        Assert.EndsWith(".pdf", map.Resolve(name), StringComparison.Ordinal);
    }

    [Fact]
    public void Shared_incremental_keeps_prior_aliases_and_protects_unrelated_existing_files()
    {
        string destination = _temp.Combine("shared");
        var task = Task(destination);
        task.Layout.SeparateFolders = false;
        var limits = new FilePathLimits(MaxComponentUtf8: 64);
        Limits(destination, limits);
        string name = new string('я', 40) + ".doc";
        string alias = FilePathMap.Preview(limits, destination, name, false);
        _temp.WriteFile("shared/" + alias, "unrelated", Start.UtcDateTime);
        _temp.WriteFile("source/" + name, "original", Start.UtcDateTime);
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);

        using var first = File.OpenRead(Path.Combine(destination, SetManifest.FileName));
        var recorded = Assert.Single(SetManifest.ReadFiles(first)).PhysicalPath!;
        first.Close();
        Assert.NotEqual(alias, recorded);
        _temp.WriteFile("source/" + recorded, "another", Start.AddDays(1).UtcDateTime);
        Assert.Equal(RunStatuses.Success, Run(task, 1).Status);
        Assert.Equal("unrelated", File.ReadAllText(Path.Combine(destination, alias)));
        using var second = File.OpenRead(Path.Combine(destination, SetManifest.FileName));
        var header = SetManifest.ReadHeader(second);
        Assert.True(header.InPlace);
        string restored = _temp.Combine("recover");
        var result = Restore([new StoredSet(destination, header)], restored);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.Equal("original", File.ReadAllText(Path.Combine(restored, name)));
        Assert.Equal("another", File.ReadAllText(Path.Combine(restored, recorded)));
    }

    [Fact]
    public void Disabled_mapping_fails_before_output_and_does_not_prevent_other_destinations_finishing()
    {
        string nas = _temp.Combine("nas");
        string native = _temp.Combine("native");
        var task = Task(nas, native);
        task.Layout.ShortenIncompatiblePaths = false;
        Limits(nas, new(MaxComponentUtf8: 64));
        _temp.WriteFile("source/" + new string('ю', 49) + ".doc", "data", Start.UtcDateTime);
        var result = Run(task, 0);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(SetCatalog.Scan(nas, task.Id));
        Assert.Single(SetCatalog.Scan(native, task.Id));
        Assert.Null(_state.GetBackupState(task.Id).FullRunId);
    }

    [Fact]
    public void Tight_total_budget_does_not_shorten_a_path_to_fit_a_staging_suffix()
    {
        string nas = _temp.Combine("nas");
        var task = Task(nas);
        task.Layout.ShortenIncompatiblePaths = false;
        string folder = new('d', 46);
        string file = folder + "/legal.txt";
        _temp.WriteFile("source/" + file, "plain", Start.UtcDateTime);
        int cap = Path.Combine(nas, "set", folder, BackupEngine.TemporaryNameExample).Length;
        Limits(nas, new(MaxPathUtf16: cap));
        var result = Run(task, 0);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.Equal("plain", File.ReadAllText(Path.Combine(nas, "set", file)));
    }

    [Fact]
    public void A_deletion_and_a_new_empty_folder_are_restorable_without_changed_file_bytes()
    {
        string nas = _temp.Combine("nas");
        var task = Task(nas);
        Limits(nas, new(MaxComponentUtf8: 64));
        string old = _temp.WriteFile("source/removed", "data", Start.UtcDateTime);
        Assert.Equal(RunStatuses.Success, Run(task, 0).Status);
        File.Delete(old);
        string folder = new('я', 45);
        Directory.CreateDirectory(_temp.Combine("source", folder));
        var update = Run(task, 1);
        Assert.Equal(RunStatuses.Success, update.Status);
        Assert.False(update.NothingToDo);
        Assert.Equal(0, update.FilesProcessed);
        string restored = _temp.Combine("recovered");
        Assert.Equal(RunStatuses.Success, Restore(SetCatalog.Scan(nas, task.Id), restored).Status);
        Assert.True(Directory.Exists(Path.Combine(restored, folder)));
        Assert.False(File.Exists(Path.Combine(restored, "removed")));
        Assert.True(Run(task, 2).NothingToDo);
    }

    [Fact]
    public void A_file_created_after_alias_planning_is_not_replaced()
    {
        string final = _temp.Combine("short~alias.pdf");
        using var store = new LocalStore(_temp.Path);
        using (var writer = store.BeginWrite(final, BackupEngine.TempSuffix))
        {
            writer.Stream.Write("backup"u8);
            File.WriteAllText(final, "someone else");
            Assert.Throws<IOException>(() => store.CommitMapped(writer, final, replace: false));
        }
        Assert.Equal("someone else", File.ReadAllText(final));
        Assert.Single(Directory.GetFiles(_temp.Path));
    }

    private TaskDefinition Task(params string[] destinations) => new()
    {
        Name = "Docs", BackupType = BackupTypes.Incremental,
        Sources = [new TaskSource { Path = _temp.Combine("source") }],
        Destinations = [.. destinations.Select(d => new TaskDestination { Kind = DestinationKinds.Local, Path = d })],
        Layout = new LayoutOptions { NameTemplate = "set", KeepTopDir = false, ShortenIncompatiblePaths = true },
        Vss = new VssOptions { Enabled = false }, Verify = new VerifyOptions { EveryRuns = 1 },
    };

    private void Limits(string root, FilePathLimits limits) => _platform.WrapStore = store =>
    {
        var local = (LocalStore)store;
        local.KnownPathLimits = local.Root == root ? limits : new(MaxComponentUtf16: 255);
        return local;
    };

    private BackupResult Run(TaskDefinition task, int day)
    {
        var request = new BackupRequest { Task = task, RunId = $"run-{day}", Trigger = RunTriggers.Manual,
            StartedAt = Start.AddDays(day), TimeZone = TimeZoneInfo.Utc };
        using var gate = new PauseGate();
        return new BackupEngine(_platform, _state, _log).Run(request, gate, TestContext.Current.CancellationToken);
    }

    private RestoreResult Restore(IReadOnlyList<StoredSet> sets, string destination) => new RestoreEngine(_log).Run(
        new RestoreRequest { Sets = sets, Set = sets.MaxBy(s => s.Header.StartedAt)!, TargetFolder = destination,
            Access = new ArchiveAccess(_platform.Archives, null) }, TestContext.Current.CancellationToken);
}
