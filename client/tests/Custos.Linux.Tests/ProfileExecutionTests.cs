using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Linux.Profiles;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

// Run separately in a throwaway compilation with one extra embedded JSON resource.
// No test-only profile registration, write permission or environment switch in the product.
public sealed class ProfileExecutionTests
{
    [Fact]
    public async Task Office_profile_survives_restart_and_verifies_only_the_selected_targets()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_PROFILE_LAB") == "1", "Run the Office profile lab separately.");
        Assert.False(TestPlace.Installed);
        const string id = "office-example";
        Assert.NotNull(ProfileCatalog.Find(id));
        string root = TestPlace.NewFolder("example");
        string config = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "config")).FullName, "service.json");
        var docs = Directory.CreateDirectory(Path.Combine(root, "documents")).FullName;
        File.WriteAllText(Path.Combine(docs, "evidence.txt"), "document before capture");
        File.WriteAllText(Path.Combine(root, "excluded.txt"), "not selected");
        File.WriteAllText(Path.Combine(root, "office.ini"), "settings");
        string unrelated = TestPlace.NewFolder("unrelated");
        File.WriteAllText(config, $$"""{"driver":"mariadb","dbhost":"127.0.0.1","dbport":3411,"dbname":"shop","destination":"{{unrelated}}"}""");

        TaskDefinition saved;
        await using (var first = new ServiceFixture())
        {
            await first.InitializeAsync();
            Assert.True(first.Hello.IsAdmin);
            var request = (await ApplicationServiceTests.CreateTemplate(first, new ApplicationLab()))
                with { Kind = id, Name = "Office", Root = root };
            var template = Assert.Single((await first.SnapshotAsync()).Tasks, t => t.Id == request.TaskId);
            var targets = template.Destinations.Select(d => (d.Id, d.Path)).ToArray();
            Assert.Equal(2, targets.Length);
            var preview = await Send(first, request);
            Assert.True(Commands.MatchesApplication(request, template, preview));
            Assert.Equal("shop", Assert.Single(Assert.Single(preview.Task!.DbServers).Include));
            Assert.Equal(targets, preview.Task.Destinations.Select(d => (d.Id, d.Path)));
            await Assert.ThrowsAsync<ServiceRequestException>(() => Send(first, request with { Remote = true }));
            var approve = request with { Accept = preview.PlanId };
            var response = await Send(first, approve);
            Assert.True(Commands.MatchesApplication(approve, template, response));
            saved = response.Task!;
            Assert.True(saved.Application is { Version: 2, Kind: id, Capture: "logical" });
            Assert.Equal(targets, saved.Destinations.Select(d => (d.Id, d.Path)));
            Assert.Empty(saved.Sources);
            Assert.Empty(saved.DbServers);
        }

        await using (var next = new ServiceFixture())
        {
            await next.InitializeAsync();
            var loaded = Assert.Single((await next.SnapshotAsync()).Tasks, t => t.Id == saved.Id);
            Assert.Equal(saved.Application, loaded.Application);
            var run = await next.RunAsync(saved.Id);
            Assert.True(run.Status == RunStatuses.Success, run.ErrorMessage ?? string.Join("\n", await next.RunLogAsync(run.RunId)));
            var check = await Send(next, new("check", saved.Id, saved.Revision));
            Assert.True(ApplicationChecks.Matches(saved, check.Status));
            Assert.False(check.Status!.Remote);
            Assert.Equal(2, check.Status.Destinations.Count);
            Assert.All(check.Status.Destinations, d => Assert.Equal("verified", d.State));
            foreach (var target in saved.Destinations)
            {
                string set = Assert.Single(Directory.GetDirectories(target.Path));
                string Find(string file) => Assert.Single(Directory.GetFiles(set, file, SearchOption.AllDirectories));
                Assert.Equal("document before capture", File.ReadAllText(Find("evidence.txt")));
                Assert.Equal("settings", File.ReadAllText(Find("office.ini")));
                Assert.Equal(File.ReadAllText(config), File.ReadAllText(Find("service.json")));
                Assert.Empty(Directory.GetFiles(set, "excluded.txt", SearchOption.AllDirectories));
            }
            Assert.Empty(Directory.GetFileSystemEntries(unrelated));
        }

        // Load the real on-disk state. The original, ordinary template is a different task.
        var store = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        store.Load();
        Assert.DoesNotContain(Snapshot(false), t => t.GetProperty("id").GetString() == saved.Id);
        var projected = Assert.Single(Snapshot(true), t => t.GetProperty("id").GetString() == saved.Id);
        var marker = projected.GetProperty("application");
        Assert.Equal(id, marker.GetProperty("kind").GetString());
        Assert.Equal(2, marker.GetProperty("version").GetInt32());
        Assert.Equal("logical", marker.GetProperty("capture").GetString());
        Assert.Equal(saved.Application!.PlanId, marker.GetProperty("plan_id").GetString());
        Assert.DoesNotContain(TestPlace.Root, projected.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("shop", projected.GetRawText(), StringComparison.Ordinal);
        Assert.Empty(projected.GetProperty("destinations").EnumerateArray());

        JsonElement[] Snapshot(bool enabled)
        {
            using var json = JsonDocument.Parse(store.BuildSnapshot(new LinkState { IncludeProfiles = enabled }));
            return [.. json.RootElement.GetProperty("tasks").EnumerateArray().Select(t => t.Clone())];
        }
        static Task<ApplicationResponse> Send(ServiceFixture agent, ApplicationRequest request) =>
            agent.RequestAsync(ApplicationRequest.Method, request, ApplicationJson.Default.ApplicationRequest,
                ApplicationJson.Default.ApplicationResponse);
    }
}
