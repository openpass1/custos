using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Platform;

/// <summary>Holds one verified, read-only view of a classic LVM snapshot until its reader has stopped.</summary>
internal static partial class StrictLvmSnapshot
{
    private static readonly SnapshotScope Helper = new("custos-helper");
    private const uint PrivateMode = 0x1c0; // 0700

    // Keep the agent's exception types and diagnostics intact. Only the standalone helper
    // translates these local failure reasons to wire statuses, never by parsing tool output.
    internal enum Failure { Policy, UnsafeEnvironment, SourceChanged, NoSpace, InvalidSnapshot, CleanupFailed }

    internal static Failure? FailureOf(Exception error) => error.Data[typeof(Failure)] as Failure?;

    private static IOException Error(Failure reason, string message, Exception? inner = null) =>
        new(message, inner) { Data = { [typeof(Failure)] = reason } };

    // The SSH helper and the agent may run concurrently. Their locks, mount points, LV names and
    // recovery tags must all be disjoint, including after a reboot when /run has been cleared.
    private sealed class SnapshotScope(string tag)
    {
        internal string Tag { get; } = tag;
        internal string DirectoryName { get; } = tag + "-lvm";
        internal string RunDirectory => "/run/" + DirectoryName;
        internal string Prefix { get; } = tag + "-snap-";

        internal bool IsSnapshotName(string name) =>
            name.StartsWith(Prefix, StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out _);

        internal bool Owns(VolumeState volume) => volume.Attributes.StartsWith('s') && IsSnapshotName(volume.Name)
            && IsLvmUuid(volume.OriginUuid) && volume.Tags.Split(',').Contains(Tag, StringComparer.Ordinal);
    }

    internal static string OriginUuid(LogicalVolume origin) => ReadOrigin(origin).Uuid;

    /// <summary>A local timer skips a live export, even when it cannot see the export's private mounts.</summary>
    internal static async Task RecoverHelperAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Native.IsRoot)
        {
            throw new UnauthorizedAccessException("Helper snapshot recovery requires root.");
        }

        using var runLock = await TryAcquireLockAsync(Helper, wait: false, token).ConfigureAwait(false);
        if (runLock is not null)
        {
            RecoverLeftovers(Helper, token);
        }
    }

    private static VolumeState ReadOrigin(LogicalVolume origin)
    {
        if (!IsLvmName(origin.Group) || !IsLvmName(origin.Name))
        {
            throw new IOException("Invalid LVM volume name.");
        }

        if (ReadVolumes([origin.FullName]) is not [{ IsClassicOrigin: true } current] || current.FullName != origin.FullName
            || current.Major != origin.Major || current.Minor != origin.Minor || current.Size != origin.Size)
        {
            throw Error(Failure.SourceChanged, $"The source {origin.FullName} is no longer an active classic LVM volume of the expected size.");
        }
        return current;
    }

    /// <summary>
    /// Run one SSH reader with an explicit COW reservation and a pinned origin. The reader must close
    /// all handles and stop its child processes on cancellation. Report success only after this method returns.
    /// </summary>
    internal static async Task ReadAsync(LogicalVolume origin, long extents, string fileSystem, string expectedOriginUuid,
        Func<string, CancellationToken, Task> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(read);
        if (extents <= 0 || string.IsNullOrEmpty(expectedOriginUuid) || !IsLvmUuid(expectedOriginUuid))
        {
            throw Error(Failure.Policy, "The helper requires a positive snapshot extent count and an origin UUID.");
        }

        await WithSnapshotAsync(Helper, origin, extents, fileSystem, expectedOriginUuid, null, null,
            (root, _, cancellation) => read(root, cancellation), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    private static async Task WithSnapshotAsync(SnapshotScope scope, LogicalVolume origin, long extents, string fileSystem,
        string? expectedOriginUuid, Action<string>? confirmLayout, Func<MountEntry, LogicalVolume, long>? automaticExtents,
        Func<string, Func<bool>, CancellationToken, Task> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Native.IsRoot)
        {
            throw new UnauthorizedAccessException("Creating a strict LVM snapshot requires root.");
        }

        if (fileSystem is not ("ext4" or "xfs") || extents < 0)
        {
            throw new IOException("Strict snapshots require an ext4 or XFS classic LVM volume.");
        }

        using var runLock = await AcquireLockAsync(scope, token).ConfigureAwait(false);
        RecoverLeftovers(scope, token);

        token.ThrowIfCancellationRequested();
        var current = ReadOrigin(origin);
        if (expectedOriginUuid is not null && current.Uuid != expectedOriginUuid)
        {
            throw Error(Failure.SourceChanged, $"The UUID of {origin.FullName} changed after the capture was approved.");
        }

        extents = SnapshotExtents(origin, current, fileSystem, extents, automaticExtents);
        token.ThrowIfCancellationRequested();
        string name = scope.Prefix + Guid.NewGuid().ToString("N");
        string fullName = origin.Group + "/" + name;
        string mountPoint = Path.Combine(scope.RunDirectory, name);
        string? snapshotUuid = null;
        bool cleanupAttempted = false;
        void Cleanup()
        {
            cleanupAttempted = true;
            try
            {
                RemoveSnapshot(scope, fullName, mountPoint, current.Uuid, snapshotUuid);
            }
            catch (Exception error)
            {
                error.Data[typeof(Failure)] = Failure.CleanupFailed;
                throw;
            }
        }

        if (Native.mkdir(mountPoint, PrivateMode) != 0)
        {
            throw new IOException($"Cannot reserve the snapshot mount point {mountPoint}.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        try
        {
            if (Lvm.CreateSnapshot(origin, name, extents, scope.Tag) is { } problem)
            {
                // Another LV may have claimed the reserve since the preflight check.
                if (scope == Helper && Lvm.Get(origin.Group, origin.Name) is { } now
                    && now.Major == current.Major && now.Minor == current.Minor && extents > now.GroupFree / now.ExtentSize)
                {
                    throw Error(Failure.NoSpace, problem);
                }
                throw new IOException(problem);
            }

            var snapshot = ReadVolumes([fullName]).SingleOrDefault();
            snapshotUuid = snapshot?.Uuid;
            token.ThrowIfCancellationRequested();
            if (snapshot is not { IsUsableSnapshot: true } || !scope.Owns(snapshot)
                || snapshot.FullName != fullName || snapshot.OriginUuid != current.Uuid)
            {
                throw new IOException($"The new snapshot {fullName} could not be verified.");
            }

            bool VolumesStillValid()
            {
                // Include source identity to detect a changed or replaced LV and check the COW usage even while the
                // device stays active. LVM can invalidate a snapshot without removing its mount.
                var volumes = ReadVolumes([current.FullName, snapshot.FullName]);
                return volumes.Any(volume => volume.IsClassicOrigin && volume.SameDevice(current) && volume.Size == current.Size)
                    && volumes.Any(volume => scope.Owns(volume) && volume.IsUsableSnapshot
                        && volume.SameDevice(snapshot) && volume.OriginUuid == current.Uuid);
            }

            if (!VolumesStillValid())
            {
                throw new IOException($"The snapshot {fullName} became invalid before it could be mounted.");
            }

            token.ThrowIfCancellationRequested();
            string device = Native.ResolvePath(snapshot.Path);
            if (!device.StartsWith("/dev/", StringComparison.Ordinal)
                || !Native.IsBlockDevice(device, snapshot.Major, snapshot.Minor))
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

            bool SnapshotValid()
            {
                try
                {
                    return VolumesStillValid() && SnapshotMountAt(mountPoint, fileSystem, snapshot)?.MountId == mount.MountId;
                }
                catch (Exception error)
                {
                    error.Data[typeof(Failure)] = Failure.InvalidSnapshot;
                    throw;
                }
            }

            token.ThrowIfCancellationRequested();
            confirmLayout?.Invoke(mountPoint);
            token.ThrowIfCancellationRequested();
            if (!SnapshotValid())
            {
                throw Error(Failure.InvalidSnapshot, $"The snapshot {fullName} became invalid before reading.");
            }

            await ReadGuardedAsync(scope, mountPoint, SnapshotValid, Cleanup, read, token).ConfigureAwait(false);
        }
        catch (Exception captureError) when (!cleanupAttempted)
        {
            try
            {
                Cleanup();
            }
            catch (Exception cleanupError)
            {
                throw Error(Failure.CleanupFailed, $"Snapshot capture failed: {captureError.Message} Cleanup also failed: {cleanupError.Message}",
                    new AggregateException(captureError, cleanupError));
            }
            throw;
        }
    }

    private static async Task ReadGuardedAsync(SnapshotScope scope, string mountPoint, Func<bool> snapshotValid, Action cleanup,
        Func<string, Func<bool>, CancellationToken, Task> read, CancellationToken token)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        // The watchdog and the final check must agree. Latch a failure even if lvs throws.
        // The agent must release the snapshot before renaming its archive. The SSH reader
        // cannot finalize the snapshot itself, so we always finish here upon its return.
        var gate = new Lock();
        bool valid = true, finished = false;
        bool Validate(bool final)
        {
            lock (gate)
            {
                if (!valid || finished)
                {
                    return valid;
                }
                valid = false;
                valid = snapshotValid();
                if (final && valid)
                {
                    finished = true;
                    cleanup();
                }
                return valid;
            }
        }

        // Keep checking even when a reader does synchronous work before its first await.
        Task reader = Task.Run(() => read(mountPoint, () => Validate(final: true), cancellation.Token), cancellation.Token);
        using var checks = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            while (!reader.IsCompleted)
            {
                Task<bool> nextCheck = checks.WaitForNextTickAsync(cancellation.Token).AsTask();
                if (await Task.WhenAny(reader, nextCheck).ConfigureAwait(false) == reader)
                {
                    break;
                }

                await nextCheck.ConfigureAwait(false);
                if (!reader.IsCompleted && !Validate(final: false))
                {
                    throw Error(Failure.InvalidSnapshot, "The strict snapshot became invalid during reading.");
                }
            }
        }
        catch (Exception failure)
        {
            // Wait for the reader to stop and close its files before trying to unmount the source.
            try
            {
                await Task.WhenAll(cancellation.CancelAsync(), reader).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The reader stopped in response to the cancellation above.
            }
            catch (Exception readerError)
            {
                var combined = new IOException($"{failure.Message} The snapshot reader also failed: {readerError.Message}",
                    new AggregateException(failure, readerError));
                if ((FailureOf(readerError) ?? FailureOf(failure)) is { } reason)
                {
                    combined.Data[typeof(Failure)] = reason;
                }
                throw combined;
            }
            throw;
        }

        try
        {
            await reader.ConfigureAwait(false);
        }
        catch (Exception failure) when (scope == Helper && !finished && !token.IsCancellationRequested)
        {
            // A read error can be the first symptom of a full COW area, before the next
            // watchdog tick. Check the LV while it still exists, then let the caller clean up.
            if (!Validate(final: false))
            {
                failure.Data[typeof(Failure)] = Failure.InvalidSnapshot;
            }
            throw;
        }
        if (!finished)
        {
            token.ThrowIfCancellationRequested();
            if (!Validate(final: true))
            {
                throw Error(Failure.InvalidSnapshot, "The strict snapshot became invalid during reading.");
            }
        }
    }

    private static long SnapshotExtents(LogicalVolume origin, VolumeState current, string fileSystem, long limit,
        Func<MountEntry, LogicalVolume, long>? automaticExtents)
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
            throw Error(Failure.SourceChanged, $"The source {origin.FullName} is no longer mounted as {fileSystem}.");
        }

        if (limit == 0)
        {
            return automaticExtents?.Invoke(mount, available) ?? throw new IOException("An explicit snapshot size is required.");
        }

        return limit <= available.GroupFree / available.ExtentSize ? limit
            : throw Error(Failure.NoSpace, $"The volume group {available.Group} has insufficient free extents for the requested snapshot.");
    }

    private static async Task<SafeFileHandle> AcquireLockAsync(SnapshotScope scope, CancellationToken token) =>
        await TryAcquireLockAsync(scope, wait: true, token).ConfigureAwait(false)
            ?? throw new IOException("Cannot lock the strict snapshot directory.");

    private static async Task<SafeFileHandle?> TryAcquireLockAsync(SnapshotScope scope, bool wait, CancellationToken token)
    {
        using var run = Native.open("/run", Native.DirectoryPathFlags);
        if (run.IsInvalid || Native.Stat(run) is not { Uid: 0 } stat || (stat.Mode & 0x12) != 0)
        {
            throw Error(Failure.UnsafeEnvironment, "The Linux runtime directory is inaccessible or not controlled by root.");
        }

        _ = mkdirat(run, scope.DirectoryName, PrivateMode);
        var handle = Native.openat(run, scope.DirectoryName, Native.DirectoryPathFlags & ~Native.PathOnly);
        try
        {
            if (handle.IsInvalid || Native.Stat(handle) is not { Uid: 0 } directory || (directory.Mode & 0xfff) != PrivateMode)
            {
                throw Error(Failure.UnsafeEnvironment, $"The strict snapshot directory {scope.RunDirectory} is inaccessible or does not have root-only access.");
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
                if (error == 11 && !wait) // EAGAIN: another process still holds this inode.
                {
                    handle.Dispose();
                    return null;
                }
                if (error is not (4 or 11)) // EINTR, EAGAIN
                {
                    throw new IOException("Cannot lock the strict snapshot directory.", new Win32Exception(error));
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

    private static void RecoverLeftovers(SnapshotScope scope, CancellationToken token)
    {
        try
        {
            RecoverOwnedSnapshots(scope, token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            error.Data[typeof(Failure)] = Failure.CleanupFailed;
            throw;
        }
    }

    private static void RecoverOwnedSnapshots(SnapshotScope scope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var volumes = ReadVolumes([], scope);
        var snapshots = volumes.Where(scope.Owns).ToArray();
        foreach (var mount in ReadMounts().Where(entry => entry.MountPoint.StartsWith(scope.RunDirectory + "/", StringComparison.Ordinal)))
        {
            if (!snapshots.Any(volume => mount.MountPoint == Path.Combine(scope.RunDirectory, volume.Name) && IsSnapshotMount(mount, volume)))
            {
                throw new IOException($"Cannot identify the mount at {mount.MountPoint} as a strict snapshot.");
            }
        }

        foreach (var snapshot in snapshots)
        {
            token.ThrowIfCancellationRequested();
            RemoveSnapshot(scope, snapshot.FullName, Path.Combine(scope.RunDirectory, snapshot.Name), snapshot.OriginUuid, snapshot.Uuid);
        }

        foreach (string directory in Directory.EnumerateDirectories(scope.RunDirectory).Where(path => scope.IsSnapshotName(Path.GetFileName(path))))
        {
            token.ThrowIfCancellationRequested();
            if (!volumes.Exists(v => v.Name == Path.GetFileName(directory) && !scope.Owns(v)))
            {
                RemoveDirectory(directory);
            }
        }
    }

    private static void RemoveSnapshot(SnapshotScope scope, string fullName, string mountPoint, string originUuid, string? snapshotUuid)
    {
        var snapshot = ReadVolumes([], scope).SingleOrDefault(volume => volume.FullName == fullName);
        if (snapshot is not null && (!scope.Owns(snapshot) || snapshot.OriginUuid != originUuid
            || snapshotUuid is not null && snapshot.Uuid != snapshotUuid))
        {
            throw new IOException($"Refusing to remove an unrecognized or replaced strict snapshot: {fullName}.");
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
                throw new IOException($"The strict snapshot {fullName} is still mounted.");
            }
            // lvremove applies --select under its VG lock. A reused LV name is insufficient, even if
            // the replacement appeared between checking the mount table and invoking lvremove.
            RunChecked("lvremove", ["--force", "--yes", "--select",
                $"lv_uuid={snapshot.Uuid} && origin_uuid={originUuid} && lv_tags={scope.Tag}", fullName]);
            if (ReadVolumes([], scope).Any(volume => volume.FullName == fullName || volume.Uuid == snapshot.Uuid))
            {
                throw new IOException($"Cannot remove the strict snapshot {fullName}.");
            }
        }

        RemoveDirectory(mountPoint);
    }

    private static List<VolumeState> ReadVolumes(string[] names, SnapshotScope? scope = null)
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
            if (scope is not null && fields.Length >= 2 && !scope.IsSnapshotName(fields[1]))
            {
                // Recovery only needs volumes in our name space, including our snapshot if its tag was removed.
                continue;
            }

            if (fields.Length != 11 || !IsLvmName(fields[0]) || !IsLvmName(fields[1]) || !IsLvmUuid(fields[2])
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
        MountEntry? match = null;
        foreach (string line in File.ReadLines("/proc/self/mountinfo"))
        {
            var entry = MountTable.Parse(line) ?? throw new IOException("Cannot verify the Linux mount table.");
            if (entry.MountPoint.StartsWith(mountPoint + "/", StringComparison.Ordinal))
            {
                return null;
            }
            if (entry.MountPoint != mountPoint)
            {
                continue;
            }
            string[] options = line.Split(' ', 7)[5].Split(',');
            if (match is not null || entry.MountId == 0 || entry.FileSystem != fileSystem || !IsSnapshotMount(entry, volume)
                || !options.Contains("ro") || !options.Contains("noexec") || !options.Contains("nodev") || !options.Contains("nosuid"))
            {
                return null;
            }
            match = entry;
        }
        return match;
    }

    private static bool IsSameDevice(MountEntry entry, VolumeState volume) =>
        volume.Major > 0 && volume.Minor >= 0 && entry.Major == (uint)volume.Major && entry.Minor == (uint)volume.Minor;

    private static bool IsSnapshotMount(MountEntry entry, VolumeState volume) =>
        entry.Root == "/" && entry.FileSystem is "ext4" or "xfs" && IsSameDevice(entry, volume);

    private static bool IsLvmName(string name) => name.Length > 0 && !name.StartsWith('-') && name is not ("." or "..")
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '_' or '.' or '-');

    private static bool IsLvmUuid(string value) =>
        value.Length == 38 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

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
        private bool Active => Attributes.Length >= 9 && Attributes[4] == 'a' && Attributes[8] == '-' && Major > 0 && Minor >= 0;
        internal bool IsClassicOrigin => Major > 0 && Minor >= 0 && LogicalVolume.IsActiveClassicOrigin(Attributes);
        internal bool IsUsableSnapshot => Active && Percent is >= 0 and < 100;
        internal bool SameDevice(VolumeState other) =>
            FullName == other.FullName && Uuid == other.Uuid && Major == other.Major && Minor == other.Minor;
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int mkdirat(SafeFileHandle directory, string name, uint mode);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int flock(SafeFileHandle handle, int operation);
}

internal static unsafe partial class Native
{
    internal static bool IsBlockDevice(string path, int major, int minor)
    {
        // Linux statx.stx_rdev_major and stx_rdev_minor identify the block device before mount.
        byte* buffer = stackalloc byte[256];
        return statx(AtFdCwd, path, AtSymlinkNoFollow, StatxBasicStats, buffer) == 0 && (*(uint*)buffer & StatxType) != 0
            && (*(ushort*)(buffer + 28) & 0xf000) == 0x6000
            && *(uint*)(buffer + 128) == major && *(uint*)(buffer + 132) == minor;
    }
}
