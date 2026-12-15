using System.Text.Json;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Linux.Profiles;

namespace Custos.Linux.Tests;

[Collection("Application planner")]
public sealed class ApplicationDiscoveryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static AnalysisReport Inspect(params string[] roots)
    {
        var request = new AnalysisRequest([]) { Discover = roots };
        Assert.True(request.IsValid());
        var apps = ApplicationInventory.Read(request, null, Token);
        return apps.Attach(LinuxInventory.Collect(apps.WithPaths([]), Token, overviewIfEmpty: false));
    }

    private static string Json(AnalysisReport report) => JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport);

    private static string Cloud(string root, string? external = null)
    {
        string data = external ?? Path.Combine(root, "data");
        foreach (var path in new[] { data, Path.Combine(root, "apps"), Path.Combine(root, "themes"), Path.Combine(root, "custom_apps"), Path.Combine(root, "config") })
        {
            Directory.CreateDirectory(path);
        }
        File.WriteAllText(Path.Combine(data, ".ncdata"), "# Nextcloud data directory");
        File.WriteAllText(Path.Combine(root, "occ"), "never run this");
        File.WriteAllText(Path.Combine(root, "version.php"), "<?php $OC_VersionCanBeUpgradedFrom = ['nextcloud' => []];");
        File.WriteAllText(Path.Combine(root, "config/config.php"), $$"""
            <?php $CONFIG = [
            'installed' => true, 'dbtype' => 'pgsql', 'dbhost' => 'db.internal:5432',
            'dbport' => '', 'dbname' => 'documents', 'secret' => 'secret-for-test',
            'datadirectory' => '{{data}}', 'destination' => '/ignored-delivery'
            ];
            """);
        return root;
    }

    [Fact]
    public void A_common_json_filename_is_insufficient_but_any_application_evidence_keeps_the_warning()
    {
        var profile = ProfileReader.Parse(System.Text.Encoding.UTF8.GetBytes(ProfileReaderTests.Example()));
        string root = TestPlace.NewFolder("unrelated");
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "config")).FullName, "service.json");
        AppDefinition? Find() => ProfileDiscovery.Find(profile, root, new AppFiles(root, Token));
        foreach (string text in new[] { "{}", "[1]", "{", """{"driver":"mysql"}""", """{"DbHost":"localhost"}""",
            """{"ignored":1,"ignored":2}""" })
        {
            File.WriteAllText(path, text);
            Assert.Throws<ApplicationPlanException>(() => Find());
        }
        File.WriteAllText(path, """{"theme":"blue","mail":{"driver":"smtp"}}""");
        Assert.Null(Find());
        // Explicit selection must still refuse this same unrelated configuration.
        Assert.Throws<ApplicationPlanException>(() => ProfileDiscovery.Read(profile, root, new AppFiles(root, Token)));
        Directory.CreateDirectory(Path.Combine(root, "documents"));
        Assert.Throws<ApplicationPlanException>(() => Find());
    }

    [Fact]
    public void One_opt_in_search_handles_different_apps_external_data_and_overlapping_scopes()
    {
        var lab = new ApplicationLab();
        string external = Path.Combine(lab.Root, "files");
        string cloud = Cloud(Path.Combine(lab.Sites, "team"), external);
        Cloud(Path.Combine(lab.Sites, "not-a-site", "deeper"));
        Cloud(Path.Combine(cloud, "another")); // Never recurse into an identified installation.
        var report = Inspect(lab.Mail, lab.Sites, cloud + "/", lab.Site, lab.Sites);
        var review = Assert.IsType<ApplicationReview>(report.Applications);
        Assert.False(review.Incomplete);
        Assert.Equal(4, review.SearchRoots!.Length);
        Assert.Equal(3, review.Plans.Length);
        Assert.Contains("wp-config.php", Assert.Single(review.Plans, p => p.Kind == "wordpress").Evidence!);
        Assert.Contains("dovecot.conf", Assert.Single(review.Plans, p => p.Kind == "dovecot").Evidence!);
        var plan = Assert.Single(review.Plans, p => p.Kind == "nextcloud");
        Assert.Equal(cloud, plan.Root);
        Assert.Equal("review", plan.State);
        Assert.Equal(new AppDatabase("postgresql", "db.internal", 5432, "documents"), plan.Database);
        Assert.Contains(plan.Paths, p => p.Role == "data" && p.Path == external);
        Assert.Contains(report.Storage.Paths, p => p.Path == external && p.MountId != null);
        Assert.Contains("nc_live", plan.Issues);
        Assert.False(report.DatabaseConnectionAttempted);
        Assert.False(report.SnapshotCreated);
        string rendered = Json(report) + Commands.FormatAnalysis(report);
        Assert.DoesNotContain("secret-for-test", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("ignored-delivery", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("mail-secret", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("wp-secret", rendered, StringComparison.Ordinal);
        Assert.Equal(ProfileStep.NextcloudConfig, ProfileCatalog.Find("nextcloud")!.Discovery);
    }

    [Fact]
    public void Config_overrides_must_not_silently_leave_a_plausible_but_wrong_database_or_data_directory()
    {
        string site = Cloud(TestPlace.NewFolder("cloud"));
        File.WriteAllText(Path.Combine(site, "config/local.config.php"), "<?php $CONFIG=['dbname'=>'not-for-report'];");
        var report = Inspect(site);
        var plan = Assert.Single(report.Applications!.Plans);
        Assert.Equal("blocked", plan.State);
        Assert.Contains("nc_config_fragments", plan.Issues);
        Assert.Null(plan.Database);
        Assert.Null(plan.Binding);
        Assert.Equal("config", Assert.Single(plan.Paths).Role);
        Assert.DoesNotContain("not-for-report", Json(report), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("occ")]
    [InlineData("config")]
    [InlineData("config/config.php")]
    [InlineData("config/hidden.config.php")]
    [InlineData("apps")]
    [InlineData("custom_apps")]
    [InlineData("data")]
    [InlineData("themes")]
    public void Links_never_select_a_marker_configuration_or_external_path(string relative)
    {
        string site = Cloud(TestPlace.NewFolder("linked-site"));
        string outside = Cloud(TestPlace.NewFolder("never-follow"));
        string path = Path.Combine(site, relative);
        if (Directory.Exists(path))
        {
            Directory.Move(path, path + "-kept");
            Directory.CreateSymbolicLink(path, Path.Combine(outside, relative));
        }
        else
        {
            File.Delete(path);
            File.CreateSymbolicLink(path, Path.Combine(outside, "config/config.php"));
        }
        var report = Inspect(site);
        Assert.True(report.Applications!.Incomplete || report.Applications.Plans is [{ State: "blocked" }]);
        Assert.DoesNotContain(outside, Json(report), StringComparison.Ordinal);
    }

    [Fact]
    public void Stock_apps_are_required_but_custom_apps_are_optional_and_occ_loss_is_visible()
    {
        string site = Cloud(TestPlace.NewFolder("cloud"));
        Directory.Move(Path.Combine(site, "custom_apps"), site + "-extras");
        var plan = Assert.Single(Inspect(site).Applications!.Plans);
        Assert.Equal("review", plan.State);
        Assert.Contains(plan.Paths, p => p.Role == "apps");
        Assert.DoesNotContain(plan.Paths, p => p.Role == "custom_apps");

        Directory.Move(Path.Combine(site, "apps"), site + "-apps");
        Assert.Equal("blocked", Assert.Single(Inspect(site).Applications!.Plans).State);
        File.Delete(Path.Combine(site, "occ"));
        plan = Assert.Single(Inspect(site).Applications!.Plans);
        Assert.Equal("blocked", plan.State);
        Assert.Contains("nc_unconfirmed_root", plan.Issues);
        Assert.DoesNotContain("occ", plan.Evidence!);
        Assert.Null(plan.Database);
    }

    [Fact]
    public void Missing_data_marker_and_multiple_applications_at_one_root_need_review()
    {
        string site = Cloud(TestPlace.NewFolder("cloud"));
        File.Delete(Path.Combine(site, "data/.ncdata"));
        var plan = Assert.Single(Inspect(site).Applications!.Plans);
        Assert.Contains("nc_data_marker", plan.Issues);
        Assert.Equal("blocked", plan.State);
        File.WriteAllText(Path.Combine(site, "wp-config.php"), "<?php");
        var review = Inspect(site).Applications!;
        Assert.Equal(2, review.Plans.Length);
        Assert.All(review.Plans, p =>
        {
            Assert.Equal("blocked", p.State);
            Assert.Contains("discovery_ambiguous", p.Issues);
        });
    }

    [Fact]
    public void Comparison_uses_the_same_roots_and_distinguishes_inaccessible_from_removed()
    {
        string root = TestPlace.NewFolder("sites");
        string site = Cloud(Path.Combine(root, "site"));
        var before = Inspect(root);
        string file = Path.Combine(TestPlace.NewFolder("reports"), "baseline.json");
        File.WriteAllText(file, Json(before));
        var baseline = Assert.IsType<AnalysisReport>(ApplicationComparison.Load(file));
        Assert.True(ApplicationComparison.SameScope(new([]) { Discover = [root + "/"] }, baseline.Applications!));
        Assert.False(ApplicationComparison.SameScope(new([]) { Discover = [] }, baseline.Applications!));
        Assert.False(ApplicationComparison.SameScope(new([]) { Sites = root }, baseline.Applications!));
        Assert.False(ApplicationComparison.SameScope(new([]) { Discover = [site] }, baseline.Applications!));
        var stable = ApplicationComparison.Compare(baseline, Inspect(root));
        Assert.Equal("unchanged", Assert.Single(stable.Applications!.Plans).State);
        File.Delete(Path.Combine(site, "config/config.php"));
        var changed = ApplicationComparison.Compare(baseline, Inspect(root)).Applications!;
        Assert.Contains(changed.Changes!, c => c.Change == "marker_changed");
        Assert.Contains(changed.Changes!, c => c.Change == "database_changed");
        Assert.Equal("blocked", Assert.Single(changed.Plans).State);

        Directory.Move(site, root + "-moved");
        var empty = Inspect(root);
        Assert.False(empty.Applications!.Incomplete);
        Assert.Empty(empty.Storage.Paths);
        Assert.Equal("removed", Assert.Single(ApplicationComparison.Compare(baseline, empty).Applications!.Changes!).Change);
        Directory.Move(root, root + "-missing");
        var missing = Inspect(root);
        Assert.True(missing.Applications!.Incomplete);
        Assert.Contains("discovery_partial", missing.Applications.SearchWarnings!);
        Assert.Equal("not_observed", Assert.Single(ApplicationComparison.Compare(baseline, missing).Applications!.Changes!).Change);
        File.WriteAllText(file, Json(missing));
        Assert.Null(ApplicationComparison.Load(file));
    }

    [Fact]
    public void A_new_parent_installation_does_not_make_an_unvisited_child_look_deleted()
    {
        string root = TestPlace.NewFolder("parent");
        string child = Cloud(Path.Combine(root, "first"));
        var before = Inspect(root);
        Cloud(root);
        var after = Inspect(root);
        var changes = ApplicationComparison.Compare(before, after).Applications!.Changes!;
        Assert.Contains(changes, c => c.Root == child && c.Change == "not_observed");
        Assert.Contains(changes, c => c.Root == root && c.Change == "added");
        Assert.Equal(2, Inspect(root, child).Applications!.Plans.Length);
    }

    [Fact]
    public void Scope_limits_and_cancellation_apply_to_every_search()
    {
        Assert.False(new AnalysisRequest([]) { Discover = [.. Enumerable.Repeat("/srv", 9)] }.IsValid());
        Assert.False(new AnalysisRequest([]) { Discover = [null!] }.IsValid());
        Assert.False(new AnalysisRequest([]) { Discover = [], WordPress = ["/srv"] }.IsValid());
        Assert.False(new AnalysisRequest([]) { Discover = [], SqliteFile = "/srv/test.sqlite" }.IsValid());
        Assert.False(new AnalysisRequest([]) { Discover = ["/tmp/../etc"] }.IsValid());
        Assert.Contains("/var/www", ApplicationDiscovery.Roots([]));
        var lab = new ApplicationLab();
        for (int i = 1; i <= ApplicationInventory.MaxSites; i++)
        {
            lab.AddSite($"blog-{i}", 3411);
        }
        var review = Inspect(lab.Sites).Applications!;
        Assert.Equal(ApplicationInventory.MaxSites, review.Plans.Length);
        Assert.True(review.Incomplete);
        Assert.Contains("discovery_limit", review.SearchWarnings!);
        Assert.All(review.Plans, p => Assert.Contains("shared_database", p.Issues));
        Assert.Throws<OperationCanceledException>(() =>
            ApplicationInventory.Read(new([]) { Discover = [lab.Sites] }, null, new CancellationToken(true)));
    }
}
