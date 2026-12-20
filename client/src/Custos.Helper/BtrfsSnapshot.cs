using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Custos.Core.Remote;
using Custos.Helper;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Platform;

internal static partial class StrictLvmSnapshot
{
    // linux/btrfs.h, identical on x64 and arm64. Use stable IDs from the kernel, never
    // parse a "subvolume list" containing arbitrary filenames and newlines as root.
    private const uint GetSubvolumeInfo = 0x81f8943c;
    private const uint GetSubvolumeFlags = 0x80089419;
    private const uint GetSubvolumeReferences = 0xd000943d;
    private const uint LookupInode = 0xd0009412;
    private const uint CreateSnapshotV2 = 0x50009417;
    private const uint DestroySnapshotV2 = 0x5000943f;
    private const ulong SubvolumeRoot = 256;
    private const ulong ReadOnlySubvolume = 1UL << 1;
    private const ulong SubvolumeById = 1UL << 4;

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static unsafe partial int BtrfsIoctl(SafeFileHandle fd, nuint request, byte* data);

    private static unsafe void BtrfsCall(SafeFileHandle directory, uint request, Span<byte> arguments)
    {
        fixed (byte* pointer = arguments)
        {
            // GET_SUBVOL_INFO can return the positive btrfs_search_slot result
            // after copying a valid structure. ioctl signals an error with -1.
            if (BtrfsIoctl(directory, request, pointer) < 0)
            {
                int error = Marshal.GetLastPInvokeError();
                var failure = new IOException($"Btrfs operation 0x{request:X8} failed.", new Win32Exception(error));
                if (error is 28 or 122) // ENOSPC, EDQUOT
                {
                    failure.Data[typeof(SnapshotStatus)] = SnapshotStatus.NativeNoSpace;
                }
                throw failure;
            }
        }
    }

    private static SafeFileHandle BtrfsDirectory(string path)
    {
        var directory = Native.open(path, Native.DirectoryPathFlags & ~Native.PathOnly);
        if (directory.IsInvalid)
        {
            directory.Dispose();
            throw new IOException("Cannot open a Btrfs directory.");
        }
        return directory;
    }

    private static (ulong Id, Guid Uuid, Guid ParentUuid) SubvolumeInfo(SafeFileHandle directory)
    {
        if (Native.ChangeStamp(directory).Inode != SubvolumeRoot)
        {
            throw new IOException("Expected a complete subvolume, not a bound subtree.");
        }
        // btrfs_ioctl_get_subvol_info_args, including 64 bytes reserved by the kernel.
        Span<byte> info = stackalloc byte[504];
        info.Clear();
        BtrfsCall(directory, GetSubvolumeInfo, info);
        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(info);
        Guid uuid = new(info[296..312], bigEndian: true);
        if (id < SubvolumeRoot || uuid == Guid.Empty)
        {
            throw new IOException("A Btrfs subvolume UUID is required.");
        }
        return (id, uuid, new Guid(info[312..328], bigEndian: true));
    }

    private static void CheckBtrfs(Lease lease, SourcePolicy? policy)
    {
        using var origin = BtrfsDirectory(lease.Mount);
        var info = SubvolumeInfo(origin);
        if (info.Uuid.ToString("D") != lease.OriginUuid || Native.Stat(origin) is not { Uid: 0 } stat || (stat.Mode & 0x12) != 0)
        {
            throw new IOException("The Btrfs origin or its permissions changed.");
        }
        if (policy is null)
        {
            return;
        }

        // A Btrfs subvolume can begin anywhere along the selected path without a mountinfo entry.
        Span<byte> lookup = stackalloc byte[4096];
        foreach (string path in policy.SelectedRoots)
        {
            using var root = BtrfsDirectory(path);
            lookup.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(lookup[8..], SubvolumeRoot);
            BtrfsCall(root, LookupInode, lookup);
            if (BinaryPrimitives.ReadUInt64LittleEndian(lookup) != info.Id)
            {
                throw SourcePolicy.CoverageError(policy.Scope is not null);
            }
        }

        // Snapshotting a parent leaves empty stubs in place of its children. Resolve every
        // direct child's containing directory. EOVERFLOW (>255 references) fails closed.
        Span<byte> references = stackalloc byte[4096];
        references.Clear();
        BtrfsCall(origin, GetSubvolumeReferences, references);
        var roots = policy.RelativeRoots;
        for (int i = 0; i < references[4088]; i++)
        {
            ulong parent = BinaryPrimitives.ReadUInt64LittleEndian(references[(16 + 16 * i)..]);
            if (parent == SubvolumeRoot)
            {
                continue;
            }
            lookup.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(lookup, info.Id);
            BinaryPrimitives.WriteUInt64LittleEndian(lookup[8..], parent);
            BtrfsCall(origin, LookupInode, lookup);
            int length = lookup[16..].IndexOf((byte)0);
            if (length <= 0)
            {
                throw new IOException("Cannot resolve a nested subvolume.");
            }
            string folder = Encoding.UTF8.GetString(lookup.Slice(16, length)).Trim('/');
            if (folder.Contains('\uFFFD', StringComparison.Ordinal)
                || roots.Any(selected => folder == selected || folder.StartsWith(selected + "/", StringComparison.Ordinal)))
            {
                throw SourcePolicy.CoverageError(policy.Scope is not null);
            }
        }
    }

    private static void CreateBtrfs(Lease lease)
    {
        using var origin = BtrfsDirectory(lease.Mount);
        if (SubvolumeInfo(origin).Uuid.ToString("D") != lease.OriginUuid || Native.mkdir(lease.Container, PrivateMode) != 0)
        {
            throw new IOException("Cannot reserve a Btrfs snapshot directory.");
        }
        try
        {
            using var parent = BtrfsDirectory(lease.Container);
            // btrfs_ioctl_vol_args_v2.fd, flags and name. The kernel creates the snapshot
            // read-only in a single operation. Only the helper's private parent is writable.
            Span<byte> arguments = stackalloc byte[4096];
            arguments.Clear();
            BinaryPrimitives.WriteInt64LittleEndian(arguments, origin.DangerousGetHandle().ToInt64());
            BinaryPrimitives.WriteUInt64LittleEndian(arguments[16..], ReadOnlySubvolume);
            "snapshot"u8.CopyTo(arguments[56..]);
            BtrfsCall(parent, CreateSnapshotV2, arguments);
            GC.KeepAlive(origin);
        }
        catch
        {
            RemoveDirectory(lease.Container);
            throw;
        }
    }

    private static void CheckBtrfsPlaceholders(string view, string relative, CancellationToken token)
    {
        // A child could have been created and removed between the two origin checks.
        // A frozen Btrfs snapshot represents it by an empty directory with inode 2
        // (BTRFS_EMPTY_SUBVOL_DIR_OBJECTID), which tar would otherwise accept as complete.
        void Check(string path)
        {
            token.ThrowIfCancellationRequested();
            using var directory = BtrfsDirectory(path);
            if (Native.ChangeStamp(directory).Inode is 2 or SubvolumeRoot)
            {
                throw Error(Failure.InvalidSnapshot, "A nested subvolume was present when the snapshot was taken.");
            }
        }

        SourcePolicy.CheckDirectory(view, relative);
        string root = Path.Combine(view, relative);
        Check(root);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (string directory in Directory.EnumerateDirectories(root, "*", options))
        {
            Check(directory);
        }
    }

    private static string BtrfsIdentity(Lease lease, string path)
    {
        if (Native.Stat(lease.Container) is not { Uid: 0 } parent || (parent.Mode & 0xffff) != (0x4000 | PrivateMode)
            || ReadMounts().Any(m => m.MountPoint == lease.Container || m.MountPoint.StartsWith(lease.Container + "/", StringComparison.Ordinal)))
        {
            throw new IOException("The private Btrfs snapshot directory was replaced.");
        }
        using var directory = BtrfsDirectory(path);
        var info = SubvolumeInfo(directory);
        Span<byte> flags = stackalloc byte[8];
        BtrfsCall(directory, GetSubvolumeFlags, flags);
        if (info.ParentUuid.ToString("D") != lease.OriginUuid
            || (BinaryPrimitives.ReadUInt64LittleEndian(flags) & ReadOnlySubvolume) == 0)
        {
            throw new IOException("Expected a read-only snapshot of the approved subvolume.");
        }
        return info.Uuid.ToString("D") + ":" + info.Id.ToString(CultureInfo.InvariantCulture);
    }

    private static void DeleteBtrfs(Lease lease)
    {
        using var origin = BtrfsDirectory(lease.Mount);
        if (SubvolumeInfo(origin).Uuid.ToString("D") != lease.OriginUuid || BtrfsIdentity(lease, lease.Subvolume) != lease.SnapshotUuid
            || !ulong.TryParse(lease.SnapshotUuid.AsSpan(37), NumberStyles.None, CultureInfo.InvariantCulture, out ulong id))
        {
            throw new IOException("The Btrfs snapshot was replaced.");
        }
        // Delete the verified tree ID on this pinned filesystem, never whatever happens
        // to be at the old name after an intervening rename.
        Span<byte> arguments = stackalloc byte[4096];
        arguments.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(arguments[16..], SubvolumeById);
        BinaryPrimitives.WriteUInt64LittleEndian(arguments[56..], id);
        BtrfsCall(origin, DestroySnapshotV2, arguments);
        RemoveDirectory(lease.Container);
    }
}
