using System.Text.Json;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Agent;

namespace Custos.Linux.Tests;

// A dedicated service directory keeps the test signing keys out of unrelated suites.
public sealed class MixedFormatsLabTests
{
    [Fact]
    public async Task Shared_markers_do_not_select_a_profile_and_other_apps_remain_visible()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_FORMAT_LAB") == "1", "Run the mixed profile lab in a separate process.");
        Assert.False(TestPlace.Installed);
        string parent = TestPlace.NewFolder("mixed");
        string decoy = TestPlace.NewFolder("decoy");
        File.WriteAllText(Path.Combine(parent, ".env"), $"THEME=green\nDESTINATION={decoy}\n");
        var applications = new[]
        {
            ("gitea", "git", DatabaseConfigTests.Ini),
            ("bookstack", "library", DatabaseConfigTests.Dotenv + $"DESTINATION={decoy}\n"),
            ("snipeit", "library", DatabaseConfigTests.Dotenv + $"DESTINATION={decoy}\n"),
            ("ghost", "blog", DatabaseConfigTests.Nested),
            ("wikijs", "wiki", DatabaseConfigTests.Yaml),
        };
        foreach (var (id, folder, contents) in applications)
        {
            byte[] source = DatabaseConfigTests.Source(id);
            await ApplicationRestoreLabTests.InstallProfile(id, source);
            var profile = ProfileReader.Parse(source);
            var root = Directory.CreateDirectory(Path.Combine(parent, folder)).FullName;
            File.WriteAllText(Path.Combine(root, profile.Config!.Path), contents);
            foreach (var entry in profile.Includes) Directory.CreateDirectory(Path.Combine(root, entry.Path));
        }

        await using var agent = new ServiceFixture();
        await agent.InitializeAsync();
        var report = await agent.RequestAsync(AnalysisRequest.Method, new AnalysisRequest([]) { Discover = [parent] },
            AnalysisJson.Default.AnalysisRequest, AnalysisJson.Default.AnalysisReport);
        Assert.False(report.DatabaseConnectionAttempted || report.SnapshotCreated);
        var review = Assert.IsType<ApplicationReview>(report.Applications);
        Assert.False(review.Incomplete);
        Assert.Equal(applications.Length, review.Plans.Length);
        foreach (var (id, folder, _) in applications)
        {
            var plan = Assert.Single(review.Plans, p => p.Kind == id);
            Assert.Equal(Path.Combine(parent, folder), plan.Root);
            Assert.Equal(ProfileCatalog.Resolve(id)!.Pin, plan.Installed);
            Assert.Equal(new AppDatabase("mysql", "127.0.0.1", 14306, "custoslab"), plan.Database);
            Assert.Equal(folder == "library" ? "blocked" : "review", plan.State);
            Assert.Equal(folder == "library", plan.Issues.Contains("discovery_ambiguous", StringComparer.Ordinal));
        }
        var json = JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport);
        Assert.DoesNotContain("private-marker", json, StringComparison.Ordinal);
        Assert.DoesNotContain(decoy, json, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(decoy));
        Assert.Empty((await agent.SnapshotAsync()).Tasks);
    }
}
