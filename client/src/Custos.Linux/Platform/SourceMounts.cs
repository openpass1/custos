using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Custos.Core;
using Custos.Core.Backup;

namespace Custos.Service.Platform;

internal static class SourceMounts
{
    internal static IReadOnlyList<SourceMount> Read(string path, MountTable mounts)
    {
        var root = mounts.Of(path) ?? throw new BackupException(Messages.Format(Messages.PathMountMissing, path));
        var result = new List<SourceMount> { Describe(root) };
        var skipped = new List<string>();
        foreach (var mount in mounts.Below(path))
        {
            if (MountTable.IsSystem(mount.FileSystem) || MountTable.IsNetwork(mount.FileSystem)
                || DataFolders.IsMountFolder(mount.MountPoint)
                || Path.GetFileName(mount.MountPoint).StartsWith(ShadowCopies.BtrfsPrefix, StringComparison.Ordinal))
            {
                skipped.Add(mount.MountPoint + "/");
            }
            else if (!skipped.Any(prefix => mount.MountPoint.StartsWith(prefix, StringComparison.Ordinal)))
            {
                result.Add(Describe(mount));
            }
        }
        return result;
    }

    internal static SourceMount Describe(MountEntry entry)
    {
        // Device numbers and mount ids are ephemeral. The filesystem source and the mounted root
        // distinguish bind mounts of two directories on the same volume. Do not persist a remote URI.
        string spec = string.Join('\0', entry.FileSystem, entry.Source, entry.Root);
        string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(spec)));
        string session = string.Create(CultureInfo.InvariantCulture, $"{entry.Major}:{entry.Minor}:{entry.MountId}");
        return new SourceMount(entry.MountPoint, identity, session);
    }
}
