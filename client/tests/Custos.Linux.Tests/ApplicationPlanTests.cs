using System.Globalization;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

internal sealed class ApplicationLab
{
    internal string Root { get; } = TestPlace.NewFolder("app-lab");
    internal string Sites => Path.Combine(Root, "sites");
    internal string Mail => Path.Combine(Root, "config");
    internal string Archive => Path.Combine(Root, "archive");
    internal string Media => Path.Combine(Root, "media");
    internal string Site => Path.Combine(Sites, "one");
    internal AnalysisRequest Request => new([]) { Sites = Sites, Dovecot = Mail };

    internal ApplicationLab(int port = 3411)
    {
        Directory.CreateDirectory(Media);
        Directory.CreateDirectory(Archive);
        Directory.CreateDirectory(Path.Combine(Root, "vmail"));
        AddSite("one", port);
        Directory.CreateDirectory(Path.Combine(Mail, "conf.d"));
        File.WriteAllText(Path.Combine(Mail, "dovecot.conf"), "!include conf.d/*.conf\n");
        File.WriteAllText(Path.Combine(Mail, "conf.d", "10-mail.conf"), $$"""
            mail_location = maildir:{{Root}}/vmail/%d/%n
            namespace archive {
              prefix = Archive/
              location = maildir:{{Archive}}/%d/%n
            }
            passdb {
              driver = sql
              args = {{Mail}}/dovecot-sql.conf.ext
            }
            """);
        File.WriteAllText(Path.Combine(Mail, "dovecot-sql.conf.ext"), FormattableString.Invariant(
            $"driver = mysql\nconnect = host=127.0.0.1 port={port} dbname=mail user=test-login password=mail-secret\n"));
    }

    internal void AddSite(string name, int port)
    {
        string site = Path.Combine(Sites, name);
        Directory.CreateDirectory(Path.Combine(site, "wp-content"));
        Directory.CreateSymbolicLink(Path.Combine(site, "media"), Media);
        File.WriteAllText(Path.Combine(site, "wp-config.php"), $$"""
            <?php
            define('DB_HOST', '127.0.0.1:{{port.ToString(CultureInfo.InvariantCulture)}}');
            define('DB_NAME', 'shop');
            define('DB_PASSWORD', 'wp-secret');
            define('UPLOADS', 'media');
            file_put_contents('{{Root}}/executed', 'never');
            """);
    }

    internal AnalysisReport Inspect(TaskDefinition? task = null, Action<ApplicationInventory>? inspect = null)
    {
        var token = TestContext.Current.CancellationToken;
        var apps = ApplicationInventory.Read(Request, task, token);
        inspect?.Invoke(apps);
        return apps.Attach(LinuxInventory.Collect(apps.WithPaths([]), token));
    }
}

[Collection("Application planner")]
public sealed class ApplicationPlanTests
{
    private static string Json(AnalysisReport report) => JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport);

    [Fact]
    public void Two_independent_plans_explain_moved_uploads_and_mail_without_executing_php_or_disclosing_passwords()
    {
        var lab = new ApplicationLab();
        var report = lab.Inspect();
        Assert.False(report.DatabaseConnectionAttempted);
        Assert.False(report.SnapshotCreated);
        var review = report.Applications!;
        Assert.False(review.Incomplete);
        var wp = Assert.Single(review.Plans, p => p.Kind == "wordpress");
        var mail = Assert.Single(review.Plans, p => p.Kind == "dovecot");
        Assert.Equal("shop", wp.Database?.Name);
        Assert.Equal("mail", mail.Database?.Name);
        Assert.Equal("no_task", mail.Binding?.Endpoint);
        Assert.Contains(mail.Paths, p => p.Role == "archive" && p.Path == lab.Archive);
        var uploads = Assert.Single(wp.Paths, p => p.Role == "uploads");
        Assert.Equal(lab.Media, Assert.Single(report.Storage.Paths, p => p.Path == uploads.Path).Resolved);
        string text = Json(report) + Commands.FormatAnalysis(report);
        Assert.DoesNotContain("wp-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("mail-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("test-login", text, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(lab.Root, "executed")));
    }

    [Fact]
    public void Review_detects_a_second_site_and_changed_volume_but_ignores_session_mount_ids()
    {
        var lab = new ApplicationLab();
        var original = lab.Inspect();
        string file = Path.Combine(lab.Root, "approved.json");
        File.WriteAllText(file, Json(original));
        Assert.Equal("found", original.Storage.State);
        Assert.False(original.Applications!.Incomplete);
        var baseline = Assert.IsType<AnalysisReport>(ApplicationComparison.Load(file));
        Assert.True(ApplicationComparison.SameScope(lab.Request, baseline.Applications!));
        Assert.False(ApplicationComparison.SameScope(lab.Request with { Sites = "/srv" }, baseline.Applications!));
        lab.AddSite("two", 3412);
        var next = lab.Inspect();
        var result = ApplicationComparison.Compare(baseline, next).Applications!;
        Assert.Equal("added", Assert.Single(result.Changes!).Change);
        Assert.Equal("unchanged", Assert.Single(result.Plans, p => p.Kind == "dovecot").State);

        var external = new VolumeFact(99001, Path.Combine(lab.Archive, "old"), "/", "ext4", "1:2", "id-A", null, "none", "unsupported", "plain");
        AnalysisReport Mounted(VolumeFact volume) => original with
        {
            Storage = original.Storage with { Volumes = [.. original.Storage.Volumes, volume] },
        };
        var accepted = Mounted(external);
        Assert.Empty(ApplicationComparison.Compare(accepted, Mounted(external with { MountId = 99002 })).Applications!.Changes!);
        var replacement = ApplicationComparison.Compare(accepted, Mounted(external with { Identity = "id-B" }));
        Assert.Equal("mount_replaced", Assert.Single(replacement.Applications!.Changes!).Change);
        var missing = ApplicationComparison.Compare(accepted, original).Applications!;
        var lost = Assert.Single(missing.Changes!);
        Assert.Equal("mount_missing", lost.Change);
        Assert.Equal("dovecot", lost.Kind);
        Assert.Equal(external.MountPoint, lost.Path);
        Assert.Equal("id-A", lost.Expected?.Identity);
        Assert.NotNull(lost.Actual);
        Assert.NotEqual(lost.Expected?.Identity, lost.Actual.Identity);
        Assert.Equal("blocked", Assert.Single(missing.Plans, p => p.Kind == "dovecot").State);
        Assert.Equal("unchanged", Assert.Single(missing.Plans, p => p.Kind == "wordpress").State);
    }

    [Fact]
    public void Shared_database_warning_applies_only_to_the_sites_on_that_instance()
    {
        var lab = new ApplicationLab();
        lab.AddSite("same", 3411);
        lab.AddSite("different", 3412);
        var plans = lab.Inspect().Applications!.Plans;
        Assert.Equal(4, plans.Length);
        Assert.Equal(2, plans.Count(p => p.Issues.Contains("shared_database", StringComparer.Ordinal)));
        Assert.All(plans.Where(p => p.Kind == "dovecot" || p.Database?.Port == 3412),
            p => Assert.DoesNotContain("shared_database", p.Issues));
    }

    [Fact]
    public void A_real_detached_archive_leaves_an_empty_directory_but_changes_only_mail()
    {
        Assert.SkipUnless(TestPlace.IsRoot, "Mounting the synthetic archive requires root.");
        var lab = new ApplicationLab();
        string external = TestPlace.NewFolder("app-mount");
        File.WriteAllText(Path.Combine(external, "message"), "mail-body");
        string inner = Directory.CreateDirectory(Path.Combine(lab.Archive, "old")).FullName;
        AnalysisReport before;
        Disks.Run("mount", "--bind", external, inner);
        try
        {
            before = lab.Inspect();
            Assert.Contains(before.Storage.Volumes, v => v.MountPoint == inner);
            Assert.DoesNotContain("mail-body", Json(before), StringComparison.Ordinal);
        }
        finally
        {
            Disks.Run("umount", inner);
        }
        Assert.Empty(Directory.GetFileSystemEntries(inner));
        var result = ApplicationComparison.Compare(before, lab.Inspect()).Applications!;
        var lost = Assert.Single(result.Changes!);
        Assert.Equal("mount_missing", lost.Change);
        Assert.Equal(inner, lost.Path);
        Assert.Equal(inner, lost.Expected?.MountPoint);
        Assert.NotNull(lost.Actual);
        Assert.NotEqual(lost.Expected?.Identity, lost.Actual.Identity);
        Assert.Equal("dovecot", lost.Kind);
        Assert.Equal("unchanged", Assert.Single(result.Plans, p => p.Kind == "wordpress").State);
    }

    [Fact]
    public void Matching_requires_one_explicit_endpoint_and_respects_the_actual_instance_name_rules_and_rights_scope()
    {
        var lab = new ApplicationLab();
        var instance = new TaskDatabaseServer { Engine = DbEngines.MariaDb, Host = "127.0.0.1", Port = 3411,
            AllDatabases = false, Include = ["Shop"] };
        var task = new TaskDefinition { DbServers = [instance] };
        ApplicationPlan Site(bool sensitive) => lab.Inspect(task, a => a.Observe(1, instance,
            new DbServerInfo("11", ["Shop", "unrelated"], null) { CaseSensitiveNames = sensitive })).Applications!.Plans[0];
        Assert.Equal("case_unknown", lab.Inspect(task).Applications!.Plans[0].Binding!.Selection);
        Assert.Equal("visible", Site(false).Binding!.Visibility);
        Assert.Equal("selected", Site(false).Binding!.Selection);
        var strict = Site(true);
        Assert.Equal("not_visible", strict.Binding!.Visibility);
        Assert.Equal("excluded", strict.Binding.Selection);
        Assert.Equal("server_accounts", strict.Binding.Grants);
        instance.Port = 3412;
        Assert.Equal("no_match", Site(true).Binding!.Endpoint);
        instance.Port = 3411;
        task.DbServers.Add(instance);
        Assert.Equal("ambiguous", Site(true).Binding!.Endpoint);
    }

    [Theory]
    [InlineData("localhost:3411")]
    [InlineData("localhost:/run/mysql.sock")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:3306")]
    public void Implicit_sockets_and_default_local_access_do_not_confirm_a_tcp_instance(string host)
    {
        var db = AppEndpoints.Parse("mysql", host, "shop")!;
        Assert.False(AppEndpoints.Matches(db, new TaskDatabaseServer { Host = db.Host, Port = db.Port }));
    }

    [Fact]
    public async Task Reject_bad_references_and_request_shapes_before_calling_the_service()
    {
        Assert.False(new AnalysisRequest([]) { Sites = "/" }.IsValid());
        Assert.False(new AnalysisRequest([]) { Dovecot = "/etc/../private" }.IsValid());
        Assert.False(new AnalysisRequest([]) { WordPress = ["/ok"], SqliteFile = "/srv/app.db" }.IsValid());
        Assert.False(new AnalysisRequest([]) { WordPress = [.. Enumerable.Repeat("/ok", 9)] }.IsValid());
        var path = Path.Combine(TestPlace.NewFolder("invalid-review"), "base.json");
        foreach (string text in new[] { "{", "null", "{}", """{"schema_version":1,"applications":{"plans":[null]}}""" })
        {
            File.WriteAllText(path, text);
            Assert.Null(ApplicationComparison.Load(path));
        }
        Assert.Equal(1, await Commands.RunAsync(["analyze", "--compare", path]));
        Assert.Equal(1, await Commands.RunAsync(["analyze", "--sites", "/srv", "--compare", path]));
    }
}

public sealed class ApplicationDatabaseTests
{
    [Fact]
    public void The_approved_server_is_second_in_task_order_and_the_first_contains_an_unrelated_shop()
    {
        string? root = Environment.GetEnvironmentVariable("CUSTOS_TEST_MARIADB_PAIR");
        Assert.SkipWhen(string.IsNullOrEmpty(root), "Run tools/test-mariadb-ports.sh.");
        var token = TestContext.Current.CancellationToken;
        var servers = File.ReadAllLines(Path.Combine(root, "ports")).Reverse().Select(port => new TaskDatabaseServer
        {
            Host = "127.0.0.1", Engine = DbEngines.MariaDb, Port = int.Parse(port, CultureInfo.InvariantCulture),
            BinDir = Path.Combine(root, "bin"),
        }).ToList();
        var task = new TaskDefinition { DbServers = servers };
        var lab = new ApplicationLab(servers[1].Port!.Value);
        var apps = ApplicationInventory.Read(lab.Request with { CheckDatabases = true }, task, token);
        var platform = new LinuxBackupPlatform(new ConfigStore(DataFolders.Config, new KeyFileProtector()),
            new ShadowCopies(DataFolders.PendingShadowsFile));
        var report = DatabaseAssessment.TaskSources(LinuxInventory.Collect(apps.WithPaths([]), token), task, platform,
            _ => null, true, token, apps);
        Assert.True(report.DatabaseConnectionAttempted);
        Assert.Equal(2, report.Databases.Sources![0].Readiness.SelectedCount);
        Assert.Equal(3, report.Databases.Sources[1].Readiness.SelectedCount);
        var plans = apps.Attach(report).Applications!.Plans;
        Assert.Equal(2, plans.Length);
        Assert.All(plans, plan =>
        {
            Assert.Equal(2, plan.Binding?.Source);
            Assert.Equal("visible", plan.Binding?.Visibility);
            Assert.Equal("selected", plan.Binding?.Selection);
            Assert.Equal("all", plan.Binding?.Scope);
            Assert.Equal("server_accounts", plan.Binding?.Grants);
        });
    }
}
