using System.Globalization;
using System.Runtime.InteropServices;

namespace Custos.Core.Backup;

/// <summary>Open an application component without following links, including links in parent directories.
/// O_PATH first inspects each entry without opening a device or waiting for a FIFO writer.</summary>
internal static class ApplicationFiles
{
    internal static FileStream Open(string path)
    {
        int fd = Pin(path, directory: false);
        try
        {
            return File.OpenRead("/proc/self/fd/" + fd.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            _ = close(fd);
        }
    }

    internal static void RequireDirectory(string path) => _ = close(Pin(path, directory: true));

    internal static void RequireRegularFile(string path) => _ = close(Pin(path, directory: false));

    private static unsafe int Pin(string path, bool directory)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path) || path.Contains('\0'))
        {
            throw new IOException(Messages.SourceNotRegular);
        }

        const int atCwd = -100, pathOnly = 0x200000, closeOnExec = 0x80000;
        int noFollow = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x8000 : 0x20000;
        int flags = pathOnly | closeOnExec | noFollow;
        int fd = openat(atCwd, "/", flags);
        try
        {
            foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (fd < 0 || part is "." or "..")
                {
                    throw new IOException(Messages.SourceNotRegular);
                }
                // O_NOFOLLOW pins a link itself. openat cannot traverse it as a parent.
                int next = openat(fd, part, flags);
                _ = close(fd);
                fd = next;
            }

            byte* metadata = stackalloc byte[256]; // statx ABI on Linux x64 and arm64
            if (fd < 0 || statx(fd, "", 0x1000 /* AT_EMPTY_PATH */, 1 /* STATX_TYPE */, metadata) != 0
                || (*(uint*)metadata & 1) == 0 || (*(ushort*)(metadata + 28) & 0xf000) != (directory ? 0x4000 : 0x8000))
            {
                throw new IOException(Messages.SourceNotRegular);
            }
            return fd;
        }
        catch
        {
            if (fd >= 0)
            {
                _ = close(fd);
            }
            throw;
        }
    }

#pragma warning disable SYSLIB1054, CA2101 // libc uses UTF-8. These signatures also compile for the shared .NET 6 library.
    [DllImport("libc")]
    private static extern int openat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc")]
    private static extern int close(int fd);
    [DllImport("libc")]
    private static extern unsafe int statx(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte* output);
#pragma warning restore SYSLIB1054, CA2101
}
