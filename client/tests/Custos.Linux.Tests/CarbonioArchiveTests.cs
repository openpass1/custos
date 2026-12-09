using System.Formats.Tar;
using System.IO.Compression;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class CarbonioArchiveTests
{
    [Fact]
    public async Task The_private_gzip_tar_contains_only_selected_paths_and_keeps_symbolic_links()
    {
        string snapshot = TestPlace.NewFolder("carbonio-snapshot");
        string output = Target();
        const string relative = "почтовый том:2025/store";
        string store = Directory.CreateDirectory(Path.Combine(snapshot, relative)).FullName;
        File.WriteAllText(Path.Combine(store, "message.eml"), "an archived message");
        File.WriteAllText(Path.Combine(snapshot, "-mail database"), "mailbox dump");
        string outside = TestPlace.NewFolder("carbonio-outside");
        File.WriteAllText(Path.Combine(outside, "never-archived"), "unrelated contents");
        Directory.CreateSymbolicLink(Path.Combine(store, "elsewhere"), outside);
        File.WriteAllText(Path.Combine(snapshot, "unrelated"), "unrelated contents");

        await CarbonioArchive.WriteAsync(snapshot, ["/" + relative, "/-mail database"], output, () => true,
            TestContext.Current.CancellationToken);

        var entries = ReadArchive(output);
        Assert.Equal(4, entries.Count);
        Assert.Equal("an archived message", entries[relative + "/message.eml"].Value);
        Assert.Equal("mailbox dump", entries["-mail database"].Value);
        Assert.Equal((TarEntryType.SymbolicLink, outside), entries[relative + "/elsewhere"]);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(output));
        Assert.Equal(output, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!)));
    }

    [Fact]
    public async Task Selecting_a_missing_path_or_going_through_a_symbolic_directory_fails()
    {
        string snapshot = TestPlace.NewFolder("carbonio-snapshot");
        string output = Target();
        string outside = TestPlace.NewFolder("carbonio-outside");
        File.WriteAllText(Path.Combine(outside, "data"), "unrelated contents");
        Directory.CreateSymbolicLink(Path.Combine(snapshot, "link"), outside);
        CancellationToken token = TestContext.Current.CancellationToken;

        var missing = await Assert.ThrowsAsync<IOException>(() => CarbonioArchive.WriteAsync(snapshot, ["/missing"], output, () => true, token));
        var symbolicParent = await Assert.ThrowsAsync<IOException>(() => CarbonioArchive.WriteAsync(snapshot, ["/link/data"], output, () => true, token));

        Assert.Contains("missing from the Carbonio snapshot", missing.Message, StringComparison.Ordinal);
        Assert.Contains("symbolic link", symbolicParent.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!));
    }

    [Fact]
    public async Task A_new_destination_appearing_at_publication_is_preserved()
    {
        string snapshot = SnapshotWithMessage();
        string output = Target();
        CancellationToken token = TestContext.Current.CancellationToken;
        const string concurrentData = "other writer won";

        var exception = await Assert.ThrowsAsync<IOException>(() => CarbonioArchive.WriteAsync(snapshot, ["/message"], output, () =>
        {
            File.WriteAllText(output, concurrentData);
            return true;
        }, token));

        Assert.Contains("already exists", exception.Message, StringComparison.Ordinal);
        Assert.Equal(concurrentData, File.ReadAllText(output));
        Assert.Equal(output, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!)));
    }

    [Fact]
    public async Task Replacement_keeps_an_old_archive_on_failure_and_replaces_it_after_validation()
    {
        string snapshot = SnapshotWithMessage();
        string output = Target();
        CancellationToken token = TestContext.Current.CancellationToken;
        const string previous = "existing backup";
        File.WriteAllText(output, previous);

        var exception = await Assert.ThrowsAsync<IOException>(() =>
            CarbonioArchive.WriteAsync(snapshot, ["/message"], output, () => false, token, replace: true));

        Assert.Contains("snapshot is no longer valid", exception.Message, StringComparison.Ordinal);
        Assert.Equal(previous, File.ReadAllText(output));
        Assert.Equal(output, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!)));

        await CarbonioArchive.WriteAsync(snapshot, ["/message"], output, () => true, token, replace: true);

        Assert.Equal("new backup", ReadArchive(output)["message"].Value);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(output));
        Assert.Equal(output, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!)));
    }

    [Fact]
    public async Task Cancellation_before_publication_removes_the_partial_archive()
    {
        string snapshot = SnapshotWithMessage();
        string output = Target();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CarbonioArchive.WriteAsync(snapshot, ["/message"], output, () =>
        {
            cancellation.Cancel();
            return true;
        }, cancellation.Token));

        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!));
    }

    [Fact]
    public async Task A_destination_directory_writable_by_others_is_refused()
    {
        string snapshot = SnapshotWithMessage();
        string output = Target();
        string directory = Path.GetDirectoryName(output)!;
        File.SetUnixFileMode(directory, File.GetUnixFileMode(directory) | UnixFileMode.GroupWrite);

        var exception = await Assert.ThrowsAsync<IOException>(() => CarbonioArchive.WriteAsync(snapshot, ["/message"], output, () => true,
            TestContext.Current.CancellationToken));

        Assert.Contains("must not be writable by group or others", exception.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
    }

    private static string SnapshotWithMessage()
    {
        string snapshot = TestPlace.NewFolder("carbonio-snapshot");
        File.WriteAllText(Path.Combine(snapshot, "message"), "new backup");
        return snapshot;
    }

    private static string Target() => Path.Combine(TestPlace.NewFolder("carbonio-archive"), "carbonio.tar.gz");

    private static Dictionary<string, (TarEntryType Type, string? Value)> ReadArchive(string file)
    {
        using var stream = File.OpenRead(file);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var entries = new Dictionary<string, (TarEntryType Type, string? Value)>(StringComparer.Ordinal);
        while (tar.GetNextEntry() is { } entry)
        {
            string? value = entry.LinkName;
            if (entry.DataStream is { } data)
            {
                using var reader = new StreamReader(data, leaveOpen: true);
                value = reader.ReadToEnd();
            }

            entries.Add(entry.Name, (entry.EntryType, value));
        }

        return entries;
    }
}
