using System.Globalization;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Service.Platform;

internal sealed record WorkspaceDatabaseEndpoint(string Engine, string SocketFile, int Port, uint Owner,
    string? BinDir, string? RunUser = null)
{
    internal bool Postgres => Engine == DbEngines.PostgreSql;

    internal DbLocalAccess Access => new(Postgres ? Path.GetDirectoryName(SocketFile) : SocketFile,
        RunUser is null ? null : "postgres", RunUser) { SocketOnly = true };
}

internal static partial class DbFinder
{
    // The general Find operation also sees TCP listeners, containers, Oracle homes and /tmp.
    // None of those are authority to issue a privileged command through the panel.
    internal static IEnumerable<WorkspaceDatabaseEndpoint> WorkspaceEndpoints(CancellationToken token)
    {
        if (!Native.IsRoot)
        {
            throw new WorkspaceDatabaseException("access_denied");
        }
        token.ThrowIfCancellationRequested();
        var mounts = MountTable.Read();
        bool TrustedTool(string file) => WorkspaceTool(file, mounts);
        string? Folder(string engine)
        {
            string? bin = ToolFolder(engine, TrustedTool, (directory, pattern) =>
                TrustedDirectory(directory, mounts) ? Directory.EnumerateDirectories(directory, pattern) : []);
            return bin is not null && DbTools.QueryTool(bin, engine) is { } query && TrustedTool(query)
                && DbTools.DumpTool(bin, engine) is { } dump && TrustedTool(dump) ? bin : null;
        }

        if (Native.Account("postgres") is { Uid: > 0 } postgres)
        {
            string? folder = Folder(DbEngines.PostgreSql);
            string? runuser = Tool.Find("runuser", TrustedTool);
            if (runuser is null || !TrustedTool("/usr/bin/env"))
            {
                folder = null;
            }
            foreach (string directory in PostgresSocketFolders)
            {
                if (directory == "/tmp" || !TrustedDirectory(directory, mounts, postgres))
                {
                    continue;
                }
                foreach (string socket in Directory.EnumerateFileSystemEntries(directory, ".s.PGSQL.*"))
                {
                    token.ThrowIfCancellationRequested();
                    if (PostgresSocketPort(Path.GetFileName(socket)) is { } port && IsSocket(socket, postgres.Uid))
                    {
                        yield return new WorkspaceDatabaseEndpoint(DbEngines.PostgreSql, socket, port, postgres.Uid, folder, runuser);
                    }
                }
            }
        }

        if (Native.Account("mysql") is { Uid: > 0 } mysql)
        {
            string? folder = Folder(DbEngines.MariaDb) ?? Folder(DbEngines.MySql);
            string engine = folder is not null && TrustedTool(Path.Combine(folder, "mariadb-dump"))
                ? DbEngines.MariaDb : DbEngines.MySql;
            foreach (string socket in MySqlSockets)
            {
                token.ThrowIfCancellationRequested();
                if (socket != "/tmp/mysql.sock" && TrustedDirectory(Path.GetDirectoryName(socket)!, mounts, mysql)
                    && IsSocket(socket, mysql.Uid))
                {
                    yield return new WorkspaceDatabaseEndpoint(engine, socket, DbEngines.DefaultPort(engine), mysql.Uid, folder);
                }
            }
        }
    }

    internal static int? PostgresSocketPort(string file)
    {
        const string prefix = ".s.PGSQL.";
        return file.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(file.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            && port is >= 1 and <= 65535 && file[prefix.Length..] == port.ToString(CultureInfo.InvariantCulture) ? port : null;
    }

    internal static bool IsSocket(string path, uint owner) =>
        Native.Stat(path) is { } st && (st.Mode & 0xf000) == 0xc000 && st.Uid == owner;

    private static bool TrustedDirectory(string directory, MountTable mounts, UnixAccount? service = null)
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
}
