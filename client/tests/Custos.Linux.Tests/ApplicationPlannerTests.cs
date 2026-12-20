using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;

namespace Custos.Linux.Tests;

// Other Linux suites mount real volumes. Their namespace changes invalidate a strict mount-table read.
[CollectionDefinition("Application planner", DisableParallelization = true)]
public sealed class ApplicationPlannerGroup;

[Collection("Application planner")]
public sealed class ApplicationPlannerTests
{
    private sealed class Fixture : LocalBackupPlatform, IDbClient
    {
        internal readonly ApplicationLab Lab = new();
        internal readonly Credential Login = new() { Kind = CredentialKinds.Db, User = "backup" };
        internal readonly TaskDefinition Template = new()
        {
            Name = "Application",
            Enabled = false,
            Sources = [new() { Path = "/unrelated" }],
            Destinations = [new() { Path = TestPlace.NewFolder("target") }],
            Events = new() { Pre = [new() { Command = "ignored" }] },
        };
        internal TaskDatabaseServer Saved => Template.DbServers[1];
        internal DbServerInfo Catalog = new("10", ["shop", "mail", "other"], null);
        internal int Calls;
        internal Action? OnInspect;

        internal Fixture()
        {
            Template.DbServers = [
                new() { Engine = DbEngines.MariaDb, Port = 3412 },
                new() { Engine = DbEngines.MariaDb, Port = 3411, BinDir = TestPlace.NewFolder("bin") },
            ];
            foreach (string tool in new[] { "mariadb", "mariadb-dump", "pg_dump", "pg_dumpall", "psql" })
            {
                string file = Path.Combine(Saved.BinDir, tool);
                File.WriteAllText(file, "");
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
        }

        public override DbAccount GetDbAccount(string credentialId)
        {
            Assert.Equal(Login.Id, credentialId);
            return new(Login.User, "password");
        }

        public override IDbClient CreateDbClient(TaskDatabaseServer server, DbAccount? account)
        {
            Assert.Equal(Saved.Host, server.Host);
            Assert.Equal(Saved.Port, server.Port);
            Assert.Equal(Saved.CredentialId, server.CredentialId);
            Assert.Equal(Saved.CredentialId is null ? null : Login.User, account?.User);
            Assert.False(server.AllDatabases);
            Assert.Single(server.Include);
            Calls++;
            return this;
        }

        public DbServerInfo Inspect(CancellationToken cancellationToken)
        {
            OnInspect?.Invoke();
            return Catalog;
        }

        public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();

        internal PreparedApplication Build(bool mail = false, CancellationToken? token = null) =>
            ApplicationPlanner.Build(mail ? "dovecot" : "wordpress", mail ? Lab.Mail : Lab.Site, Template, this,
                id => id == Login.Id ? Login : null, token ?? TestContext.Current.CancellationToken);

        internal void Refused(string reason = "database") =>
            Assert.Equal(reason, Assert.Throws<ApplicationPlanException>(() => Build()).Reason);
    }

    [Fact]
    public void A_new_recipe_selects_only_its_declared_files_and_one_known_database()
    {
        var f = new Fixture();
        var profile = ProfileReader.Parse(System.Text.Encoding.UTF8.GetBytes(ProfileReaderTests.Example()));
        string root = TestPlace.NewFolder("example");
        string config = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "config")).FullName, "service.json");
        string documents = Directory.CreateDirectory(Path.Combine(root, "documents")).FullName;
        string settings = Path.Combine(root, "office.ini");
        File.WriteAllText(settings, "example");
        File.WriteAllText(Path.Combine(root, "excluded"), "outside the plan");
        const string data = """{"driver":"mariadb","dbhost":"127.0.0.1","dbport":3411,"dbname":"shop","password":"ignored"}""";
        File.WriteAllText(config, data);

        PreparedApplication Build() => ApplicationPlanner.Build(profile, root, f.Template, f,
            _ => null, TestContext.Current.CancellationToken);
        var plan = Build();
        Assert.Equal([config, documents, settings], plan.Task.Sources.Select(s => s.Path));
        Assert.Equal([SourceKinds.File, SourceKinds.Folder, SourceKinds.File], plan.Task.Sources.Select(s => s.Kind));
        Assert.Equal("shop", Assert.Single(Assert.Single(plan.Task.DbServers).Include));
        Assert.Null(plan.Task.DbServers[0].CredentialId);
        Assert.Equal(1, f.Calls);
        Assert.Null(ProfileCatalog.Find(profile.Id));

        File.WriteAllText(config, data.Replace("3411", "3413", StringComparison.Ordinal));
        Assert.Equal("database", Assert.Throws<ApplicationPlanException>(Build).Reason);
        Assert.Equal(1, f.Calls);

        File.WriteAllText(config, data);
        f.OnInspect = () => File.WriteAllText(config, data.Replace("shop", "other", StringComparison.Ordinal));
        Assert.Equal("plan_changed", Assert.Throws<ApplicationPlanException>(Build).Reason);
        Assert.Equal(2, f.Calls);

        File.WriteAllText(config, data);
        File.Move(settings, settings + ".old");
        Assert.Equal("storage", Assert.Throws<ApplicationPlanException>(Build).Reason);
        File.CreateSymbolicLink(settings, settings + ".old");
        Assert.Equal("storage", Assert.Throws<ApplicationPlanException>(Build).Reason);
        Assert.Equal(2, f.Calls);
    }

    [Fact]
    public void One_saved_endpoint_only_and_full_plain_independent_verified_sets()
    {
        var f = new Fixture();
        var prepared = f.Build();
        Assert.Equal(1, f.Calls);
        Assert.Empty(prepared.Notices);
        Assert.Equal(f.Lab.Media, prepared.Links[Path.Combine(f.Lab.Site, "media")]);
        Assert.Equal(SourceKinds.File, prepared.Paths[Path.Combine(f.Lab.Site, "wp-config.php")]);
        Assert.Equal(SourceKinds.Folder, prepared.Paths[Path.Combine(f.Lab.Site, "wp-content")]);
        Assert.Equal(SourceKinds.Folder, prepared.Paths[f.Lab.Media]);
        var task = prepared.Task;
        Assert.Equal(f.Template.Id, task.Id);
        Assert.Equal(f.Template.Name, task.Name);
        Assert.False(task.Enabled);
        Assert.NotSame(f.Template.Schedule, task.Schedule);
        Assert.Equal(f.Template.Destinations[0].Path, Assert.Single(task.Destinations).Path);
        Assert.Equal([f.Lab.Media, f.Lab.Site], task.Sources.Select(s => s.Path));
        var db = Assert.Single(task.DbServers);
        Assert.Equal("shop", Assert.Single(db.Include));
        Assert.False(db.AllDatabases);
        Assert.Empty(db.Exclude);
        Assert.Equal(BackupTypes.Full, task.BackupType);
        Assert.Equal(ArchiveFormats.None, task.Archive.Format);
        Assert.False(task.Vss.Enabled);
        Assert.True(task.Layout.KeepTopDir && task.Layout.SeparateFolders);
        Assert.Equal(1, task.Verify.EveryRuns);
        Assert.Equal(RetentionModes.None, task.Retention.Mode);
        Assert.Empty(task.Filters.Exclude);
        Assert.Empty(task.Events.Pre);
        Assert.True(f.Saved.AllDatabases);
        Assert.False(File.Exists(Path.Combine(f.Lab.Root, "executed")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(task.Destinations[0].Path));
    }

    [Fact]
    public void Maildir_prefixes_and_postgres_login_only_from_saved_task()
    {
        var f = new Fixture();
        f.Saved.Engine = DbEngines.PostgreSql;
        Assert.Throws<ApplicationPlanException>(() => f.Build(mail: true));
        File.WriteAllText(Path.Combine(f.Lab.Mail, "dovecot-sql.conf.ext"),
            "driver = pgsql\nconnect = host=127.0.0.1 port=3411 dbname=mail user=test-login password=ignored\n");
        Assert.Throws<ApplicationPlanException>(() => f.Build(mail: true)); // Would connect via peer/socket.
        Assert.Equal(0, f.Calls);
        f.Saved.CredentialId = f.Login.Id;
        var prepared = f.Build(mail: true);
        Assert.Equal("mail_template", Assert.Single(prepared.Notices));
        Assert.Equal([f.Lab.Archive, f.Lab.Mail, Path.Combine(f.Lab.Root, "vmail")], prepared.Task.Sources.Select(s => s.Path));
        Assert.Equal("mail", Assert.Single(Assert.Single(prepared.Task.DbServers).Include));
    }

    [Fact]
    public void Rebuild_is_independent_of_ids_catalog_versions_data_and_schedule_but_tracks_login_and_destination()
    {
        var f = new Fixture();
        var first = f.Build();
        Assert.Equal(64, first.Fingerprint.Length);
        f.Template.Id = TaskDefinition.NewId();
        f.Saved.Id = TaskDefinition.NewId();
        f.Template.Destinations[0].Id = TaskDefinition.NewId();
        f.Template.Schedule.Type = ScheduleTypes.Manual;
        f.Catalog = new("11", ["new", "shop"], null);
        File.WriteAllText(Path.Combine(f.Lab.Media, "new.png"), "data");
        var again = f.Build();
        Assert.Equal(first.Fingerprint, again.Fingerprint);
        Assert.Equal(first.Task.Sources.Select(s => s.Id), again.Task.Sources.Select(s => s.Id));
        again.Task.Sources.Clear();
        var narrowed = ApplicationPlanner.Build("wordpress", f.Lab.Site, again.Task, f, _ => null, TestContext.Current.CancellationToken);
        Assert.Equal(first.Fingerprint, narrowed.Fingerprint);
        f.Saved.CredentialId = f.Login.Id;
        string credential = f.Build().Fingerprint;
        Assert.NotEqual(first.Fingerprint, credential);
        f.Template.Destinations[0].Path = TestPlace.NewFolder("other");
        Assert.NotEqual(credential, f.Build().Fingerprint);
    }

    [Fact]
    public void Every_link_in_a_chain_is_approved_and_a_switch_during_inspection_stops_the_plan()
    {
        var f = new Fixture();
        string next = TestPlace.NewFolder("external");
        Directory.Delete(f.Lab.Media);
        Directory.CreateSymbolicLink(f.Lab.Media, next);
        var plan = f.Build();
        Assert.Equal(2, plan.Links.Count);
        Assert.All(plan.Links.Values, path => Assert.Equal(next, path));
        Assert.Contains(plan.Task.Sources, source => source.Path == next);
        f.OnInspect = () =>
        {
            Directory.Delete(f.Lab.Media);
            Directory.CreateSymbolicLink(f.Lab.Media, TestPlace.NewFolder("changed"));
        };
        f.Refused("plan_changed");
    }

    [Fact]
    public void Default_uploads_require_review_and_an_existing_directory()
    {
        var f = new Fixture();
        string config = Path.Combine(f.Lab.Site, "wp-config.php");
        File.WriteAllText(config, File.ReadAllText(config).Replace("define('UPLOADS', 'media');", "", StringComparison.Ordinal));
        f.Refused("storage");
        Assert.Equal(0, f.Calls);
        Directory.CreateDirectory(Path.Combine(f.Lab.Site, "wp-content", "uploads"));
        Assert.Equal("wp_uploads_default", Assert.Single(f.Build().Notices));
    }

    [Fact]
    public void Configuration_cannot_pull_in_the_application_parent_and_other_sites()
    {
        var f = new Fixture();
        File.AppendAllText(Path.Combine(f.Lab.Site, "wp-config.php"), $"\ndefine('WP_CONTENT_DIR', '{f.Lab.Sites}');");
        f.Refused("storage");
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public void Review_refuses_partial_or_dynamic_configuration_and_unapproved_transport()
    {
        var f = new Fixture();
        string config = Path.Combine(f.Lab.Site, "wp-config.php");
        string initial = File.ReadAllText(config);
        File.WriteAllText(config, initial.Replace("'shop'", "getenv('DB_NAME')", StringComparison.Ordinal));
        f.Refused("unavailable");
        File.WriteAllText(config, initial.Replace("127.0.0.1:3411", "localhost:3411", StringComparison.Ordinal));
        f.Saved.Host = "localhost";
        f.Saved.CredentialId = f.Login.Id;
        f.Refused();
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public void Ambiguous_excluded_or_unavailable_server_and_unknown_credentials_do_not_connect()
    {
        var f = new Fixture();
        f.Template.DbServers[0].Port = f.Saved.Port;
        f.Refused();
        f.Template.DbServers[0].Port = 3412;
        f.Saved.Exclude.Add("shop");
        f.Refused();
        f.Saved.Exclude.Clear();
        f.Saved.CredentialId = TaskDefinition.NewId();
        f.Refused();
        f.Saved.CredentialId = null;
        File.Delete(Path.Combine(f.Saved.BinDir, "mariadb-dump"));
        f.Refused();
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public void Exact_catalog_name_and_unambiguous_case_are_required()
    {
        var f = new Fixture();
        f.Catalog = new("1", ["mail"], null);
        f.Refused();
        f.Catalog = new("1", ["Shop"], null);
        f.Refused();
        f.Catalog = new("1", ["Shop", "shop"], null);
        f.Refused();
        f.Catalog = f.Catalog with { CaseSensitiveNames = true };
        Assert.Equal("shop", Assert.Single(f.Build().Task.DbServers[0].Include));
        f.Saved.AllDatabases = false;
        f.Saved.Include = ["Shop"];
        f.Refused();
    }

    [Fact]
    public void Probe_errors_do_not_leak_and_cancellation_propagates()
    {
        var f = new Fixture { OnInspect = () => throw new DbException("secret") };
        var error = Assert.Throws<ApplicationPlanException>(() => f.Build());
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
        using var stop = new CancellationTokenSource();
        f.OnInspect = stop.Cancel;
        Assert.ThrowsAny<OperationCanceledException>(() => f.Build(token: stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => f.Build(token: stop.Token));
        Assert.Equal(2, f.Calls);
    }

    [Fact]
    public void Reject_widening_link_and_nonlocal_overlapping_linked_or_variable_destinations_before_probing()
    {
        var f = new Fixture();
        var target = f.Template.Destinations[0];
        string original = target.Path;
        target.Kind = DestinationKinds.S3;
        f.Refused("storage");
        target.Kind = DestinationKinds.Local;
        target.Path = f.Lab.Root;
        f.Refused("storage");
        target.Path = f.Lab.Media;
        f.Refused("storage");
        target.Path = Directory.CreateSymbolicLink(Path.Combine(f.Lab.Root, "alias"), original).FullName;
        f.Refused("storage");
        target.Path = Directory.CreateDirectory(Path.Combine(original, "{task}")).FullName;
        f.Refused("storage");
        target.Path = original;
        Directory.Delete(f.Lab.Media);
        Directory.CreateSymbolicLink(f.Lab.Media, f.Lab.Root);
        f.Refused("storage");
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public void Nested_bind_identity_is_stable_across_remounts_and_a_destination_alias_is_rejected()
    {
        Assert.SkipUnless(TestPlace.IsRoot, "Requires Linux mount privileges.");
        var f = new Fixture();
        string inner = Path.Combine(f.Lab.Site, "wp-content");
        string external = TestPlace.NewFolder("content");
        string original = f.Build().Fingerprint;
        string MountAndCheck()
        {
            Disks.Run("mount", "--bind", external, inner);
            try
            {
                return f.Build().Fingerprint;
            }
            finally
            {
                Disks.Run("umount", inner);
            }
        }

        string mounted = MountAndCheck();
        Assert.NotEqual(original, mounted);
        Assert.Equal(mounted, MountAndCheck());
        Assert.Equal(original, f.Build().Fingerprint);
        f.Template.Destinations[0].Path = external;
        Assert.Equal("storage", Assert.Throws<ApplicationPlanException>(MountAndCheck).Reason);
    }
}
