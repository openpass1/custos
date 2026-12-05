using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Custos.Core.Destinations;

/// <summary>Queries the volume that contains the actual destination (including volumes mounted in directories).</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsFileVolume
{
    internal sealed record Volume(string Root, uint? Serial, int? ComponentLimit, bool Network);

    internal static unsafe Volume Read(string path)
    {
        string root = Path.GetPathRoot(path) ?? path;
        // GetVolumePathName can fail for a UNC or a destination directory which has not been created yet.
        // Query the existing parent of a new directory so a mounted volume is not mistaken for its host drive.
        string? existing = path;
        while (existing is not null && !Directory.Exists(existing))
        {
            existing = Path.GetDirectoryName(existing);
        }

        if (existing is not null)
        {
            var buffer = new char[32768];
            fixed (char* address = buffer)
            {
                if (GetVolumePathNameW(ExtendedPath(existing), address, (uint)buffer.Length))
                {
                    root = new string(address);
                }
            }
        }

        root = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        // These are direct Win32 calls, outside the long-path handling provided by System.IO on .NET 6.
        string nativeRoot = ExtendedPath(root);
        bool network = nativeRoot.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || nativeRoot.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase)
            || GetDriveTypeW(nativeRoot) == 4;
        bool ok = GetVolumeInformationW(nativeRoot, IntPtr.Zero, 0, out uint serial, out uint limit, out _, IntPtr.Zero, 0);
        return new(root, ok ? serial : null, ok && limit is > 0 and <= int.MaxValue ? (int)limit : null, network);
    }

    /// <summary>Create one directory exclusively. Delete only directories this call actually created.</summary>
    internal static void CreateExclusiveDirectory(string path)
    {
        if (!CreateDirectoryW(ExtendedPath(path), IntPtr.Zero))
        {
            int error = Marshal.GetLastWin32Error();
            throw new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);
        }
    }

    private static string ExtendedPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
        : @"\\?\" + path;

#if CUSTOS_LEGACY
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetVolumePathNameW(string path, char* root, uint capacity);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string path);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string path, IntPtr name, uint capacity, out uint serial,
        out uint componentLimit, out uint flags, IntPtr type, uint typeCapacity);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
#else
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumePathNameW(string path, char* root, uint capacity);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveTypeW(string path);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(string path, IntPtr name, uint capacity, out uint serial,
        out uint componentLimit, out uint flags, IntPtr type, uint typeCapacity);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryW(string path, IntPtr security);
#endif
}
