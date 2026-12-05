using System.Collections.Concurrent;
using Custos.Core.Model;

namespace Custos.Core.Destinations;

internal static class UnixMountGuard
{
    // A manually mounted share need not appear in fstab. Remember its mount point after observing it,
    // so the now-empty directory left by umount is not mistaken for the original destination.
    private static readonly ConcurrentDictionary<string, bool> NetworkPoints = new(StringComparer.Ordinal);

    internal static void Check(string root, string canonical, UnixDestinationMount mount, string kind, string? volumeRoot)
    {
        if (kind == DestinationKinds.Unc && !mount.Network)
        {
            throw new StoreException(Messages.Format(Messages.PathMountMissing, root));
        }
        if (volumeRoot is not null &&
            (!Directory.Exists(volumeRoot) || UnixFileVolume.RealPath(volumeRoot) != mount.Point))
        {
            throw new StoreException(Messages.Format(Messages.PathMountMissing, volumeRoot));
        }
        if (kind == DestinationKinds.Local)
        {
            string? expected = NetworkPoints.Keys.Where(p => UnixFileVolume.Below(canonical, p))
                .OrderByDescending(p => p.Length).FirstOrDefault();
            if (OperatingSystem.IsLinux() && ExpectedFromFstab(canonical) is { } configured
                && configured.Length > (expected?.Length ?? 0))
            {
                expected = configured;
            }
            if (expected is not null && !(mount.Network && mount.Point == expected)
                && !(mount.Point != expected && UnixFileVolume.Below(mount.Point, expected)))
            {
                throw new StoreException(Messages.Format(Messages.PathMountMissing, expected));
            }
            if (mount.Network)
            {
                NetworkPoints.TryAdd(mount.Point, true);
            }
        }

        if (OperatingSystem.IsMacOS() && root.StartsWith("/Volumes/", StringComparison.Ordinal))
        {
            int slash = root.IndexOf('/', "/Volumes/".Length);
            string volume = slash < 0 ? root : root[..slash];
            // macOS may expose the boot volume under /Volumes as a link to "/".
            if (!Directory.Exists(volume) || new DirectoryInfo(volume).LinkTarget is null && !UnixFileVolume.Below(mount.Point, volume))
            {
                throw new StoreException(Messages.Format(Messages.PathMountMissing, volume));
            }
        }
    }

    private static string? ExpectedFromFstab(string root)
    {
        try
        {
            return ExpectedFromFstab(root, File.ReadLines("/etc/fstab"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? ExpectedFromFstab(string root, IEnumerable<string> lines)
    {
        string? expected = null;
        foreach (var line in lines)
        {
            string value = line.Split('#', 2)[0].Trim();
            if (value.Length == 0)
            {
                continue;
            }
            var fields = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || !(UnixFileVolume.IsNetworkType(fields[2]) || fields[3].Split(',').Contains("_netdev", StringComparer.Ordinal)))
            {
                continue;
            }
            string point = fields[1].Replace(@"\040", " ", StringComparison.Ordinal).Replace(@"\011", "\t", StringComparison.Ordinal)
                .Replace(@"\134", "\\", StringComparison.Ordinal);
            if (Path.IsPathFullyQualified(point) && UnixFileVolume.Below(root, point) && point.Length > (expected?.Length ?? 0))
            {
                expected = point;
            }
        }
        return expected;
    }
}
