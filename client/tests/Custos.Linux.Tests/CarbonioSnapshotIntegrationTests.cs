using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class CarbonioSnapshotIntegrationTests
{
    [Theory]
    [InlineData("ext4")]
    [InlineData("xfs")]
    public async Task Mail_and_database_files_round_trip_through_one_temporary_lvm_snapshot(string fileSystem)
    {
        Disks.Require(Disks.CanLvm, "Needs root, LVM and the kernel device mapper.");
        Disks.Require(Disks.Have("mkfs." + fileSystem, "tar", "gzip"), $"Needs mkfs.{fileSystem}, tar and gzip.");
        using var disk = new Disks.LvmVolume(768, 384, fileSystem);
        var cancellation = TestContext.Current.CancellationToken;
        const string mailPath = "mail/store";
        const string databasePath = "mail/db";
        string mail = Directory.CreateDirectory(Path.Combine(disk.MountPoint, mailPath)).FullName;
        string database = Directory.CreateDirectory(Path.Combine(disk.MountPoint, databasePath)).FullName;
        await File.WriteAllTextAsync(Path.Combine(mail, "message"), "message body", cancellation);
        await File.WriteAllTextAsync(Path.Combine(database, "data"), "mail metadata", cancellation);
        await File.WriteAllTextAsync(Path.Combine(disk.MountPoint, "unrelated"), "outside the backup", cancellation);
        var mount = MountTable.Read().At(disk.MountPoint);
        Assert.NotNull(mount);
        var origin = Lvm.Get(disk.Group, "data");
        Assert.NotNull(origin);
        var plan = Assert.Single(SnapshotPlan.Describe([mount], [origin], null));
        Assert.True(plan.CanSnapshot, plan.Problem);
        string destination = TestPlace.NewFolder("carbonio-archive");
        File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string archive = Path.Combine(destination, "mail.tar.gz");

        await CarbonioLvmSnapshot.CaptureAsync(origin, plan.Extents, fileSystem, ["/" + mailPath, "/" + databasePath], archive, cancellation);

        string restored = TestPlace.NewFolder("carbonio-restored");
        Disks.Run("tar", "-xzf", archive, "-C", restored);
        Assert.Equal("message body", await File.ReadAllTextAsync(Path.Combine(restored, mailPath, "message"), cancellation));
        Assert.Equal("mail metadata", await File.ReadAllTextAsync(Path.Combine(restored, databasePath, "data"), cancellation));
        Assert.False(File.Exists(Path.Combine(restored, "unrelated")));
        Assert.Equal(["data"], disk.Volumes());
    }
}
