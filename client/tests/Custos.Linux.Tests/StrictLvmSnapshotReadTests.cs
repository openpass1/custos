using Custos.Service.Platform;
using Failure = Custos.Service.Platform.StrictLvmSnapshot.Failure;

namespace Custos.Linux.Tests;

// Do not start the service fixture here. Its own startup recovery can (correctly) remove
// a simulated orphan of the agent before the Helper test even starts.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HelperLabGroup
{
    public const string Name = "Standalone snapshot helper";
}

[Collection(HelperLabGroup.Name)]
public sealed class StrictLvmSnapshotReadTests
{
    [Theory]
    [InlineData("ext4")]
    [InlineData("xfs")]
    public async Task One_read_only_view_survives_live_changes_and_agent_recovery(string fileSystem)
    {
        Disks.Require(Disks.CanLvm && Disks.Have("mkfs." + fileSystem), $"Needs root, LVM and mkfs.{fileSystem}.");
        using var disk = new Disks.LvmVolume(768, 384, fileSystem);
        var origin = GetOrigin(disk);
        string source = Path.Combine(disk.MountPoint, "message");
        File.WriteAllText(source, "before");
        string? view = null;
        await StrictLvmSnapshot.ReadAsync(origin, 16, fileSystem, StrictLvmSnapshot.OriginUuid(origin),
            async (root, token) =>
            {
                view = root;
                Assert.StartsWith("/run/custos-helper-lvm/custos-helper-snap-", root, StringComparison.Ordinal);
                var mount = Assert.Single(MountTable.Read().Entries, m => m.MountPoint == root);
                Assert.Equal(fileSystem, mount.FileSystem);
                var snapshot = Lvm.Find(Lvm.List(out _, "@custos-helper"), mount);
                Assert.NotNull(snapshot);
                Assert.True(snapshot.IsSnapshot);
                Assert.Equal(Path.GetFileName(root), snapshot.Name);
                var denied = Record.Exception(() => File.WriteAllText(Path.Combine(root, "forbidden"), "test"));
                Assert.True(denied is IOException or UnauthorizedAccessException);

                await File.WriteAllTextAsync(source, "after", token);
                await File.WriteAllTextAsync(Path.Combine(disk.MountPoint, "late"), "new", token);
                // The agent must neither contend for the helper lock nor recover this live helper snapshot.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                await StrictLvmSnapshot.RecoverAsync(timeout.Token);
                Assert.Equal("before", await File.ReadAllTextAsync(Path.Combine(root, "message"), token));
                Assert.False(File.Exists(Path.Combine(root, "late")));
            }, TestContext.Current.CancellationToken);

        AssertReleased(disk, view);
        Assert.Equal("after", File.ReadAllText(source));
    }

    [Fact]
    public async Task Helper_recovers_only_its_own_stale_snapshot_before_reading()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = GetOrigin(disk);
        string agent = "custos-strict-snap-" + Guid.NewGuid().ToString("N");
        string unrelated = "custos-helper-snap-" + Guid.NewGuid().ToString("N");
        string stale = "custos-helper-snap-" + Guid.NewGuid().ToString("N");
        Assert.Null(Lvm.CreateSnapshot(origin, agent, 4, "custos-strict"));
        Assert.Null(Lvm.CreateSnapshot(origin, unrelated, 4, "unrelated"));
        Assert.Null(Lvm.CreateSnapshot(origin, "foreign-name", 4, "custos-helper"));
        Assert.Null(Lvm.CreateSnapshot(origin, stale, 4, "custos-helper"));
        string[] retained = ["data", agent, unrelated, "foreign-name"];
        void Check(params string[] extra) => Assert.Equal(retained.Concat(extra).Order(StringComparer.Ordinal),
            disk.Volumes().Order(StringComparer.Ordinal));

        Check(stale);
        var token = TestContext.Current.CancellationToken;
        await StrictLvmSnapshot.ReadAsync(origin, 8, "ext4", StrictLvmSnapshot.OriginUuid(origin), (view, _) =>
        {
            Check(Path.GetFileName(view));
            return Task.CompletedTask;
        }, token);
        Check();

        // A timer has neither an approved policy nor a request to create a fresh view.
        Assert.Null(Lvm.CreateSnapshot(origin, stale, 4, "custos-helper"));
        await StrictLvmSnapshot.RecoverHelperAsync(token);
        await StrictLvmSnapshot.RecoverHelperAsync(token);
        Check();

        // Only a subsequent recovery by the agent is allowed to remove its own orphan.
        await StrictLvmSnapshot.RecoverAsync(token);
        Assert.Equal(new[] { "data", unrelated, "foreign-name" }.Order(StringComparer.Ordinal),
            disk.Volumes().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Agent_and_helper_read_different_generations_of_the_same_volume_concurrently()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = GetOrigin(disk);
        string uuid = StrictLvmSnapshot.OriginUuid(origin);
        string file = Path.Combine(disk.MountPoint, "record");
        string archive = Path.Combine(TestPlace.NewFolder("agent-copy"), "data.tar.gz");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        File.WriteAllText(file, "first");
        await StrictLvmSnapshot.ReadAsync(origin, 8, "ext4", uuid, async (helper, token) =>
        {
            File.WriteAllText(file, "second");
            await StrictLvmSnapshot.CaptureAsync(origin, 8, "ext4", ["/record"], archive, token,
                expectedOriginUuid: uuid, confirmLayout: agent =>
                {
                    File.WriteAllText(file, "third");
                    Assert.Equal("first", File.ReadAllText(Path.Combine(helper, "record")));
                    Assert.Equal("second", File.ReadAllText(Path.Combine(agent, "record")));
                    Assert.Equal(3, disk.Volumes().Count);
                });
            Assert.Equal(new[] { "data", Path.GetFileName(helper) }.Order(StringComparer.Ordinal),
                disk.Volumes().Order(StringComparer.Ordinal));
            Assert.Equal("first", File.ReadAllText(Path.Combine(helper, "record")));
        }, timeout.Token);

        Assert.Equal("third", File.ReadAllText(file));
        Assert.Equal("second", Disks.Run("tar", "-xOzf", archive, "--", "record"));
        Assert.Equal(["data"], disk.Volumes());
    }

    [Fact]
    public async Task Helper_requires_a_pinned_origin_and_an_explicit_available_reservation()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = GetOrigin(disk);
        string uuid = StrictLvmSnapshot.OriginUuid(origin);
        string changedUuid = (uuid[0] == 'X' ? "Y" : "X") + uuid[1..];
        Task Attempt(long extents, string fs, string expected) =>
            StrictLvmSnapshot.ReadAsync(origin, extents, fs, expected, (_, _) =>
                throw new InvalidOperationException("The reader must not run."), TestContext.Current.CancellationToken);

        async Task RefusedAsync(long extents, string fs, string expected, Failure reason)
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => Attempt(extents, fs, expected));
            Assert.Equal(reason, StrictLvmSnapshot.FailureOf(failure));
        }

        await RefusedAsync(0, "ext4", uuid, Failure.Policy);
        await RefusedAsync(8, "ext4", string.Empty, Failure.Policy);
        await RefusedAsync(8, "ext4", changedUuid, Failure.SourceChanged);
        await RefusedAsync(8, "xfs", uuid, Failure.SourceChanged);
        await RefusedAsync(origin.GroupFree / origin.ExtentSize + 1, "ext4", uuid, Failure.NoSpace);
        Assert.Equal(["data"], disk.Volumes());
    }

    [Fact]
    public async Task Cancellation_and_reader_failure_both_release_the_snapshot()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = GetOrigin(disk);
        string uuid = StrictLvmSnapshot.OriginUuid(origin);
        string? view = null;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StrictLvmSnapshot.ReadAsync(origin, 8, "ext4", uuid, (root, token) =>
            {
                view = root;
                cancel.Cancel();
                Assert.True(token.IsCancellationRequested);
                return Task.CompletedTask;
            }, cancel.Token));
        AssertReleased(disk, view);

        view = null;
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            StrictLvmSnapshot.ReadAsync(origin, 8, "ext4", uuid, (root, _) =>
            {
                view = root;
                throw new IOException("Broken pipe");
            }, TestContext.Current.CancellationToken));
        Assert.Equal("Broken pipe", failure.Message);
        AssertReleased(disk, view);
    }

    [Fact]
    public async Task A_missing_mount_on_reader_return_is_a_failed_backup()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = GetOrigin(disk);
        string? view = null;
        var failure = await Assert.ThrowsAsync<IOException>(() => StrictLvmSnapshot.ReadAsync(origin, 8, "ext4",
            StrictLvmSnapshot.OriginUuid(origin), (root, _) =>
            {
                view = root;
                Disks.Run("umount", "--", root);
                return Task.CompletedTask;
            }, TestContext.Current.CancellationToken));
        Assert.Equal(Failure.InvalidSnapshot, StrictLvmSnapshot.FailureOf(failure));
        AssertReleased(disk, view);
    }

    [Fact]
    public async Task Overflow_is_detected_even_when_the_reader_fails_before_the_watchdog_ticks()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = GetOrigin(disk);
        string? view = null;
        // Overwrite existing, synced blocks. Allocating a new zero-filled file need not
        // change the same set of origin blocks on every kernel and storage stack.
        string path = Path.Combine(disk.MountPoint, "changes");
        void Overwrite(byte value)
        {
            using var changed = File.OpenWrite(path);
            byte[] block = new byte[1024 * 1024];
            Array.Fill(block, value);
            for (int i = 0; i < 32; i++)
            {
                changed.Write(block);
            }
            changed.Flush(flushToDisk: true);
        }
        Overwrite(0x33);
        // Flush ext4 metadata too. Leave room for journal/metadata writes during mount
        // (24 MiB on the lab VG), still less than the 32 MiB overwritten by the reader.
        Disks.Run("sync", "-f", disk.MountPoint);
        var failure = await Assert.ThrowsAsync<IOException>(() => StrictLvmSnapshot.ReadAsync(origin, 6, "ext4",
            StrictLvmSnapshot.OriginUuid(origin), (root, _) =>
            {
                view = root;
                Overwrite(0x77);
                throw new IOException("An archive read failed.");
            }, TestContext.Current.CancellationToken));
        Assert.True(view is not null && StrictLvmSnapshot.FailureOf(failure) == Failure.InvalidSnapshot, failure.ToString());
        AssertReleased(disk, view);
    }

    [Fact]
    public async Task Cleanup_failure_takes_priority_over_a_failed_reader_and_recovery_refuses_foreign_mounts()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = GetOrigin(disk);
        string foreign = TestPlace.NewFolder("helper-foreign");
        File.WriteAllText(Path.Combine(foreign, "marker"), "unrelated");
        string? view = null;
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => StrictLvmSnapshot.ReadAsync(origin, 8, "ext4",
                StrictLvmSnapshot.OriginUuid(origin), (root, _) =>
                {
                    Disks.Run("umount", "--", root);
                    Disks.Run("mount", "--bind", foreign, root);
                    view = root;
                    throw new IOException("Broken pipe");
                }, TestContext.Current.CancellationToken));
            Assert.NotNull(view);
            Assert.Equal(Failure.CleanupFailed, StrictLvmSnapshot.FailureOf(failure));
            Assert.Equal(2, Assert.IsType<AggregateException>(failure.InnerException).InnerExceptions.Count);
            var retry = await Assert.ThrowsAsync<IOException>(() =>
                StrictLvmSnapshot.RecoverHelperAsync(TestContext.Current.CancellationToken));
            Assert.Equal(Failure.CleanupFailed, StrictLvmSnapshot.FailureOf(retry));
            Assert.Equal("unrelated", File.ReadAllText(Path.Combine(view, "marker")));
        }
        finally
        {
            if (view is not null && MountTable.Read().At(view) is not null)
            {
                Disks.Try("umount", "--", view);
            }
            await StrictLvmSnapshot.RecoverHelperAsync(CancellationToken.None);
        }
        AssertReleased(disk, view);
    }

    private static LogicalVolume GetOrigin(Disks.LvmVolume disk) => Assert.IsType<LogicalVolume>(Lvm.Get(disk.Group, "data"));

    private static void AssertReleased(Disks.LvmVolume disk, string? view)
    {
        Assert.NotNull(view);
        Assert.Null(MountTable.Read().At(view));
        Assert.False(Directory.Exists(view));
        Assert.Equal(["data"], disk.Volumes());
    }
}
