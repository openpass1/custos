using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Monitor;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Platform;

/// <summary>
/// A panel operation can only see the children of an explicitly granted local folder.
/// Hold each component by descriptor, including the directory used for the anonymous write.
/// </summary>
internal static partial class WorkspaceFiles
{
    private static readonly string[] Protected = ["/boot", "/dev", "/etc", "/proc", "/root", "/run", "/sys",
        "/opt/custos", "/var/lib/custos", "/var/log/custos", CustosInfo.DataDirectory, CustosInfo.LogsDirectory];
    private const int ListLimit = 32 * 1024;

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static WorkspaceGrant? CreateGrant(string url, string? fingerprint, List<string>? roots, bool helper, bool editable,
        bool database = false, bool cloud = false)
    {
        if (roots is not { Count: <= 8 } || (roots.Count == 0 ? helper || database || cloud : !editable) || fingerprint is not { Length: 16 }
            || !fingerprint.All(Uri.IsHexDigit) || !Uri.TryCreate(url, UriKind.Absolute, out var panel)
            || panel.Scheme != Uri.UriSchemeHttps || panel.UserInfo.Length != 0)
        {
            return null;
        }

        try
        {
            var mounts = MountTable.Read();
            var anchors = new List<WorkspaceAnchor>();
            foreach (string path in roots)
            {
                if (!ValidPath(path) || anchors.Any(a => Below(path, a.Path) || Below(a.Path, path)))
                {
                    return null;
                }
                using var handle = Pin(mounts, path, path, null, out string identity);
                anchors.Add(new WorkspaceAnchor(path, identity));
            }

            anchors.Sort((x, y) => string.CompareOrdinal(x.Path, y.Path));
            return new WorkspaceGrant(Guid.NewGuid().ToString("N"), url, fingerprint, helper, anchors, Revoked: anchors.Count == 0,
                Database: database, Cloud: cloud);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool Below(string path, string root) => path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    internal static bool ValidPath(string? path) => ValidPath(path, application: false);

    private static bool ValidPath(string? path, bool application) => path is { Length: > 1 and <= 1024 } && path[0] == '/' && !path.EndsWith('/')
        && !path.Contains("//", StringComparison.Ordinal) && !path.Contains('\\') && !path.Contains('\ufffd')
        && !path.EnumerateRunes().Any(r => r == Rune.ReplacementChar || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format)
        && Encoding.UTF8.GetByteCount(path) <= 1024 && path.Count(c => c == '/') <= 64
        && !path.Split('/').Any(s => s is "." or ".." || s.Trim() != s || Encoding.UTF8.GetByteCount(s) > 255)
        && !Protected.Any(p => Below(path, p) && !(application && p == "/etc" && Below(path, "/etc/dovecot")));

    internal static string? VolumeId(WorkspaceGrant grant, string path) => VolumeId(grant.Roots, path, application: false);

    private static string? VolumeId(List<WorkspaceAnchor> roots, string path, bool application)
    {
        if (!ValidPath(path, application) || roots.Find(a => Below(path, a.Path)) is not { } anchor)
        {
            return null;
        }

        try
        {
            using var handle = Pin(MountTable.Read(), path, anchor.Path, anchor.Identity, out string identity, application);
            return identity;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static CommandOutcome Execute(WorkspaceGrant grant, string revision, string kind, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var mounts = MountTable.Read();
            if (path.Length == 0 && kind == CommandKinds.WorkspaceList)
            {
                return ListRoots(grant, revision, mounts);
            }
            if (!ValidPath(path) || grant.Roots.Find(a => Below(path, a.Path)) is not { } anchor)
            {
                return CommandOutcome.WorkspaceError("unsafe_path");
            }

            using var directory = Pin(mounts, path, anchor.Path, anchor.Identity, out string identity);
            CommandOutcome outcome = kind switch
            {
                CommandKinds.WorkspaceList => ListChildren(directory, mounts, revision, path, token),
                CommandKinds.WorkspaceCheck => Probe(directory, revision, path, identity),
                _ => CommandOutcome.WorkspaceError("bad_request"),
            };
            return VolumeId(grant, path) == identity ? outcome : CommandOutcome.WorkspaceError("unavailable", CommandStatuses.Failed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandOutcome.WorkspaceError("unavailable", CommandStatuses.Failed);
        }
    }

    private static CommandOutcome ListRoots(WorkspaceGrant grant, string revision, MountTable mounts)
    {
        var entries = new List<WorkspaceEntry>();
        foreach (var anchor in grant.Roots)
        {
            using var folder = Pin(mounts, anchor.Path, anchor.Path, anchor.Identity, out _);
            entries.Add(new WorkspaceEntry(Path.GetFileName(anchor.Path), anchor.Path));
        }
        return Listing(entries, revision, false);
    }

    private static CommandOutcome ListChildren(SafeFileHandle folder, MountTable mounts, string revision, string path, CancellationToken token)
    {
        var mount = mounts.Of(path) ?? throw new IOException();
        var entries = new List<WorkspaceEntry>();
        int budget = ListLimit - 256;
        int scanned = 0;
        bool truncated = false;
        // Bound all entries, including files and skipped names. Only open a candidate as a directory, never as data.
        foreach (string item in Directory.EnumerateFileSystemEntries(Descriptor(folder, "fd")))
        {
            token.ThrowIfCancellationRequested();
            if (++scanned > 2048)
            {
                truncated = true;
                break;
            }
            string name = Path.GetFileName(item);
            string child = Path.Combine(path, name);
            if (!ValidPath(child) || mounts.Of(child)?.MountId != mount.MountId)
            {
                continue;
            }

            using var handle = Native.openat(folder, name, Native.DirectoryPathFlags);
            if (handle.IsInvalid || !Trusted(handle, mount, false))
            {
                continue;
            }

            var entry = new WorkspaceEntry(name, child);
            budget -= JsonSerializer.SerializeToUtf8Bytes(entry, MonitorJsonContext.Default.WorkspaceEntry).Length + 1;
            if (entries.Count == 100 || budget < 0)
            {
                truncated = true;
                break;
            }
            entries.Add(entry);
        }
        return Listing(entries, revision, truncated);
    }

    private static CommandOutcome Listing(List<WorkspaceEntry> entries, string revision, bool truncated)
    {
        entries.Sort((x, y) => string.CompareOrdinal(x.Path, y.Path));
        var result = new WorkspaceResult { Revision = revision, Entries = entries, Truncated = truncated };
        return JsonSerializer.SerializeToUtf8Bytes(result, MonitorJsonContext.Default.WorkspaceResult).Length <= ListLimit
            ? CommandOutcome.Done() with { Workspace = result }
            : CommandOutcome.WorkspaceError("unavailable", CommandStatuses.Failed);
    }

    private static SafeFileHandle Pin(MountTable mounts, string path, string root, string? expected, out string identity,
        bool application = false)
    {
        identity = string.Empty;
        if (!(application ? ValidApplicationRoot(root) && ValidPath(path, application: true) : ValidPath(path) && ValidPath(root))
            || !Below(path, root) || mounts.Of(root) is not { } origin)
        {
            throw new IOException();
        }

        SafeFileHandle? handle = Native.open("/", Native.DirectoryPathFlags);
        try
        {
            string current = "/";
            foreach (string name in path[1..].Split('/'))
            {
                current = Path.Combine(current, name);
                if (mounts.Of(current) is not { } mount
                    || mount.FileSystem is not ("ext2" or "ext3" or "ext4" or "xfs" or "btrfs" or "zfs" or "f2fs" or "overlay")
                    || (Below(current, root) && mount.MountId != origin.MountId))
                {
                    throw new IOException();
                }

                var next = Native.openat(handle, name, Native.DirectoryPathFlags);
                handle.Dispose();
                handle = next;
                if (handle.IsInvalid || !Trusted(handle, mount, !Below(current, root),
                    applicationChild: application && current != root && Below(current, root)))
                {
                    throw new IOException();
                }
                if (current == root || current == path)
                {
                    identity = Identity(handle, mount, current);
                    if (application)
                    {
                        identity = ApplicationIdentity(handle, identity);
                    }
                    if (current == root && expected is not null && identity != expected)
                    {
                        throw new IOException();
                    }
                }
            }

            var result = handle;
            handle = null;
            return result;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static string Descriptor(SafeFileHandle folder, string category) =>
        string.Create(CultureInfo.InvariantCulture, $"/proc/self/{category}/{folder.DangerousGetHandle()}");

    private static bool Trusted(SafeFileHandle handle, MountEntry mount, bool ancestor, bool applicationChild = false)
    {
        // A non-writable or sticky root-owned ancestor (e.g. /tmp) cannot be used to replace a granted folder.
        string? row = File.ReadLines(Descriptor(handle, "fdinfo")).FirstOrDefault(s => s.StartsWith("mnt_id:", StringComparison.Ordinal));
        if (row is null || !uint.TryParse(row.AsSpan(7), CultureInfo.InvariantCulture, out uint id)
            || id != mount.MountId || Native.Stat(handle) is not { } stat)
        {
            return false;
        }
        // In a rootless mount namespace the filesystem owner can be mapped to a different
        // uid. This exception is limited to ancestors, and never applies to a root service.
        bool trustedOwner = stat.Uid == 0 || (!Native.IsRoot && ancestor && stat.Uid == Native.Stat("/")?.Uid);
        // A web service may own a site *below* a pinned, admin-owned discovery root.
        // This exception is read-only and never covers a storage folder or a write probe.
        return (trustedOwner || stat.Uid == Native.geteuid() || applicationChild)
            && ((stat.Mode & 0x12) == 0 || (ancestor && trustedOwner && (stat.Mode & 0x200) != 0));
    }

    private static unsafe string Identity(SafeFileHandle folder, MountEntry mount, string path)
    {
        // struct statfs on x64 and arm64: f_fsid at byte 56. Unlike a mount id this survives reboot.
        byte* stats = stackalloc byte[256];
        if (fstatfs(folder, stats) != 0)
        {
            throw new IOException();
        }
        return Hash(string.Create(CultureInfo.InvariantCulture,
            $"{path}\0{mount.FileSystem}\0{mount.Source}\0{mount.MountPoint}\0{mount.Root}\0{*(ulong*)(stats + 56)}\0{Native.ChangeStamp(folder).Inode}"));
    }

    private static unsafe CommandOutcome Probe(SafeFileHandle directory, string revision, string path, string identity)
    {
        try
        {
            // O_TMPFILE | O_RDWR: create an unnamed inode in the authorized directory. There
            // is never a user-controlled filename to overwrite or clean up, even on a crash.
            int flags = (Native.DirectoryPathFlags & ~Native.PathOnly) | 0x400000 | 2;
            using var scratch = CreateAnonymous(directory, ".", flags, 0x180);
            if (!scratch.IsInvalid)
            {
                RandomAccess.Write(scratch, [0x43], 0);
                RandomAccess.FlushToDisk(scratch);
                Span<byte> data = stackalloc byte[1];
                byte* stats = stackalloc byte[256];
                if (RandomAccess.Read(scratch, data, 0) == 1 && data[0] == 0x43 && fstatfs(directory, stats) == 0)
                {
                    long fragment = *(long*)(stats + 72); // f_frsize, falling back to f_bsize.
                    long free = checked((fragment > 0 ? fragment : *(long*)(stats + 8)) * *(long*)(stats + 32));
                    if (free >= 0)
                    {
                        return CommandOutcome.Done() with
                        {
                            Workspace = new WorkspaceResult { Revision = revision, Path = path, Volume = identity, FreeBytes = free },
                        };
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            // Fail closed on an unsupported probe, read-only media, no free space or write error.
        }
        return CommandOutcome.WorkspaceError("not_writable", CommandStatuses.Failed);
    }

    [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle CreateAnonymous(SafeFileHandle directory, string name, int flags, uint mode);

    [LibraryImport("libc")]
    private static unsafe partial int fstatfs(SafeFileHandle handle, byte* stats);
}
