extern alias SshHelper;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Export = SshHelper::Custos.Helper.SnapshotExport;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Snapshots = SshHelper::Custos.Service.Platform.StrictLvmSnapshot;

namespace Custos.Linux.Tests;

[Collection(HelperLabGroup.Name)]
public sealed class HelperNativeSnapshotTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Native_permissions_pin_one_origin_and_have_no_LVM_reserve()
    {
        var btrfs = new Policy("/srv", "/srv/site", "btrfs", Guid.NewGuid().ToString("D"), 0, 60);
        var zfs = btrfs with { FileSystem = "zfs", OriginUuid = "18446744073709551615" };
        foreach (var valid in new[] { btrfs, zfs })
        {
            Assert.Equal(valid, Policy.Parse(JsonSerializer.SerializeToUtf8Bytes(valid)));
            foreach (var invalid in new[]
            {
                valid with { Extents = 1 }, valid with { OriginUuid = "0" }, valid with { OriginUuid = "001" },
                valid with { OriginUuid = Guid.Empty.ToString("D") }, valid with { OriginUuid = "18446744073709551616" },
            })
            {
                Assert.Throws<InvalidDataException>(() => Policy.Parse(JsonSerializer.SerializeToUtf8Bytes(invalid)));
            }
        }
    }

    [Fact]
    public async Task Btrfs_uses_one_read_only_subvolume_and_refuses_nested_subvolumes_and_mounts()
    {
        RequireBtrfsLab();
        using var disk = new Disks.BtrfsVolume();
        var policy = BtrfsPolicy(disk);
        string original = Disks.Run("btrfs", "subvolume", "list", "-o", disk.MountPoint);
        Inspect(policy);
        Assert.Equal(original, Disks.Run("btrfs", "subvolume", "list", "-o", disk.MountPoint));
        await RefusedAsync(policy with { Root = disk.Source });
        await RefusedAsync(policy with { Root = disk.Nested });
        HelperScopeTests.RefuseMixed(policy.Root, disk.Source);
        HelperScopeTests.RefuseMixed(policy.Root, disk.Nested);
        await RefusedAsync(policy with { OriginUuid = Guid.NewGuid().ToString("D") });
        string below = Directory.CreateDirectory(Path.Combine(policy.Root, "child")).FullName;
        Disks.Run("mount", "--bind", TestPlace.NewFolder("helper-bind"), below);
        try
        {
            await RefusedAsync(policy);
        }
        finally
        {
            Disks.Run("umount", "--", below);
        }
        Directory.Delete(below);
        // The unmounted child under the unrelated sibling must not block the approved folder.
        await RoundTripAsync(policy);
        await HelperScopeTests.RoundTripAsync(policy);
        Assert.Equal(original, Disks.Run("btrfs", "subvolume", "list", "-o", disk.MountPoint));
        Assert.Empty(Directory.GetDirectories(disk.MountPoint, ".custos-helper-native-*"));
    }

    [Fact]
    public async Task Replacement_mount_prevents_release_until_independent_recovery()
    {
        RequireBtrfsLab();
        using var disk = new Disks.BtrfsVolume();
        var policy = BtrfsPolicy(disk);
        string foreign = TestPlace.NewFolder("helper-foreign");
        File.WriteAllText(Path.Combine(foreign, "marker"), "unrelated");
        string? view = null;
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => Export.ExportAsync(policy, Pin(policy), (_, _) =>
            {
                view = CurrentView().MountPoint;
                Disks.Run("umount", "--", view);
                Disks.Run("mount", "--bind", foreign, view);
                throw new IOException("Broken pipe");
            }, Token));
            Assert.Equal(Snapshots.Failure.CleanupFailed, Snapshots.FailureOf(failure));
            Assert.NotNull(view);
            Assert.Single(Directory.GetDirectories(disk.MountPoint, ".custos-helper-native-*"));
            await Assert.ThrowsAsync<IOException>(() => Snapshots.RecoverAllHelperAsync(Token));
            Assert.Equal("unrelated", File.ReadAllText(Path.Combine(view, "marker")));
        }
        finally
        {
            if (view is not null && MountTable.Read().At(view) is not null)
            {
                Disks.Run("umount", "--", view);
            }
            await Snapshots.RecoverAllHelperAsync(CancellationToken.None);
        }
        Assert.Empty(Directory.GetDirectories(disk.MountPoint, ".custos-helper-native-*"));
        Assert.True(Directory.Exists(disk.Nested));
    }

    private static void RequireBtrfsLab()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_HELPER_BTRFS_LAB") == "1", "Needs the disposable Btrfs lab.");
        Assert.True(Disks.CanBtrfs);
    }

    private static Policy BtrfsPolicy(Disks.BtrfsVolume disk)
    {
        string show = Disks.Run("btrfs", "subvolume", "show", disk.MountPoint);
        string uuid = Assert.Single(show.Split('\n', StringSplitOptions.TrimEntries),
            line => line.StartsWith("UUID:", StringComparison.Ordinal))["UUID:".Length..].Trim();
        Assert.True(Guid.TryParseExact(uuid, "D", out _));
        string root = Directory.CreateDirectory(Path.Combine(disk.MountPoint, "site")).FullName;
        return new Policy(disk.MountPoint, root, "btrfs", uuid, 0, 60);
    }

    internal static MountEntry CurrentView() => Assert.Single(MountTable.Read().Entries,
        entry => entry.MountPoint.StartsWith("/run/custos-helper-lvm/custos-helper-native-", StringComparison.Ordinal));

    internal static byte[] Pin(Policy policy) =>
        SnapshotWire.BoundHash("74f970d628f64c459d76562171e3d60a", SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(policy)));

    internal static void Inspect(Policy policy)
    {
        string id = Guid.NewGuid().ToString("N");
        byte[] config = Snapshots.PreparePolicy(Convert.ToBase64String(Encoding.UTF8.GetBytes(policy.Root)), "1024", "60");
        Assert.Equal(policy, Policy.Parse(config));
        byte[] hash = SHA256.HashData(config);
        byte[] reply = Snapshots.DescribePolicy(id, policy, hash);
        var info = SnapshotSetup.ParseInfo(reply, id, policy.Root);
        Assert.Equal(policy.FileSystem, info.Method);
        Assert.Equal(Convert.ToHexString(hash), info.PolicySha256);
        Assert.Equal(0, info.Extents);
        Assert.DoesNotContain(policy.OriginUuid, Encoding.UTF8.GetString(reply), StringComparison.Ordinal);
    }

    internal static async Task RefusedAsync(Policy policy)
    {
        using var wire = new MemoryStream();
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            Export.ExportAsync(policy, Pin(policy), (bytes, _) => wire.Write(bytes), Token));
        Assert.Equal(0, wire.Length);
        Assert.True(Snapshots.FailureOf(failure) == Snapshots.Failure.SourceChanged
            || failure.Data[typeof(SshHelper::Custos.Core.Remote.SnapshotStatus)] is SshHelper::Custos.Core.Remote.SnapshotStatus.SourceChanged);
    }

    internal static async Task RoundTripAsync(Policy policy)
    {
        byte[] pin = Pin(policy);
        string file = Path.Combine(policy.Root, "record");
        File.WriteAllText(file, "before");
        File.WriteAllText(Path.Combine(policy.Mount, "outside"), "excluded");
        using var wire = new MemoryStream();
        string? view = null;
        await Export.ExportAsync(policy, pin, (bytes, _) =>
        {
            if (wire.Length == 0)
            {
                var mount = CurrentView();
                view = mount.MountPoint;
                Assert.Equal(policy.FileSystem, mount.FileSystem);
                string readOnly = Path.Combine(view, policy.RelativeRoot, "record");
                var denied = Record.Exception(() => File.WriteAllText(readOnly, "forbidden"));
                Assert.True(denied is IOException or UnauthorizedAccessException);
                File.WriteAllText(file, "after");
                File.WriteAllText(Path.Combine(policy.Root, "late"), "new");
            }
            if (bytes.Length == 44 && bytes[..4].SequenceEqual(new byte[4]))
            {
                Assert.NotNull(view);
                Assert.Null(MountTable.Read().At(view));
                Assert.False(Directory.Exists(view));
            }
            wire.Write(bytes);
        }, Token);
        using var archive = HelperSnapshotTests.Receive(wire.ToArray(), policy.RelativeRoot, pin);
        var files = HelperSnapshotTests.Contents(archive);
        Assert.Single(files);
        Assert.Equal("before", files[policy.RelativeRoot + "/record"]);
        Assert.Equal("after", File.ReadAllText(file));

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        string? cancelled = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Export.ExportAsync(policy, pin, (_, token) =>
        {
            cancelled = CurrentView().MountPoint;
            cancel.Cancel();
            token.ThrowIfCancellationRequested();
        }, cancel.Token));
        Assert.NotNull(cancelled);
        Assert.False(Directory.Exists(cancelled));
        Assert.Null(MountTable.Read().At(cancelled));
    }
}
