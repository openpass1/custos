extern alias SshHelper;

using System.Formats.Tar;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Core.Storage;
using Custos.Service.Platform;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Snapshots = SshHelper::Custos.Service.Platform.StrictLvmSnapshot;

namespace Custos.Linux.Tests;

public sealed partial class HelperSshLabTests
{
    private const int MigrationPort = 55292;
    private static readonly string[] Selected = ["site", "stock", "jobs-archive", "app_stage", "sales"];

    [Fact]
    public async Task Bash_and_Helper_2_restore_separately_with_the_reviewed_exclusions_and_Postgres_permissions()
    {
        string helper = RequirePostgresLab();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        var token = limit.Token;
        await CheckBashAsync(token);
        string backup = PrivateFolder("migration-archives");
        string permissions = PrivateFolder("migration-permissions");
        using (var source = new MigrationCluster(MigrationPort))
        using (var disk = new Disks.LvmVolume(320, 128))
        {
            await SqlAsync("postgres", Roles, token, MigrationPort);
            foreach (string name in Selected.Append("unselected"))
            {
                await SqlAsync("postgres", $"CREATE DATABASE \"{name}\";", token, MigrationPort);
                await SqlAsync(name, $"""
                    CREATE TABLE public.inventory(label text);
                    INSERT INTO public.inventory VALUES ('before-{name}');
                    {TableRights}
                    """, token, MigrationPort);
            }
            await TakeBothCopiesAsync(helper, disk, backup, DbEngines.PostgreSql, permissions, token);
            AssertReleased(disk);
        }
        await RestoreBothCopiesAsync(backup, DbEngines.PostgreSql,
            (set, old, folder) => CheckRestoredDatabasesAsync(set, old, folder, permissions, token), token);
    }

    internal static async Task RunMysqlMigrationAsync(string helper, string engine, CancellationToken token)
    {
        Assert.True(engine is DbEngines.MySql or DbEngines.MariaDb);
        await CheckBashAsync(token);
        string backup = PrivateFolder("migration-archives");
        using (var disk = new Disks.LvmVolume(320, 128))
        {
            await TakeBothCopiesAsync(helper, disk, backup, engine, null, token);
            AssertReleased(disk);
        }
        HelperMysqlMigrationTests.Phase("stop", token);
        await RestoreBothCopiesAsync(backup, engine,
            (set, old, folder) => HelperMysqlMigrationTests.CheckAsync(set, old, folder, engine, token), token);
    }

    private static async Task CheckBashAsync(CancellationToken token)
    {
        string? bash = Environment.GetEnvironmentVariable("CUSTOS_HELPER_BASH_LAB");
        Assert.NotNull(bash);
        Assert.True(Path.IsPathFullyQualified(bash));
        Assert.Equal(HelperScript.Text, await File.ReadAllTextAsync(bash, token));
    }

    private static string PrivateFolder(string name)
    {
        // The legacy ZIP and restored folder include the server's account dump.
        string path = TestPlace.NewFolder(name);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static async Task RestoreBothCopiesAsync(string backup, string engine,
        Func<StoredSet, bool, string, Task> checkDatabases, CancellationToken token)
    {
        // The source server, LVM volume and SSH keys are gone. Give each recovery only its own
        // ZIP, a reviewed permission record, a blank folder and a freshly initialised cluster.
        var archives = Directory.GetFiles(backup, "*.zip");
        Assert.Equal(2, archives.Length);
        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (string zip in archives)
        {
            string folder = PrivateFolder("migration-recovery");
            File.Copy(zip, Path.Combine(folder, Path.GetFileName(zip)));
            var access = new ArchiveAccess(new LocalBackupPlatform().Archives, null);
            var sets = SetCatalog.Scan(folder, null, access);
            var set = Assert.Single(sets);
            var remote = Assert.IsType<ManifestRemote>(set.Header.Remote);
            bool old = remote.SnapshotMount is null;
            Assert.Equal(old ? HelperScript.Version : "2.2", remote.HelperVersion);
            Assert.True(versions.Add(remote.HelperVersion));
            string restored = PrivateFolder("migration-restore");
            Assert.Empty(Directory.GetFileSystemEntries(restored));
            var result = new RestoreEngine(new LabLog()).Run(new RestoreRequest
            {
                Sets = sets, Set = set, Access = access, TargetFolder = restored,
            }, token);
            Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
            CheckRestoredFiles(remote, old, restored);
            Assert.Equal(old ? 6 : 5, Directory.GetFiles(restored, "*.sql", SearchOption.AllDirectories).Length);
            Assert.Equal(Selected.Order(StringComparer.Ordinal),
                set.Header.Databases.Where(db => !db.IsUsers).Select(db => db.Name).Order(StringComparer.Ordinal));
            Assert.Equal(old, File.Exists(Path.Combine(restored, "db", engine, "_users.sql")));
            await checkDatabases(set, old, restored);
        }
    }

    private static async Task TakeBothCopiesAsync(string helper, Disks.LvmVolume disk, string backup,
        string databaseEngine, string? postgresPermissions, CancellationToken token)
    {
        string Folder(string path) => Directory.CreateDirectory(Path.Combine(disk.MountPoint, path)).FullName;
        string[] roots = [Folder("site"), Folder("data/Проект 2"), Folder("configs")];
        string nested = Path.Combine(Folder("site/sub"), "also.tmp");
        File.WriteAllText(nested, "excluded by Bash, review depth before approving the snapshot");
        File.WriteAllText(Path.Combine(Folder("site/cache"), "leaf"), "excluded");
        File.WriteAllText(Path.Combine(roots[0], "draft.tmp"), "excluded");
        File.WriteAllText(Path.Combine(Folder("data/Проект 2/sub"), "skip.log"), "excluded");
        File.WriteAllText(Path.Combine(roots[2], "secret-1.ini"), "excluded");
        File.WriteAllText(Path.Combine(roots[1], "record"), "second");
        File.WriteAllText(Path.Combine(roots[2], "secret-12.ini"), "third");
        File.WriteAllText(Path.Combine(roots[0], "sub/keep.txt"), "keep");
        bool postgres = databaseEngine == DbEngines.PostgreSql;
        var settings = new RemoteHelperSettings
        {
            Roots = [.. roots], DbEngines = [databaseEngine], DbExclude = postgres ? ["postgres"] : [],
            DbDefaultsFile = postgres ? null : "/run/custos-migration/client.cnf",
            Excludes = [roots[0] + "/cache", roots[0] + "/*.tmp", roots[1] + "/*/skip.log", roots[2] + "/secret-?.ini"],
        };
        var choice = new RemoteDatabaseChoice
        {
            AllDatabases = false, Include = [.. Selected.Select(name => RemoteDatabaseChoice.Key(databaseEngine, name))],
        };
        // GNU find -path allows '*' across '/'. An unchanged import would add a private file.
        bool Matches(string mask) => SnapshotScope.Matches(Encoding.UTF8.GetBytes(nested), Encoding.UTF8.GetBytes(mask));
        Assert.DoesNotContain(settings.Excludes, Matches);
        string extra = roots[0] + "/*/*.tmp";
        Assert.True(Matches(extra));
        var scope = new SnapshotScope([.. settings.Roots], [.. settings.Excludes, extra], databaseEngine,
            postgres ? MigrationPort : 3306, [.. RemoteDatabaseChoice.Names(choice.Include, databaseEngine)]);

        string directory = PrivateFolder("migration-agent");
        var protector = new KeyFileProtector(directory);
        var config = new ConfigStore(directory, protector);
        config.Load();
        var history = new AgentDatabase(Path.Combine(directory, "history.db"));
        var oldKey = config.CreateSshKey("legacy", "custos-legacy");
        var coordinator = new HelperCoordinator(directory, protector, config, SshNetConnector.Instance, (_, _) => null);
        HelperResult Call(HelperRequest request)
        {
            var result = coordinator.Handle(request, "admin", "admin", null, null, _ => { }, _ => false, () => true, token);
            Assert.True(result.Ok, result.Error);
            return result;
        }

        // Reserve the new login before starting sshd. It accepts only the two forced keys.
        // Confirming the new grant and creating the draft wait until after the first real backup.
        using var daemon = new LabDaemon();
        var connection = Call(new HelperRequest
        {
            Action = "prepare", Host = "127.0.0.1", Port = daemon.Port, Scope = scope, Root = roots[0],
            SigningKeySha256 = new string('B', 64), ReserveMiB = 64, TimeoutSeconds = 90,
        }).Connection!;
        var policy = Policy.Parse(Snapshots.PreparePolicy(scope.Encode(), "64", "90", token));
        using var site = new Source(policy, "before", connection.Id, config.GetSshKey(connection.CredentialId));
        await daemon.StartAsync(helper, site, null, token,
            new BashGrant(oldKey.PublicKey!, HelperSetup.Config(settings, RemotePresets.Custom)));
        var target = daemon.Target(site);
        var task = config.SaveTask(new TaskDefinition
        {
            Name = "Bash", BackupType = BackupTypes.Full, Archive = new ArchiveOptions { Format = ArchiveFormats.Zip },
            Destinations = [new TaskDestination { Path = backup }], Verify = new VerifyOptions { EveryRuns = 1 },
            Sources = [new TaskSource
            {
                Kind = SourceKinds.Ssh, Host = target.Host, Port = target.Port, User = target.User,
                HostKeySha256 = target.HostKeySha256, CredentialId = oldKey.Id, Preset = RemotePresets.Custom,
                Helper = settings, Databases = choice,
            }],
        }, null, "admin", DateTimeOffset.UtcNow).Saved;
        var platform = new LocalBackupPlatform();
        var log = new LabLog();
        async Task BackupAsync(TaskDefinition job, bool old)
        {
            string credential = job.Sources.Single().CredentialId!;
            platform.SshKeySeeds[credential] = config.GetSshKey(credential);
            using var gate = new PauseGate();
            var engine = new BackupEngine(platform, history, log);
            var request = new BackupRequest
            {
                Task = job, Trigger = RunTriggers.Manual, RunId = TaskDefinition.NewId(), StartedAt = DateTimeOffset.UtcNow,
            };
            if (postgres)
            {
                Assert.NotNull(postgresPermissions);
                await SavePermissionsAsync(postgresPermissions, request.RunId, token);
            }
            else
            {
                HelperMysqlMigrationTests.Phase(old ? "before" : "after", token);
            }
            var result = old ? engine.Run(request, gate, token) : coordinator.Run(engine, request, new QueuedRun
            {
                TaskId = job.Id, Trigger = RunTriggers.Manual, HelperPermission = (job.Revision, connection.Id),
            }, gate, token);
            Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage + "\n" + string.Join('\n', log.Errors));
            Assert.True(Assert.Single(result.Verify.Checks).Ok);
            history.SaveSetChecks(job.Id, result.Verify.Checks, DateTimeOffset.UtcNow);
            Assert.Equal(request.RunId, history.GetBackupState(job.Id).LastRunId);
        }

        await BackupAsync(task, true);
        var state = history.GetBackupState(task.Id);
        string original = JsonSerializer.Serialize(task, ConfigJsonContext.Default.TaskDefinition);
        string first = Assert.Single(Directory.GetFiles(backup, "*.zip"));
        byte[] bytes = await File.ReadAllBytesAsync(first, token);
        var probe = Call(new HelperRequest { Action = "probe", ConnectionId = connection.Id });
        Assert.Equal(target.HostKeySha256, probe.HostKeySha256);
        var confirmed = Call(new HelperRequest
        {
            Action = "confirm", ConnectionId = connection.Id, HostKeySha256 = probe.HostKeySha256,
        }).Connection!;
        Assert.True(scope.SameAs(confirmed.Scope));
        var draft = confirmed.CreateDraft("Helper 2");
        draft.Destinations.Add(new TaskDestination { Path = backup });
        var plan = Call(new HelperRequest { Action = "plan", ConnectionId = connection.Id, Task = draft });
        var saved = Call(new HelperRequest { Action = "save", Confirmation = plan.Confirmation }).Task!;
        Assert.False(saved.Enabled);
        Assert.NotEqual(task.Id, saved.Id);
        Assert.NotEqual(oldKey.Id, saved.Sources.Single().CredentialId);
        File.WriteAllText(Path.Combine(roots[0], "record"), "after");
        if (postgres)
        {
            foreach (string name in Selected)
            {
                await SqlAsync(name, $"UPDATE inventory SET label = 'after-{name}';", token, MigrationPort);
            }
        }
        else
        {
            HelperMysqlMigrationTests.Phase("change", token);
        }
        await BackupAsync(saved, false);
        config.Load();
        Assert.Equal(2, config.GetTasks().Count);
        Assert.Equal(original, JsonSerializer.Serialize(config.GetTask(task.Id)!, ConfigJsonContext.Default.TaskDefinition));
        Assert.Equal(state, history.GetBackupState(task.Id));
        Assert.True(history.GetBackupState(saved.Id).HasSnapshotHistory);
        foreach (string id in new[] { task.Id, saved.Id })
        {
            var check = Assert.Single(history.GetSetChecks(id)).Value;
            Assert.True(check.Ok);
            Assert.Equal(history.GetBackupState(id).LastRunId, check.RunId);
        }
        byte[] originalZip = await File.ReadAllBytesAsync(first, token);
        Assert.True(bytes.AsSpan().SequenceEqual(originalZip), "The original Bash archive changed.");
    }

    private static void CheckRestoredFiles(ManifestRemote remote, bool old, string restored)
    {
        Assert.Equal(3, remote.Roots.Count);
        Assert.Equal(3, Directory.GetFiles(restored, "*.tar", SearchOption.AllDirectories).Length);
        if (!old)
        {
            Assert.Equal(["site/cache", "site/*.tmp", "data/Проект 2/*/skip.log", "configs/secret-?.ini", "site/*/*.tmp"],
                remote.SnapshotExcludes);
        }
        // Only these locally generated archives are extracted, never a user-supplied tar.
        string files = PrivateFolder("migration-files");
        foreach (string root in remote.Roots)
        {
            TarFile.ExtractToDirectory(Path.Combine(restored, RestoreEngine.TarName(root)), files, overwriteFiles: false);
        }
        Assert.Equal(4, Directory.GetFiles(files, "*", SearchOption.AllDirectories).Length);
        string Read(int root, string name) => File.ReadAllText(Path.Combine(files, remote.Roots[root].TrimStart('/'), name));
        Assert.Equal(old ? "before" : "after", Read(0, "record"));
        Assert.Equal("keep", Read(0, "sub/keep.txt"));
        Assert.Equal("second", Read(1, "record"));
        Assert.Equal("third", Read(2, "secret-12.ini"));
    }

    // Only the synthetic application's roles, membership, owner and direct non-owner ACL.
    // These records are data, never SQL. No pg_authid, remote admin command or password is needed.
    private const string ReadRights = """
        SELECT rolname, rolcanlogin, rolsuper, rolcreatedb, rolcreaterole, rolinherit, rolreplication, rolbypassrls
        FROM pg_roles WHERE rolname IN ('custos_owner','custos_read','custos_user') ORDER BY rolname;
        SELECT roleid::regrole, member::regrole, admin_option, inherit_option, set_option
        FROM pg_auth_members WHERE member = 'custos_user'::regrole ORDER BY 1;
        SELECT c.relowner::regrole, a.grantee::regrole, a.privilege_type, a.is_grantable
        FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) a
        WHERE c.oid = 'public.inventory'::regclass AND a.grantee <> c.relowner ORDER BY 2, 3;
        """;

    private const string Reviewed = """
        custos_owner|f|f|f|f|t|f|f
        custos_read|f|f|f|f|t|f|f
        custos_user|t|f|f|f|t|f|f
        custos_read|custos_user|f|t|t
        custos_owner|custos_read|SELECT|f
        """;

    private const string Roles = """
        CREATE ROLE custos_owner NOLOGIN;
        CREATE ROLE custos_read NOLOGIN;
        CREATE ROLE custos_user LOGIN;
        GRANT custos_read TO custos_user;
        """;

    private const string TableRights = """
        ALTER TABLE public.inventory OWNER TO custos_owner;
        GRANT SELECT ON TABLE public.inventory TO custos_read;
        """;

    private static async Task SavePermissionsAsync(string permissions, string runId, CancellationToken token)
    {
        foreach (string name in Selected)
        {
            string record = await SqlAsync(name, "SET SESSION AUTHORIZATION custos_user; " + ReadRights, token, MigrationPort);
            Assert.Equal(Reviewed, record);
            await File.WriteAllTextAsync(Path.Combine(permissions, runId + "-" + name), record, token);
        }
    }

    private static async Task CheckRestoredDatabasesAsync(StoredSet set, bool old, string folder, string permissions,
        CancellationToken token)
    {
        int port = old ? 55293 : 55294;
        using var recovery = new MigrationCluster(port, applicationLogin: true);
        if (old)
        {
            // pg_dumpall also carries privileged roles. Inspect this synthetic output; never replay it.
            string accounts = Path.Combine(folder, "db", DbEngines.PostgreSql, "_users.sql");
            string globals = await File.ReadAllTextAsync(accounts, token);
            Assert.True(globals.Contains("CREATE ROLE custos_user;", StringComparison.Ordinal)
                && globals.Contains("GRANT custos_read TO custos_user", StringComparison.Ordinal), "Missing application role or grant.");
        }
        foreach (string name in Selected)
        {
            string path = Path.Combine(permissions, set.Header.RunId + "-" + name);
            Assert.Equal(Reviewed, await File.ReadAllTextAsync(path, token));
        }
        // Only the fixed DDL for exactly the reviewed application roles is permitted.
        await SqlAsync("postgres", Roles, token, port);
        Assert.Empty(await SqlAsync("postgres", "", token, port, PostgresSession.LoginDenied));
        foreach (string name in Selected)
        {
            var row = Assert.Single(set.Header.Databases, db => db.Name == name);
            Assert.True(row.Ok);
            Assert.Equal(DbEngines.PostgreSql, row.Engine);
            string sql = await File.ReadAllTextAsync(Path.Combine(folder, row.File!.Replace('\\', '/')), token);
            Assert.DoesNotContain("before-unselected", sql, StringComparison.Ordinal);
            await SqlAsync("postgres", $"CREATE DATABASE \"{name}\";", token, port);
            await SqlAsync(name, sql, token, port);
            // Verify the backend's original login as well as the method and OS identity used at authentication.
            Assert.Equal("custos_user|custos_user|custos_user|peer:postgres", await SqlAsync(name, """
                SELECT session_user, current_user, usename, system_user FROM pg_stat_activity WHERE pid = pg_backend_pid();
                """, token, port, PostgresSession.Application));
            const string read = "SELECT label FROM public.inventory;";
            if (!old)
            {
                // Snapshot pg_dump uses --no-owner --no-acl. Demonstrate the missing access before repair.
                Assert.Equal("postgres|f", await SqlAsync(name, """
                    SELECT relowner::regrole, has_table_privilege('custos_user', oid, 'SELECT')
                    FROM pg_class WHERE oid = 'public.inventory'::regclass;
                    """, token, port));
                Assert.Empty(await SqlAsync(name, read, token, port, PostgresSession.TableDenied));
                await SqlAsync(name, TableRights, token, port);
            }
            Assert.Equal(Reviewed, await SqlAsync(name, ReadRights, token, port, PostgresSession.Application));
            Assert.Empty(await SqlAsync(name, "UPDATE public.inventory SET label = 'denied' WHERE false;",
                token, port, PostgresSession.TableDenied));
            Assert.Equal((old ? "before-" : "after-") + name,
                await SqlAsync(name, read, token, port, PostgresSession.Application));
        }
    }

    private sealed class MigrationCluster : IDisposable
    {
        private const string Bin = "/usr/lib/postgresql/16/bin/";
        private readonly string _data;

        public MigrationCluster(int port, bool applicationLogin = false)
        {
            string number = port.ToString(CultureInfo.InvariantCulture);
            _data = "/run/postgresql/migration-" + number;
            Assert.False(Directory.Exists(_data));
            AsPostgres(Bin + "initdb", "-D", _data, "-E", "UTF8", "--locale=C", "--auth-local=peer", "--auth-host=reject", "--no-sync");
            if (applicationLogin)
            {
                // Only the recovery fixtures allow the existing private socket's OS peer to log in
                // as the application, and only for the fixed test databases. No password or TCP.
                AsPostgres("/usr/bin/sed", "-i", "1i custos_lab postgres custos_user", _data + "/pg_ident.conf");
                AsPostgres("/usr/bin/sed", "-i", $"1i local {string.Join(',', Selected)} custos_user peer map=custos_lab",
                    _data + "/pg_hba.conf");
            }
            AsPostgres(Bin + "pg_ctl", "-D", _data, "-l", _data + ".log", "-w", "-t", "30",
                "-o", "-c cluster_name=custos-migration -c listen_addresses='' -k /run/postgresql -p " + number
                    + " -c max_connections=12 -c shared_buffers=16MB", "start");
        }

        private static void AsPostgres(string program, params string[] arguments) =>
            Disks.Run("/usr/sbin/runuser", ["-u", "postgres", "--", "/usr/bin/env", "-i", "LC_ALL=C",
                "PATH=/usr/bin:/bin", "HOME=/run/postgresql/home", program, .. arguments]);

        public void Dispose()
        {
            AsPostgres(Bin + "pg_ctl", "-D", _data, "-m", "fast", "-w", "-t", "30", "stop");
            // Return the temporary data and WAL space before initialising the next cluster.
            Directory.Delete(_data, recursive: true);
        }
    }

    private sealed record BashGrant(string PublicKey, string Configuration);

    private sealed partial class LabDaemon
    {
        private void AuthorizeBash(BashGrant grant)
        {
            // This key alone sees helper.conf. Executing the embedded copy also avoids following
            // any user-writable path from the checkout as root. The test checks the two match.
            var legacy = Directory.CreateDirectory(Path.Combine(_home, "legacy"));
            string config = Path.Combine(legacy.FullName, "helper.conf");
            File.WriteAllText(config, grant.Configuration);
            File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(Path.Combine(_home, "bash-helper"), HelperScript.Text);
            File.WriteAllText(Path.Combine(_home, "launch-bash"), $$"""
                set -eu
                exec /usr/bin/unshare --mount --propagation private /bin/sh -ec '
                    /usr/bin/mount --bind "$HOME/legacy" /etc/custos
                    exec /usr/bin/env -i LC_ALL=C PATH=/usr/lib/postgresql/16/bin:/usr/sbin:/usr/bin:/sbin:/bin \
                        PGHOST=/run/postgresql PGPORT={{MigrationPort.ToString(CultureInfo.InvariantCulture)}} \
                        "SSH_ORIGINAL_COMMAND=$SSH_ORIGINAL_COMMAND" /bin/bash "$HOME/bash-helper"
                '
                """);
            File.AppendAllText(Path.Combine(_home, "authorized_keys"),
                $"restrict,from=\"{Address}\",command=\"/bin/sh {_home}/launch-bash\" {grant.PublicKey}\n");
        }
    }
}
