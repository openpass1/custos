extern alias SshHelper;

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Snapshots = SshHelper::Custos.Service.Platform.StrictLvmSnapshot;

namespace Custos.Linux.Tests;

/// <summary>Disposable CI machine only. The daemon has its own mount namespace, account table,
/// host key, allow-list and loopback port. No system account, daemon or SSH configuration is edited.</summary>
[Collection(HelperLabGroup.Name)]
public sealed partial class HelperSshLabTests
{
    private const int PostgresPort = 55291;

    [Fact]
    public async Task SQLite_WAL_and_files_restore_from_one_SSH_snapshot_while_the_live_data_changes()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_HELPER_SSH_SQLITE_LAB") == "1"
            && Environment.GetEnvironmentVariable("CUSTOS_HELPER_SSH_LAB") == "1", "Needs the disposable SQLite and SSH lab.");
        string? executable = Environment.GetEnvironmentVariable("CUSTOS_HELPER_LAB");
        Assert.NotNull(executable);
        Assert.True(Path.IsPathFullyQualified(executable) && File.Exists(executable));
        Assert.True(Disks.CanLvm && !TestPlace.Installed);
        Assert.Equal("tmpfs", MountTable.Read().At("/var/tmp")?.FileSystem);
        Assert.NotEqual(Assert.IsType<string>(new FileInfo("/proc/1/ns/mnt").LinkTarget),
            Assert.IsType<string>(new FileInfo("/proc/self/ns/mnt").LinkTarget));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var token = limit.Token;

        using var disk = new Disks.LvmVolume(320, 128);
        string Folder(string path) => Directory.CreateDirectory(Path.Combine(disk.MountPoint, path)).FullName;
        string[] roots = [Folder("site"), Folder("data"), Folder("configs")];
        string[] folders = [Folder("site/store"), Folder("data/Проект 2")];
        string[] databases = [.. folders.Select(folder => Path.Combine(folder, "state.sqlite"))];
        string changing = Path.Combine(roots[2], "record");
        File.WriteAllText(changing, "before");
        File.WriteAllText(databases[1] + ".txt", "neighbour");
        File.WriteAllText(Path.Combine(roots[0], "draft.tmp"), "excluded");
        Disks.Run("chown", ["--", "65534:65534", .. folders]);
        var scope = new SnapshotScope(roots, [roots[0] + "/*.tmp"], DbEngines.Sqlite, 0, databases);

        // The large, compressible first image exceeds the SSH window. Both markers are present
        // ONLY in committed WAL frames. Keep the two connections open until after the restore.
        using var writer = StartSqliteLab("""
            import os, sqlite3, sys
            assert os.geteuid() != 0
            handles = []
            for n, path in enumerate(sys.argv[1:]):
                db = sqlite3.connect(path)
                handles.append(db)
                db.execute("CREATE TABLE inventory(label TEXT)")
                if n == 0:
                    db.execute("CREATE TABLE payload(bytes BLOB)")
                    db.execute("INSERT INTO payload VALUES (zeroblob(9437184))")
                db.commit()
                assert db.execute("PRAGMA journal_mode=WAL").fetchone()[0] == "wal"
                db.execute("PRAGMA wal_autocheckpoint=0")
                db.execute("INSERT INTO inventory VALUES (?)", ("before-" + str(n),))
                db.commit()
                plain = sqlite3.connect("file:" + path + "?mode=ro&immutable=1", uri=True)
                assert plain.execute("SELECT COUNT(*) FROM inventory").fetchone()[0] == 0
                plain.close()
            print("ready", flush=True)
            if sys.stdin.readline().strip() == "advance":
                handles[1].execute("UPDATE inventory SET label='after'")
                handles[1].commit()
                print(handles[1].execute("SELECT label FROM inventory").fetchone()[0], flush=True)
                sys.stdin.readline()
            for db in handles:
                db.close()
            """, databases);
        using var stop = KillOnStop(writer, token);
        try
        {
            Assert.Equal("ready", await writer.StandardOutput.ReadLineAsync(token));
            foreach (string file in databases)
            {
                Assert.True(new FileInfo(file + "-wal").Length > 32);
                Assert.True(File.Exists(file + "-shm"));
            }
            var policy = Policy.Parse(Snapshots.PreparePolicy(scope.Encode(), "64", "90", token));
            using var site = new Source(policy, "site-data");
            using var other = new Source(policy with { Root = Folder("unrelated"), Scope = null, DatabaseIds = null }, "private");
            using var daemon = new LabDaemon();
            await daemon.StartAsync(executable, site, other, token);
            var target = daemon.Target(site);
            using (var session = SshNetConnector.Instance.Connect(target, token))
            {
                Refused(session, SnapshotWire.DatabaseCommand + policy.DatabaseIds![0], 64, token);
                using var query = session.Start(SnapshotSetup.InfoCommand, token);
                byte[] metadata = new byte[SnapshotSetup.InfoLimit + 1];
                int size = await query.Output.ReadAtLeastAsync(metadata, metadata.Length, false, token);
                Assert.Equal(0, query.WaitForExit().Code);
                var info = SnapshotSetup.ParseInfo(metadata.AsSpan(0, size), site.Id, site.Policy.Root, scope);
                Assert.Equal(policy.DatabaseIds, info.DatabaseIds);
                Assert.Equal(Convert.ToHexString(site.Hash), info.PolicySha256);
            }

            var probe = new FirstFramePlatform(() =>
            {
                Assert.NotEmpty(SnapshotFolders());
                writer.StandardInput.WriteLine("advance");
                writer.StandardInput.Flush();
                Assert.Equal("after", writer.StandardOutput.ReadLine());
                File.WriteAllText(changing, "after");
            });
            var restored = BackupAndRestore(site, target, token, scope: scope, receiver: probe);
            Assert.True(restored.HasValue);
            Assert.Equal(1, probe.Transfers);
            Assert.Equal("after", File.ReadAllText(changing));
            AssertReleased(disk);
            Assert.False(Directory.Exists(Path.Combine(SnapshotScope.SqliteWork, "work")));
            var (set, folder) = restored.Value;
            var remote = Assert.IsType<ManifestRemote>(set.Header.Remote);
            Assert.Equal("2.3", remote.HelperVersion);
            Assert.False(string.IsNullOrEmpty(remote.SnapshotWindow));
            Assert.Equal(remote.SnapshotWindow, remote.DatabaseWindow);
            Assert.Equal(2, remote.SnapshotDatabaseCount);
            Assert.Equal(policy.RelativeExcludes, remote.SnapshotExcludes);
            Assert.Equal(3, Directory.GetFiles(folder, "*.tar", SearchOption.AllDirectories).Length);
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string root in policy.RelativeRoots)
            {
                using var input = File.OpenRead(Path.Combine(folder, RestoreEngine.TarName(root)));
                foreach (var (path, body) in HelperSnapshotTests.Contents(input))
                {
                    Assert.StartsWith(root + "/", path, StringComparison.Ordinal);
                    files.Add(path, body);
                }
            }
            foreach (string forbidden in SnapshotScope.SqliteExclusions(scope.RelativeSqliteFiles(policy.Mount)))
            {
                Assert.DoesNotContain(forbidden, files.Keys);
            }
            Assert.Equal(3, files.Count);
            Assert.Equal("site-data", files["site/record"]);
            Assert.Equal("neighbour", files["data/Проект 2/state.sqlite.txt"]);
            Assert.Equal("before", files["configs/record"]);
            Assert.Equal(2, set.Header.Databases.Count);
            string[] images = Directory.GetFiles(folder, "*.sqlite", SearchOption.AllDirectories);
            Assert.Equal(2, images.Length);
            for (int i = 0; i < databases.Length; i++)
            {
                var row = Assert.Single(set.Header.Databases, db => db.Name == databases[i]);
                Assert.Equal(DbEngines.Sqlite, row.Engine);
                Assert.True(row.Ok);
                Assert.NotNull(row.File);
                string path = row.File.Replace('\\', '/');
                Assert.StartsWith("db/sqlite/", path, StringComparison.Ordinal);
                string restoredFile = Path.Combine(folder, path);
                Assert.Contains(restoredFile, images);
                Assert.Equal(i == 0 ? "before-0" : "before-1", await CheckRestoredSqliteAsync(restoredFile, token));
            }
        }
        finally
        {
            if (!writer.HasExited)
            {
                writer.StandardInput.Close();
            }
            await writer.WaitForExitAsync(CancellationToken.None);
        }
        Assert.Equal(0, writer.ExitCode);
    }

    // Test only. The receiver never opens databases. Verify just these synthetic restored
    // images in an unprivileged process with no paths or SQL supplied by the source.
    private static async Task<string> CheckRestoredSqliteAsync(string path, CancellationToken token)
    {
        using var reader = StartSqliteLab("""
            import os, sqlite3, sys
            assert os.geteuid() != 0
            image = sys.stdin.buffer.read()
            assert image[18:20] == b"\x01\x01"
            db = sqlite3.connect(":memory:")
            db.deserialize(image)
            db.execute("PRAGMA trusted_schema=OFF")
            db.execute("PRAGMA query_only=ON")
            assert db.execute("PRAGMA quick_check(1)").fetchall() == [("ok",)]
            rows = db.execute("SELECT label FROM inventory").fetchall()
            assert len(rows) == 1
            print(rows[0][0])
            """, []);
        using var stop = KillOnStop(reader, token);
        using var input = File.OpenRead(path);
        await input.CopyToAsync(reader.StandardInput.BaseStream, token);
        reader.StandardInput.Close();
        string? value = await reader.StandardOutput.ReadLineAsync(token);
        await reader.WaitForExitAsync(token);
        Assert.Equal(0, reader.ExitCode);
        return Assert.IsType<string>(value);
    }

    private static Process StartSqliteLab(string script, string[] paths)
    {
        var start = new ProcessStartInfo("/usr/bin/setpriv")
        {
            WorkingDirectory = "/", UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, StandardInputEncoding = new UTF8Encoding(false),
            ArgumentList =
            {
                "--reuid=65534", "--regid=65534", "--clear-groups", "--no-new-privs",
                "/usr/bin/python3", "-I", "-S", "-c", script,
            },
        };
        start.Environment.Clear();
        start.Environment["LC_ALL"] = "C.UTF-8";
        foreach (string path in paths)
        {
            start.ArgumentList.Add(path);
        }
        return Process.Start(start)!;
    }

    // This observes an actual SSH.NET channel. Hold the consumer until the server has begun
    // sending the first database, then change both the second live database and a live file.
    private sealed class FirstFramePlatform(Action afterFirstBytes) : LocalBackupPlatform, ISshConnector
    {
        public int Transfers { get; private set; }
        public override ISshConnector Ssh => this;

        public ISshSession Connect(SshTarget target, CancellationToken cancellationToken) =>
            new Session(SshNetConnector.Instance.Connect(target, cancellationToken), this, afterFirstBytes);

        private sealed class Session(ISshSession inner, FirstFramePlatform owner, Action change) : ISshSession
        {
            public string HostKeySha256 => inner.HostKeySha256;
            public void Dispose() => inner.Dispose();
            public ISshCommand Start(string command, CancellationToken cancellationToken)
            {
                Assert.Equal(SnapshotWire.Command, command);
                Assert.Equal(1, ++owner.Transfers);
                var channel = inner.Start(command, cancellationToken);
                try
                {
                    Assert.True(SpinWait.SpinUntil(() => channel.Buffered > 0 || cancellationToken.IsCancellationRequested,
                        TimeSpan.FromSeconds(30)), "No SQLite frame arrived over SSH.");
                    cancellationToken.ThrowIfCancellationRequested();
                    change();
                    return channel;
                }
                catch
                {
                    channel.Dispose();
                    throw;
                }
            }
        }
    }

    private static string RequirePostgresLab()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_HELPER_SSH_POSTGRES_LAB") == "1"
            && Environment.GetEnvironmentVariable("CUSTOS_HELPER_SSH_LAB") == "1", "Needs the disposable socket and SSH lab.");
        string? executable = Environment.GetEnvironmentVariable("CUSTOS_HELPER_LAB");
        Assert.NotNull(executable);
        Assert.True(Path.IsPathFullyQualified(executable) && File.Exists(executable));
        Assert.True(Disks.CanLvm && !TestPlace.Installed);
        Assert.Equal("tmpfs", MountTable.Read().At("/run/postgresql")?.FileSystem);
        Assert.NotEqual(Assert.IsType<string>(new FileInfo("/proc/1/ns/mnt").LinkTarget),
            Assert.IsType<string>(new FileInfo("/proc/self/ns/mnt").LinkTarget));
        Assert.DoesNotContain(File.ReadLines("/proc/self/mountinfo"),
            line => line.Contains(" shared:", StringComparison.Ordinal) || line.Contains(" master:", StringComparison.Ordinal));
        var postgres = Assert.IsType<UnixAccount>(Native.Account("postgres"));
        Assert.True(postgres is { Uid: > 0, Gid: > 0 });
        Assert.Equal(postgres.Gid, Native.GroupId("postgres"));
        Assert.True(DbFinder.IsSocket("/run/postgresql/.s.PGSQL.55291", postgres.Uid));
        return executable;
    }

    [Fact]
    public async Task One_SSH_grant_restores_three_roots_four_exclusions_and_five_of_six_Postgres_databases()
    {
        string executable = RequirePostgresLab();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var token = limit.Token;

        // Never create databases in a runner's pre-existing installation. The lab has its own
        // empty cluster, no TCP listener and a Unix socket in the private tmpfs above.
        Assert.Equal("custos-helper-lab|/run/postgresql/lab|55291||0", await SqlAsync("postgres", """
            SELECT current_setting('cluster_name'), current_setting('data_directory'), current_setting('port'),
                current_setting('listen_addresses'), count(*) FROM pg_database
                WHERE NOT datistemplate AND datname <> 'postgres';
            """, token));
        string[] selected = ["site", "Запасы 1С", "jobs-archive", "app.stage", "sales"];
        const string other = "unselected";
        foreach (string name in selected.Append(other))
        {
            await SqlAsync("postgres", $"CREATE DATABASE \"{name}\";", token);
            await SqlAsync(name, $"CREATE TABLE inventory(label text); INSERT INTO inventory VALUES ('marker-{name}');", token);
        }

        using var disk = new Disks.LvmVolume(320, 128);
        string Folder(string path) => Directory.CreateDirectory(Path.Combine(disk.MountPoint, path)).FullName;
        string[] roots = [Folder("site"), Folder("data/Проект 2"), Folder("configs")];
        string[] masks = [roots[0] + "/cache", roots[0] + "/*.tmp", roots[1] + "/*/skip.log", roots[2] + "/secret-?.ini"];
        var scope = new SnapshotScope(roots, masks, DbEngines.PostgreSql, PostgresPort, selected);
        var neighbour = new SnapshotScope([Folder("private")], [], DbEngines.PostgreSql, PostgresPort, [other]);
        Policy Prepare(SnapshotScope choice) => Policy.Parse(Snapshots.PreparePolicy(choice.Encode(), "64", "90", token));
        using var site = new Source(Prepare(scope), "first");
        using var hidden = new Source(Prepare(neighbour), "separate grant");
        File.WriteAllText(Path.Combine(roots[1], "record"), "second");
        File.WriteAllText(Path.Combine(roots[2], "record"), "third");
        File.WriteAllText(Path.Combine(Folder("site/cache"), "leaf"), "excluded");
        File.WriteAllText(Path.Combine(roots[0], "draft.tmp"), "excluded");
        File.WriteAllText(Path.Combine(Folder("data/Проект 2/sub"), "skip.log"), "excluded");
        File.WriteAllText(Path.Combine(roots[2], "secret-1.ini"), "excluded");
        File.WriteAllText(Path.Combine(Folder("site/sub"), "keep.tmp"), "different depth");

        using var daemon = new LabDaemon();
        await daemon.StartAsync(executable, site, hidden, token);
        var target = daemon.Target(site);
        using (var session = SshNetConnector.Instance.Connect(target, token))
        {
            Refused(session, SnapshotWire.DatabaseCommand + Assert.Single(hidden.Policy.DatabaseIds!), 64, token);
            using var query = session.Start(SnapshotSetup.InfoCommand, token);
            byte[] metadata = new byte[SnapshotSetup.InfoLimit + 1];
            int size = await query.Output.ReadAtLeastAsync(metadata, metadata.Length, false, token);
            Assert.Equal(0, query.WaitForExit().Code);
            var info = SnapshotSetup.ParseInfo(metadata.AsSpan(0, size), site.Id, site.Policy.Root, scope);
            Assert.Equal(Convert.ToHexString(site.Hash), info.PolicySha256);
            Assert.Equal(site.Policy.DatabaseIds, info.DatabaseIds);
        }

        var restored = BackupAndRestore(site, target, token, scope: scope);
        Assert.True(restored.HasValue);
        var (set, folder) = restored.Value;
        AssertReleased(disk);
        var remote = Assert.IsType<ManifestRemote>(set.Header.Remote);
        Assert.Equal(site.Policy.RelativeRoots.Select(r => "/" + r), remote.Roots);
        Assert.Equal(site.Policy.RelativeExcludes, remote.SnapshotExcludes);
        Assert.Equal(5, remote.SnapshotDatabaseCount);
        Assert.False(string.IsNullOrEmpty(remote.DatabaseWindow));
        Assert.False(string.IsNullOrEmpty(remote.SnapshotWindow));
        Assert.Equal(3, Directory.GetFiles(folder, "*.tar", SearchOption.AllDirectories).Length);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string root in remote.Roots)
        {
            using var input = File.OpenRead(Path.Combine(folder, RestoreEngine.TarName(root)));
            foreach (var (path, body) in HelperSnapshotTests.Contents(input))
            {
                Assert.StartsWith(root[1..] + "/", path, StringComparison.Ordinal);
                files.Add(path, body);
            }
        }
        Assert.Equal(4, files.Count);
        Assert.Equal("first", files["site/record"]);
        Assert.Equal("second", files["data/Проект 2/record"]);
        Assert.Equal("third", files["configs/record"]);
        Assert.Equal("different depth", files["site/sub/keep.tmp"]);

        Assert.Equal(5, set.Header.Databases.Count);
        string[] dumps = Directory.GetFiles(folder, "*.sql", SearchOption.AllDirectories);
        Assert.Equal(5, dumps.Length);
        foreach (string name in selected)
        {
            var row = Assert.Single(set.Header.Databases, db => db.Name == name);
            Assert.Equal(DbEngines.PostgreSql, row.Engine);
            Assert.True(row.Ok);
            Assert.NotNull(row.File);
            string relative = row.File.Replace('\\', '/');
            Assert.StartsWith("db/postgresql/", relative, StringComparison.Ordinal);
            string path = Path.Combine(folder, relative);
            Assert.Contains(path, dumps);
            string sql = await File.ReadAllTextAsync(path, token);
            Assert.DoesNotContain("marker-" + other, sql, StringComparison.Ordinal);
            string restoredName = "restored " + name;
            await SqlAsync("postgres", $"CREATE DATABASE \"{restoredName}\";", token);
            await SqlAsync(restoredName, sql, token);
            Assert.Equal("marker-" + name, await SqlAsync(restoredName, "SELECT label FROM inventory;", token));
        }
        Assert.Equal("marker-" + other, await SqlAsync(other, "SELECT label FROM inventory;", token));

        // A new database with the same name is a different object, even on the same socket.
        await SqlAsync("postgres", "ALTER DATABASE site RENAME TO original_site;", token);
        await SqlAsync("postgres", "CREATE DATABASE site;", token);
        using var stale = SshNetConnector.Instance.Connect(target, token);
        Refused(stale, SnapshotSetup.InfoCommand, 66, token);
        Refused(stale, SnapshotWire.DatabaseCommand + site.Policy.DatabaseIds![0], 66, token);
        Refused(stale, SnapshotWire.Command, 66, token);
        AssertReleased(disk);
    }

    private enum PostgresSession { Administrator, Application, TableDenied, LoginDenied }

    // Only the known local peer of this synthetic lab receives SQL on stdin. The product restores
    // files only. It never invokes a database client on the destination to execute remote output.
    private static async Task<string> SqlAsync(string database, string sql, CancellationToken token,
        int port = PostgresPort, PostgresSession session = PostgresSession.Administrator)
    {
        var start = new ProcessStartInfo("/usr/sbin/runuser")
        {
            WorkingDirectory = "/", UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false),
            ArgumentList =
            {
                "-u", "postgres", "--", "/usr/bin/env", "-i", "LC_ALL=C", "PGCLIENTENCODING=UTF8",
                "HOME=/run/postgresql/home", "PATH=/usr/bin:/bin", "/usr/lib/postgresql/16/bin/psql",
                "-X", "-w", "-qAt", "-v", "ON_ERROR_STOP=1", "-v", "VERBOSITY=verbose",
                "--host=/run/postgresql", "--port=" + port.ToString(CultureInfo.InvariantCulture), "--dbname", database,
                "--username", session == PostgresSession.Administrator ? "postgres" : "custos_user",
            },
        };
        start.Environment.Clear();
        using var process = Process.Start(start)!;
        using var stop = KillOnStop(process, token);
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        if (session != PostgresSession.LoginDenied)
            await process.StandardInput.WriteLineAsync(sql.AsMemory(), token);
        process.StandardInput.Close();
        await process.WaitForExitAsync(token);
        if (session == PostgresSession.LoginDenied)
        {
            Assert.Equal(2, process.ExitCode);
            Assert.Contains("Peer authentication failed for user \"custos_user\"", await errors, StringComparison.Ordinal);
        }
        else if (session == PostgresSession.TableDenied)
        {
            Assert.Equal(3, process.ExitCode);
            string message = await errors;
            Assert.Contains("42501:", message, StringComparison.Ordinal);
            Assert.Contains("permission denied for table inventory", message, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(process.ExitCode == 0, await errors);
        }
        return (await output).Trim();
    }

    private static CancellationTokenRegistration KillOnStop(Process process, CancellationToken token) =>
        token.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The lab process already exited.
            }
        });

    [Fact]
    public async Task Forced_keys_isolate_their_roots_and_a_failed_snapshot_never_publishes_a_backup()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_HELPER_SSH_LAB") == "1", "Needs the disposable SSH lab.");
        string? executable = Environment.GetEnvironmentVariable("CUSTOS_HELPER_LAB");
        Assert.NotNull(executable);
        Assert.True(Path.IsPathFullyQualified(executable) && File.Exists(executable));
        Assert.True(Disks.CanLvm && Disks.Have("unshare", "sshd", "ssh-keygen", "mount", "tar"));
        Assert.True(Directory.Exists("/etc/custos/helper.d") && Directory.Exists("/run/sshd"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var token = timeout.Token;

        using var disk = new Disks.LvmVolume(320, 128);
        var origin = Assert.IsType<LogicalVolume>(Lvm.Get(disk.Group, "data"));
        var policy = new Policy(disk.MountPoint, Path.Combine(disk.MountPoint, "site"), "ext4",
            StrictLvmSnapshot.OriginUuid(origin), 16, 30);
        using var site = new Source(policy, "first");
        using var docs = new Source(policy with { Root = Path.Combine(disk.MountPoint, "docs") }, "second");
        using var daemon = new LabDaemon();
        await daemon.StartAsync(executable, site, docs, token);
        var first = daemon.Target(site);
        var second = daemon.Target(docs);

        // The server actually presents its ephemeral host key. A stale pin fails before authentication.
        var stale = first with { HostKeySha256 = SshKeys.Fingerprint(new byte[32]) };
        var changed = Assert.Throws<SshHostKeyException>(() => SshNetConnector.Instance.Connect(stale, token));
        Assert.Equal(first.HostKeySha256, changed.Actual);
        Assert.Equal(stale.HostKeySha256, changed.Expected);

        using (var session = SshNetConnector.Instance.Connect(first, token))
        {
            foreach (string command in new[] { "info", "--recover", "--prepare-policy", "tar-since 0 gzip",
                SnapshotWire.Command + " docs", SnapshotWire.Command + "\n", SnapshotSetup.InfoCommand + " docs",
                SnapshotApplications.Command + " docs" })
            {
                Refused(session, command, 64, token);
            }
            using var query = session.Start(SnapshotSetup.InfoCommand, token);
            byte[] metadata = new byte[SnapshotSetup.InfoLimit + 1];
            int size = await query.Output.ReadAtLeastAsync(metadata, metadata.Length, false, token);
            Assert.Equal(0, query.WaitForExit().Code);
            SnapshotSourceInfo info = SnapshotSetup.ParseInfo(metadata.AsSpan(0, size), site.Id, site.Policy.Root);
            Assert.Equal(Convert.ToHexString(site.Hash), info.PolicySha256);
            Assert.Equal(site.Policy.Mount, info.Mount);
            Assert.Equal(site.Policy.TimeoutSeconds, info.TimeoutSeconds);
            Assert.Equal(site.Policy.Extents, info.Extents);
            Assert.Equal(["data"], disk.Volumes());
        }

        // Both keys address the same helper executable but report only their own root.
        // This site has no database grant. The peer must not echo any name or config text.
        string content = Path.Combine(site.Policy.Root, "wp-content");
        string config = Path.Combine(site.Policy.Root, "wp-config.php");
        Directory.CreateDirectory(Path.Combine(content, "uploads"));
        File.WriteAllText(config, """
            <?php
            define('DB_NAME', 'private_site');
            define('DB_HOST', 'localhost:/run/mysqld/mysqld.sock');
            define('DB_PASSWORD', 'not-an-ssh-result');
            """);
        foreach (var (target, grant, expected) in new[] { (first, site, "unapproved"), (second, docs, "missing") })
        {
            using var session = SshNetConnector.Instance.Connect(target, token);
            using var command = session.Start(SnapshotApplications.Command, token);
            var data = new byte[SnapshotApplications.Size(null) + 1];
            int size = await command.Output.ReadAtLeastAsync(data, data.Length, false, token);
            Assert.Equal(0, command.WaitForExit().Code);
            byte[] pin = SnapshotWire.BoundHash(grant.Id, grant.Hash);
            Assert.Equal(new HelperApplication(expected), Assert.Single(SnapshotApplications.Decode(data.AsSpan(0, size), pin, null)));
        }
        File.Delete(config);
        Directory.Delete(Path.Combine(content, "uploads"));
        Directory.Delete(content);
        AssertReleased(disk);

        BackupAndRestore(site, first, token);
        BackupAndRestore(docs, second, token);
        AssertReleased(disk);

        // Both failures must clean up by themselves, before another request can run orphan recovery.
        foreach (bool cancel in new[] { false, true })
        {
            await InterruptPausedReaderAsync(first, Path.Combine(site.Policy.Root, "large"), cancel, token);
            using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(token);
            cleanup.CancelAfter(TimeSpan.FromSeconds(60));
            while (disk.Volumes().Count != 1 || SnapshotFolders().Any())
            {
                await Task.Delay(200, cleanup.Token);
            }
            AssertReleased(disk);
        }

        // Revoke only the first public key. Neither a cached session nor a daemon restart is involved.
        daemon.Authorize(docs);
        var revoked = Assert.Throws<SshFailedException>(() => SshNetConnector.Instance.Connect(first, token));
        Assert.Equal(Messages.Format(Messages.RemoteKeyRefused, $"{first.Host}:{first.Port}", first.User), revoked.Message);
        BackupAndRestore(docs, second, token);
        AssertReleased(disk);

        // Consume only extents from this test's loop device. Free space inside ext4 cannot help.
        Disks.Run("lvcreate", "-q", "-y", "-Wy", "-n", "reserve", "-l", "100%FREE", disk.Group);
        try
        {
            using (var session = SshNetConnector.Instance.Connect(second, token))
            {
                Refused(session, SnapshotSetup.InfoCommand, 68, token);
                Refused(session, SnapshotWire.Command, 68, token);
            }
            BackupAndRestore(docs, second, token, noSpace: true);
        }
        finally
        {
            Disks.Run("lvremove", "-q", "-y", "-f", disk.Group + "/reserve");
        }
        AssertReleased(disk);
    }

    private static void Refused(ISshSession session, string operation, int code, CancellationToken token)
    {
        using var command = session.Start(operation, token);
        Assert.Equal(-1, command.Output.ReadByte());
        var status = command.WaitForExit();
        Assert.Equal(code, status.Code);
        Assert.True(string.IsNullOrEmpty(status.Errors));
    }

    private static async Task InterruptPausedReaderAsync(SshTarget target, string path, bool cancel, CancellationToken token)
    {
        using (var file = File.Create(path))
        {
            file.SetLength(64L * 1024 * 1024);
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var session = SshNetConnector.Instance.Connect(target, token);
        ISshCommand? command = null;
        try
        {
            command = session.Start(SnapshotWire.Command, stop.Token);
            var magic = new byte[SnapshotWire.Magic.Length];
            await command.Output.ReadExactlyAsync(magic, token);
            Assert.Equal(SnapshotWire.Magic.ToArray(), magic);

            // Leave SSH.NET receiving while the destination is paused. The window must fill
            // and stay bounded with the snapshot still live, well before the Helper timeout.
            const long window = 4L * 1024 * 1024;
            using var fill = CancellationTokenSource.CreateLinkedTokenSource(token);
            fill.CancelAfter(TimeSpan.FromSeconds(10));
            while (command.Buffered < window)
            {
                await Task.Delay(20, fill.Token);
            }
            await Task.Delay(100, fill.Token);
            Assert.Equal(window, command.Buffered);
            Assert.NotEmpty(SnapshotFolders());
            if (cancel)
            {
                await stop.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.Throws<IOException>(() => command.Output.ReadByte());
            }
        }
        finally
        {
            // In the disconnect case the session must release the blocked receive callback
            // on its own. Disposing the command first would hide a deadlock here.
            try
            {
                await Task.Run(session.Dispose, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            finally
            {
                command?.Dispose();
            }
        }
    }

    private const string SnapshotFolder = "/run/custos-helper-lvm";

    private static IEnumerable<string> SnapshotFolders() =>
        Directory.EnumerateDirectories(SnapshotFolder, "custos-helper-snap-*");

    private static void AssertReleased(Disks.LvmVolume disk)
    {
        Assert.Equal(["data"], disk.Volumes());
        Assert.Empty(SnapshotFolders());
        Assert.Empty(MountTable.Read().Below(SnapshotFolder));
        Assert.NotNull(MountTable.Read().At(disk.MountPoint));
    }

    private static (StoredSet Set, string Folder)? BackupAndRestore(Source source, SshTarget target, CancellationToken token,
        bool noSpace = false, SnapshotScope? scope = null, LocalBackupPlatform? receiver = null)
    {
        var platform = receiver ?? new LocalBackupPlatform();
        platform.SshKeySeeds["key"] = source.Seed;
        string destination = TestPlace.NewFolder("ssh-copy");
        var task = new TaskDefinition
        {
            Name = "SSH lab",
            BackupType = BackupTypes.Full,
            Sources =
            [
                new TaskSource
                {
                    Kind = SourceKinds.Ssh, Host = target.Host, Port = target.Port, User = target.User,
                    CredentialId = "key", HostKeySha256 = target.HostKeySha256, SnapshotGrantId = source.Id,
                },
            ],
            Archive = new ArchiveOptions { Format = ArchiveFormats.Zip, Level = 1 },
            Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = destination }],
            Verify = new VerifyOptions { EveryRuns = 1 },
        };
        var log = new LabLog();
        using var gate = new PauseGate();
        var request = new BackupRequest
        {
            Task = task, RunId = Guid.NewGuid().ToString(), Trigger = RunTriggers.Manual, StartedAt = DateTimeOffset.UtcNow,
            Snapshot = SnapshotGrant.Approve(task, source.Seed, source.Policy.Mount, source.Policy.RelativeRoot,
                source.Hash, 16 * 1024 * 1024, TimeSpan.FromSeconds(60), scope: scope, databaseIds: source.Policy.DatabaseIds),
        };
        var result = new BackupEngine(platform, new MemoryFileStateStore(), log).Run(request, gate, token);
        // Folder-only scanning would miss both a valid ZIP and an archive published by mistake.
        var access = new ArchiveAccess(platform.Archives, null);
        var sets = SetCatalog.Scan(destination, task.Id, access);
        if (noSpace)
        {
            Assert.Equal(RunStatuses.Error, result.Status);
            Assert.True(result.VssFailed);
            Assert.Equal(Messages.SnapshotNoSpace, result.ErrorMessage);
            Assert.Contains(Messages.SnapshotNoSpace, log.Errors);
            Assert.Empty(sets);
            Assert.Empty(Directory.EnumerateFiles(destination, "*.zip", SearchOption.AllDirectories));
            var report = RunReports.Finish(new RunRecord
            {
                RunId = request.RunId, TaskId = task.Id, TaskName = task.Name, Trigger = request.Trigger,
                BackupType = result.BackupType, StartedAt = request.StartedAt, Status = result.Status,
                ErrorMessage = result.ErrorMessage, Errors = result.Errors, Remote = result.Remote,
            }, result, null);
            Assert.Equal(RunStatuses.Error, report.Status);
            Assert.Equal(Messages.SnapshotNoSpace, report.ErrorMessage);
            return null;
        }

        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.True(Assert.Single(result.Verify.Checks).Ok);
        var set = Assert.Single(sets);
        string restored = TestPlace.NewFolder("ssh-restore");
        var restore = new RestoreEngine(log).Run(new RestoreRequest
        {
            Sets = sets, Set = set, TargetFolder = restored, Access = access,
        }, token);
        Assert.True(restore.Status == RunStatuses.Success, restore.ErrorMessage);
        if (scope is null)
        {
            string root = source.Policy.RelativeRoot;
            string archive = Assert.Single(Directory.EnumerateFiles(restored, "*.tar", SearchOption.AllDirectories));
            Assert.Equal(Path.Combine(restored, root + ".tar"), archive);
            using var stream = File.OpenRead(archive);
            var record = Assert.Single(HelperSnapshotTests.Contents(stream));
            Assert.Equal(root + "/record", record.Key);
            Assert.Equal(source.Marker, record.Value);
        }
        return (set, restored);
    }

    private sealed class LabLog : IRunLog
    {
        public List<string> Errors { get; } = [];

        public void Write(RunLogLevel level, string message)
        {
            if (level == RunLogLevel.Error)
            {
                Errors.Add(message);
            }
        }
    }

    private sealed class Source : IDisposable
    {
        public string Id { get; }
        public byte[] Seed { get; }
        public Policy Policy { get; }
        public string Marker { get; }
        public byte[] Hash { get; }
        private string Config => "/etc/custos/helper.d/" + Id + ".json";

        public Source(Policy policy, string marker, string? id = null, byte[]? seed = null)
        {
            Id = id ?? Guid.NewGuid().ToString("N");
            Seed = seed ?? SshKeys.NewSeed();
            Policy = policy;
            Marker = marker;
            Directory.CreateDirectory(policy.Root);
            File.WriteAllText(Path.Combine(policy.Root, "record"), marker);
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(policy);
            Hash = SHA256.HashData(json);
            using var file = new FileStream(Config, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            file.Write(json);
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(Seed);
            File.Delete(Config);
        }
    }

    private sealed partial class LabDaemon : IDisposable
    {
        private const string Address = "127.0.0.1";
        private readonly string _home = "/run/custos-ssh-lab-" + Guid.NewGuid().ToString("N");
        private string _login = "custoslab" + Guid.NewGuid().ToString("N")[..12];
        public int Port { get; } = FreePort();
        private string? _fingerprint;
        private Process? _process;

        public SshTarget Target(Source source) => new(Address, Port, _login, source.Seed, _fingerprint);

        public void Authorize(params Source[] sources)
        {
            string path = Path.Combine(_home, "authorized_keys");
            File.WriteAllLines(path, sources.Select(s =>
                $"restrict,from=\"{Address}\",command=\"/bin/sh {_home}/launch {s.Id}\" {SshKeys.PublicKeyLine(s.Seed, "lab")}"));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public async Task StartAsync(string executable, Source first, Source? second, CancellationToken token, BashGrant? bash = null)
        {
            Directory.CreateDirectory(_home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (bash is not null)
            {
                _login = SnapshotSetup.LoginName(first.Id);
            }
            string key = Path.Combine(_home, "host");
            Disks.Run("ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", key, "-C", "lab");
            _fingerprint = SshKeys.Fingerprint(Convert.FromBase64String(File.ReadAllText(key + ".pub").Split(' ')[1]));

            // The namespace needs OpenSSH's unprivileged user and one synthetic UID 0 login for LVM.
            // It has no valid password hash. No real login can match AllowUsers or the ephemeral keys.
            string sshd = File.ReadLines("/etc/passwd").Single(line => line.StartsWith("sshd:", StringComparison.Ordinal));
            var accounts = new List<string> { sshd, $"{_login}:x:0:0:lab:{_home}:/bin/sh" };
            if (first.Policy.Scope?.Engine is DbEngines.PostgreSql or DbEngines.MySql or DbEngines.MariaDb)
            {
                // Preserve the database socket owner's identity without any group memberships
                // or login shell. Only the synthetic account can use SSH.
                bool postgres = first.Policy.Scope.Engine == DbEngines.PostgreSql;
                string name = postgres ? "postgres" : "mysql";
                string home = postgres ? "/run/postgresql/home" : "/nonexistent";
                var owner = Assert.IsType<UnixAccount>(Native.Account(name));
                var daemon = Assert.IsType<UnixAccount>(Native.Account("sshd"));
                Assert.True(owner is { Uid: > 0, Gid: > 0 } && daemon is { Uid: > 0, Gid: > 0 });
                Assert.NotEqual(owner.Uid, daemon.Uid);
                Assert.NotEqual(owner.Gid, daemon.Gid);
                accounts.Add(FormattableString.Invariant(
                    $"{name}:x:{owner.Uid}:{owner.Gid}:lab:{home}:/usr/sbin/nologin"));
                File.WriteAllLines(Path.Combine(_home, "group"),
                [
                    "root:x:0:", FormattableString.Invariant($"sshd:x:{daemon.Gid}:"),
                    FormattableString.Invariant($"{name}:x:{owner.Gid}:"),
                ]);
            }
            File.WriteAllLines(Path.Combine(_home, "passwd"), accounts);
            File.CreateSymbolicLink(Path.Combine(_home, "helper"), executable);
            File.WriteAllText(Path.Combine(_home, "launch"), """
                set -eu
                exec /usr/bin/env -i LC_ALL=C PATH=/usr/sbin:/usr/bin:/sbin:/bin "SSH_ORIGINAL_COMMAND=${SSH_ORIGINAL_COMMAND-}" \
                    /usr/bin/unshare --mount --propagation private "$HOME/helper" "$1"
                """);
            Authorize(second is null ? [first] : [first, second]);
            if (bash is not null)
            {
                AuthorizeBash(bash);
            }
            File.WriteAllText(Path.Combine(_home, "config"), $"""
                AddressFamily inet
                ListenAddress {Address}
                Port {Port.ToString(CultureInfo.InvariantCulture)}
                HostKey {key}
                PidFile {_home}/pid
                AuthorizedKeysFile {_home}/authorized_keys
                AllowUsers {_login}@{Address}
                PermitRootLogin forced-commands-only
                AuthenticationMethods publickey
                PubkeyAuthentication yes
                PasswordAuthentication no
                KbdInteractiveAuthentication no
                UsePAM no
                UseDNS no
                DisableForwarding yes
                PermitTunnel no
                PermitTTY no
                PermitUserEnvironment no
                PermitUserRC no
                PrintMotd no
                PrintLastLog no
                StrictModes yes
                LogLevel ERROR
                """);

            // These bind mounts are local to the daemon. Only controlled filenames are shell inputs.
            var start = new ProcessStartInfo("/usr/bin/unshare")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "--mount", "--propagation", "private", "/bin/sh", "-ec",
                    "/usr/bin/mount --bind \"$1\" /etc/passwd; " +
                    "if test -f \"$3\"; then /usr/bin/mount --bind \"$3\" /etc/group; fi; " +
                    "exec /usr/sbin/sshd -D -e -f \"$2\"",
                    "lab", Path.Combine(_home, "passwd"), Path.Combine(_home, "config"), Path.Combine(_home, "group"),
                },
            };
            start.Environment.Clear();
            start.Environment["LC_ALL"] = "C";
            start.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
            _process = Process.Start(start) ?? throw new IOException("Cannot start the private SSH daemon.");
            _process.BeginErrorReadLine();
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
            ready.CancelAfter(TimeSpan.FromSeconds(15));
            while (!_process.HasExited)
            {
                using var probe = new TcpClient(AddressFamily.InterNetwork);
                try
                {
                    await probe.ConnectAsync(IPAddress.Loopback, Port, ready.Token);
                    return;
                }
                catch (SocketException)
                {
                    await Task.Delay(100, ready.Token);
                }
            }
            Assert.Fail("The private loopback daemon exited before accepting a connection.");
        }

        public void Dispose()
        {
            try
            {
                if (_process is { HasExited: false })
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit();
                }
            }
            finally
            {
                _process?.Dispose();
                if (Directory.Exists(_home))
                {
                    Directory.Delete(_home, recursive: true);
                }
            }
        }
    }
}
