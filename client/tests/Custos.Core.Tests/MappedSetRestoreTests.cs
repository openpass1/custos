using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class MappedSetRestoreTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly DateTime _date = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(BackupTypes.Incremental)]
    [InlineData(BackupTypes.Differential)]
    public void Restore_uses_the_physical_name_in_the_set_that_holds_each_file(string type)
    {
        const string logical = "Документы/Очень длинное имя.pdf";
        var firstFile = new ManifestFile(logical, 4, _date, true, Hash("full")) { PhysicalPath = "_custos-long/first.pdf" };
        var first = Write("one", BackupTypes.Full, [firstFile]);
        _temp.WriteFile("one/_custos-long/first.pdf", "full", _date);

        // A later destination can lay out an unchanged file differently. Its bytes live in the parent set.
        var changed = new ManifestFile("Документы/Новое имя.pdf", 5, _date, true, Hash("today")) { PhysicalPath = "short/file.pdf" };
        var folder = new ManifestFile("Документы/пустая папка", 0, _date, true, null) { IsDirectory = true, PhysicalPath = "short/dir" };
        var second = Write("two", type, [firstFile with { PhysicalPath = "not-here.pdf", InSet = false }, changed, folder]);
        _temp.WriteFile("two/short/file.pdf", "today", _date);
        Directory.CreateDirectory(_temp.Combine("two", "short", "dir"));

        string output = _temp.Combine("restored");
        var result = Restore([first, second], second, output);

        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal(2, result.FilesRestored);
        Assert.Equal("full", File.ReadAllText(Path.Combine(output, logical)));
        Assert.Equal("today", File.ReadAllText(Path.Combine(output, changed.Path)));
        Assert.True(Directory.Exists(Path.Combine(output, folder.Path)));
        Assert.False(Directory.Exists(Path.Combine(output, "short")));
    }

    [Fact]
    public void An_unchanged_file_keeps_the_selected_spelling_and_the_last_stored_revision()
    {
        var old = new ManifestFile("Data/report.txt", 3, _date, true, Hash("old")) { PhysicalPath = "first.bin" };
        var first = Write("one", BackupTypes.Full, [old]);
        _temp.WriteFile("one/first.bin", "old", _date);

        var newer = old with { Path = "Data/Report.txt", Sha256 = Hash("new"), PhysicalPath = "second.bin" };
        var second = Write("two", BackupTypes.Incremental, [newer]);
        _temp.WriteFile("two/second.bin", "new", _date);

        var today = newer with { Path = "Data/REPORT.txt", PhysicalPath = "unused.bin", InSet = false };
        var third = Write("three", BackupTypes.Incremental, [today], days: 2);
        var result = Restore([first, second, third], third, _temp.Combine("output"));

        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal("REPORT.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(_temp.Combine("output", "Data")))));
        Assert.Equal("new", File.ReadAllText(_temp.Combine("output", today.Path)));
    }

    [Theory]
    [InlineData("../elsewhere.bin")]
    [InlineData("/absolute.bin")]
    [InlineData(@"\rooted.bin")]
    [InlineData(@"dir\.. \elsewhere.bin")]
    public void A_damaged_mapping_cannot_escape_its_set(string physical)
    {
        var set = Write("one", BackupTypes.Full, [new ManifestFile("source.bin", 1, _date, true, null) { PhysicalPath = physical }]);
        Assert.Throws<InvalidDataException>(() => Restore([set], set, _temp.Combine("output")));
        Assert.False(Directory.Exists(_temp.Combine("output")));
    }

    [Fact]
    public void A_Unix_literal_backslash_and_a_subdirectory_restore_as_distinct_paths()
    {
        const string literalName = @"docs/a\b.txt";
        var firstFile = new ManifestFile(literalName, 4, _date, true, Hash("file")) { PhysicalPath = "short/file.txt" };
        var first = Write("one", BackupTypes.Full, [firstFile], version: SetManifestHeader.UnixMappedPathsVersion);
        _temp.WriteFile("one/short/file.txt", "file", _date);
        var nestedFile = firstFile with { Path = "docs/a/b.txt", PhysicalPath = "short/nested.txt", Sha256 = Hash("tree") };
        var two = Write("two", BackupTypes.Incremental, [firstFile with { InSet = false }, nestedFile], version: SetManifestHeader.UnixMappedPathsVersion);
        _temp.WriteFile("two/short/nested.txt", "tree", _date);

        string output = _temp.Combine("restored");
        var result = Restore([first, two], two, output);

        Assert.Equal("tree", File.ReadAllText(Path.Combine(output, "docs", "a", "b.txt")));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(RunStatuses.Error, result.Status);
            Assert.Equal(1, result.FilesFailed);
            Assert.Equal(1, result.FilesRestored);
        }
        else
        {
            Assert.Equal(RunStatuses.Success, result.Status);
            Assert.Equal(2, result.FilesRestored);
            Assert.Equal("file", File.ReadAllText(Path.Combine(output, literalName)));
        }
    }

    [Theory]
    [InlineData("//nas/share")]
    [InlineData(@"\\nas\share")]
    public void Unix_restore_never_reinterprets_an_unmounted_network_source_as_a_local_path(string networkRoot)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows handles UNC paths directly.");
        var file = new ManifestFile("Documents/report", 4, _date, true, Hash("file"));
        var set = Write("one", BackupTypes.Full, [file], version: SetManifestHeader.UnixMappedPathsVersion);
        set.Header.Sources.Add(new ManifestSource { Path = networkRoot, Target = "Documents" });
        Assert.Null(RestoreEngine.Destination(set.Header, file.Path, null));
        Assert.Throws<InvalidDataException>(() => Restore([set], set, networkRoot));
        Assert.Equal(Path.Combine(_temp.Path, file.Path), RestoreEngine.Destination(set.Header, file.Path, _temp.Path));
    }

    [Fact]
    public void A_Unix_physical_path_keeps_its_literal_backslash()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows paths cannot store a literal backslash.");
        var file = new ManifestFile("original", 4, _date, true, Hash("file")) { PhysicalPath = @"folder/a\b" };
        var set = Write("one", BackupTypes.Full, [file], version: SetManifestHeader.UnixMappedPathsVersion);
        _temp.WriteFile(@"one/folder/a\b", "file", _date);
        _temp.WriteFile("one/folder/a/b", "other", _date);
        var result = Restore([set], set, _temp.Combine("restored"));
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal("file", File.ReadAllText(_temp.Combine("restored", "original")));
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, false)]
    public void Restore_reserves_ancestor_spellings_on_the_destination_volume(bool caseSensitive, bool normalizationSensitive,
        bool acceptsCaseVariants, bool acceptsCanonicalVariants)
    {
        string root = _temp.Path;
        var paths = new RestorePaths(_ => new FilePathLimits { CaseSensitive = caseSensitive, NormalizationSensitive = normalizationSensitive });
        Assert.Null(paths.Add(root, Path.Combine(root, "docs", "a.txt"), false));
        Assert.Null(paths.Add(root, Path.Combine(root, "Café", "a.txt"), false));

        Verify("Docs", acceptsCaseVariants);
        Verify("Cafe\u0301", acceptsCanonicalVariants);

        void Verify(string folder, bool accepted)
        {
            string target = Path.Combine(root, folder, "different.txt");
            if (accepted)
            {
                Assert.Null(paths.Add(root, target, false));
            }
            else
            {
                Assert.Throws<InvalidDataException>(() => paths.Add(root, target, false));
            }
        }
    }

    [Fact]
    public void Unix_manifests_allow_case_normalization_and_valid_replacement_characters()
    {
        string[] names = ["docs/f", "Docs/f", "Café", "Cafe\u0301", "valid-\uFFFD", @"a\b", "a/b", "name.", "name ", "a:b"];
        var files = names.Select(path => new ManifestFile(path, 4, _date, true, null)).ToList();
        var set = Write("one", BackupTypes.Full, files, version: SetManifestHeader.UnixMappedPathsVersion);
        Assert.Equal(names, SetCatalog.ReadManifest(set, null).Files.Select(f => f.Path));
    }

    [Theory]
    [InlineData("../bad")]
    [InlineData("/absolute")]
    [InlineData("two//parts")]
    [InlineData("last/..")]
    [InlineData("nul\0byte")]
    public void Unix_entries_refuse_invalid_relative_components(string badPath)
    {
        var file = new ManifestFile("original", 1, _date, true, null) { PhysicalPath = badPath };
        var set = Write("one", BackupTypes.Full, [file], version: SetManifestHeader.UnixMappedPathsVersion);
        Assert.Throws<InvalidDataException>(() => Restore([set], set, _temp.Combine("output")));
        Assert.False(Directory.Exists(_temp.Combine("output")));
    }

    [Fact]
    public void Two_logical_names_cannot_read_the_same_physical_file()
    {
        var item = new ManifestFile("first.bin", 1, _date, true, null) { PhysicalPath = "name.bin" };
        var set = Write("one", BackupTypes.Full, [item, item with { Path = "second.bin", PhysicalPath = "NAME.bin" }]);
        Assert.Throws<InvalidDataException>(() => Restore([set], set, _temp.Combine("output")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_mapped_set_cannot_read_through_a_link_to_another_folder(bool shortened)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating a directory symlink needs special privileges on Windows.");
        string original = shortened ? "original.pdf" : "link/file.pdf";
        var file = new ManifestFile(original, 4, _date, true, Hash("full")) { PhysicalPath = shortened ? "link/file.pdf" : null };
        var set = Write("one", BackupTypes.Full, [file]);
        _temp.WriteFile("elsewhere/file.pdf", "full", _date);
        Directory.CreateSymbolicLink(_temp.Combine("one", "link"), _temp.Combine("elsewhere"));

        var result = Restore([set], set, _temp.Combine("output"));
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.False(File.Exists(_temp.Combine("output", original)));
    }

    [Fact]
    public void Changed_format_discriminator_makes_the_set_unrecognizable_to_version_one_readers()
    {
        var set = Write("one", BackupTypes.Full, []);
        using var file = File.OpenRead(Path.Combine(set.Location, SetManifest.FileName));
        using var json = JsonDocument.Parse(file);
        Assert.NotEqual(SetManifestHeader.FormatName, json.RootElement.GetProperty("format").GetString());
        Assert.Equal(SetManifestHeader.MappedPathsVersion, set.Header.FormatVersion);
    }

    [Fact]
    public void Restore_can_use_an_original_name_at_the_component_limit()
    {
        string logical = new string('a', 251) + ".pdf";
        var file = new ManifestFile(logical, 4, _date, true, Hash("full")) { PhysicalPath = "short.pdf" };
        var set = Write("one", BackupTypes.Full, [file]);
        _temp.WriteFile("one/short.pdf", "full", _date);
        var result = Restore([set], set, _temp.Combine("output"));

        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal("full", File.ReadAllText(_temp.Combine("output", logical)));
    }

    [Fact]
    public void An_original_name_too_long_for_the_restore_target_reports_a_usable_alternative()
    {
        string logical = new string('x', 500);
        var file = new ManifestFile(logical, 4, _date, true, Hash("full")) { PhysicalPath = "short.pdf" };
        var set = Write("one", BackupTypes.Full, [file]);
        _temp.WriteFile("one/short.pdf", "full", _date);

        string output = _temp.Combine("output");
        Directory.CreateDirectory(output);
        var result = Restore([set], set, output);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains("shorter restore root", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFileSystemEntries(output));
        Assert.Equal("full", File.ReadAllText(_temp.Combine("one", "short.pdf")));
    }

    [Fact]
    public void A_failed_mapped_restore_keeps_the_existing_original_and_removes_only_its_temp()
    {
        var file = new ManifestFile("original.pdf", 4, _date, true, Hash("full")) { PhysicalPath = "short.pdf" };
        var set = Write("one", BackupTypes.Full, [file]);
        _temp.WriteFile("one/short.pdf", "damaged", _date);
        string destination = _temp.WriteFile("output/original.pdf", "existing data", _date);
        string unrelated = _temp.WriteFile("output/original.pdf.custos-partial", "unrelated", _date);
        string output = _temp.Combine("output");
        var result = Restore([set], set, output, RestoreExisting.Overwrite);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal("existing data", File.ReadAllText(destination));
        Assert.Equal("unrelated", File.ReadAllText(unrelated));
        Assert.Equal(2, Directory.GetFiles(output).Length);
    }

    [Fact]
    public void A_mapped_in_place_incremental_is_discovered_and_restored_without_an_old_set()
    {
        var item = new ManifestFile("original.pdf", 4, _date, true, Hash("full")) { PhysicalPath = "short.pdf" };
        var shared = Write("shared", BackupTypes.Incremental, [item], inPlace: true);
        _temp.WriteFile("shared/short.pdf", "full", _date);
        var old = Write("shared/old", BackupTypes.Full, [], version: SetManifestHeader.NativePathsVersion);

        var results = SetCatalog.Scan(shared.Location, "task", mirror: true);
        Assert.Contains(results, s => s.Location == shared.Location);
        Assert.Contains(results, s => s.Location == old.Location);
        Assert.DoesNotContain(SetCatalog.Scan(_temp.Path, "task"), s => s.Location == shared.Location);
        Assert.Throws<IOException>(() => SetCatalog.DeleteSet(shared));

        var result = Restore([shared], shared, _temp.Combine("output"));
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal("full", File.ReadAllText(_temp.Combine("output", "original.pdf")));
    }

    [Fact]
    public void An_interrupted_in_place_write_hides_the_prior_manifest_and_protects_the_root()
    {
        var shared = Write("shared", BackupTypes.Full, [], inPlace: true);
        using var store = new LocalStore(shared.Location);
        UnfinishedMarker.Write(store, shared.Location, new UnfinishedMarker.Info("task", "next-run",
            UnfinishedMarker.MappedInPlaceWriting, _date));

        Assert.Empty(SetCatalog.Scan(shared.Location, "task", mirror: true));
        Assert.Throws<InvalidDataException>(() => Restore([shared], shared, _temp.Combine("output")));
        Assert.Throws<IOException>(() => SetCatalog.DeleteSet(shared));
        Assert.True(File.Exists(_temp.Combine("shared", SetManifest.FileName)));
    }

    private StoredSet Write(string name, string type, List<ManifestFile> files, bool inPlace = false, int version = SetManifestHeader.MappedPathsVersion, int? days = null)
    {
        string folder = Directory.CreateDirectory(_temp.Combine(name)).FullName;
        string manifest = Path.Combine(folder, SetManifest.FileName);
        var header = new SetManifestHeader
        {
            FormatVersion = version,
            InPlace = inPlace,
            RunId = name,
            TaskId = "task",
            SetName = name,
            StartedAt = new DateTimeOffset(_date).AddDays(days ?? (type == BackupTypes.Full ? 0 : 1)),
            BackupType = type,
            ParentFullRunId = type == BackupTypes.Full ? null : "one",
        };
        using (var stream = File.Create(manifest))
        {
            SetManifest.Write(stream, header, files);
        }
        using var read = File.OpenRead(manifest);
        return new StoredSet(folder, SetManifest.ReadHeader(read));
    }

    private static RestoreResult Restore(List<StoredSet> sets, StoredSet selected, string output, RestoreExisting existing = RestoreExisting.Skip) =>
        new RestoreEngine(new TestLog()).Run(new RestoreRequest
        {
            Sets = sets,
            Set = selected,
            TargetFolder = output,
            Existing = existing,
            Access = new ArchiveAccess(new TestPlatform().Archives, null),
        }, TestContext.Current.CancellationToken);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
