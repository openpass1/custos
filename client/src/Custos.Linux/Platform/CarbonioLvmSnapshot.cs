using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Platform;

/// <summary>Holds one classic LVM snapshot and its read-only view for a Carbonio archive.</summary>
internal static partial class CarbonioLvmSnapshot
{
    private const string DirectoryName = "custos-carbonio-lvm";
    private const string RunDirectory = "/run/" + DirectoryName;
    private const string SnapshotTag = "custos-carbonio";
    private const string SnapshotPrefix = "custos-carbonio-snap-";
    private const uint PrivateMode = 0x1c0; // 0700

    internal static async Task CaptureAsync(LogicalVolume origin, long extents, string fileSystem,
        IReadOnlyList<string> absolutePaths, string outputPath, CancellationToken token, bool replace = false,
        Action<string>? confirmLayout = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Native.IsRoot)
        {
            throw new UnauthorizedAccessException("Creating a Carbonio LVM snapshot requires root.");
        }

        if (fileSystem is not ("ext4" or "xfs") || extents < 0 || !IsLvmName(origin.Group) || !IsLvmName(origin.Name))
        {
            throw new IOException("Carbonio snapshots require an ext4 or XFS classic LVM volume.");
        }

        using var runLock = await AcquireLockAsync(token).ConfigureAwait(false);
        RecoverLeftovers(token);

        var current = ReadVolumes(origin.FullName).SingleOrDefault();
        if (current is not { IsClassicOrigin: true } || current.FullName != origin.FullName
            || current.Major != origin.Major || current.Minor != origin.Minor || current.Size != origin.Size)
        {
            throw new IOException($"The source {origin.FullName} is no longer an active classic LVM volume of the expected size.");
        }

        extents = SnapshotExtents(origin, current, fileSystem, extents);
        token.ThrowIfCancellationRequested();
        string name = SnapshotPrefix + Guid.NewGuid().ToString("N");
        string fullName = origin.Group + "/" + name;
        string mountPoint = Path.Combine(RunDirectory, name);
        if (Native.mkdir(mountPoint, PrivateMode) != 0)
        {
            throw new IOException($"Cannot reserve the snapshot mount point {mountPoint}.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        try
        {
            if (Lvm.CreateSnapshot(origin, name, extents, SnapshotTag) is { } problem)
            {
                throw new IOException(problem);
            }

            token.ThrowIfCancellationRequested();
            var snapshot = ReadVolumes(fullName).SingleOrDefault();
            if (snapshot is not { IsOwnedSnapshot: true, IsUsableSnapshot: true }
                || snapshot.FullName != fullName || snapshot.OriginUuid != current.Uuid)
            {
                throw new IOException($"The new snapshot {fullName} could not be verified.");
            }

            bool VolumesStillValid()
            {
                // Include source identity to detect a changed or replaced LV and check the COW usage even while the
                // device stays active. LVM can invalidate a snapshot without removing its mount.
                var volumes = ReadVolumes(current.FullName, snapshot.FullName);
                return volumes.Any(volume => volume.IsClassicOrigin && volume.SameDevice(current) && volume.Size == current.Size)
                    && volumes.Any(volume => volume.IsOwnedSnapshot && volume.IsUsableSnapshot
                        && volume.SameDevice(snapshot) && volume.OriginUuid == current.Uuid);
            }

            if (!VolumesStillValid())
            {
                throw new IOException($"The snapshot {fullName} became invalid before it could be mounted.");
            }

            string device = Native.ResolvePath(snapshot.Path);
            if (!device.StartsWith("/dev/", StringComparison.Ordinal)
                || Native.Stat(device) is not { } stat || (stat.Mode & 0xf000) != 0x6000)
            {
                throw new IOException($"The snapshot {fullName} did not report a block device.");
            }

            string options = fileSystem == "xfs" ? "ro,nodev,nosuid,noexec,nouuid" : "ro,nodev,nosuid,noexec";
            RunChecked("mount", ["-t", fileSystem, "-o", options, "--", device, mountPoint]);
            token.ThrowIfCancellationRequested();
            var mount = SnapshotMountAt(mountPoint, fileSystem, snapshot);
            if (mount is null || !VolumesStillValid())
            {
                throw new IOException($"The mounted snapshot {fullName} could not be verified.");
            }

            bool SnapshotValid() => VolumesStillValid() && SnapshotMountAt(mountPoint, fileSystem, snapshot)?.MountId == mount.MountId;
            confirmLayout?.Invoke(mountPoint);
            token.ThrowIfCancellationRequested();
            if (!SnapshotValid())
            {
                throw new IOException($"The snapshot {fullName} became invalid before archiving.");
            }

            await WriteArchiveAsync(mountPoint, absolutePaths, outputPath, SnapshotValid, replace, token).ConfigureAwait(false);
        }
        catch (Exception captureError)
        {
            try
            {
                RemoveSnapshot(fullName, mountPoint);
            }
            catch (Exception cleanupError)
            {
                throw new IOException($"Snapshot capture failed: {captureError.Message} Cleanup also failed: {cleanupError.Message}",
                    new AggregateException(captureError, cleanupError));
            }
            throw;
        }

        RemoveSnapshot(fullName, mountPoint);
    }

    private static async Task WriteArchiveAsync(string mountPoint, IReadOnlyList<string> absolutePaths, string outputPath,
        Func<bool> snapshotValid, bool replace, CancellationToken token)
    {
        using var archiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task archive = CarbonioArchive.WriteAsync(mountPoint, absolutePaths, outputPath, snapshotValid,
            archiveCancellation.Token, replace);
        using var checks = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            while (!archive.IsCompleted)
            {
                Task<bool> nextCheck = checks.WaitForNextTickAsync(archiveCancellation.Token).AsTask();
                if (await Task.WhenAny(archive, nextCheck).ConfigureAwait(false) == archive)
                {
                    break;
                }

                await nextCheck.ConfigureAwait(false);
                if (!archive.IsCompleted && !snapshotValid())
                {
                    throw new IOException("The Carbonio snapshot became invalid during archiving.");
                }
            }
        }
        catch (Exception failure)
        {
            // Wait for the writer to kill and close tar before attempting to unmount its source.
            await archiveCancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await archive.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The writer stopped in response to the cancellation above.
            }
            catch (Exception archiveError)
            {
                throw new IOException($"{failure.Message} The archive writer also failed: {archiveError.Message}",
                    new AggregateException(failure, archiveError));
            }
            throw;
        }

        await archive.ConfigureAwait(false);
    }

    private static long SnapshotExtents(LogicalVolume origin, VolumeState current, string fileSystem, long limit)
    {
        var volumes = Lvm.List(out string? problem, origin.FullName);
        if (volumes is not [var available] || available.FullName != origin.FullName || available.Size != current.Size
            || available.Major != current.Major || available.Minor != current.Minor)
        {
            throw new IOException(problem ?? $"Cannot check free extents for {origin.FullName}.");
        }

        var mount = ReadMounts().FirstOrDefault(entry => entry.Root == "/" && entry.FileSystem == fileSystem && IsSameDevice(entry, current));
        if (mount is null)
        {
            throw new IOException($"The source {origin.FullName} is no longer mounted as {fileSystem}.");
        }

        if (limit == 0)
        {
            var plan = SnapshotPlan.Describe([mount], [available], problem).Single();
            return plan.CanSnapshot ? plan.Extents : throw new IOException(plan.Problem);
        }

        long extents = Math.Min(limit, available.GroupFree / available.ExtentSize);
        return extents > 0 ? extents : throw new IOException($"The volume group {available.Group} has no free extents for a snapshot.");
    }

    private static async Task<SafeFileHandle> AcquireLockAsync(CancellationToken token)
    {
        using var run = Native.open("/run", Native.DirectoryPathFlags);
        if (run.IsInvalid || Native.Stat(run) is not { Uid: 0 } stat || (stat.Mode & 0x12) != 0)
        {
            throw new IOException("The Linux runtime directory is inaccessible or not controlled by root.");
        }

        _ = mkdirat(run, DirectoryName, PrivateMode);
        var handle = Native.openat(run, DirectoryName, Native.DirectoryPathFlags & ~Native.PathOnly);
        try
        {
            if (handle.IsInvalid || Native.Stat(handle) is not { Uid: 0 } directory || (directory.Mode & 0xfff) != PrivateMode)
            {
                throw new IOException($"The Carbonio snapshot directory {RunDirectory} is inaccessible or does not have root-only access.");
            }

            // flock applies to this directory inode. Keep it in place across runs, so contenders use the same lock.
            const int exclusiveNonblocking = 2 | 4;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (flock(handle, exclusiveNonblocking) == 0)
                {
                    return handle;
                }

                int error = Marshal.GetLastPInvokeError();
                if (error is not (4 or 11)) // EINTR, EAGAIN
                {
                    throw new IOException("Cannot lock the Carbonio snapshot directory.", new Win32Exception(error));
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), token).ConfigureAwait(false);
            }
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void RecoverLeftovers(CancellationToken token)
    {
        var snapshots = ReadVolumes().Where(volume => volume.IsOwnedSnapshot).ToArray();
        foreach (var mount in ReadMounts().Where(entry => entry.MountPoint.StartsWith(RunDirectory + "/", StringComparison.Ordinal)))
        {
            if (!snapshots.Any(volume => mount.MountPoint == Path.Combine(RunDirectory, volume.Name) && IsSnapshotMount(mount, volume)))
            {
                throw new IOException($"Cannot identify the mount at {mount.MountPoint} as a Carbonio snapshot.");
            }
        }

        foreach (var snapshot in snapshots)
        {
            token.ThrowIfCancellationRequested();
            RemoveSnapshot(snapshot.FullName, Path.Combine(RunDirectory, snapshot.Name));
        }

        foreach (string directory in Directory.EnumerateDirectories(RunDirectory).Where(path => IsSnapshotName(Path.GetFileName(path))))
        {
            token.ThrowIfCancellationRequested();
            RemoveDirectory(directory);
        }
    }

    private static void RemoveSnapshot(string fullName, string mountPoint)
    {
        var snapshot = ReadVolumes().SingleOrDefault(volume => volume.FullName == fullName);
        if (snapshot is { IsOwnedSnapshot: false })
        {
            throw new IOException($"Refusing to remove a volume that is not a Carbonio snapshot: {fullName}.");
        }

        var mounted = ReadMounts();
        var atPoint = mounted.Where(entry => entry.MountPoint == mountPoint).ToArray();
        if (atPoint.Length > 0)
        {
            if (atPoint.Length != 1 || snapshot is null || !IsSnapshotMount(atPoint[0], snapshot)
                || mounted.Any(entry => entry.MountPoint.StartsWith(mountPoint + "/", StringComparison.Ordinal)))
            {
                throw new IOException($"Refusing to unmount a file system that cannot be identified as the snapshot {fullName}.");
            }

            RunChecked("umount", ["--", mountPoint]);
        }

        if (snapshot is not null)
        {
            if (ReadMounts().Any(entry => entry.MountPoint == mountPoint || IsSameDevice(entry, snapshot)))
            {
                throw new IOException($"The Carbonio snapshot {fullName} is still mounted.");
            }
            if (!Lvm.Remove(fullName))
            {
                throw new IOException($"Cannot remove the Carbonio snapshot {fullName}.");
            }
        }

        RemoveDirectory(mountPoint);
    }

    private static List<VolumeState> ReadVolumes(params string[] names)
    {
        var (code, error) = Tool.Run("lvs",
            ["--noheadings", "--nosuffix", "--units", "b", "--separator", "|", "-o",
             "vg_name,lv_name,lv_uuid,origin_uuid,lv_kernel_major,lv_kernel_minor,lv_size,lv_attr,lv_dm_path,lv_tags,data_percent",
             .. names], out string report, TimeSpan.FromMinutes(1));
        if (code != 0)
        {
            throw new IOException(Tool.Reason(error, "lvs", code));
        }

        var volumes = new List<VolumeState>();
        foreach (string line in report.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] fields = line.Split('|', StringSplitOptions.TrimEntries);
            if (names.Length == 0 && fields.Length >= 2 && !IsSnapshotName(fields[1]))
            {
                // Recovery only needs volumes in our name space, including our snapshot if its tag was removed.
                continue;
            }

            if (fields.Length != 11 || !IsLvmName(fields[0]) || !IsLvmName(fields[1]) || fields[2].Length == 0
                || !decimal.TryParse(fields[6], NumberStyles.Number, CultureInfo.InvariantCulture, out decimal size)
                || size <= 0 || size > long.MaxValue || decimal.Truncate(size) != size)
            {
                throw new IOException("LVM returned incomplete volume information.");
            }

            double? used = double.TryParse(fields[10], NumberStyles.Float, CultureInfo.InvariantCulture, out double percent) ? percent : null;
            volumes.Add(new VolumeState(fields[0], fields[1], fields[2], fields[3], DeviceNumber(fields[4]), DeviceNumber(fields[5]),
                (long)size, fields[7], fields[8], fields[9], used));
        }
        return volumes;
    }

    private static int DeviceNumber(string field) => int.TryParse(field, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : -1;

    private static MountEntry[] ReadMounts() => [.. File.ReadLines("/proc/self/mountinfo").Select(line =>
        MountTable.Parse(line) ?? throw new IOException("Cannot verify the Linux mount table."))];

    private static MountEntry? SnapshotMountAt(string mountPoint, string fileSystem, VolumeState volume)
    {
        var matches = ReadMounts().Where(entry => entry.MountPoint == mountPoint
            || entry.MountPoint.StartsWith(mountPoint + "/", StringComparison.Ordinal)).ToArray();
        return matches is [var entry] && entry.MountPoint == mountPoint && entry.MountId > 0
            && entry.FileSystem == fileSystem && IsSnapshotMount(entry, volume) ? entry : null;
    }

    private static bool IsSameDevice(MountEntry entry, VolumeState volume) =>
        volume.Major > 0 && volume.Minor >= 0 && entry.Major == (uint)volume.Major && entry.Minor == (uint)volume.Minor;

    private static bool IsSnapshotMount(MountEntry entry, VolumeState volume) =>
        entry.Root == "/" && entry.FileSystem is "ext4" or "xfs" && IsSameDevice(entry, volume);

    private static bool IsSnapshotName(string name) =>
        name.StartsWith(SnapshotPrefix, StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(SnapshotPrefix.Length), "N", out _);

    private static bool IsLvmName(string name) => name.Length > 0 && !name.StartsWith('-') && name is not ("." or "..")
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '_' or '.' or '-');

    private static void RemoveDirectory(string path)
    {
        if (Native.Stat(path) is { } stat)
        {
            if (stat.Uid != 0 || (stat.Mode & 0xffff) != (0x4000 | PrivateMode))
            {
                throw new IOException($"The snapshot directory {path} is not a root-owned private directory.");
            }
            Directory.Delete(path);
        }
    }

    private static void RunChecked(string tool, string[] arguments)
    {
        var (code, error) = Tool.Run(tool, arguments, TimeSpan.FromMinutes(2));
        if (code != 0)
        {
            throw new IOException(Tool.Reason(error, tool, code));
        }
    }

    private sealed record VolumeState(string Group, string Name, string Uuid, string OriginUuid, int Major, int Minor,
        long Size, string Attributes, string Path, string Tags, double? Percent)
    {
        internal string FullName => Group + "/" + Name;
        private bool Active => Attributes.Length > 4 && Attributes[4] == 'a' && Major > 0 && Minor >= 0;
        internal bool IsClassicOrigin => Major > 0 && Minor >= 0 && LogicalVolume.IsActiveClassicOrigin(Attributes);
        internal bool IsOwnedSnapshot => Attributes.StartsWith('s') && IsSnapshotName(Name)
            && Tags.Split(',').Contains(SnapshotTag, StringComparer.Ordinal);
        internal bool IsUsableSnapshot => Active && Percent is >= 0 and < 100;
        internal bool SameDevice(VolumeState other) =>
            FullName == other.FullName && Uuid == other.Uuid && Major == other.Major && Minor == other.Minor;
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int mkdirat(SafeFileHandle directory, string name, uint mode);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int flock(SafeFileHandle handle, int operation);
}
