using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Platform;

// Shared by the Linux agent, CLI, SSH helper and desktop. No service state is required.
internal static unsafe partial class Native
{
    public const int PathOnly = 0x200000;
    public const int CloseOnExec = 0x80000;

    // Linux arm64 overrides the asm-generic O_NOFOLLOW value.
    public static int NoFollow => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x8000 : 0x20000;

    private const string LibC = "libc";
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 1;
    private const uint StatxBasicStats = 0x7ff;

    [LibraryImport(LibC, StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial SafeFileHandle open(string path, int flags);

    [LibraryImport(LibC, StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int statx(int dirfd, string path, int flags, uint mask, byte* buffer);

    public static FileStream OpenProfile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl))
        {
            throw new IOException("Invalid profile path.");
        }

        // Pin the inode, reject the final symlink and keep the path local to the client.
        using var pinned = open(Path.GetFullPath(path), PathOnly | NoFollow | CloseOnExec);
        return OpenRegularFile(pinned, 4096);
    }

    public static FileStream OpenRegularFile(SafeFileHandle original, int bufferSize, bool randomAccess = false)
    {
        if (original.IsInvalid || Stat(original) is not { } stat || !IsRegular(stat.Mode))
        {
            throw new IOException("Cannot read a source that is not an accessible regular file.");
        }

        // O_PATH only inspects a FIFO or device. Reopen the pinned regular inode instead of resolving its name again.
        string descriptor = original.DangerousGetHandle().ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
        const int nonBlocking = 0x800;
        // On .NET 11 a non-blocking descriptor does not reliably honour seeks between reads of ZIP metadata.
        // Only a pinned, verified regular file reaches this point. Keep existing sequential readers non-blocking.
        var readable = open("/proc/self/fd/" + descriptor, CloseOnExec | (randomAccess ? 0 : nonBlocking));
        try
        {
            if (readable.IsInvalid)
            {
                throw new IOException(new Win32Exception(Marshal.GetLastPInvokeError()).Message);
            }

            return new FileStream(readable, FileAccess.Read, bufferSize);
        }
        catch
        {
            readable.Dispose();
            throw;
        }
    }

    private static bool IsRegular(uint mode) => (mode & 0xf000) == 0x8000;

    public static (uint Uid, uint Gid, uint Mode)? Stat(SafeFileHandle file) => Stat((int)file.DangerousGetHandle(), "", AtEmptyPath, out _);

    private static (uint Uid, uint Gid, uint Mode)? Stat(int directory, string path, int flags, out int error)
    {
        // struct statx (the same on every processor): stx_mask u32, stx_blksize u32, stx_attributes u64, stx_nlink u32,
        // stx_uid u32 (20), stx_gid u32 (24), stx_mode u16 (28) … 256 bytes in all.
        byte* buffer = stackalloc byte[256];
        if (statx(directory, path, flags, StatxBasicStats, buffer) != 0)
        {
            error = Marshal.GetLastPInvokeError();
            return null;
        }

        error = 0;
        return (*(uint*)buffer & StatxType) == 0 ? null : (*(uint*)(buffer + 20), *(uint*)(buffer + 24), *(ushort*)(buffer + 28));
    }
}
