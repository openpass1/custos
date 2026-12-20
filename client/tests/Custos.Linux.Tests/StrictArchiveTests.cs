using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Custos.Service.Platform;
using Microsoft.Win32.SafeHandles;

namespace Custos.Linux.Tests;

public sealed class StrictArchiveTests
{
    [Fact]
    public async Task The_private_gzip_tar_contains_only_selected_paths_and_keeps_symbolic_links()
    {
        string snapshot = TestPlace.NewFolder("strict-snapshot");
        string output = Target();
        const string relative = "почтовый том:2025/store";
        string store = Directory.CreateDirectory(Path.Combine(snapshot, relative)).FullName;
        File.WriteAllText(Path.Combine(store, "message.eml"), "an archived message");
        File.WriteAllText(Path.Combine(snapshot, "-mail database"), "mailbox dump");
        string outside = TestPlace.NewFolder("strict-outside");
        File.WriteAllText(Path.Combine(outside, "never-archived"), "unrelated contents");
        Directory.CreateSymbolicLink(Path.Combine(store, "elsewhere"), outside);
        File.WriteAllText(Path.Combine(snapshot, "unrelated"), "unrelated contents");

        await StrictArchive.WriteAsync(snapshot, ["/" + relative, "/-mail database"], output, () => true,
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
        string snapshot = TestPlace.NewFolder("strict-snapshot");
        string output = Target();
        string outside = TestPlace.NewFolder("strict-outside");
        File.WriteAllText(Path.Combine(outside, "data"), "unrelated contents");
        Directory.CreateSymbolicLink(Path.Combine(snapshot, "link"), outside);
        CancellationToken token = TestContext.Current.CancellationToken;

        var missing = await Assert.ThrowsAsync<IOException>(() => StrictArchive.WriteAsync(snapshot, ["/missing"], output, () => true, token));
        var symbolicParent = await Assert.ThrowsAsync<IOException>(() => StrictArchive.WriteAsync(snapshot, ["/link/data"], output, () => true, token));

        Assert.Contains("missing from the strict snapshot", missing.Message, StringComparison.Ordinal);
        Assert.Contains("symbolic link", symbolicParent.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("message")]
    [InlineData("/message/")]
    [InlineData("/../message")]
    [InlineData("/./message")]
    public async Task Only_canonical_absolute_paths_below_the_snapshot_root_are_accepted(string path)
    {
        string output = Target();
        await Assert.ThrowsAsync<ArgumentException>(() => StrictArchive.WriteAsync(SnapshotWithMessage(),
            [path], output, () => true, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task A_cleanup_failure_before_rename_preserves_the_previous_backup_and_discards_the_partial_archive()
    {
        string output = Target();
        File.WriteAllText(output, "previous");
        var exception = await Assert.ThrowsAsync<IOException>(() => StrictArchive.WriteAsync(SnapshotWithMessage(), ["/message"],
            output, () => throw new IOException("unmount failed"), TestContext.Current.CancellationToken, replace: true));

        Assert.Equal("unmount failed", exception.Message);
        Assert.Equal("previous", File.ReadAllText(output));
        Assert.Equal(output, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!)));
    }

    [Fact]
    public async Task A_symbolic_link_appearing_at_publication_is_preserved_even_if_replacement_is_allowed()
    {
        string output = Target();
        string other = Path.Combine(TestPlace.NewFolder("strict-other"), "other");
        File.WriteAllText(other, "unrelated");
        await Assert.ThrowsAsync<IOException>(() => StrictArchive.WriteAsync(SnapshotWithMessage(), ["/message"], output, () =>
        {
            File.CreateSymbolicLink(output, other);
            return true;
        }, TestContext.Current.CancellationToken, replace: true));

        Assert.Equal(other, new FileInfo(output).LinkTarget);
        Assert.Equal("unrelated", File.ReadAllText(other));
        Assert.Equal(output, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!)));
    }

    [Fact]
    public async Task A_new_destination_appearing_at_publication_is_preserved()
    {
        string snapshot = SnapshotWithMessage();
        string output = Target();
        CancellationToken token = TestContext.Current.CancellationToken;
        const string concurrentData = "other writer won";

        var exception = await Assert.ThrowsAsync<IOException>(() => StrictArchive.WriteAsync(snapshot, ["/message"], output, () =>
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
            StrictArchive.WriteAsync(snapshot, ["/message"], output, () => false, token, replace: true));

        Assert.Contains("snapshot is no longer valid", exception.Message, StringComparison.Ordinal);
        Assert.Equal(previous, File.ReadAllText(output));
        Assert.Equal(output, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!)));

        await StrictArchive.WriteAsync(snapshot, ["/message"], output, () => true, token, replace: true);

        Assert.Equal("new backup", ReadArchive(output)["message"].Value);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(output));
        Assert.Equal(output, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_finished_writer_releases_the_lock_even_when_the_directory_close_is_delayed(bool valid)
    {
        string snapshot = SnapshotWithMessage();
        string output = Target();
        CancellationToken token = TestContext.Current.CancellationToken;
        SafeFileHandle? held = null;
        bool retained = false;
        try
        {
            // Hold the open file description past disposal, like a concurrent fork before exec.
            var first = StrictArchive.WriteAsync(snapshot, ["/message"], output, () => valid, false, handle =>
            {
                held = handle;
                handle.DangerousAddRef(ref retained);
                return true;
            }, token);
            if (valid)
            {
                await first;
            }
            else
            {
                var failure = await Assert.ThrowsAsync<IOException>(() => first);
                Assert.Contains("snapshot is no longer valid", failure.Message, StringComparison.Ordinal);
                Assert.False(File.Exists(output));
            }

            Assert.True(retained);
            await StrictArchive.WriteAsync(snapshot, ["/message"], output, () => true, true, _ => true, token);
            Assert.Equal("new backup", ReadArchive(output)["message"].Value);
        }
        finally
        {
            if (retained)
            {
                held!.DangerousRelease();
            }
        }
    }

    [Fact]
    public async Task Cancellation_before_publication_removes_the_partial_archive()
    {
        string snapshot = SnapshotWithMessage();
        string output = Target();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StrictArchive.WriteAsync(snapshot, ["/message"], output, () =>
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

        var exception = await Assert.ThrowsAsync<IOException>(() => StrictArchive.WriteAsync(snapshot, ["/message"], output, () => true,
            TestContext.Current.CancellationToken));

        Assert.Contains("must not be writable by group or others", exception.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
    }

    [Fact]
    public async Task A_retry_recovers_the_partial_archive_only_after_the_previous_writer_was_killed()
    {
        string? flock = Tool.Find("flock");
        Assert.SkipWhen(flock is null, "The test needs flock to simulate an interrupted writer.");
        string snapshot = SnapshotWithMessage();
        string output = Target();
        string directory = Path.GetDirectoryName(output)!;
        string partial = PartialName(output);
        string unrelated = Path.Combine(directory, ".custos-strict-unrelated.partial");
        File.WriteAllText(unrelated, "unrelated contents");
        CancellationToken token = TestContext.Current.CancellationToken;
        var start = new ProcessStartInfo(flock!) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (string argument in new[] { "--exclusive", "--no-fork", directory, "/bin/sh", "-c",
                     "umask 077; printf %s interrupted > \"$1\" && printf '%s\\n' ready && exec sleep 120", "sh", partial })
        {
            start.ArgumentList.Add(argument);
        }

        using var writer = Process.Start(start)!;
        try
        {
            string? ready = await writer.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Equal("ready", ready);

            var busy = await Assert.ThrowsAsync<IOException>(() => WriteWithRecoveryAsync(snapshot, output, token));
            Assert.Contains("Another strict archive", busy.Message, StringComparison.Ordinal);
            Assert.Equal("interrupted", File.ReadAllText(partial));
            Assert.False(File.Exists(output));

            writer.Kill();
            await writer.WaitForExitAsync(token);
            Assert.Equal("interrupted", File.ReadAllText(partial));

            await WriteWithRecoveryAsync(snapshot, output, token);
            Assert.Equal("new backup", ReadArchive(output)["message"].Value);
            Assert.False(File.Exists(partial));
            Assert.Equal("unrelated contents", File.ReadAllText(unrelated));
        }
        finally
        {
            if (!writer.HasExited)
            {
                writer.Kill();
                await writer.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_refuses_a_symbolic_link_or_a_file_with_incorrect_permissions(bool symbolicLink)
    {
        string snapshot = SnapshotWithMessage();
        string output = Target();
        string partial = PartialName(output);
        string unrelated = Path.Combine(TestPlace.NewFolder("strict-unrelated"), "file");
        File.WriteAllText(unrelated, "unrelated contents");
        if (symbolicLink)
        {
            File.CreateSymbolicLink(partial, unrelated);
        }
        else
        {
            File.WriteAllText(partial, "unrelated partial contents");
            File.SetUnixFileMode(partial, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }

        var exception = await Assert.ThrowsAsync<IOException>(() => WriteWithRecoveryAsync(snapshot, output, TestContext.Current.CancellationToken));

        Assert.Contains("expected a regular file owned by the user running CUSTOS with mode 0600", exception.Message, StringComparison.Ordinal);
        Assert.Equal("unrelated contents", File.ReadAllText(unrelated));
        Assert.True(File.Exists(partial));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task A_filesystem_without_safe_recovery_keeps_existing_partial_files()
    {
        string snapshot = SnapshotWithMessage();
        string output = Target();
        string partial = PartialName(output);
        File.WriteAllText(partial, "left by another host");
        File.SetUnixFileMode(partial, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        await StrictArchive.WriteAsync(snapshot, ["/message"], output, () => true, replace: false, _ => false,
            TestContext.Current.CancellationToken);

        Assert.Equal("left by another host", File.ReadAllText(partial));
        Assert.Equal("new backup", ReadArchive(output)["message"].Value);
    }

    private static string SnapshotWithMessage()
    {
        string snapshot = TestPlace.NewFolder("strict-snapshot");
        File.WriteAllText(Path.Combine(snapshot, "message"), "new backup");
        return snapshot;
    }

    private static string Target() => Path.Combine(TestPlace.NewFolder("strict-archive"), "strict.tar.gz");

    private static string PartialName(string output)
    {
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(output))));
        return Path.Combine(Path.GetDirectoryName(output)!, $".custos-strict-{id}.partial");
    }

    private static Task WriteWithRecoveryAsync(string snapshot, string output, CancellationToken token) =>
        StrictArchive.WriteAsync(snapshot, ["/message"], output, () => true, replace: false, _ => true, token);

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
