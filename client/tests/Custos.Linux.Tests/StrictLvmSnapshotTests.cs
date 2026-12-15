using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class StrictLvmSnapshotTests
{
    [Theory]
    [InlineData("-wi-ao----", true)]
    [InlineData("owi-aos---", true)]
    [InlineData("-wi-a---p-", false)]
    [InlineData("-wi-------", false)]
    [InlineData("Vwi-a-tz--", false)]
    [InlineData("swi-I-s---", false)]
    [InlineData("-wi-a", false)]
    public void Strict_requires_a_healthy_active_classic_origin(string attributes, bool eligible) =>
        Assert.Equal(eligible, LogicalVolume.IsActiveClassicOrigin(attributes));

    [Fact]
    public async Task Cancellation_precedes_locking_and_any_LVM_command()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var origin = new LogicalVolume("dummy", "origin", 253, 0, 100, "-wi-ao----", 100, 1, null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StrictLvmSnapshot.RecoverAsync(cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StrictLvmSnapshot.CaptureAsync(origin, 8, "ext4", ["/message"], "output.tar.gz", cancel.Token));
    }

    [Fact]
    public async Task Startup_recovery_leaves_an_unrelated_snapshot_and_a_tagged_non_snapshot_intact()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        string unrelated = "custos-strict-snap-" + Guid.NewGuid().ToString("N");
        string tagged = "custos-strict-snap-" + Guid.NewGuid().ToString("N");
        string stale = "custos-strict-snap-" + Guid.NewGuid().ToString("N");
        Assert.Null(Lvm.CreateSnapshot(GetOrigin(disk), unrelated, 4, "custos-strict-other"));
        Disks.Run("lvcreate", "-q", "-y", "-Wy", "-n", tagged, "-l", "4", "--addtag", "custos-strict", disk.Group);
        Assert.Null(Lvm.CreateSnapshot(GetOrigin(disk), stale, 4, "custos-strict"));

        await StrictLvmSnapshot.RecoverAsync(TestContext.Current.CancellationToken);
        await StrictLvmSnapshot.RecoverAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "data", unrelated, tagged }.Order(StringComparer.Ordinal), disk.Volumes().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_different_origin_uuid_prevents_capture_even_with_the_same_device_and_size()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = GetOrigin(disk);
        string uuid = StrictLvmSnapshot.OriginUuid(origin);
        string archive = Path.Combine(TestPlace.NewFolder("strict-wrong-origin"), "mail.tar.gz");
        File.WriteAllText(archive, "previous");
        string changedUuid = (uuid[0] == 'X' ? "Y" : "X") + uuid[1..];

        var failure = await Assert.ThrowsAsync<IOException>(() => StrictLvmSnapshot.CaptureAsync(origin, 8, "ext4", ["/mail"],
            archive, TestContext.Current.CancellationToken, replace: true, expectedOriginUuid: changedUuid,
            confirmLayout: _ => Assert.Fail("Unapproved origin must never be mounted.")));

        Assert.Contains("UUID", failure.Message, StringComparison.Ordinal);
        Assert.Equal("previous", File.ReadAllText(archive));
        Assert.Equal(["data"], disk.Volumes());
    }

    [Fact]
    public async Task A_replaced_mount_is_not_unmounted_and_capture_and_cleanup_errors_are_both_reported()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        string archive = Path.Combine(TestPlace.NewFolder("strict-replaced"), "mail.tar.gz");
        string foreign = TestPlace.NewFolder("strict-foreign");
        File.WriteAllText(Path.Combine(foreign, "marker"), "unrelated");
        string? point = null;
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => StrictLvmSnapshot.CaptureAsync(GetOrigin(disk), 8,
                "ext4", ["/marker"], archive, TestContext.Current.CancellationToken, confirmLayout: snapshot =>
                {
                    Disks.Run("umount", "--", snapshot);
                    Disks.Run("mount", "--bind", foreign, snapshot);
                    point = snapshot;
                }));

            Assert.NotNull(point);
            Assert.Equal(2, Assert.IsType<AggregateException>(failure.InnerException).InnerExceptions.Count);
            Assert.Equal("unrelated", File.ReadAllText(Path.Combine(point, "marker")));
            Assert.False(File.Exists(archive));
            await Assert.ThrowsAsync<IOException>(() => StrictLvmSnapshot.RecoverAsync(TestContext.Current.CancellationToken));
            Assert.NotNull(MountTable.Read().At(point));
        }
        finally
        {
            if (point is not null && MountTable.Read().At(point) is not null)
            {
                Disks.Try("umount", "--", point);
            }
            await StrictLvmSnapshot.RecoverAsync(CancellationToken.None);
        }
        Assert.Equal(["data"], disk.Volumes());
    }

    [Fact]
    public async Task A_replacement_snapshot_with_the_same_name_and_tag_is_not_removed_by_the_active_capture()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        string archive = Path.Combine(TestPlace.NewFolder("strict-swapped"), "mail.tar.gz");
        string? name = null;
        var failure = await Assert.ThrowsAsync<IOException>(() => StrictLvmSnapshot.CaptureAsync(GetOrigin(disk), 8,
            "ext4", ["/mail"], archive, TestContext.Current.CancellationToken, confirmLayout: snapshot =>
            {
                name = Path.GetFileName(snapshot);
                Assert.StartsWith("custos-strict-snap-", name, StringComparison.Ordinal);
                Disks.Run("umount", "--", snapshot);
                Assert.True(Lvm.Remove(disk.Group + "/" + name));
                Assert.Null(Lvm.CreateSnapshot(GetOrigin(disk), name, 8, "custos-strict"));
            }));

        Assert.NotNull(name);
        Assert.Contains("replaced", failure.Message, StringComparison.Ordinal);
        Assert.Contains(name, disk.Volumes());
        Assert.False(File.Exists(archive));
        Directory.Delete(Path.Combine("/run/custos-strict-lvm", name));
    }

    [Fact]
    public async Task Recovery_frees_the_full_volume_group_and_removes_only_the_strict_mount()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(768, 384);
        var origin = GetOrigin(disk);
        string serviceSnapshot = Lvm.SnapshotPrefix + Guid.NewGuid().ToString("N")[..8] + "-0";
        Assert.Null(Lvm.CreateSnapshot(origin, serviceSnapshot, 4));
        origin = GetOrigin(disk);
        string staleName = "custos-strict-snap-" + Guid.NewGuid().ToString("N");
        Assert.Null(Lvm.CreateSnapshot(origin, staleName, origin.GroupFree / origin.ExtentSize, "custos-strict"));
        origin = GetOrigin(disk);
        Assert.Equal(0, origin.GroupFree);

        const UnixFileMode privateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const string runDirectory = "/run/custos-strict-lvm";
        Directory.CreateDirectory(runDirectory, privateDirectory);
        string staleMount = Path.Combine(runDirectory, staleName);
        Directory.CreateDirectory(staleMount, privateDirectory);
        try
        {
            Disks.Run("mount", "-t", "ext4", "-o", "ro,nodev,nosuid,noexec", $"/dev/{disk.Group}/{staleName}", staleMount);
            Assert.NotNull(MountTable.Read().At(staleMount));
            string archive = Path.Combine(TestPlace.NewFolder("strict-cancelled"), "mail.tar.gz");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            bool confirmed = false;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StrictLvmSnapshot.CaptureAsync(origin, 0,
                "ext4", ["/mail"], archive, cancel.Token, confirmLayout: _ =>
                {
                    confirmed = true;
                    cancel.Cancel();
                }));

            Assert.True(confirmed, "Recovery should make room to create the next snapshot before cancellation.");
            Assert.False(Directory.Exists(staleMount));
            Assert.Null(MountTable.Read().At(staleMount));
            Assert.False(File.Exists(archive));
            Assert.Equal([serviceSnapshot, "data"], disk.Volumes().Order(StringComparer.Ordinal));
        }
        finally
        {
            if (MountTable.Read().At(staleMount) is not null)
            {
                Disks.Try("umount", staleMount);
            }
            if (Directory.Exists(staleMount))
            {
                Directory.Delete(staleMount);
            }
        }
    }

    [Fact]
    public async Task A_failed_archive_cleans_up_its_snapshot_without_publishing_a_file()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        string archive = Path.Combine(TestPlace.NewFolder("strict-missing-source"), "mail.tar.gz");

        await Assert.ThrowsAnyAsync<IOException>(() => StrictLvmSnapshot.CaptureAsync(GetOrigin(disk), 8,
            "ext4", ["/no-such-source"], archive, TestContext.Current.CancellationToken));

        Assert.False(File.Exists(archive));
        Assert.Equal(["data"], disk.Volumes());
    }

    [Fact]
    public async Task Stopping_during_gzip_cleans_the_live_snapshot_and_only_its_partial_file()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        string folder = TestPlace.NewFolder("strict-interrupted");
        string archive = Path.Combine(folder, "mail.tar.gz");
        File.WriteAllText(archive, "previous");
        using (var mail = File.Create(Path.Combine(disk.MountPoint, "mail")))
        {
            byte[] data = new byte[1024 * 1024];
            for (int i = 0; i < 32; i++)
            {
                System.Security.Cryptography.RandomNumberGenerator.Fill(data);
                mail.Write(data);
            }
            mail.Flush(flushToDisk: true);
        }

        string? view = null;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var capture = StrictLvmSnapshot.CaptureAsync(GetOrigin(disk), 8, "ext4", ["/mail"], archive,
            cancel.Token, replace: true, confirmLayout: path => view = path);
        bool inFlight = false;
        while (!capture.IsCompleted)
        {
            if (Directory.EnumerateFiles(folder, "*.partial").Any(file => new FileInfo(file) is { Exists: true, Length: > 0 }))
            {
                inFlight = true;
                cancel.Cancel();
                break;
            }
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
        Assert.True(inFlight);
        Assert.NotNull(view);
        Assert.Null(MountTable.Read().At(view));
        Assert.False(Directory.Exists(view));
        Assert.Equal(["data"], disk.Volumes());
        Assert.Equal(archive, Assert.Single(Directory.GetFileSystemEntries(folder)));
        Assert.Equal("previous", File.ReadAllText(archive));
    }

    [Fact]
    public async Task An_overflowed_snapshot_is_rejected_and_cleaned_up()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        Directory.CreateDirectory(Path.Combine(disk.MountPoint, "mail"));
        Disks.Run("sync", "-f", disk.MountPoint);
        string archive = Path.Combine(TestPlace.NewFolder("strict-overflow"), "mail.tar.gz");
        bool confirmed = false;

        await Assert.ThrowsAnyAsync<IOException>(() => StrictLvmSnapshot.CaptureAsync(GetOrigin(disk), 2,
            "ext4", ["/mail"], archive, TestContext.Current.CancellationToken, confirmLayout: _ =>
            {
                confirmed = true;
                using var changed = File.Create(Path.Combine(disk.MountPoint, "changes"));
                byte[] block = new byte[1024 * 1024];
                for (int i = 0; i < 32; i++)
                {
                    changed.Write(block);
                }
                changed.Flush(flushToDisk: true);
            }));

        Assert.True(confirmed, "The snapshot must have been mounted before making the origin overflow its COW area.");
        Assert.False(File.Exists(archive));
        Assert.Equal(["data"], disk.Volumes());
    }

    private static LogicalVolume GetOrigin(Disks.LvmVolume disk) => Assert.IsType<LogicalVolume>(Lvm.Get(disk.Group, "data"));
}
