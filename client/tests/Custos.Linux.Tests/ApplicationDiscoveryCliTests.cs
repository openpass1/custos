using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class ApplicationDiscoveryCliTests
{
    [Fact]
    public void Discovery_is_opt_in_and_explicit_roots_do_not_add_defaults()
    {
        var existing = Commands.ParseAnalysis(["--wordpress", "/var/www/blog", "--json"]);
        Assert.NotNull(existing);
        Assert.Null(existing.Request.Discover);
        Assert.Null(Commands.ParseAnalysis([])!.Request.Discover);

        var defaults = Commands.ParseAnalysis(["--discover", "--json"]);
        Assert.NotNull(defaults);
        Assert.True(defaults.Json);
        Assert.True(defaults.Request.HasApplications);
        Assert.NotNull(defaults.Request.Discover);
        Assert.Empty(defaults.Request.Discover);
        Assert.False(defaults.Check);
        Assert.Null(defaults.Task);

        var custom = Commands.ParseAnalysis(["--discover", "/srv/site", "--path", "/media", "--task", "Web",
            "--discover", "/opt/Other Sites", "--check-db", "--compare", "previous.json", "--json"]);
        Assert.NotNull(custom);
        Assert.Equal(["/srv/site", "/opt/Other Sites"], custom.Request.Discover!);
        Assert.Equal("/media", Assert.Single(custom.Request.Paths));
        Assert.Equal("Web", custom.Task);
        Assert.True(custom.Check);
        Assert.Equal("previous.json", custom.Compare);
        Assert.True(custom.Json);
        Assert.Contains("--discover", LinuxStrings.AnalyzeUsage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--discover --discover")]
    [InlineData("--discover /srv --discover")]
    [InlineData("--discover --discover /srv")]
    [InlineData("--discover --json --discover /opt")]
    [InlineData("--discover /")]
    [InlineData("--discover ../site")]
    [InlineData("--discover /opt/../etc")]
    [InlineData("--discover /srv /opt")]
    [InlineData("--discover --wordpress /blog")]
    [InlineData("--sites /srv --discover /opt")]
    [InlineData("--discover /opt --dovecot /etc/dovecot")]
    [InlineData("--discover --sqlite /db.sqlite")]
    [InlineData("--discover --check-db")]
    [InlineData("--compare --discover")]
    [InlineData("--discover --to /backup")]
    [InlineData("--discover --command /bin/true")]
    public void Invalid_discovery_arguments_are_rejected_before_opening_a_session(string line)
    {
        Assert.Null(Commands.ParseAnalysis(line.Split(' ')));
    }

    [Fact]
    public void A_partial_search_never_claims_that_applications_are_absent_or_unchanged()
    {
        var review = new ApplicationReview([], null, null, false, []) { Discover = [], SearchRoots = ["/var/www"] };
        string complete = Show(review);
        Assert.Contains("/var/www", complete, StringComparison.Ordinal);
        Assert.Contains(LinuxStrings.AppDiscoveryEmpty, complete, StringComparison.Ordinal);
        Assert.DoesNotContain(LinuxStrings.AppIncomplete, complete, StringComparison.Ordinal);

        string incomplete = Show(review with
        {
            Incomplete = true, SearchWarnings = ["discovery_partial", "discovery_limit"], Changes = [],
        });
        Assert.Contains(LinuxStrings.AppIncomplete, incomplete, StringComparison.Ordinal);
        Assert.Contains(LinuxStrings.AppDiscoveryPartial, incomplete, StringComparison.Ordinal);
        Assert.Contains(LinuxStrings.AppDiscoveryLimit, incomplete, StringComparison.Ordinal);
        Assert.DoesNotContain(LinuxStrings.AppNoPlans, incomplete, StringComparison.Ordinal);
        Assert.DoesNotContain(LinuxStrings.AppDiscoveryEmpty, incomplete, StringComparison.Ordinal);
        Assert.DoesNotContain(LinuxStrings.AppUnchangedSummary, incomplete, StringComparison.Ordinal);
    }

    [Fact]
    public void The_console_explains_the_matching_files_data_location_and_gaps_without_terminal_controls()
    {
        var plan = new ApplicationPlan("nextcloud", "/srv/cloud", [new("data", "/media/data")], null,
            ["nc_data_marker", "nc_live", "nc_review", "nc_objectstore", "nc_config_fragments"], null, "blocked")
        {
            Evidence = ["occ", "version.php", "config/config.php\u001b[0m"],
        };
        var review = new ApplicationReview([], null, null, false, [plan])
        {
            Discover = ["/srv"], SearchRoots = ["/srv", "/opt/\u202e"],
            Changes = [new("nextcloud", "/srv/cloud", "marker_changed")],
        };
        string text = Show(review);
        foreach (string value in new[] { LinuxStrings.AppDiscovery, LinuxStrings.AppBlocked, "Nextcloud", "/srv/cloud", "/opt/?",
            LinuxStrings.Format(LinuxStrings.AppEvidence, "occ, version.php, config/config.php?[0m"), LinuxStrings.AppData,
            "/media/data", LinuxStrings.AppNcDataMarker, LinuxStrings.AppNcLive, LinuxStrings.AppNcReview,
            LinuxStrings.AppNcObjectStore, LinuxStrings.AppNcFragments, LinuxStrings.AppMarkerChanged })
        {
            Assert.Contains(value, text, StringComparison.Ordinal);
        }
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\u202e', text);
    }

    private static string Show(ApplicationReview review) => Commands.FormatAnalysis(new AnalysisReport(DateTimeOffset.UtcNow,
        new StorageInventory("found", "selected", [], []), new DatabaseInventory("found", []))
    {
        Applications = review, Mode = "application_config",
    });
}
