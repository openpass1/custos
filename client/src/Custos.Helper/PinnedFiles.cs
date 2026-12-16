using System.Globalization;
using System.Runtime.InteropServices;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Microsoft.Win32.SafeHandles;

namespace Custos.Helper;

/// <summary>Open an already approved local name component by component. Never follow links.</summary>
internal static partial class PinnedFiles
{
    private static IOException Changed() =>
        new("The selected source changed.") { Data = { [typeof(SnapshotStatus)] = SnapshotStatus.SourceChanged } };

    // struct statx is identical on Linux x86_64 and aarch64. The inode and optional birth time
    // survive writes and a read-only filesystem snapshot. ctime and the mount id do not.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct Stat
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(20)] internal uint Uid;
        [FieldOffset(24)] internal uint Gid;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal long Length;
        [FieldOffset(80)] internal long Birth;
        [FieldOffset(88)] internal uint BirthNs;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(SafeFileHandle file, string empty, int flags, uint fields, out Stat stat);

    internal static Stat Regular(SafeFileHandle file)
    {
        // A second name for the inode could otherwise let tar capture the raw bytes under another path.
        const uint required = 0x31f; // type, mode, nlink, uid, gid, ino, size
        if (file.IsInvalid || Statx(file, "", 0x1000, required | 0x800, out Stat info) != 0
            || (info.Mask & required) != required || (info.Mode & 0xf000) != 0x8000 || info.Links != 1 || info.Length < 0)
        {
            throw Changed();
        }
        return info;
    }

    internal static void ExactName(SafeFileHandle parent, string name, CancellationToken token)
    {
        // On case-folding or normalising filesystems, openat success does not imply that
        // the exclusion given to tar is the literal on-disk name. Compare ordinal names.
        string folder = "/proc/self/fd/" + parent.DangerousGetHandle().ToInt64().ToString(CultureInfo.InvariantCulture);
        foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
        {
            token.ThrowIfCancellationRequested();
            if (Path.GetFileName(entry) == name)
            {
                return;
            }
        }
        throw Changed();
    }

    internal static SafeFileHandle Parent(string view, string path, CancellationToken token) =>
        OpenDirectory(view, Path.GetDirectoryName(path) ?? throw Changed(), token);

    internal static SafeFileHandle OpenDirectory(string view, string path, CancellationToken token)
    {
        var current = Native.open("/", Native.DirectoryPathFlags);
        try
        {
            if (!Path.IsPathFullyQualified(view) || Path.GetFullPath(view) != view || !path.StartsWith('/'))
            {
                throw Changed();
            }
            foreach (string name in (view.TrimEnd('/') + path).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (name is "." or "..")
                {
                    throw Changed();
                }
                var next = Native.openat(current, name, Native.DirectoryPathFlags);
                try
                {
                    if (next.IsInvalid)
                    {
                        throw Changed();
                    }
                    ExactName(current, name, token);
                }
                catch
                {
                    next.Dispose();
                    throw;
                }
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    internal static SafeFileHandle? Entry(SafeFileHandle parent, string name, CancellationToken token)
    {
        var file = Native.openat(parent, name, Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
        try
        {
            if (file.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                file.Dispose();
                return error == 2 ? null : throw Changed();
            }
            ExactName(parent, name, token);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}
