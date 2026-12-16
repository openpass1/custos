using System.Globalization;

namespace Custos.Service.Platform;

/// <summary>Local evidence accepted by both the agent workspace and the standalone SSH helper.</summary>
internal static partial class DbFinder
{
    internal static bool IsSocket(string path, uint owner) =>
        Native.Stat(path) is { } st && (st.Mode & 0xf000) == 0xc000 && st.Uid == owner;

    internal static bool TrustedDirectory(string directory, MountTable mounts, UnixAccount? service = null)
    {
        string path = "/";
        foreach (string component in directory[1..].Split('/'))
        {
            path = Path.Combine(path, component);
            if (!OnLocalDisk(path, mounts) || Native.Stat(path) is not { } st || (st.Mode & 0xf000) != 0x4000
                || st.Uid != 0 && st.Uid != service?.Uid || (st.Mode & (uint)UnixFileMode.OtherWrite) != 0
                || (st.Mode & (uint)UnixFileMode.GroupWrite) != 0 && (st.Gid == 0 || st.Gid != service?.Gid))
            {
                return false;
            }
        }
        return true;
    }

    internal static bool OnLocalDisk(string path, MountTable mounts) =>
        mounts.Of(path) is { } mount && mount.FileSystem != "autofs" && !MountTable.IsNetwork(mount.FileSystem);

    // In particular, skip Debian pg_wrapper links and choose an actual versioned client binary.
    internal static bool WorkspaceTool(string file, MountTable mounts) =>
        file.StartsWith("/usr/", StringComparison.Ordinal) && TrustedDirectory(Path.GetDirectoryName(file)!, mounts)
        && OnLocalDisk(file, mounts) && Native.Stat(file) is { Uid: 0 } st && WorkspaceToolMode(st.Mode)
        && Native.access(file, 1) == 0;

    internal static bool WorkspaceToolMode(uint mode) => (mode & 0xf000) == 0x8000
        && (mode & (uint)(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0
        && (mode & (uint)(UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    // MariaDB does not always have a server UUID. Bind the server id and socket to its actual
    // system schema as well. A server reply never supplies a file to read, execute or restore.
    internal static string LocalSchemaIdentity(string? reported, uint owner)
    {
        if (string.IsNullOrEmpty(reported) || !Path.IsPathFullyQualified(reported) || reported.Length > 4096
            || reported.Any(char.IsControl) || Path.GetFullPath(reported) != reported)
        {
            throw new InvalidDataException();
        }
        string path = Path.TrimEndingDirectorySeparator(reported);
        var mounts = MountTable.Read();
        if (path.Length < 2 || path.Count(c => c == '/') > 64)
        {
            throw new InvalidDataException();
        }
        var current = Native.open("/", Native.DirectoryPathFlags);
        try
        {
            string walked = "/";
            foreach (string part in path[1..].Split('/').Append("mysql"))
            {
                walked = Path.Combine(walked, part);
                if (!OnLocalDisk(walked, mounts))
                {
                    throw new InvalidDataException();
                }
                var next = Native.openat(current, part, Native.DirectoryPathFlags);
                current.Dispose();
                current = next;
                if (current.IsInvalid || Native.Stat(current) is not { } stat || stat.Uid != 0 && stat.Uid != owner)
                {
                    throw new InvalidDataException();
                }
            }
            if (Native.Stat(current) is not { } schema || schema.Uid != owner || mounts.Of(walked) is not { } mount)
            {
                throw new InvalidDataException();
            }
            return string.Create(CultureInfo.InvariantCulture, $"{mount.Source}\0{mount.Root}\0{walked}\0{Native.ChangeStamp(current).Inode}");
        }
        finally
        {
            current.Dispose();
        }
    }
}
