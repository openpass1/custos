using System.Diagnostics;
using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class UnixPathPreflightTests
{
    [Fact]
    public void Remote_paths_cannot_change_a_unix_component_into_a_directory_or_a_reserved_name()
    {
        Assert.NotNull(FilePathMap.StorageNameProblem("name\nline", archive: false, mirror: false, remote: true, ftp: true));
        Assert.Null(FilePathMap.StorageNameProblem("docs/report.txt", archive: false, mirror: true, remote: true, ftp: true));
        Assert.NotNull(FilePathMap.StorageNameProblem("custos-set.json", archive: false, mirror: true, remote: false, ftp: false));
        if (!OperatingSystem.IsWindows())
        {
            Assert.NotNull(FilePathMap.StorageNameProblem(@"\custos-set.json", archive: false, mirror: true, remote: true, ftp: false));
            Assert.Null(FilePathMap.StorageNameProblem(@"sub\report", archive: false, mirror: false, remote: false, ftp: false));
        }
    }

    [Fact]
    public void An_archive_can_merge_equivalent_directory_names_but_must_never_merge_file_names()
    {
        using var index = new PathCollisionIndex(StringComparer.OrdinalIgnoreCase, mergeEquivalentDirectories: true);
        Assert.Null(index.Check("Docs", "first/Docs", true));
        Assert.Null(index.Check("DOCS", "second/DOCS", true));
        Assert.NotNull(index.Check("docs", "third/docs", false));
        Assert.Null(index.Check("Docs/a", "first/Docs/a", false));
        Assert.Null(index.Check("DOCS/b", "second/DOCS/b", false));
        Assert.NotNull(index.Check("DOCS/A", "second/DOCS/A", false));
    }

    [Fact]
    public void Spelling_collisions_are_found_after_the_index_spills_and_distinct_homonyms_are_not_lost()
    {
        using var index = new PathCollisionIndex(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 16500; i++)
        {
            string path = $"folder/item-{i}";
            Assert.Null(index.Check(path, "/source/" + path, false));
        }

        Assert.Equal("/source/folder/item-16499", index.Check("folder/ITEM-16499", "/second/ITEM-16499", false)?.Original);
        Assert.Equal("/source/folder/item-1", index.Check("folder/item-1", "/second/item-1", false)?.Original);
        Assert.Null(index.Check("dir", "/first/dir", true));
        Assert.Null(index.Check("dir", "/second/dir", true));
        Assert.Equal("/first/dir", index.Check("DIR", "/second/DIR", true)?.Original);
    }

    [Fact]
    public void A_raw_unix_name_never_opens_its_replacement_character_neighbor_twice()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var temp = new TempFolder();
        string root = temp.Combine("source");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "bad-\uFFFD"), "readable");
        Shell("name=$(printf 'bad-\\377'); printf raw > \"$1/$name\"", root);
        try
        {
            var issues = new List<string>();
            var scan = SourceScanner.Scan(new TaskSource { Path = root }, 0, root, new FileFilter(new TaskFilters()),
                (path, _) => issues.Add(path), TestContext.Current.CancellationToken);
            Assert.Equal(8, Assert.Single(scan.Files).Size);
            Assert.Single(issues);
            Assert.Equal(1, scan.UnreadableFolders);

            File.Delete(Path.Combine(root, "bad-\uFFFD"));
            long volume = 0;
            issues.Clear();
            SourceScanner.Measure(new TaskSource { Path = root }, root, new FileFilter(new TaskFilters()), size => volume += size,
                (path, _) => issues.Add(path), TestContext.Current.CancellationToken);
            Assert.Single(issues);
            Assert.Equal(0, volume);
        }
        finally
        {
            Shell("name=$(printf 'bad-\\377'); rm -f -- \"$1/$name\"", root);
        }
    }

    private static void Shell(string script, string directory)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", script, "sh", directory]));
        Assert.NotNull(process);
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
