using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using Custos.Service.Platform;
using Microsoft.Win32.SafeHandles;

namespace Custos.Linux.Analysis;

/// <summary>One bounded, read-only view of local configuration files. Never follow a link, including in the root.</summary>
internal sealed partial class AppFiles(string root, MountTable? mounts, CancellationToken token)
{
    internal AppFiles(string root, CancellationToken token) : this(root, LinuxInventory.ReadMountTable(token), token) { }

    private const int FileLimit = 256 * 1024;
    private const int MatchLimit = 128;
    private const uint Regular = 0x8000;
    private const uint Folder = 0x4000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly MountTable? _mounts = mounts;
    private readonly string _prefix = root.TrimEnd('/') + "/";
    private int _remaining = 1024 * 1024;
    private int _entriesLeft = 1024;
    private int _operationsLeft = 512;

    public bool Incomplete { get; private set; }

    internal AppFiles At(string directory) => new(directory, _mounts, token);

    // Probe a fixed marker without opening its contents. Use the same component and
    // mount checks as Read/Glob, including for the final component of a scope.
    internal bool HasFile(string path) => HasKind(path, Regular);
    internal bool HasDirectory(string path) => HasKind(path, Folder);

    private bool HasKind(string path, uint expected)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            Validate(path, pattern: false, allowRoot: expected == Folder);
            using var parent = OpenDirectory(Path.GetDirectoryName(path)!);
            if (parent is null)
            {
                return false;
            }
            using var entry = Pin(parent, path, out uint kind);
            return entry is not null && kind == expected;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Incomplete = true;
            return false;
        }
    }

    public string? Read(string absolutePath) => Read(absolutePath, tracked: false, out _);

    internal string? Read(string absolutePath, bool tracked, out (ulong Inode, long Seconds, uint Nanoseconds) stamp)
    {
        stamp = default;
        token.ThrowIfCancellationRequested();
        try
        {
            Validate(absolutePath, pattern: false);
            using var parent = OpenDirectory(Path.GetDirectoryName(absolutePath)!);
            if (parent is null)
            {
                return null;
            }

            using var file = Pin(parent, absolutePath, out uint kind);
            if (file is null)
            {
                return null;
            }

            if (kind != Regular)
            {
                throw new IOException();
            }

            if (tracked)
            {
                stamp = Native.ChangeStamp(file);
            }
            using var stream = Native.OpenRegularFile(file, 4096);
            long size = stream.Length;
            if (size > FileLimit || size > _remaining)
            {
                throw new IOException();
            }

            _remaining -= (int)size;
            byte[] data = new byte[size];
            stream.ReadExactly(data);
            token.ThrowIfCancellationRequested();
            if (stream.ReadByte() != -1 || tracked && Native.ChangeStamp(file) != stamp)
            {
                throw new IOException(); // File grew. Never parse only the prefix.
            }

            return Utf8.GetString(!tracked && data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? data.AsSpan(3) : data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Incomplete = true;
            return null;
        }
    }

    /// <summary>Match only the last component. Return absolute names of regular files and directories.</summary>
    public string[] Glob(string absolutePattern) => Glob(absolutePattern, directoriesOnly: false);

    internal string[] ChildDirectories() => Glob(Path.Combine(root, "*"), directoriesOnly: true);

    private string[] Glob(string absolutePattern, bool directoriesOnly)
    {
        token.ThrowIfCancellationRequested();
        var matches = new List<string>();
        try
        {
            Validate(absolutePattern, pattern: true);
            string directory = Path.GetDirectoryName(absolutePattern)!;
            string pattern = Path.GetFileName(absolutePattern);
            using var parent = OpenDirectory(directory);
            if (parent is null)
            {
                // A missing site search root differs from a valid, empty site directory.
                Incomplete |= directory == root;
                return [];
            }

            foreach (string name in Names(parent, pattern))
            {
                token.ThrowIfCancellationRequested();
                string path = Path.Combine(directory, name);
                try
                {
                    if (name.Any(char.IsControl) || Utf8.GetByteCount(path) >= 4096)
                    {
                        throw new IOException();
                    }

                    using var child = Pin(parent, path, out uint kind);
                    if (child is not null && (!directoriesOnly || kind == Folder))
                    {
                        matches.Add(path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Incomplete = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Incomplete = true;
        }

        return [.. matches];
    }

    private SortedSet<string> Names(SafeFileHandle parent, string pattern)
    {
        // Directory.EnumerateFileSystemEntries may stat a link target to decide whether it is a directory.
        // Read only dirent names and inspect matches relative to the already pinned parent.
        bool classes = pattern.Contains('[', StringComparison.Ordinal);
        // libc can backtrack on chains of stars. Use the managed matcher for ordinary wildcards
        // and keep bracket expressions to simple patterns such as [0-9][0-9]-*.conf.
        if (classes && pattern.Count(c => c == '*') > 2)
        {
            throw new IOException();
        }

        var entries = opendir(Descriptor(parent, "fd"));
        if (entries == 0)
        {
            throw new IOException();
        }

        try
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            while (NextName(entries) is { } name)
            {
                token.ThrowIfCancellationRequested();
                if (name is "." or "..")
                {
                    continue;
                }

                if (--_entriesLeft < 0)
                {
                    Incomplete = true;
                    break;
                }

                // POSIX glob patterns, including [0-9] and the leading-dot rule. No path expansion.
                bool match = classes ? fnmatch(pattern, name, 4 /* FNM_PERIOD */) == 0
                    : (!name.StartsWith('.') || pattern.StartsWith('.')) && FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: false);
                if (match && names.Add(name) && names.Count > MatchLimit)
                {
                    names.Remove(names.Max!);
                    Incomplete = true;
                }
            }

            return names;
        }
        finally
        {
            _ = closedir(entries);
        }
    }

    private void Validate(string path, bool pattern, bool allowRoot = false)
    {
        if (--_operationsLeft < 0 || !root.StartsWith('/') || root.Contains("//", StringComparison.Ordinal)
            || (!(allowRoot && path == root) && !path.StartsWith(_prefix, StringComparison.Ordinal)) || Utf8.GetByteCount(Path.GetFileName(path)) > 255
            || path.Length >= 4096 || path.EndsWith('/') || path.Any(char.IsControl) || Utf8.GetByteCount(path) >= 4096
            || path.Contains("//", StringComparison.Ordinal) || path.Count(c => c == '/') > 64
            || path.Split('/').Any(piece => piece is "." or "..")
            || (pattern && Path.GetDirectoryName(path).AsSpan().ContainsAny('*', '?', '[')))
        {
            throw new IOException();
        }
    }

    private SafeFileHandle? OpenDirectory(string directory)
    {
        var current = Pin(null, "/", out _);
        try
        {
            string path = "/";
            foreach (string part in directory.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                token.ThrowIfCancellationRequested();
                if (current is null)
                {
                    return null;
                }
                path = Path.Combine(path, part);
                var next = Pin(current, path, out uint kind);
                current.Dispose();
                current = next;
                if (kind != Folder)
                {
                    return null; // Missing directory, or e.g. a plain file among candidate site directories.
                }
            }

            var result = current;
            current = null;
            return result;
        }
        finally
        {
            current?.Dispose();
        }
    }

    private SafeFileHandle? Pin(SafeFileHandle? parent, string path, out uint kind, bool allowLinkMetadata = false)
    {
        kind = 0;
        // Check the mount before lookup. O_PATH on one component does not trigger a dormant automount.
        // Match the pinned descriptor's actual mount before stat or traversal, including after a remount.
        if (_mounts?.Of(path) is not { } mount || mount.FileSystem is not
            ("ext2" or "ext3" or "ext4" or "xfs" or "btrfs" or "zfs" or "f2fs" or "overlay" or "tmpfs" or "ramfs" or "squashfs"))
        {
            throw new IOException();
        }

        var file = parent is null ? Native.open("/", Native.DirectoryPathFlags)
            : Native.openat(parent, Path.GetFileName(path), Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
        try
        {
            if (file.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                file.Dispose();
                if (error == 2) // ENOENT
                {
                    return null;
                }

                throw Native.SourceFileError(path, error);
            }

            string? line = File.ReadLines(Descriptor(file, "fdinfo")).FirstOrDefault(l => l.StartsWith("mnt_id:", StringComparison.Ordinal));
            if (line is null || !uint.TryParse(line.AsSpan(7), CultureInfo.InvariantCulture, out uint id) || id != mount.MountId
                || Native.Stat(file) is not { } stat || ((stat.Mode & 0xf000) is not (Regular or Folder)
                    && !(allowLinkMetadata && (stat.Mode & 0xf000) == Symlink)))
            {
                throw new IOException();
            }

            kind = stat.Mode & 0xf000;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static string Descriptor(SafeFileHandle file, string folder) =>
        string.Create(CultureInfo.InvariantCulture, $"/proc/self/{folder}/{file.DangerousGetHandle()}");

    private static unsafe string? NextName(nint directory)
    {
        nint record = readdir(directory);
        if (record == 0)
        {
            return Marshal.GetLastPInvokeError() == 0 ? null : throw new IOException();
        }

        // Linux glibc x64 and arm64: d_ino, d_off, d_reclen (16), d_type (18), d_name (19).
        int length = (ushort)Marshal.ReadInt16(record, 16);
        if (length <= 19)
        {
            throw new IOException();
        }
        var name = new ReadOnlySpan<byte>((void*)(record + 19), length - 19);
        int end = name.IndexOf((byte)0);
        return end > 0 ? Utf8.GetString(name[..end]) : throw new IOException();
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int fnmatch(string pattern, string name, int flags);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint opendir(string path);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint readdir(nint directory);

    [LibraryImport("libc")]
    private static partial int closedir(nint directory);
}
