using System.Text.RegularExpressions;
using Custos.Core;
using Custos.Core.Backup;

namespace Custos.Service.Platform;

/// <summary>
/// The macOS counterpart of the shadow copies of Windows: a local APFS snapshot of the startup disk, made the way Time
/// Machine makes them (<c>tmutil localsnapshot</c>), mounted read-only into <see cref="DataFolders.Snapshots"/> for
/// the run and deleted when it ends. Only the Data volume of the startup disk gets one (/Users, /Applications,
/// /Library, /opt, /private …). The engine applies the task's failure policy to all other volumes.
/// </summary>
/// <remarks>
/// A snapshot outlives the process, so the ones made are written to a file and any left there by a crash are
/// deleted when the service starts again. Mounting a snapshot needs Full Disk Access for the service.
/// </remarks>
internal sealed partial class ShadowCopies(string pendingFile)
{
    private const string DataVolume = "/System/Volumes/Data";
    private const string Tmutil = "/usr/bin/tmutil";

    /// <summary>Folders of the root that are the Data volume (/usr/share/firmlinks lists them on every Mac).</summary>
    private static readonly Lazy<string[]> Firmlinks = new(ReadFirmlinks);

    private readonly Lock _fileLock = new();

    public ISnapshotSet Create(IReadOnlyCollection<string> paths)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return NoSnapshots.Instance;
        }

        if (!paths.Any(IsOnDataVolume))
        {
            throw new BackupException(Messages.MacSnapshotOffData);
        }

        string mounts = ReadMounts();
        string device = DeviceAt(mounts, DataVolume) ?? throw new BackupException("no device of " + DataVolume);
        // A filesystem mounted over a folder in Data is absent from the snapshot. Reading that
        // folder would silently copy the old contents below the mount, even in a non-strict task.
        if (OverlappingMount(mounts, paths) is { } other)
        {
            throw new BackupException(Messages.Format(Messages.SnapshotPathUncovered, other));
        }

        var (code, output) = Tool.Run(Tmutil, ["localsnapshot"], TimeSpan.FromMinutes(2));
        var match = CreatedLine().Match(output);
        if (code != 0 || !match.Success)
        {
            throw new BackupException(Reason(output, "tmutil", code));
        }

        string date = match.Groups[1].Value;
        string mountPoint = Path.Combine(DataFolders.Snapshots, date);
        try
        {
            Remember(date);
            Directory.CreateDirectory(mountPoint);
            var (mounted, mountOutput) = Tool.Run("/sbin/mount_apfs", ["-o", "nobrowse", "-o", "rdonly", "-s", SnapshotName(date), device, mountPoint], TimeSpan.FromMinutes(1));
            if (mounted != 0)
            {
                throw new BackupException(Reason(mountOutput, "mount_apfs", mounted));
            }

            var mountedDevice = DeviceAt(ReadMounts(), mountPoint) ?? throw new BackupException(Messages.Format(Messages.SnapshotLost, DataVolume));
            return new Set(this, date, mountPoint, mountedDevice);
        }
        catch
        {
            Delete(date);
            throw;
        }
    }

    /// <summary>
    /// What a tool said, for the run log (the engine puts «APFS snapshot failed» in front): without the note tmutil
    /// always prints about purgeable snapshots, on one line.
    /// </summary>
    internal static string Reason(string output, string tool, int code)
    {
        string said = string.Join(" ", output.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("NOTE:", StringComparison.Ordinal)));
        return said.Length > 0 ? said.TrimEnd('.') : $"{tool}: {code}";
    }

    /// <summary>Deletes the snapshots a crashed run left behind.</summary>
    public int DeleteLeftovers()
    {
        List<string> dates;
        lock (_fileLock)
        {
            if (!File.Exists(pendingFile))
            {
                return 0;
            }

            dates = [.. File.ReadAllLines(pendingFile).Select(l => l.Trim()).Where(l => l.Length > 0)];
        }

        foreach (string date in dates)
        {
            Delete(date);
        }

        return dates.Count;
    }

    /// <summary>Whether the file is on the Data volume of the startup disk.</summary>
    internal static bool IsOnDataVolume(string path)
    {
        if (BackupEngine.IsNetworkPath(path))
        {
            return false;
        }

        string full = WithoutSystemLinks(path);
        if (full == DataVolume)
        {
            return true;
        }

        bool explicitData = full.StartsWith(DataVolume + "/", StringComparison.Ordinal);
        string relative = explicitData ? full[DataVolume.Length..] : full;
        if (relative.Equals("/Volumes", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("/Volumes/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return explicitData || Firmlinks.Value.Any(root => full == root || full.StartsWith(root + "/", StringComparison.Ordinal));
    }

    /// <summary>Where a file of the Data volume is inside its mounted snapshot.</summary>
    internal static string InSnapshot(string mountPoint, string path)
    {
        string full = WithoutSystemLinks(path);
        string inVolume = full == DataVolume || full.StartsWith(DataVolume + "/", StringComparison.Ordinal) ? full[DataVolume.Length..] : full;
        return mountPoint + inVolume;
    }

    /// <summary>/tmp, /var and /etc are links of the system to /private/…; the snapshot only has /private.</summary>
    private static string WithoutSystemLinks(string path)
    {
        string full = Path.GetFullPath(path);
        foreach (string link in new[] { "/tmp", "/var", "/etc" })
        {
            if (full == link || full.StartsWith(link + "/", StringComparison.Ordinal))
            {
                return "/private" + full;
            }
        }

        return full;
    }

    private static string[] ReadFirmlinks()
    {
        try
        {
            if (File.Exists("/usr/share/firmlinks"))
            {
                return [.. File.ReadAllLines("/usr/share/firmlinks")
                    .Select(l => l.Split('\t')[0].Trim())
                    .Where(l => l.StartsWith('/') && l != "/Volumes")];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The usual list below.
        }

        return ["/Applications", "/Library", "/Users", "/opt", "/private", "/usr/local", "/cores", "/System/Library/Caches"];
    }

    private static string ReadMounts()
    {
        var (code, output) = Tool.Run("/sbin/mount", [], TimeSpan.FromSeconds(30));
        return code == 0 ? output : string.Empty;
    }

    private static IEnumerable<(string Device, string Point)> Mounts(string output)
    {
        foreach (string line in output.Split('\n'))
        {
            int on = line.IndexOf(" on /", StringComparison.Ordinal);
            int end = line.LastIndexOf(" (", StringComparison.Ordinal);
            if (on > 0 && end > on + 4)
            {
                yield return (line[..on], line[(on + 4)..end]);
            }
        }
    }

    internal static string? DeviceAt(string output, string mountPoint)
    {
        string full = WithoutSystemLinks(mountPoint);
        foreach (var (device, mount) in Mounts(output))
        {
            if (WithoutSystemLinks(mount) == full)
            {
                return device;
            }
        }

        return null;
    }

    internal static string? OverlappingMount(string output, IEnumerable<string> sources)
    {
        var local = sources.Where(IsOnDataVolume).Select(p => InSnapshot("", p).TrimEnd('/')).ToList();
        foreach (var (_, mount) in Mounts(output))
        {
            if (mount == DataVolume || !IsOnDataVolume(mount))
            {
                continue;
            }

            string point = InSnapshot("", mount);
            if (local.Exists(path => path == point || path.StartsWith(point + "/", StringComparison.Ordinal)
                || point.StartsWith(path + "/", StringComparison.Ordinal)))
            {
                return mount;
            }
        }

        return null;
    }

    private static string SnapshotName(string date) => $"com.apple.TimeMachine.{date}.local";

    private void Remember(string date)
    {
        lock (_fileLock)
        {
            File.AppendAllLines(pendingFile, [date]);
        }
    }

    private void Delete(string date)
    {
        string mountPoint = Path.Combine(DataFolders.Snapshots, date);
        if (Directory.Exists(mountPoint))
        {
            Tool.Run("/sbin/umount", ["-f", mountPoint], TimeSpan.FromMinutes(1));
            try
            {
                Directory.Delete(mountPoint);
            }
            catch (IOException)
            {
                // Still mounted: tried again at the next start.
            }
        }

        var (code, output) = Tool.Run(Tmutil, ["deletelocalsnapshots", date], TimeSpan.FromMinutes(2));
        bool gone = code == 0 || output.Contains("No local snapshot", StringComparison.OrdinalIgnoreCase)
            || output.Contains("not found", StringComparison.OrdinalIgnoreCase);
        if (!gone)
        {
            return;
        }

        lock (_fileLock)
        {
            if (File.Exists(pendingFile))
            {
                var left = File.ReadAllLines(pendingFile).Select(l => l.Trim()).Where(l => l.Length > 0 && l != date).ToList();
                if (left.Count == 0)
                {
                    File.Delete(pendingFile);
                }
                else
                {
                    File.WriteAllLines(pendingFile, left);
                }
            }
        }
    }

    [GeneratedRegex(@"(\d{4}-\d{2}-\d{2}-\d{6})")]
    private static partial Regex CreatedLine();

    private sealed class Set(ShadowCopies owner, string date, string mountPoint, string device) : ISnapshotSet
    {
        private bool _disposed;

        public string Map(string path) => IsOnDataVolume(path) ? InSnapshot(mountPoint, path) : path;

        public string? Verify() => DeviceAt(ReadMounts(), mountPoint) == device ? null : Messages.Format(Messages.SnapshotLost, DataVolume);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            owner.Delete(date);
        }
    }
}
