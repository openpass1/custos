using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Monitor;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Platform;

// The local receipt covers names and inode change stamps, including empty directories.
// Never send this inventory, the pickup group's numeric ID or any source path to the panel.
internal sealed record RestoreInventory(string Stamp, long RequiredBytes);

internal sealed partial class RestoreExportFiles(string directory, uint group)
{
    private const int MaxEntries = 100_000;
    private const long Reserve = 64L * 1024 * 1024;
    private const string Pickup = "/srv/custos-restores";

    internal static RestoreExportFiles? Local() => Native.IsRoot && Native.Stat(Pickup) is { Uid: 0, Mode: 0x41e8, Gid: > 0 } stat
        && Native.GroupId("custos-restore") == stat.Gid ? new RestoreExportFiles(Pickup, stat.Gid) : null;

    internal static string? LocalApproval() => Local()?.Approval();

    internal string? Approval()
    {
        try
        {
            using var folder = OpenPickup(out string revision);
            return revision;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }

    private SafeFileHandle OpenPickup(out string revision)
    {
        using var root = MonitorRestoreFiles.OpenDirectory(directory, requireProtected: true);
        var folder = Native.openat(root, ".", Native.DirectoryPathFlags & ~Native.PathOnly);
        try
        {
            if (folder.IsInvalid || Native.Stat(folder) is not { Mode: 0x41e8 } stat // directory, 0750
                || stat.Uid != Native.geteuid() || stat.Gid != group || !NoAcl(folder, "system.posix_acl_access")
                || !NoAcl(folder, "system.posix_acl_default") || FreeBytes(folder) < 0)
            {
                throw new IOException();
            }
            var stamp = Native.RestoreMetadata(folder);
            revision = WorkspaceFiles.Hash(string.Create(CultureInfo.InvariantCulture,
                $"{stamp.Mount}/{stamp.Inode}/{stamp.Seconds}/{stamp.Nanoseconds}/{group}"));
            return folder;
        }
        catch
        {
            folder.Dispose();
            throw;
        }
    }

    private static bool NoAcl(SafeFileHandle file, string name) =>
        GetAttribute(file, name, IntPtr.Zero, 0) < 0 && Marshal.GetLastPInvokeError() == 61; // ENODATA

    private static unsafe long FreeBytes(SafeFileHandle folder)
    {
        // Linux x64 and arm64 statfs. Only local filesystems supporting anonymous files.
        byte* stats = stackalloc byte[256];
        if (FileSystemStats(folder, stats) != 0
            || *(long*)stats is not (0xef53 or 0x58465342 or 0x9123683e or 0x794c7630 or 0x01021994))
        {
            throw new IOException();
        }
        long fragment = *(long*)(stats + 72);
        return checked((fragment > 0 ? fragment : *(long*)(stats + 8)) * *(long*)(stats + 32));
    }

    /// <summary>Walk only the reserved output directory. Refuse links, mount crossings, special files
    /// and changes since completion. File descriptors pin every lookup, including the file we copy.</summary>
    internal static RestoreInventory Inventory(Guid job, ZipArchive? zip = null, long maxBytes = long.MaxValue, CancellationToken token = default)
    {
        using var root = MonitorRestoreFiles.OpenDirectory(MonitorRestoreFiles.Output(job), requireProtected: true);
        if (Native.Stat(root) is not { Mode: 0x41c0 } owner || owner.Uid != Native.geteuid())
        {
            throw new IOException();
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var origin = Native.RestoreMetadata(root);
        long required = Reserve;
        int remaining = MaxEntries;
        int names = 16 * 1024 * 1024;
        int files = 0;
        byte[] buffer = zip is null ? [] : new byte[128 * 1024];
        Walk(root, "", 0);
        return files == 0 ? throw new IOException() : new RestoreInventory(Convert.ToHexStringLower(hash.GetHashAndReset()), required);

        void Walk(SafeFileHandle item, string path, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 64 || item.IsInvalid || Native.Stat(item) is not { } stat || stat.Uid != owner.Uid
                || (stat.Mode & 0x12) != 0 || (stat.Mode & 0xf000) is not (0x4000 or 0x8000))
            {
                throw new IOException();
            }
            var before = Native.RestoreMetadata(item);
            bool folder = (stat.Mode & 0xf000) == 0x4000;
            if (before.Mount != origin.Mount || (!folder && before.Links != 1))
            {
                throw new IOException();
            }
            hash.AppendData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
                $"{path}\0{stat.Mode}/{before.Inode}/{before.Seconds}/{before.Nanoseconds}/{before.Size}\0")));
            if (folder)
            {
                if (path.Length > 0)
                {
                    zip?.CreateEntry(path + "/", CompressionLevel.NoCompression);
                }
                var children = new List<string>();
                foreach (string entry in Directory.EnumerateFileSystemEntries(Descriptor(item)))
                {
                    token.ThrowIfCancellationRequested();
                    string name = Path.GetFileName(entry);
                    int length = Encoding.UTF8.GetByteCount(path) + Encoding.UTF8.GetByteCount(name) + 1;
                    if (--remaining < 0 || length > 4096 || (names -= length) < 0 || name is "" or "." or ".."
                        || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(['\\', ':', '\ufffd']) >= 0 || name.Any(char.IsControl))
                    {
                        throw new IOException();
                    }
                    required = checked(required + 256 + length * 2);
                    children.Add(name);
                }
                children.Sort(StringComparer.Ordinal);
                foreach (string name in children)
                {
                    using var child = Native.openat(item, name, Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
                    Walk(child, path.Length == 0 ? name : path + "/" + name, depth + 1);
                }
            }
            else
            {
                files++;
                required = checked(required + before.Size);
                if (required > maxBytes)
                {
                    throw new IOException();
                }
                if (zip is not null)
                {
                    using var input = Native.OpenRegularFile(item, 4096);
                    using var output = zip.CreateEntry(path, CompressionLevel.NoCompression).Open();
                    for (long left = before.Size; left > 0;)
                    {
                        token.ThrowIfCancellationRequested();
                        int count = input.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                        if (count == 0)
                        {
                            throw new EndOfStreamException();
                        }
                        output.Write(buffer, 0, count);
                        left -= count;
                    }
                }
            }
            if (Native.RestoreMetadata(item) != before)
            {
                throw new IOException();
            }
        }
    }

    internal async Task<MonitorRestoreExport> PublishAsync(Guid job, RestoreInventory expected, string approval,
        Func<CancellationToken, Task<bool>> confirm, Func<bool> current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var folder = OpenPickup(out string revision);
        if (approval != revision || !current())
        {
            throw new UnauthorizedAccessException();
        }
        if (FreeBytes(folder) < expected.RequiredBytes)
        {
            throw new InsufficientExportSpaceException();
        }

        // O_TMPFILE | O_RDWR. Until linkat succeeds there is no name, even on a crash.
        int flags = (Native.DirectoryPathFlags & ~Native.PathOnly) | 0x400000 | 2;
        using var file = CreateAnonymous(folder, ".", flags, 0x180);
        if (file.IsInvalid || !NoAcl(file, "system.posix_acl_access"))
        {
            throw new IOException();
        }
        using var output = new FileStream(file, FileAccess.ReadWrite);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            if (Inventory(job, zip, expected.RequiredBytes, token) != expected)
            {
                throw new IOException();
            }
        }
        output.Flush(flushToDisk: true);
        output.Position = 0;
        string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(output, token).ConfigureAwait(false));
        var receipt = new MonitorRestoreExport(job.ToString("D"), output.Length, digest);
        if (Inventory(job, token: token) != expected || FreeBytes(folder) < Reserve
            || ChangeGroup(file, uint.MaxValue, group) != 0 || ChangeMode(file, 0x1a0) != 0 // 0640
            || Native.Stat(file) is not { Mode: 0x81a0 } stat || stat.Gid != group || stat.Uid != Native.geteuid()
            || !NoAcl(file, "system.posix_acl_access"))
        {
            throw new IOException();
        }
        if (!current() || !await confirm(token).ConfigureAwait(false) || Approval() != approval || !current())
        {
            throw new UnauthorizedAccessException();
        }
        token.ThrowIfCancellationRequested();
        // Follow only our own kernel descriptor. linkat never replaces an existing name, including a symlink.
        if (Publish(-100, Descriptor(file), folder, receipt.JobId + ".zip", 0x400 /* AT_SYMLINK_FOLLOW */) != 0)
        {
            throw new IOException();
        }
        return receipt;
    }

    private static string Descriptor(SafeFileHandle file) =>
        string.Create(CultureInfo.InvariantCulture, $"/proc/self/fd/{file.DangerousGetHandle()}");

    [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle CreateAnonymous(SafeFileHandle directory, string name, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "fstatfs")]
    private static unsafe partial int FileSystemStats(SafeFileHandle handle, byte* stats);

    [LibraryImport("libc", EntryPoint = "fgetxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint GetAttribute(SafeFileHandle handle, string name, IntPtr value, nuint size);

    [LibraryImport("libc", EntryPoint = "fchown")]
    private static partial int ChangeGroup(SafeFileHandle file, uint owner, uint group);

    [LibraryImport("libc", EntryPoint = "fchmod")]
    private static partial int ChangeMode(SafeFileHandle file, uint mode);

    [LibraryImport("libc", EntryPoint = "linkat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Publish(int source, string path, SafeFileHandle directory, string name, int flags);
}

internal sealed class InsufficientExportSpaceException : IOException;

internal static unsafe partial class Native
{
    internal static (ulong Inode, long Seconds, uint Nanoseconds, long Size, uint Links, ulong Mount) RestoreMetadata(SafeFileHandle file)
    {
        // stx_nlink, stx_ino, stx_size, stx_ctime and stx_mnt_id. Reject a kernel that cannot identify mounts.
        const uint needed = 0x4 | 0x100 | 0x200 | 0x80 | 0x1000;
        byte* data = stackalloc byte[256];
        if (statx((int)file.DangerousGetHandle(), "", AtEmptyPath, needed, data) != 0 || (*(uint*)data & needed) != needed)
        {
            throw new IOException();
        }
        return (*(ulong*)(data + 32), *(long*)(data + 96), *(uint*)(data + 104),
            *(long*)(data + 40), *(uint*)(data + 16), *(ulong*)(data + 144));
    }
}
