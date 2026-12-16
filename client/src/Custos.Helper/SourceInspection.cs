using System.Globalization;
using System.Text;
using System.Text.Json;
using Custos.Core.Remote;
using Custos.Helper;

namespace Custos.Service.Platform;

// The local installer obtains a candidate policy with the same checks as the
// read-only SSH operation. Neither entry point takes a snapshot or runs recovery.
internal static partial class StrictLvmSnapshot
{
    internal static byte[] PreparePolicy(string encodedPath, string reserve, string timeout)
    {
        if (encodedPath.Length is 0 or > 5464
            || !int.TryParse(reserve, NumberStyles.None, CultureInfo.InvariantCulture, out int mib) || mib is < 16 or > 1048576
            || !int.TryParse(timeout, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds is < 10 or > 3600)
        {
            throw new InvalidDataException();
        }
        string root = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(encodedPath));
        if (!Path.IsPathFullyQualified(root) || root.Length is < 2 or >= 4096 || root.Any(char.IsControl)
            || root != Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
        {
            throw new InvalidDataException();
        }
        SourcePolicy.CheckDirectory("/", root[1..]);
        var mount = MountTable.Read().Of(root) ?? throw new IOException("No source mount.");
        string uuid;
        long extents = 0;
        switch (mount.FileSystem)
        {
            case "ext4":
            case "xfs":
                var volume = ClassicVolume(mount);
                uuid = OriginUuid(volume);
                extents = checked((mib * 1048576L + volume.ExtentSize - 1) / volume.ExtentSize);
                break;
            case "btrfs":
                using (var directory = BtrfsDirectory(mount.MountPoint))
                {
                    uuid = SubvolumeInfo(directory).Uuid.ToString("D");
                }
                break;
            case "zfs":
                CheckDatasetName(mount.Source);
                uuid = QueryZfs("get", "-H", "-p", "-o", "value", "guid", mount.Source);
                break;
            default:
                throw new IOException("Unsupported source filesystem.");
        }
        var policy = new SourcePolicy(mount.MountPoint, root, mount.FileSystem, uuid, extents, seconds);
        // Emit only fields accepted by the strict loader. Never serialize computed paths.
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            policy.Mount, policy.Root, policy.FileSystem, policy.OriginUuid, policy.Extents, policy.TimeoutSeconds,
        });
        if (bytes.Length > 16384 || SourcePolicy.Parse(bytes) != policy)
        {
            throw new InvalidDataException();
        }
        CheckForInspection(policy);
        return bytes;
    }

    internal static byte[] DescribePolicy(string id, SourcePolicy policy, byte[] hash)
    {
        CheckForInspection(policy);
        byte[] info = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Protocol = 2,
            GrantId = id,
            policy.Root,
            policy.Mount,
            policy.FileSystem,
            PolicySha256 = Convert.ToHexString(hash),
            policy.TimeoutSeconds,
            policy.Extents,
        });
        return info.Length <= 16384 ? info : throw new InvalidDataException();
    }

    private static LogicalVolume ClassicVolume(MountEntry mount)
    {
        var volumes = Lvm.List(out string? problem);
        var origin = Lvm.Find(volumes, mount);
        if (problem is not null || origin is null || !LogicalVolume.IsActiveClassicOrigin(origin.Attributes))
        {
            throw new IOException("A classic LVM origin is required.") { Data = { [typeof(SnapshotStatus)] = SnapshotStatus.Unsupported } };
        }
        return origin;
    }

    private static void CheckForInspection(SourcePolicy policy)
    {
        var mount = policy.CheckLive();
        if (Tool.Find("tar") is null || Tool.Find("mount") is null || Tool.Find("umount") is null
            || mount.FileSystem == "zfs" && Tool.Find("zfs") is null
            || mount.FileSystem is "ext4" or "xfs" && (Tool.Find("lvcreate") is null || Tool.Find("lvremove") is null))
        {
            throw new IOException("Missing snapshot tools.") { Data = { [typeof(SnapshotStatus)] = SnapshotStatus.Unsupported } };
        }

        if (mount.FileSystem is "ext4" or "xfs")
        {
            var volume = ClassicVolume(mount);
            var current = ReadOrigin(volume);
            if (current.Uuid != policy.OriginUuid)
            {
                throw Error(Failure.SourceChanged, "A different volume is mounted.");
            }
            _ = SnapshotExtents(volume, current, mount.FileSystem, policy.Extents, null);
        }
        else
        {
            CheckOrigin(new Lease("", mount.FileSystem, mount.MountPoint,
                mount.FileSystem == "zfs" ? mount.Source : mount.Root, policy.OriginUuid, ""), policy, mount);
        }
        if (policy.CheckLive() != mount)
        {
            throw Error(Failure.SourceChanged, "The mount changed during inspection.");
        }
    }
}
