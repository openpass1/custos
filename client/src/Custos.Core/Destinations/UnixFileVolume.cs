using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Custos.Core.Model;

namespace Custos.Core.Destinations;

/// <summary>A mount as seen by this agent, including its identity across distinct paths and directory mounts.</summary>
public sealed record UnixDestinationMount(string Point, string FileSystem, string? Identity, bool Network);

/// <summary>Linux can use its existing kernel mount table, including share sources and bind mount roots.</summary>
public interface IUnixDestinationMounts
{
    UnixDestinationMount? FindDestinationMount(string canonicalDirectory);
}

internal static partial class UnixFileVolume
{
    internal sealed record Volume(UnixDestinationMount Mount, FilePathLimits Limits, bool MeasureNames, string CanonicalPath);

    internal static Volume Read(string path, IUnixDestinationMounts? mounts = null)
    {
        string? existing = path;
        while (existing is not null && !Directory.Exists(existing))
        {
            existing = Path.GetDirectoryName(existing);
        }
        if (existing is null)
        {
            throw new DirectoryNotFoundException(path);
        }
        string canonical = RealPath(existing);
        var mount = mounts?.FindDestinationMount(canonical) ?? SystemMount(canonical);
        string fs = mount.FileSystem.ToLowerInvariant();
        bool mac = OperatingSystem.IsMacOS();
        // pathconf selectors differ on Darwin and Linux. PATH_MAX includes the terminating NUL. CUSTOS
        // issues absolute-path IO, so query the path budget at "/" (POSIX defines it relative to the queried dir).
        int? name = Limit(canonical, mac ? 4 : 3);
        int? pathSize = Limit("/", mac ? 5 : 4) is int p && p > 1 ? p - 1 : null;
        bool windows = fs is "vfat" or "msdos" or "exfat" or "ntfs" or "ntfs3";
        bool apple = fs is "apfs" or "hfs" or "hfs+";
        // Some drivers report 255 even when 255 multibyte *characters* fit. Only use the direct byte count
        // on filesystems with native byte component limits, never assume SMB, APFS or a FAT driver uses it.
        bool nativeBytes = !mount.Network && fs is "ext" or "ext2" or "ext3" or "ext4" or "xfs" or "btrfs" or "tmpfs" or "overlay" or "f2fs" or "zfs";
        bool? caseSensitive = mac ? Flag(canonical, 11) : null; // Darwin _PC_CASE_SENSITIVE
        bool? normalization = apple ? false : null;
        if (!mac && (fs is "ext" or "ext4" or "f2fs" or "overlay" or "tmpfs") && DirectoryCaseFold(canonical) is { } folded)
        {
            caseSensitive = !folded;
            normalization = !folded;
        }
        if (fs is "ext2" or "ext3" or "btrfs")
        {
            caseSensitive = true;
            normalization = true;
        }

        var limits = new FilePathLimits(MaxComponentUtf8: nativeBytes ? name : null, MaxPathUtf8: pathSize)
        {
            CaseSensitive = caseSensitive,
            NormalizationSensitive = normalization,
            UsesWindowsNames = windows ? true : mount.Network || (!nativeBytes && !apple) ? null : false,
        };
        string canonicalPath = path == existing ? canonical : Path.Combine(canonical, Path.GetRelativePath(existing, path));
        return new(mount, limits, !nativeBytes || name is null, canonicalPath);
    }

    private static UnixDestinationMount SystemMount(string directory)
    {
        var drive = new DriveInfo(directory);
        string fs = drive.DriveFormat;
        string point = DriveInfo.GetDrives().Select(d => Path.TrimEndingDirectorySeparator(d.Name))
            .Where(p => Below(directory, p)).OrderByDescending(p => p.Length).FirstOrDefault() ?? "/";
        bool network = drive.DriveType == DriveType.Network || IsNetworkType(fs);
        // macOS exposes fsid via getattrlist, both on Intel and on Apple silicon. All Linux production
        // agents use their mount table; standalone readers use statx when no agent platform is supplied.
        string? identity = OperatingSystem.IsMacOS() ? DarwinIdentity(directory) : LinuxIdentity(directory);
        return new(point, fs, identity, network);
    }

    internal static bool IsNetworkType(string fs) => fs.Equals("cifs", StringComparison.OrdinalIgnoreCase)
        || fs.Equals("smbfs", StringComparison.OrdinalIgnoreCase) || fs.Equals("smb2", StringComparison.OrdinalIgnoreCase)
        || fs.Equals("smb3", StringComparison.OrdinalIgnoreCase) || fs.Equals("nfs", StringComparison.OrdinalIgnoreCase)
        || fs.Equals("nfs4", StringComparison.OrdinalIgnoreCase) || fs.Equals("sshfs", StringComparison.OrdinalIgnoreCase)
        || fs.Equals("fuse.sshfs", StringComparison.OrdinalIgnoreCase);

    internal static bool Below(string path, string point) =>
        path == point || path.StartsWith(point.EndsWith('/') ? point : point + '/', StringComparison.Ordinal);

    internal static string RealPath(string existing)
    {
        IntPtr value = realpath(existing, IntPtr.Zero);
        if (value == IntPtr.Zero)
        {
            throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }
        try
        {
            return Marshal.PtrToStringUTF8(value) ?? existing;
        }
        finally
        {
            free(value);
        }
    }

    internal static void CreateExclusiveDirectory(string path)
    {
        if (mkdir(path, 0x1c0) != 0) // 0700, fail if the scratch directory already exists
        {
            int error = Marshal.GetLastWin32Error();
            throw new IOException(new Win32Exception(error).Message, error);
        }
    }

    private static int? Limit(string path, int selector)
    {
        long value = pathconf(path, selector);
        return value is > 0 and <= int.MaxValue ? (int)value : null;
    }

    private static bool? Flag(string path, int selector) => pathconf(path, selector) switch { 1 => true, 0 => false, _ => null };

    private static bool? DirectoryCaseFold(string path)
    {
        // Linux assigns O_DIRECTORY a different bit on arm64. The x64 bit is O_DIRECT there.
        int directoryFlag = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x4000 : 0x10000;
        int fd = open(path, 0x80000 | directoryFlag); // O_RDONLY | O_CLOEXEC | O_DIRECTORY
        if (fd < 0)
        {
            return null;
        }
        try
        {
            // FS_IOC_GETFLAGS on the 64-bit Linux targets. The supported Linux filesystems use FS_CASEFOLD_FL on
            // directories; the flag is inherited when a new subdirectory is created.
            return ioctl(fd, 0x80086601, out long flags) == 0 ? (flags & 0x40000000) != 0 : null;
        }
        finally
        {
            _ = close(fd);
        }
    }

    private static unsafe string? DarwinIdentity(string directory)
    {
        uint* attributes = stackalloc uint[6] { 5, 4, 0, 0, 0, 0 }; // attrlist: five groups, ATTR_CMN_FSID
        uint* values = stackalloc uint[3];
        return getattrlist(directory, attributes, values, 12, 0) == 0 && values[0] == 12
            ? string.Create(CultureInfo.InvariantCulture, $"{values[1]:x8}:{values[2]:x8}") : null;
    }

    private static unsafe string? LinuxIdentity(string directory)
    {
        byte* result = stackalloc byte[256]; // statx ABI is the same on x64 and arm64
        if (statx(-100, directory, 0, 0x1000, result) != 0)
        {
            return null;
        }
        uint major = *(uint*)(result + 136), minor = *(uint*)(result + 140);
        ulong mount = (*(uint*)result & 0x1000) != 0 ? *(ulong*)(result + 144) : 0;
        return string.Create(CultureInfo.InvariantCulture, $"{major}:{minor}:{mount}");
    }

    // Only the Unix flagships execute this interop. The shared assembly also compiles for the legacy Windows client.
#pragma warning disable SYSLIB1054, CA2101 // libc uses UTF-8 rather than Win32 UTF-16. Both the .NET 6 and .NET 11 builds use these blittable libc signatures.
    [DllImport("libc", SetLastError = true)]
    private static extern long pathconf([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int selector);
    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr output);
    [DllImport("libc")]
    private static extern void free(IntPtr pointer);
    [DllImport("libc", SetLastError = true)]
    private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc")]
    private static extern int close(int fd);
    [DllImport("libc")]
    private static extern int ioctl(int fd, nuint request, out long flags);
    [DllImport("libc")]
    private static extern unsafe int getattrlist([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint* attributes, uint* output, nuint size, uint flags);
    [DllImport("libc")]
    private static extern unsafe int statx(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte* output);
#pragma warning restore SYSLIB1054, CA2101
}
