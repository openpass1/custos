using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Remote;
using Custos.Helper;
using RemoteScope = Custos.Core.Remote.SnapshotScope;

namespace Custos.Service.Platform;

// The local installer obtains a candidate policy with the same checks as the
// read-only SSH operation. Neither entry point takes a snapshot or runs recovery.
internal static partial class StrictLvmSnapshot
{
    internal static byte[] PreparePolicy(string encodedPath, string reserve, string timeout, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (encodedPath.Length is 0 or > 10924 // Up to 8192 UTF-8 bytes in the scope envelope.
            || !int.TryParse(reserve, NumberStyles.None, CultureInfo.InvariantCulture, out int mib) || mib is < 16 or > 1048576
            || !int.TryParse(timeout, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds is < 10 or > 3600)
        {
            throw new InvalidDataException();
        }
        byte[] decoded = Convert.FromBase64String(encodedPath);
        RemoteScope? scope = decoded.AsSpan().StartsWith("CUSTOS-SCOPE-2\n"u8) ? RemoteScope.Decode(encodedPath) : null;
        string root = scope?.Roots[0] ?? new UTF8Encoding(false, true).GetString(decoded);
        if (scope is null && encodedPath.Length > 5464
            || !Path.IsPathFullyQualified(root) || root.Length is < 2 or >= 4096 || root.Any(char.IsControl)
            || root != Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
        {
            throw new InvalidDataException();
        }
        string[] roots = scope?.Roots ?? [root];
        foreach (string path in roots)
        {
            SourcePolicy.CheckDirectory("/", path[1..]);
        }
        var mounts = SourcePolicy.ReadMounts();
        var mount = mounts.Of(root) ?? throw new IOException("No source mount.");
        SourcePolicy.CheckCoverage(mounts, mount, roots, scope is not null);
        if (roots.Contains(mount.MountPoint, StringComparer.Ordinal))
        {
            throw new InvalidDataException();
        }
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
        var policy = new SourcePolicy(mount.MountPoint, root, mount.FileSystem, uuid, extents, seconds) { Scope = scope };
        CheckForInspection(policy);
        if (scope is not null)
        {
            policy = policy with { DatabaseIds = scope.Engine.Length == 0 ? [] : SnapshotDatabases.Resolve(scope, token) };
        }
        // Round-trip through the same strict loader as the SSH operation before installation.
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(policy);
        _ = SourcePolicy.Parse(bytes);
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    private static readonly JsonSerializerOptions InfoOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal static byte[] DescribePolicy(string id, SourcePolicy policy, byte[] hash, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        policy.Validate();
        CheckForInspection(policy);
        SnapshotDatabases.Verify(policy, token);
        byte[] info = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Protocol = policy.Scope is null ? 2 : 3,
            GrantId = id,
            policy.Root,
            policy.Mount,
            policy.FileSystem,
            PolicySha256 = Convert.ToHexString(hash),
            policy.TimeoutSeconds,
            policy.Extents,
            policy.Scope,
            policy.DatabaseIds,
        }, InfoOptions);
        return info.Length <= policy.ByteLimit ? info : throw new InvalidDataException();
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

    internal static void CheckForInspection(SourcePolicy policy)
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
