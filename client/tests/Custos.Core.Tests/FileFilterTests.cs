using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class FileFilterTests
{
    private const FileAttributes Normal = FileAttributes.Normal;

    [Theory]
    [InlineData("report.docx", @"Docs\report.docx", true)]
    [InlineData("~$report.docx", @"Docs\~$report.docx", false)]
    [InlineData("cache.TMP", @"cache.TMP", false)]
    public void Default_filters_leave_out_office_locks_and_temporary_files(string name, string relative, bool expected)
    {
        var filter = new FileFilter(new TaskFilters());

        Assert.Equal(expected, filter.IncludesFile(name, relative, @"D:\Data\" + relative, Normal));
    }

    [Fact]
    public void Include_masks_limit_the_files()
    {
        var filter = new FileFilter(new TaskFilters { Include = ["*.xlsx", "*.docx"] });

        Assert.True(filter.IncludesFile("a.XLSX", "a.XLSX", @"D:\Data\a.XLSX", Normal));
        Assert.False(filter.IncludesFile("a.pdf", "a.pdf", @"D:\Data\a.pdf", Normal));
    }

    [Fact]
    public void Masks_with_a_backslash_match_the_relative_or_the_full_path()
    {
        var filter = new FileFilter(new TaskFilters
        {
            Exclude = [@"Archive\*.zip", @"D:\Data\Secret\*"],
            ExcludeDirs = [@"Projects\Old", "node_modules", "bin/"],
        });

        Assert.False(filter.IncludesFile("x.zip", @"Archive\x.zip", @"D:\Data\Archive\x.zip", Normal));
        Assert.True(filter.IncludesFile("x.zip", @"Other\x.zip", @"D:\Data\Other\x.zip", Normal));
        Assert.False(filter.IncludesFile("key.txt", @"Secret\key.txt", @"D:\Data\Secret\key.txt", Normal));
        Assert.False(filter.IncludesFolder("Old", @"Projects\Old", @"D:\Data\Projects\Old", FileAttributes.Directory));
        Assert.True(filter.IncludesFolder("Old", @"Other\Old", @"D:\Data\Other\Old", FileAttributes.Directory));
        Assert.False(filter.IncludesFolder("node_modules", @"web\node_modules", @"D:\Data\web\node_modules", FileAttributes.Directory));
        Assert.False(filter.IncludesFolder("bin", "bin", @"D:\Data\bin", FileAttributes.Directory));
    }

    [Fact]
    public void Attributes_are_skipped_as_configured()
    {
        var filter = new FileFilter(new TaskFilters { SkipHidden = true, SkipSystem = true, SkipTemp = true });
        var keep = new FileFilter(new TaskFilters { SkipHidden = false, SkipSystem = false, SkipTemp = false, Exclude = [] });

        Assert.False(filter.IncludesFile("a", "a", @"D:\a", FileAttributes.Hidden));
        Assert.False(filter.IncludesFile("a", "a", @"D:\a", FileAttributes.System));
        Assert.False(filter.IncludesFile("a", "a", @"D:\a", FileAttributes.Temporary));
        Assert.False(filter.IncludesFolder("a", "a", @"D:\a", FileAttributes.Directory | FileAttributes.Hidden));
        Assert.True(keep.IncludesFile("a", "a", @"D:\a", FileAttributes.Hidden | FileAttributes.System | FileAttributes.Temporary));
        Assert.True(keep.IncludesFolder("a", "a", @"D:\a", FileAttributes.Directory | FileAttributes.Hidden));
    }

    [Theory]
    [InlineData(@"D:\Data", "Data")]
    [InlineData(@"D:\Data\", "Data")]
    [InlineData(@"D:\", "D")]
    [InlineData("D:/", "D")]
    [InlineData(@"\\nas\share", "share")]
    [InlineData(@"\\nas\share\", "share")]
    [InlineData(@"\\nas\share\docs", "docs")]
    public void The_top_folder_is_named_after_the_source(string source, string expected)
    {
        Assert.Equal(expected, SourceScanner.TopFolderName(source));
    }

    [Theory]
    [InlineData(@"/data/D:\", @"D:\")]
    [InlineData(@"/data/report:2026\summary/", @"report:2026\summary")]
    public void The_top_folder_keeps_literal_unix_name_characters(string source, string expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "These are native Unix directory names.");
        Assert.Equal(expected, SourceScanner.TopFolderName(source));
    }

    [Fact]
    public void The_measurement_explains_the_same_omissions_as_the_actual_scan()
    {
        using var temp = new TempFolder();
        foreach (string name in new[] { "copy.txt", "ignore.pdf", "sub/relative.txt", "absolute.txt", "skip/inside.txt", "target/backup.txt", "mount/remote.txt" })
        {
            temp.WriteFile("source/" + name, "data", DateTime.UtcNow);
        }
        string path = temp.Combine("source");
        var source = new TaskSource { Path = path };
        // Absolute Unix masks are interpreted by the Linux edition. Other platforms use a name mask here.
        string absolute = CustosEdition.IsLinux || OperatingSystem.IsWindows() ? Path.Combine(path, "absolute.txt") : "absolute.txt";
        var filter = new FileFilter(new TaskFilters
        {
            Include = ["*.txt"], Exclude = ["sub/relative.txt", absolute], ExcludeDirs = ["skip"],
        });
        var included = new List<string>();
        var skipped = new Dictionary<string, string>(StringComparer.Ordinal);
        var token = TestContext.Current.CancellationToken;
        static string? Mounted(string read) => Path.GetFileName(read) == "mount" ? "mount boundary" : null;
        static bool Destination(string _, string original) => Path.GetFileName(original) == "target";
        var scan = SourceScanner.Scan(source, 0, path, filter, (_, reason) => Assert.Fail(reason), token,
            skipFolder: Mounted, excludeFolder: Destination);
        Assert.True(SourceScanner.Measure(source, path, filter, _ => { }, (_, reason) => Assert.Fail(reason), token,
            skipFolder: Mounted, excludeFolder: Destination, onFile: (relative, _) => included.Add(relative),
            onExcluded: (original, reason) => skipped.Add(Path.GetFileName(original), reason)));
        Assert.Equal("copy.txt", Assert.Single(included));
        Assert.Equal(Assert.Single(scan.Files).RelativePath, included[0]);
        Assert.Equal(6, skipped.Count);
        Assert.Equal(Messages.SelectionNoMatch, skipped["ignore.pdf"]);
        Assert.Equal(Messages.Format(Messages.SelectionMask, "sub/relative.txt"), skipped["relative.txt"]);
        Assert.Equal(Messages.Format(Messages.SelectionMask, absolute), skipped["absolute.txt"]);
        Assert.Equal(Messages.Format(Messages.SelectionMask, "skip"), skipped["skip"]);
        Assert.Equal(Messages.SelectionDestination, skipped["target"]);
        Assert.Equal("mount boundary", skipped["mount"]);
    }

    [Fact]
    public void Measuring_sources_reports_filtered_bytes_without_waiting_for_the_walk_to_finish()
    {
        using var temp = new TempFolder();
        temp.WriteFile("source/a.txt", "a", DateTime.UtcNow);
        temp.WriteFile("source/nested/b.txt", "bb", DateTime.UtcNow);
        temp.WriteFile("source/c.tmp", "exclude", DateTime.UtcNow);
        string path = temp.Combine("source");
        var source = new TaskSource { Path = path };
        var filter = new FileFilter(new TaskFilters { Exclude = ["*.tmp"] });
        var sizes = new List<long>();
        Assert.True(SourceScanner.Measure(source, path, filter, sizes.Add, (_, error) => Assert.Fail(error), TestContext.Current.CancellationToken));
        Assert.Equal([1L, 2L], sizes);

        using var cancel = new CancellationTokenSource();
        int visited = 0;
        Assert.Throws<OperationCanceledException>(() => SourceScanner.Measure(source, path, filter, _ =>
        {
            visited++;
            cancel.Cancel();
        }, (_, error) => Assert.Fail(error), cancel.Token));
        Assert.Equal(1, visited);
    }
}
