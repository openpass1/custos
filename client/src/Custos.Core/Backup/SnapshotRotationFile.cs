#if !CUSTOS_LEGACY
using System.Runtime.InteropServices;
using Custos.Core.Destinations;
using Microsoft.Win32.SafeHandles;

namespace Custos.Core.Backup;

/// <summary>Pin one local ZIP and its ancestors. Keep the handle used to read the bytes until
/// disposition, including for the other copies the retention decision depends on.</summary>
internal sealed partial class SnapshotRotationFile : IDisposable
{
    private readonly List<SafeFileHandle> _directories;
    private readonly string _path;
    private readonly bool _forRemoval;

    internal FileStream Stream { get; }
    internal string Identity { get; }

    private SnapshotRotationFile(List<SafeFileHandle> directories, SafeFileHandle handle, string path, bool forRemoval)
    {
        _directories = directories;
        _path = path;
        _forRemoval = forRemoval;
        Identity = Inspect(handle);
        Stream = new FileStream(handle, FileAccess.Read);
    }

    internal static bool Supported(string root)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        var directories = new List<SafeFileHandle>();
        try
        {
            PinDirectories(Canonical(root), directories);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            Release(directories);
        }
    }

    internal static SnapshotRotationFile Open(string root, string path, bool forRemoval)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        root = Canonical(root);
        path = Canonical(path);
        if (Path.GetDirectoryName(path) != root || !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid();
        }

        var directories = new List<SafeFileHandle>();
        try
        {
            PinDirectories(root, directories);
            var handle = Acquire(path, directory: false, forRemoval);
            try
            {
                return new SnapshotRotationFile(directories, handle, path, forRemoval);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        catch
        {
            Release(directories);
            throw;
        }
    }

    internal void VerifyUnchanged()
    {
        if (!Stream.CanRead || _directories.Any(d => !IsDirectory(d)) || Inspect(Stream.SafeFileHandle) != Identity)
        {
            throw Invalid();
        }
    }

    internal void Remove()
    {
        if (!_forRemoval)
        {
            throw Invalid();
        }
        VerifyUnchanged();
        const int fileDispositionInfo = 4;
        int delete = 1;
        if (!SetFileInformationByHandle(Stream.SafeFileHandle, fileDispositionInfo, ref delete, sizeof(int)))
        {
            throw Invalid();
        }
        // Only this exact handle has delete access. Never fall back to deletion by name.
        Stream.Dispose();
    }

    public void Dispose()
    {
        Stream.Dispose();
        Release(_directories);
    }

    private static void Release(List<SafeFileHandle> directories)
    {
        foreach (var directory in directories)
        {
            directory.Dispose();
        }
    }

    private static IOException Invalid() => new(Messages.RotationUncertain);

    private static string Canonical(string path)
    {
        if (path.Length <= 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path[3..].Split('\\').Any(part => !FilePathLimits.IsWindowsCompatibleName(part)))
        {
            throw Invalid();
        }
        return Path.GetFullPath(path);
    }

    private static unsafe string Volume(string path)
    {
        // Exclude redirected letters, SUBST and network paths even when DriveInfo reports a fixed disk.
        char* buffer = stackalloc char[1024];
        if (QueryDosDeviceW(path[..2], buffer, 1024) == 0)
        {
            throw Invalid();
        }
        string device = new(buffer);
        const string prefix = @"\Device\HarddiskVolume";
        if (!device.StartsWith(prefix, StringComparison.Ordinal) || device.Length == prefix.Length
            || device.AsSpan(prefix.Length).ContainsAnyExceptInRange('0', '9')
            || new DriveInfo(path[..3]) is not { DriveType: DriveType.Fixed, DriveFormat: "NTFS" })
        {
            throw Invalid();
        }
        return device;
    }

    private static unsafe void CheckName(SafeFileHandle handle, string volume, string path)
    {
        string expected = volume + path[2..];
        var buffer = new char[expected.Length + 1];
        const uint volumeNameNt = 2;
        fixed (char* name = buffer)
        {
            if (GetFinalPathNameByHandleW(handle, name, (uint)buffer.Length, volumeNameNt) != expected.Length
                || !expected.AsSpan().Equals(buffer.AsSpan(0, expected.Length), StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid();
            }
        }
    }

    private static void PinDirectories(string root, List<SafeFileHandle> directories)
    {
        string volume = Volume(root);
        string current = root[..3];
        foreach (string part in root[3..].Split('\\'))
        {
            current = Path.Combine(current, part);
            var directory = Acquire(current, directory: true, forRemoval: false);
            directories.Add(directory);
            if (!IsDirectory(directory))
            {
                throw Invalid();
            }
            CheckName(directory, volume, current);
        }
    }

    private static SafeFileHandle Acquire(string path, bool directory, bool forRemoval)
    {
        const uint genericRead = 0x80000000, delete = 0x10000, openExisting = 3;
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var handle = CreateFileW(@"\\?\" + path, genericRead | (forRemoval ? delete : 0),
            forRemoval ? FileShare.None : FileShare.Read, 0, openExisting,
            openReparsePoint | (directory ? backupSemantics : 0), 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw Invalid();
        }
        return handle;
    }

    private static bool IsDirectory(SafeFileHandle directory) =>
        (Read<BasicInfo>(directory, 0).Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private unsafe string Inspect(SafeFileHandle handle)
    {
        string volume = Volume(_path);
        CheckName(handle, volume, _path);
        var basic = Read<BasicInfo>(handle, 0);
        var standard = Read<StandardInfo>(handle, 1);
        var streams = Read<StreamInfo>(handle, 7);
        var id = Read<IdInfo>(handle, 18);
        const FileAttributes allowed = FileAttributes.Normal | FileAttributes.Archive | FileAttributes.Compressed
            | FileAttributes.NotContentIndexed | FileAttributes.ReadOnly;

        // A second stream or an output buffer too small for the list both mean refusal.
        const string data = "::$DATA";
        if ((basic.Attributes & ~allowed) != 0 || _forRemoval && (basic.Attributes & FileAttributes.ReadOnly) != 0
            || standard.Links != 1 || standard.Pending != 0 || standard.Directory != 0 || standard.Size <= 0
            || streams.Next != 0 || streams.NameLength != data.Length * sizeof(char) || streams.Size != standard.Size
            || !new ReadOnlySpan<char>(streams.Name, data.Length).SequenceEqual(data) || id.File == Guid.Empty)
        {
            throw Invalid();
        }

        return FormattableString.Invariant($"{volume}/{id.Volume:X16}/{id.File:N}/{basic.Created}/{basic.Written}/{basic.Changed}/{standard.Size}/{(int)basic.Attributes}");
    }

    private static unsafe T Read<T>(SafeFileHandle handle, int kind) where T : unmanaged
    {
        T info;
        if (!GetFileInformationByHandleEx(handle, kind, &info, (uint)sizeof(T)))
        {
            throw Invalid();
        }
        return info;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        internal long Created, Accessed, Written, Changed;
        internal FileAttributes Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        internal long Allocated, Size;
        internal uint Links;
        internal byte Pending, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct StreamInfo
    {
        internal uint Next, NameLength;
        internal long Size, Allocated;
        internal fixed char Name[256];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IdInfo
    {
        internal ulong Volume;
        internal Guid File;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint QueryDosDeviceW(string drive, char* target, uint capacity);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, char* buffer, uint capacity, uint flags);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, void* info, uint size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int info, uint size);
}
#endif
