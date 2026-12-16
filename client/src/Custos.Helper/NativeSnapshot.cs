using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Remote;
using Custos.Helper;

namespace Custos.Service.Platform;

// This part is compiled into the standalone helper only. Reuse the same root-only flock,
// watchdog, cancellation and release-before-receipt ordering as the LVM reader.
internal static partial class StrictLvmSnapshot
{
    private const string LeaseDirectory = "/var/lib/custos-helper-snapshots";
    private const string ViewOptions = "ro,nosuid,nodev,noexec";

    private sealed record Lease(string Id, string FileSystem, string Mount, string OriginName, string OriginUuid, string SnapshotUuid)
    {
        internal string PathOnDisk => Path.Combine(LeaseDirectory, Id + ".json");
        internal string Name => "custos-helper-native-" + Id;
        internal string View => Path.Combine(Helper.RunDirectory, Name);
        internal string Container => Path.Combine(Mount, "." + Name);
        internal string Subvolume => Path.Combine(Container, "snapshot");
        internal string DatasetSnapshot => OriginName + "@" + Name;
    }

    internal static async Task RecoverAllHelperAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Native.IsRoot)
        {
            throw Error(Failure.UnsafeEnvironment, "Snapshot recovery requires root.");
        }

        using var runLock = await TryAcquireLockAsync(Helper, wait: false, token).ConfigureAwait(false);
        if (runLock is null)
        {
            return;
        }

        try
        {
            if (Lvm.Installed)
            {
                RecoverLeftovers(Helper, token);
            }
        }
        finally
        {
            RecoverNative(token);
        }
    }

    internal static async Task ReadNativeAsync(SourcePolicy policy, MountEntry source,
        Func<string, CancellationToken, Task> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Native.IsRoot || !policy.ValidOrigin() || policy.FileSystem is not ("btrfs" or "zfs"))
        {
            throw Error(Failure.Policy, "A native snapshot requires a pinned origin.");
        }

        using var runLock = await AcquireLockAsync(Helper, token).ConfigureAwait(false);
        CheckLeaseDirectory(create: true);
        RecoverNative(token);
        var lease = new Lease(Guid.NewGuid().ToString("N"), policy.FileSystem, policy.Mount,
            policy.FileSystem == "zfs" ? source.Source : source.Root, policy.OriginUuid, "");
        CheckOrigin(lease, policy, source);
        token.ThrowIfCancellationRequested();

        // A crash before we record the allocated GUID leaves an incomplete lease. Recovery
        // must never infer ownership from a name alone, even for an apparently random name.
        SaveLease(lease);
        bool created = false, reserved = false, cleanupAttempted = false;
        MountEntry? mounted = null;
        void Cleanup()
        {
            cleanupAttempted = true;
            try
            {
                if (created)
                {
                    ReleaseNative(lease, mounted, reserved);
                }
                else if (lease.FileSystem == "zfs")
                {
                    ConfirmZfsAbsent(lease);
                }
                else if (Native.InspectMode(lease.Container, out int error) is not null || error != 2)
                {
                    throw new IOException("The Btrfs creation result is uncertain.");
                }
                File.Delete(lease.PathOnDisk);
            }
            catch (Exception failure)
            {
                throw Error(Failure.CleanupFailed, "Could not release the native snapshot.", failure);
            }
        }

        try
        {
            if (lease.FileSystem == "btrfs")
            {
                CreateBtrfs(lease);
            }
            else
            {
                CreateZfs(lease);
            }
            created = true;
            lease = lease with { SnapshotUuid = SnapshotIdentity(lease) };
            SaveLease(lease);
            token.ThrowIfCancellationRequested();
            if (Native.mkdir(lease.View, PrivateMode) != 0)
            {
                throw new IOException("Cannot reserve a native snapshot mount point.");
            }
            reserved = true;
            if (lease.FileSystem == "btrfs")
            {
                RunChecked("mount", ["--bind", "--", lease.Subvolume, lease.View]);
                mounted = NativeMount(lease, secure: false);
                RunChecked("mount", ["--make-private", lease.View]);
                RunChecked("mount", ["-o", "remount,bind," + ViewOptions, "--", lease.View]);
            }
            else
            {
                RunChecked("mount", ["-t", "zfs", "-o", ViewOptions, "--", lease.DatasetSnapshot, lease.View]);
                mounted = NativeMount(lease, secure: false);
            }

            bool Valid()
            {
                CheckOrigin(lease, policy, source);
                try
                {
                    return mounted == NativeMount(lease, secure: true) && SnapshotIdentity(lease) == lease.SnapshotUuid;
                }
                catch (Exception error)
                {
                    throw Error(Failure.InvalidSnapshot, "Cannot verify the native snapshot.", error);
                }
            }

            token.ThrowIfCancellationRequested();
            if (!Valid())
            {
                throw Error(Failure.InvalidSnapshot, "The native snapshot changed before reading.");
            }
            if (lease.FileSystem == "btrfs")
            {
                foreach (string root in policy.RelativeRoots)
                {
                    CheckBtrfsPlaceholders(lease.View, root, token);
                }
            }
            await ReadGuardedAsync(Helper, lease.View, Valid, Cleanup, (root, _, cancellation) => read(root, cancellation),
                token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error) when (!cleanupAttempted)
        {
            try
            {
                Cleanup();
            }
            catch (Exception cleanup)
            {
                throw Error(Failure.CleanupFailed, "The native capture and its cleanup both failed.",
                    new AggregateException(error, cleanup));
            }
            throw;
        }
    }

    private static void CheckOrigin(Lease lease, SourcePolicy? policy = null, MountEntry? source = null)
    {
        try
        {
            SourcePolicy.CheckDirectory("/", lease.Mount[1..]);
            var mount = ReadMounts().Single(entry => entry.MountPoint == lease.Mount);
            if (mount.MountId == 0 || mount.FileSystem != lease.FileSystem || source is not null && mount != source
                || policy is not null && policy.CheckLive() != mount)
            {
                throw new IOException("The source mount changed.");
            }
            if (lease.FileSystem == "btrfs" && lease.OriginName == mount.Root)
            {
                CheckBtrfs(lease, policy);
            }
            else if (lease.FileSystem == "zfs" && mount.Root == "/" && lease.OriginName == mount.Source)
            {
                CheckZfs(lease, policy);
            }
            else
            {
                throw new IOException("The mounted origin does not match the approved origin.");
            }
        }
        catch (Exception error) when (error.Data[typeof(SnapshotStatus)] is not SnapshotStatus.MixedVolumes)
        {
            throw Error(Failure.SourceChanged, "Cannot verify the native origin.", error);
        }
    }

    private static string SnapshotIdentity(Lease lease) => lease.FileSystem == "btrfs"
        ? BtrfsIdentity(lease, lease.Subvolume) : ZfsIdentity(lease);

    private static MountEntry NativeMount(Lease lease, bool secure)
    {
        MountEntry? found = null;
        foreach (string line in File.ReadLines("/proc/self/mountinfo"))
        {
            var mount = MountTable.Parse(line) ?? throw new IOException("Invalid mount information.");
            if (mount.MountPoint.StartsWith(lease.View + "/", StringComparison.Ordinal))
            {
                throw new IOException("Unexpected mount inside a snapshot.");
            }
            if (mount.MountPoint != lease.View)
            {
                continue;
            }
            string[] options = line.Split(' ', 7)[5].Split(',');
            if (found is not null || mount.MountId == 0 || mount.FileSystem != lease.FileSystem
                || lease.FileSystem == "zfs" && (mount.Source != lease.DatasetSnapshot || mount.Root != "/")
                || lease.FileSystem == "btrfs" && BtrfsIdentity(lease, lease.View) != lease.SnapshotUuid
                || secure && !ViewOptions.Split(',').All(options.Contains))
            {
                throw new IOException("Unexpected native snapshot mount.");
            }
            found = mount;
        }
        return found ?? throw new IOException("Snapshot is not mounted.");
    }

    private static void ReleaseNative(Lease lease, MountEntry? mounted, bool reserved = true)
    {
        CheckOrigin(lease);
        if (lease.SnapshotUuid.Length == 0 || SnapshotIdentity(lease) != lease.SnapshotUuid)
        {
            throw new IOException("Refusing to release an unrecognized snapshot.");
        }
        if (mounted is not null && ReadMounts().Any(entry => entry.MountPoint == lease.View))
        {
            if (NativeMount(lease, secure: false) != mounted)
            {
                throw new IOException("The snapshot mount was replaced.");
            }
            RunChecked("umount", ["--", lease.View]);
        }

        // A new timer namespace must not unmount anything it did not mount itself.
        string subvolumeRoot = Path.Combine(lease.OriginName, "." + lease.Name, "snapshot");
        if (ReadMounts().Any(entry => entry.MountPoint == lease.View
            || entry.MountPoint.StartsWith(lease.View + "/", StringComparison.Ordinal)
            || lease.FileSystem == "btrfs" && entry.FileSystem == "btrfs"
                && (entry.Root == subvolumeRoot || entry.Root.StartsWith(subvolumeRoot + "/", StringComparison.Ordinal))
            || lease.FileSystem == "zfs" && entry.Source == lease.DatasetSnapshot))
        {
            throw new IOException("The snapshot still has a mount.");
        }
        if (reserved)
        {
            RemoveDirectory(lease.View);
        }
        if (lease.FileSystem == "btrfs")
        {
            DeleteBtrfs(lease);
        }
        else
        {
            DeleteZfs(lease);
        }
    }

    private static bool CheckLeaseDirectory(bool create)
    {
        if (!create && Native.InspectMode(LeaseDirectory, out int error) is null && error == 2)
        {
            return false;
        }
        foreach (string parent in new[] { "/", "/var", "/var/lib" })
        {
            if (Native.Stat(parent) is not { Uid: 0 } stat || (stat.Mode & 0xf012) != 0x4000)
            {
                throw Error(Failure.UnsafeEnvironment, "Unsafe snapshot state directory.");
            }
        }
        if (create && Native.mkdir(LeaseDirectory, PrivateMode) != 0 && Marshal.GetLastPInvokeError() != 17)
        {
            throw Error(Failure.UnsafeEnvironment, "Cannot create the snapshot state directory.");
        }
        if (Native.Stat(LeaseDirectory) is not { Uid: 0 } directory || (directory.Mode & 0xffff) != (0x4000 | PrivateMode))
        {
            throw Error(Failure.UnsafeEnvironment, "Untrusted snapshot state directory.");
        }
        return true;
    }

    private static void SaveLease(Lease lease)
    {
        string temporary = lease.PathOnDisk + ".new";
        using (var file = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            JsonSerializer.Serialize(file, lease);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, lease.PathOnDisk, overwrite: lease.SnapshotUuid.Length != 0);
    }

    private static readonly JsonSerializerOptions LeaseOptions = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private static void RecoverNative(CancellationToken token)
    {
        if (!CheckLeaseDirectory(create: false))
        {
            return;
        }
        List<Exception>? failed = null;
        foreach (string path in Directory.EnumerateFiles(LeaseDirectory, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var handle = Native.open(path, Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
                if (handle.IsInvalid || Native.Stat(handle) is not { Uid: 0 } stat || (stat.Mode & 0xffff) != 0x8180)
                {
                    throw new IOException("Untrusted snapshot state file.");
                }
                using var file = Native.OpenRegularFile(handle, 4096);
                if (file.Length is <= 0 or > 32768 || JsonSerializer.Deserialize<Lease>(file, LeaseOptions) is not { } lease
                    || lease.Id.Length != 32 || !Guid.TryParseExact(lease.Id, "N", out _) || path != lease.PathOnDisk
                    || !Path.IsPathFullyQualified(lease.Mount) || Path.GetFullPath(lease.Mount) != lease.Mount
                    || lease.FileSystem is not ("btrfs" or "zfs") || string.IsNullOrEmpty(lease.SnapshotUuid))
                {
                    throw new IOException("Incomplete native snapshot state.");
                }
                ReleaseNative(lease, null);
                File.Delete(path);
            }
            catch (Exception failure) when (failure is IOException or JsonException or UnauthorizedAccessException
                or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                (failed ??= []).Add(failure);
            }
        }
        if (failed is not null)
        {
            throw Error(Failure.CleanupFailed, "Could not recover every native snapshot.", new AggregateException(failed));
        }
    }
}
