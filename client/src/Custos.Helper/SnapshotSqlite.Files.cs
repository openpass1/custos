using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Microsoft.Win32.SafeHandles;

namespace Custos.Helper;

internal static partial class SnapshotSqlite
{
    internal const long InputLimit = SnapshotScope.MaxSqliteBytes;

    private static IOException Error(SnapshotStatus status = SnapshotStatus.DatabaseFailed) =>
        new("The SQLite copy could not be verified.") { Data = { [typeof(SnapshotStatus)] = status } };

    // struct statx is identical on Linux x86_64 and aarch64. The inode and optional birth time
    // survive writes and a read-only filesystem snapshot. ctime and the mount id do not.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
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

    private static Stat Regular(SafeFileHandle file)
    {
        // A second name for the inode could otherwise let tar capture the raw bytes under another path.
        const uint required = 0x31f; // type, mode, nlink, uid, gid, ino, size
        if (file.IsInvalid || Statx(file, "", 0x1000, required | 0x800, out Stat info) != 0
            || (info.Mask & required) != required || (info.Mode & 0xf000) != 0x8000 || info.Links != 1 || info.Length < 0)
        {
            throw Error(SnapshotStatus.SourceChanged);
        }
        return info;
    }

    private static void ExactName(SafeFileHandle parent, string name, CancellationToken token)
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
        throw Error(SnapshotStatus.SourceChanged);
    }

    private static SafeFileHandle Parent(string view, string path, CancellationToken token)
    {
        var current = Native.open("/", Native.DirectoryPathFlags);
        try
        {
            if (!Path.IsPathFullyQualified(view) || Path.GetFullPath(view) != view || !path.StartsWith('/'))
            {
                throw Error(SnapshotStatus.SourceChanged);
            }
            foreach (string name in (view.TrimEnd('/') + Path.GetDirectoryName(path)).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (name is "." or "..")
                {
                    throw Error(SnapshotStatus.SourceChanged);
                }
                var next = Native.openat(current, name, Native.DirectoryPathFlags);
                try
                {
                    if (next.IsInvalid)
                    {
                        throw Error(SnapshotStatus.SourceChanged);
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

    private static SafeFileHandle? Entry(SafeFileHandle parent, string name, CancellationToken token)
    {
        var file = Native.openat(parent, name, Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
        try
        {
            if (file.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                file.Dispose();
                return error == 2 ? null : throw Error(SnapshotStatus.SourceChanged);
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

    private sealed record Source(string Id, FileStream Database, FileStream? Wal) : IDisposable
    {
        public void Dispose()
        {
            Database.Dispose();
            Wal?.Dispose();
        }
    }

    private static Source Open(string view, string path, string approved, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var parent = Parent(view, path, token);
        string name = Path.GetFileName(path);
        using var main = Entry(parent, name, token) ?? throw Error(SnapshotStatus.SourceChanged);
        using var wal = Entry(parent, name + "-wal", token);
        using var shm = Entry(parent, name + "-shm", token);
        using var journal = Entry(parent, name + "-journal", token);
        var stat = Regular(main);
        long walLength = wal is null ? 0 : Regular(wal).Length;
        if (shm is not null)
        {
            _ = Regular(shm);
        }
        if (stat.Length < 512 || stat.Length > InputLimit || walLength > InputLimit - stat.Length
            || journal is not null && Regular(journal).Length != 0)
        {
            throw Error();
        }

        string identity = string.Create(CultureInfo.InvariantCulture,
            $"custos-helper-sqlite-1\0{approved}\0{stat.Uid}:{stat.Gid}:{stat.Inode}:{stat.Birth}:{stat.BirthNs}");
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var database = Native.OpenRegularFile(main, SnapshotWire.BlockLimit, randomAccess: true);
        try
        {
            Span<byte> header = stackalloc byte[16];
            database.ReadExactly(header);
            database.Position = 0;
            if (!header.SequenceEqual("SQLite format 3\0"u8))
            {
                throw Error();
            }
            return new Source(id, database, wal is null || walLength == 0 ? null : Native.OpenRegularFile(wal, SnapshotWire.BlockLimit));
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    internal static string[] Resolve(SnapshotScope scope, CancellationToken token)
    {
        scope.Validate(scope.Roots?.FirstOrDefault() ?? "");
        if (!SnapshotScope.Sqlite(scope.Engine))
        {
            throw new InvalidDataException();
        }
        Probe(token);
        string[] ids = new string[scope.Databases.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            using var source = Open("/", scope.Databases[i], scope.Databases[i], token);
            ids[i] = source.Id;
        }
        return ids;
    }
}
