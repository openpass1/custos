using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class CarbonioLvmSnapshotTests
{
    [Fact]
    public async Task Recovery_frees_the_full_volume_group_and_removes_only_the_carbonio_mount()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(768, 384);
        var origin = GetOrigin(disk);
        string serviceSnapshot = Lvm.SnapshotPrefix + Guid.NewGuid().ToString("N")[..8] + "-0";
        Assert.Null(Lvm.CreateSnapshot(origin, serviceSnapshot, 4));
        origin = GetOrigin(disk);
        string staleName = "custos-carbonio-snap-" + Guid.NewGuid().ToString("N");
        Assert.Null(Lvm.CreateSnapshot(origin, staleName, origin.GroupFree / origin.ExtentSize, "custos-carbonio"));
        origin = GetOrigin(disk);
        Assert.Equal(0, origin.GroupFree);

        const UnixFileMode privateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const string runDirectory = "/run/custos-carbonio-lvm";
        Directory.CreateDirectory(runDirectory, privateDirectory);
        string staleMount = Path.Combine(runDirectory, staleName);
        Directory.CreateDirectory(staleMount, privateDirectory);
        try
        {
            Disks.Run("mount", "-t", "ext4", "-o", "ro,nodev,nosuid,noexec", $"/dev/{disk.Group}/{staleName}", staleMount);
            Assert.NotNull(MountTable.Read().At(staleMount));
            string archive = Path.Combine(TestPlace.NewFolder("carbonio-cancelled"), "mail.tar.gz");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            bool confirmed = false;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CarbonioLvmSnapshot.CaptureAsync(origin, 0,
                "ext4", ["/mail"], archive, cancel.Token, confirmLayout: () =>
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
        string archive = Path.Combine(TestPlace.NewFolder("carbonio-missing-source"), "mail.tar.gz");

        await Assert.ThrowsAnyAsync<IOException>(() => CarbonioLvmSnapshot.CaptureAsync(GetOrigin(disk), 8,
            "ext4", ["/no-such-source"], archive, TestContext.Current.CancellationToken));

        Assert.False(File.Exists(archive));
        Assert.Equal(["data"], disk.Volumes());
    }

    [Fact]
    public async Task An_overflowed_snapshot_is_rejected_and_cleaned_up()
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        using var disk = new Disks.LvmVolume(320, 128);
        Directory.CreateDirectory(Path.Combine(disk.MountPoint, "mail"));
        Disks.Run("sync", "-f", disk.MountPoint);
        string archive = Path.Combine(TestPlace.NewFolder("carbonio-overflow"), "mail.tar.gz");
        bool confirmed = false;

        await Assert.ThrowsAnyAsync<IOException>(() => CarbonioLvmSnapshot.CaptureAsync(GetOrigin(disk), 2,
            "ext4", ["/mail"], archive, TestContext.Current.CancellationToken, confirmLayout: () =>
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
