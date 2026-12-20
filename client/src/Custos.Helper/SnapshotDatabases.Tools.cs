using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Custos.Core.Databases;
using Custos.Core.Remote;
using Custos.Service.Platform;

namespace Custos.Helper;

internal static partial class SnapshotDatabases
{
    private sealed record Endpoint(string Socket, uint Owner, string Query, string Dump, string? RunUser, string Revision);

    private static Endpoint Find(SnapshotScope scope)
    {
        bool postgres = scope.Engine == "postgresql";
        if (!Native.IsRoot || Native.Account(postgres ? "postgres" : "mysql") is not { Uid: > 0 } account)
        {
            throw Failure();
        }
        var mounts = MountTable.Read();
        string suffix = "/.s.PGSQL." + scope.Port.ToString(CultureInfo.InvariantCulture);
        string[] paths = postgres ? ["/run/postgresql" + suffix, "/var/run/postgresql" + suffix] :
            ["/run/mysqld/mysqld.sock", "/var/run/mysqld/mysqld.sock", "/var/lib/mysql/mysql.sock", "/run/mariadb/mariadb.sock"];
        string[] sockets = [.. paths.Where(file => DbFinder.TrustedDirectory(Path.GetDirectoryName(file)!, mounts, account)
            && DbFinder.OnLocalDisk(file, mounts) && DbFinder.IsSocket(file, account.Uid))];
        if (sockets.Length != 1)
        {
            throw Failure();
        }

        bool Trusted(string path) => DbFinder.WorkspaceTool(path, mounts);
        string? runUser = null;
        if (postgres)
        {
            runUser = Tool.Find("runuser", Trusted) ?? throw Failure();
            if (!Trusted("/usr/bin/env"))
            {
                throw Failure();
            }
        }
        string[] names = scope.Engine switch
        {
            "postgresql" => ["psql", "pg_dump"],
            "mariadb" => ["mariadb", "mariadb-dump"],
            "mysql" => ["mysql", "mysqldump"],
            _ => throw Failure(),
        };
        bool Pair(string bin) => Trusted(Path.Combine(bin, names[0])) && Trusted(Path.Combine(bin, names[1]));
        string? folder = Tool.SystemFolders.FirstOrDefault(Pair);
        if (folder is null && postgres)
        {
            // Debian's pg_wrapper is a link. Use a matching pair of actual executables instead.
            var versions = new List<(int Major, string Folder)>();
            foreach (var (parent, pattern) in new[] { ("/usr/lib/postgresql", "*"), ("/usr", "pgsql-*") })
            {
                if (!DbFinder.TrustedDirectory(parent, mounts))
                {
                    continue;
                }
                foreach (string candidate in Directory.EnumerateDirectories(parent, pattern))
                {
                    string version = Path.GetFileName(candidate).Replace("pgsql-", "", StringComparison.Ordinal);
                    string bin = Path.Combine(candidate, "bin");
                    if (int.TryParse(version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major) && Pair(bin))
                    {
                        versions.Add((major, bin));
                    }
                }
            }
            folder = versions.Count == 0 ? null : versions.MaxBy(v => v.Major).Folder;
        }
        if (folder is null)
        {
            throw Failure();
        }

        string query = Path.Combine(folder, names[0]);
        string dump = Path.Combine(folder, names[1]);
        // A transient marker for this invocation only. A legitimate service restart or package update
        // between backups must not by itself invalidate the stable database ids.
        string[] files = runUser is null ? [sockets[0], query, dump] : [sockets[0], query, dump, runUser, "/usr/bin/env"];
        string revision = string.Join('/', files.Select(file =>
        {
            using var handle = Native.open(file, Native.PathOnly | Native.CloseOnExec | Native.NoFollow);
            var (inode, seconds, nanos) = Native.ChangeStamp(handle);
            return string.Create(CultureInfo.InvariantCulture, $"{inode}:{seconds}:{nanos}");
        }));
        return new Endpoint(sockets[0], account.Uid, query, dump, runUser, revision);
    }

    private static ProcessStartInfo Start(Endpoint instance, SnapshotScope scope, string? database)
    {
        bool postgres = scope.Engine == "postgresql";
        string tool = database is null ? instance.Query : instance.Dump;
        var start = new ProcessStartInfo(instance.RunUser ?? tool)
        {
            WorkingDirectory = "/",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var clean = SocketInventory.CleanEnvironment();
        start.Environment.Clear();
        foreach (var (key, value) in clean)
        {
            start.Environment[key] = value;
        }
        // runuser may add PAM or login defaults. Clear the child environment a second time.
        List<string> args = [];
        if (postgres)
        {
            args.AddRange(["-u", "postgres", "--", "/usr/bin/env", "-i"]);
            args.AddRange(clean.Select(kv => kv.Key + "=" + kv.Value));
            args.AddRange([tool, "--no-password", "--host=" + Path.GetDirectoryName(instance.Socket),
                "--port=" + scope.Port.ToString(CultureInfo.InvariantCulture), "--username=postgres", "--dbname=" + (database ?? "postgres")]);
        }
        else
        {
            // MySQL 8.0.36 warns even for --skip-password. It has no password by default. No
            // option files, login file, inherited variables or interactive input are available.
            args.Add("--no-defaults");
            if (scope.Engine == "mariadb")
            {
                args.Add("--skip-password");
            }
            args.AddRange(["--protocol=SOCKET", "--host=localhost", "--socket=" + instance.Socket,
                "--user=root", "--default-character-set=utf8mb4"]);
        }
        if (database is null)
        {
            args.AddRange(SocketInventory.QueryArguments(postgres));
        }
        else if (postgres)
        {
            args.AddRange(["--no-owner", "--no-acl", "--format=plain"]);
        }
        else
        {
            args.AddRange(["--single-transaction", "--quick", "--routines", "--triggers", "--events", "--hex-blob", "--no-tablespaces"]);
            if (scope.Engine == "mysql")
            {
                args.Add("--set-gtid-purged=OFF");
            }
            args.Add(database);
        }
        foreach (string argument in args)
        {
            start.ArgumentList.Add(argument);
        }
        return start;
    }

    private static async Task PumpAsync(ProcessStartInfo start, Action<ReadOnlySpan<byte>> accept, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw Failure();
        void Stop()
        {
            try
            {
                child.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // A concurrent normal exit is allowed. Reap the child below.
            }
        }
        using var cancel = token.Register(Stop);
        child.StandardInput.Close();
        var diagnostics = DrainAsync(child.StandardError.BaseStream, token);
        try
        {
            bool any = false;
            byte[] buffer = new byte[SnapshotWire.BlockLimit];
            int count;
            while ((count = await child.StandardOutput.BaseStream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                token.ThrowIfCancellationRequested();
                accept(buffer.AsSpan(0, count));
                any = true;
            }
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            bool warned = await diagnostics.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!any || child.ExitCode != 0 || warned)
            {
                throw Failure();
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                Stop();
            }
            await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
            await diagnostics.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task<bool> DrainAsync(Stream stream, CancellationToken token)
    {
        // Never forward SQL utility diagnostics, paths or query results to the SSH client.
        byte[] buffer = new byte[4096];
        bool seen = false;
        while (await stream.ReadAsync(buffer, token).ConfigureAwait(false) > 0)
        {
            seen = true;
        }
        return seen;
    }
}
