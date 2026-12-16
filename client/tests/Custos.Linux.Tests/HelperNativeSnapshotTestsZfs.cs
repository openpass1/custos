extern alias SshHelper;

using System.Globalization;
using Custos.Service.Platform;
using Export = SshHelper::Custos.Helper.SnapshotExport;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Snapshots = SshHelper::Custos.Service.Platform.StrictLvmSnapshot;

namespace Custos.Linux.Tests;

/// <summary>Explicitly requested, disposable CI only. No pool imports, physical devices or forced destroy.</summary>
[Collection(HelperLabGroup.Name)]
public sealed class HelperNativeSnapshotTestsZfs
{
    [Fact]
    public async Task Isolated_file_backed_pool_rejects_children_and_recovers_only_a_verified_snapshot()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_HELPER_ZFS_LAB") == "1", "Needs the disposable ZFS lab.");
        Assert.True(TestPlace.IsRoot && Disks.Have("zpool", "zfs", "mount.zfs"));
        string directory = TestPlace.NewFolder("helper-zfs");
        string file = Path.Combine(directory, "test-vdev.img");
        using (var backing = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            backing.SetLength(384L * 1024 * 1024);
        }

        string pool = "custoslab" + Guid.NewGuid().ToString("N");
        string mount = Path.Combine(directory, "source");
        string dataset = pool + "/data";
        Disks.Run("zpool", "create", "-o", "cachefile=none", "-O", "mountpoint=none", pool, file);
        string PoolId() => Disks.Run("zpool", "get", "-H", "-p", "-o", "value", "guid", pool).Trim();
        string poolId = PoolId();
        try
        {
            Assert.True(ulong.TryParse(poolId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id > 0);
            Disks.Run("zfs", "create", "-o", "mountpoint=" + mount, dataset);
            string origin = Disks.Run("zfs", "get", "-H", "-p", "-o", "value", "guid", dataset).Trim();
            var policy = new Policy(mount, Directory.CreateDirectory(Path.Combine(mount, "site")).FullName, "zfs", origin, 0, 60);
            await HelperNativeSnapshotTests.RefusedAsync(policy with { OriginUuid = origin == "1" ? "2" : "1" });

            string child = dataset + "/child";
            string childPoint = Path.Combine(policy.Root, "child");
            Disks.Run("zfs", "create", "-o", "mountpoint=" + childPoint, child);
            await HelperNativeSnapshotTests.RefusedAsync(policy);
            Disks.Run("zfs", "unmount", child);
            await HelperNativeSnapshotTests.RefusedAsync(policy);
            HelperScopeTests.RefuseMixed(Directory.CreateDirectory(Path.Combine(mount, "second")).FullName, policy.Root);
            Disks.Run("zfs", "destroy", child);
            if (Directory.Exists(childPoint))
            {
                Directory.Delete(childPoint);
            }

            string other = dataset + "@custos-helper-native-" + Guid.NewGuid().ToString("N");
            Disks.Run("zfs", "snapshot", other);
            string[] SnapshotNames() => Disks.Run("zfs", "list", "-H", "-o", "name", "-t", "snapshot", "-r", dataset)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            HelperNativeSnapshotTests.Inspect(policy);
            Assert.Equal([other], SnapshotNames());
            await HelperNativeSnapshotTests.RoundTripAsync(policy);
            await HelperScopeTests.RoundTripAsync(policy);
            Assert.Equal([other], SnapshotNames());
            string? held = null;
            try
            {
                var failure = await Assert.ThrowsAsync<IOException>(() => Export.ExportAsync(policy,
                    HelperNativeSnapshotTests.Pin(policy), (_, _) =>
                    {
                        held = HelperNativeSnapshotTests.CurrentView().Source;
                        Assert.StartsWith(dataset + "@custos-helper-native-", held, StringComparison.Ordinal);
                        Assert.NotEqual(other, held);
                        Disks.Run("zfs", "hold", "helper-test", held);
                        throw new IOException("Broken pipe");
                    }, TestContext.Current.CancellationToken));
                Assert.Equal(Snapshots.Failure.CleanupFailed, Snapshots.FailureOf(failure));
                Assert.NotNull(held);
                Assert.Contains(held, SnapshotNames());
            }
            finally
            {
                if (held is not null)
                {
                    Disks.Run("zfs", "release", "helper-test", held);
                }
                await Snapshots.RecoverAllHelperAsync(CancellationToken.None);
            }
            Assert.Equal([other], SnapshotNames());
        }
        finally
        {
            Assert.Equal(poolId, PoolId());
            Assert.Contains(file, Disks.Run("zpool", "status", "-P", pool), StringComparison.Ordinal);
            Disks.Run("zpool", "destroy", pool);
        }
        Assert.Null(MountTable.Read().At(mount));
    }
}
