using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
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
        void Check(string stage, string extra)
        {
            var actual = disk.Volumes();
            string[] expected = extra.Length == 0 ? retained : [.. retained, extra];
            if (actual.Count == expected.Length && actual.ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            {
                return;
            }
            // Only inspect the LVM command history for this disposable test VG.
            const string history = "/etc/lvm/archive";
            var commands = Directory.Exists(history)
                ? Directory.EnumerateFiles(history, disk.Group + "_*.vg").Order(StringComparer.Ordinal)
                    .SelectMany(file => File.ReadLines(file).Where(line => line.StartsWith("description =", StringComparison.Ordinal)))
                : [];
            Assert.Fail($"{stage}: expected {string.Join(", ", expected)}. Actual: {string.Join(", ", actual)}.\n"
                + string.Join("\n", commands));
        }
        Check("Before recovery", stale);

        await StrictLvmSnapshot.ReadAsync(origin, 8, "ext4", StrictLvmSnapshot.OriginUuid(origin), (view, _) =>
        {
            Check("During read", Path.GetFileName(view));
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);
        Check("After release", "");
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

        await Assert.ThrowsAsync<IOException>(() => Attempt(0, "ext4", uuid));
        await Assert.ThrowsAsync<IOException>(() => Attempt(8, "ext4", string.Empty));
        await Assert.ThrowsAsync<IOException>(() => Attempt(8, "ext4", changedUuid));
        await Assert.ThrowsAsync<IOException>(() => Attempt(8, "xfs", uuid));
        await Assert.ThrowsAsync<IOException>(() => Attempt(origin.GroupFree / origin.ExtentSize + 1, "ext4", uuid));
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
        await Assert.ThrowsAsync<IOException>(() => StrictLvmSnapshot.ReadAsync(origin, 8, "ext4",
            StrictLvmSnapshot.OriginUuid(origin), (root, _) =>
            {
                view = root;
                Disks.Run("umount", "--", root);
                return Task.CompletedTask;
            }, TestContext.Current.CancellationToken));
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
