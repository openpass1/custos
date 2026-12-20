using System.Runtime.InteropServices;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Microsoft.Win32.SafeHandles;
using static Custos.Helper.PinnedFiles;

namespace Custos.Helper;

internal static partial class SnapshotSqlite
{
    private const uint Worker = 65534;
    private const string Home = SnapshotScope.SqliteWork;
    private const string Jail = Home + "/work";
    private const string Stamp = "owner";
    private static ReadOnlySpan<byte> Marker => "CUSTOS-HELPER-SQLITE-2.3\n"u8;

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(SafeFileHandle fd, int operation);

    [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnlinkAt(SafeFileHandle parent, string name, int flags);

    // One protected working area and at most one copy in flight. Keeping the lock and the
    // ownership marker outside the chroot also allows recovery after a power failure.
    private static SafeFileHandle? Lock(bool recover, CancellationToken token)
    {
        if (recover && Native.Stat(Home) is null)
        {
            return null;
        }
        if (!Native.IsRoot || Native.Stat("/var") is not { Uid: 0 } parent || (parent.Mode & 0xf012) != 0x4000
            || Native.Stat("/var/tmp") is not { Uid: 0 } tmp || (tmp.Mode & 0xf000) != 0x4000
            || (tmp.Mode & 0x12) != 0 && (tmp.Mode & 0x200) == 0 || !DbFinder.OnLocalDisk(Home, MountTable.Read()))
        {
            throw Error(SnapshotStatus.UnsafeEnvironment);
        }
        bool created = !recover && Native.mkdir(Home, 0x1c0) == 0;
        using var parentHandle = Parent("/", Home, token);
        ExactName(parentHandle, Path.GetFileName(Home), token);
        var directory = Native.openat(parentHandle, Path.GetFileName(Home), Native.DirectoryPathFlags & ~Native.PathOnly);
        try
        {
            if (directory.IsInvalid || Native.Stat(directory) is not { Uid: 0, Mode: 0x41c0 })
            {
                throw Error(SnapshotStatus.UnsafeEnvironment);
            }
            while (Flock(directory, 2 | 4) != 0) // LOCK_EX | LOCK_NB
            {
                if (Marshal.GetLastPInvokeError() != 11)
                {
                    throw Error();
                }
                if (recover)
                {
                    directory.Dispose();
                    return null;
                }
                token.ThrowIfCancellationRequested();
                token.WaitHandle.WaitOne(100);
            }
            if (created)
            {
                using var marker = new FileStream(Path.Combine(Home, Stamp), new FileStreamOptions
                {
                    Access = FileAccess.Write, Mode = FileMode.CreateNew,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
                marker.Write(Marker);
                marker.Flush(flushToDisk: true);
            }
            using var entry = Entry(directory, Stamp, token);
            if (entry is null || Regular(entry) is not { Uid: 0, Mode: 0x8180 } stat || stat.Length != Marker.Length)
            {
                throw Error(SnapshotStatus.UnsafeEnvironment);
            }
            using var input = Native.OpenRegularFile(entry, 64);
            Span<byte> actual = stackalloc byte[Marker.Length];
            input.ReadExactly(actual);
            if (!actual.SequenceEqual(Marker))
            {
                throw Error(SnapshotStatus.UnsafeEnvironment);
            }
            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    private static void Clear(SafeFileHandle directory)
    {
        try
        {
            using var work = Native.openat(directory, "work", Native.DirectoryPathFlags);
            if (work.IsInvalid && Marshal.GetLastPInvokeError() == 2)
            {
                return;
            }
            if (work.IsInvalid || Native.Stat(work) is not { Uid: Worker or 0, Mode: 0x41c0 }
                || MountTable.Read().At(Jail) is not null)
            {
                throw Error();
            }
            // Never recurse, follow links, remove an unrecognised file or act on a prefix match.
            foreach (string file in new[] { "main", "main-wal", "main-shm", "main-journal", "copy", "copy-wal", "copy-shm", "copy-journal" })
            {
                using var stored = Entry(work, file, CancellationToken.None);
                if (stored is not null && (Regular(stored) is not { Uid: Worker } stat || (stat.Mode & 0x3f) != 0
                    || UnlinkAt(work, file, 0) != 0))
                {
                    throw Error();
                }
            }
            if (UnlinkAt(directory, "work", 0x200) != 0) // AT_REMOVEDIR
            {
                throw Error();
            }
        }
        catch (Exception ex)
        {
            ex.Data[typeof(SnapshotStatus)] = SnapshotStatus.CleanupFailed;
            throw;
        }
    }

    internal static void Recover()
    {
        using var directory = Lock(recover: true, CancellationToken.None);
        if (directory is not null)
        {
            Clear(directory);
        }
    }

    internal static bool Fits(long available, long bytes) => bytes is >= 512 and <= InputLimit
        && available >= 2 * bytes + 64L * 1024 * 1024 + Math.Max(available / 10, 256L * 1024 * 1024);

    private static void Prepare(long bytes)
    {
        if (!Fits(new DriveInfo(Home).AvailableFreeSpace, bytes))
        {
            throw Error(SnapshotStatus.SqliteNoSpace);
        }
        if (Native.mkdir(Jail, 0x1c0) != 0 || Native.chown(Jail, Worker, Worker) != 0)
        {
            throw Error(SnapshotStatus.UnsafeEnvironment);
        }
    }
}
