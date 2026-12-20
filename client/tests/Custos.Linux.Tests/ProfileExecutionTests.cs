using System.Security.Cryptography;
using System.Text;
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

// Isolate the fixture's service restarts and on-disk state in a separate test process.
// It uses the same service binary and built-in catalog as the other Linux tests.
public sealed class ProfileExecutionTests
{
    private const string Id = "office-example";

    [Fact]
    public async Task Signed_profile_updates_require_a_new_approval_and_keep_existing_tasks_pinned()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_PROFILE_LAB") == "1", "Run the Office profile lab separately.");
        Assert.False(TestPlace.Installed);
        Assert.Null(ProfileCatalog.Find(Id));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string example = ProfileReaderTests.Example();
        byte[] original = Encoding.UTF8.GetBytes(example);
        byte[] update = Encoding.UTF8.GetBytes(example.Replace("\"revision\": 1", "\"revision\": 2", StringComparison.Ordinal)
            .Replace("office.ini", "updated.ini", StringComparison.Ordinal));
        string publisher = Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
        var v1 = ProfileReader.Parse(original).Pin with { Publisher = publisher };
        var v2 = ProfileReader.Parse(update).Pin with { Publisher = publisher };
        Assert.Equal(2, v2.Revision);

        string root = TestPlace.NewFolder("example");
        string config = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "config")).FullName, "service.json");
        var docs = Directory.CreateDirectory(Path.Combine(root, "documents")).FullName;
        File.WriteAllText(Path.Combine(docs, "evidence.txt"), "document before capture");
        File.WriteAllText(Path.Combine(root, "excluded.txt"), "not selected");
        File.WriteAllText(Path.Combine(root, "office.ini"), "original settings");
        File.WriteAllText(Path.Combine(root, "updated.ini"), "updated settings");
        string unrelated = TestPlace.NewFolder("unrelated");
        File.WriteAllText(config, $$"""{"driver":"mariadb","dbhost":"127.0.0.1","dbport":3411,"dbname":"shop","destination":"{{unrelated}}"}""");

        TaskDefinition template, saved;
        ApplicationRequest create, replace;
        await using (var first = new ServiceFixture())
        {
            await first.InitializeAsync();
            Assert.True(first.Hello.IsAdmin);
            await Install(first, key, original, null);
            var before = CheckDiscovery(root, "office.ini", v1);
            var request = await ApplicationServiceTests.CreateTemplate(first, new ApplicationLab());
            template = Assert.Single((await first.SnapshotAsync()).Tasks, t => t.Id == request.TaskId);
            var database = Assert.Single(template.DbServers);
            database.AllDatabases = false;
            database.Include = ["shop"];
            template = await first.SaveAsync(template, template.Revision);
            request = request with { Revision = template.Revision, Kind = Id, Name = "Office", Root = root };
            await Assert.ThrowsAsync<ServiceRequestException>(() => Send(first, request with { Remote = true }));
            saved = await Approve(first, request, template, v1);
            await RunAndVerify(first, saved, v1);

            create = request with { Name = "Office 2" };
            replace = request with { ReplaceId = saved.Id, ReplaceRevision = saved.Revision };
            var staleCreate = await Send(first, create);
            var staleReplace = await Send(first, replace);
            Assert.Equal(v1, staleCreate.Profile);
            Assert.Equal(v1, staleReplace.Profile);
            await Install(first, key, update, original);
            var after = CheckDiscovery(root, "updated.ini", v2);
            var changes = ApplicationComparison.Compare(before, after).Applications!.Changes!;
            Assert.Contains(changes, c => c.Change == "profile_changed");
            Assert.Contains(changes, c => c.Change == "path_removed" && c.Path == Path.Combine(root, "office.ini"));
            Assert.Contains(changes, c => c.Change == "path_added" && c.Path == Path.Combine(root, "updated.ini"));
            await Assert.ThrowsAsync<ServiceRequestException>(() => Send(first, create with { Accept = staleCreate.PlanId }));
            await Assert.ThrowsAsync<ServiceRequestException>(() => Send(first, replace with { Accept = staleReplace.PlanId }));
            await RunAndVerify(first, saved, v1);
        }

        TaskDefinition added, replaced;
        await using (var next = new ServiceFixture())
        {
            await next.InitializeAsync();
            var loaded = Assert.Single((await next.SnapshotAsync()).Tasks, t => t.Id == saved.Id);
            Assert.Equal(saved.Application, loaded.Application);
            await RunAndVerify(next, loaded, v1);
            added = await Approve(next, create, template, v2);
            Assert.NotEqual(saved.Id, added.Id);
            await RunAndVerify(next, added, v2);
            replaced = await Approve(next, replace, template, v2);
            Assert.Equal(saved.Id, replaced.Id);
            Assert.Equal(saved.Revision + 1, replaced.Revision);
            Assert.NotEqual(saved.Application!.PlanId, replaced.Application!.PlanId);
            await RunAndVerify(next, replaced, v2);

            // Losing the catalog blocks a new backup but must not prevent checking old sets.
            string catalog = Path.Combine(DataFolders.Config, "application-profiles.bin");
            File.Move(catalog, catalog + ".absent");
            try
            {
                var check = await Send(next, new("check", replaced.Id, replaced.Revision));
                Assert.Equal("blocked", check.Status!.Readiness);
                Assert.Equal(2, check.Status.Destinations.Count);
                Assert.All(check.Status.Destinations, d => Assert.Equal("verified", d.State));
                Assert.Empty(Directory.GetFileSystemEntries(unrelated));
            }
            finally
            {
                File.Move(catalog + ".absent", catalog);
            }
        }

        // Load the real on-disk state. The original, ordinary template is a different task.
        var store = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        store.Load();
        foreach (var task in new[] { added, replaced })
        {
            Assert.DoesNotContain(Snapshot(false), t => t.GetProperty("id").GetString() == task.Id);
            var projected = Assert.Single(Snapshot(true), t => t.GetProperty("id").GetString() == task.Id);
            var marker = projected.GetProperty("application");
            Assert.Equal(Id, marker.GetProperty("kind").GetString());
            Assert.Equal(2, marker.GetProperty("version").GetInt32());
            Assert.Equal("logical", marker.GetProperty("capture").GetString());
            Assert.Equal(task.Application!.PlanId, marker.GetProperty("plan_id").GetString());
            Assert.DoesNotContain(TestPlace.Root, projected.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("shop", projected.GetRawText(), StringComparison.Ordinal);
            Assert.Empty(projected.GetProperty("destinations").EnumerateArray());
        }

        JsonElement[] Snapshot(bool enabled)
        {
            using var json = JsonDocument.Parse(store.BuildSnapshot(new LinkState { IncludeProfiles = enabled }));
            return [.. json.RootElement.GetProperty("tasks").EnumerateArray().Select(t => t.Clone())];
        }

        async Task RunAndVerify(ServiceFixture agent, TaskDefinition task, ProfilePin pin)
        {
            var run = await agent.RunAsync(task.Id);
            Assert.True(run.Status == RunStatuses.Success, run.ErrorMessage ?? string.Join("\n", await agent.RunLogAsync(run.RunId)));
            var check = await Send(agent, new("check", task.Id, task.Revision));
            Assert.True(ApplicationChecks.Matches(task, check.Status));
            Assert.False(check.Status!.Remote);
            Assert.Equal("ready", check.Status.Readiness);
            Assert.Equal(2, check.Status.Destinations.Count);
            Assert.All(check.Status.Destinations, d =>
            {
                Assert.Equal("verified", d.State);
                Assert.Equal(Guid.Parse(run.RunId), d.VerifiedRunId);
            });
            var plan = ApplicationVault.Read(task)!;
            Assert.Equal(pin, plan.Input.Profile);
            Assert.Equal(2, plan.Receipts.Count);
            foreach (var target in task.Destinations)
            {
                var receipt = Assert.Single(plan.Receipts, r => r.DestinationId == Guid.Parse(target.Id));
                string set = Path.Combine(target.Path, receipt.SetName);
                string Find(string file) => Assert.Single(Directory.GetFiles(set, file, SearchOption.AllDirectories));
                Assert.Equal("document before capture", File.ReadAllText(Find("evidence.txt")));
                Assert.Equal(File.ReadAllText(config), File.ReadAllText(Find("service.json")));
                Assert.Equal(pin == v1 ? "original settings" : "updated settings",
                    File.ReadAllText(Find(pin == v1 ? "office.ini" : "updated.ini")));
                Assert.Empty(Directory.GetFiles(set, pin == v1 ? "updated.ini" : "office.ini", SearchOption.AllDirectories));
                Assert.Empty(Directory.GetFiles(set, "excluded.txt", SearchOption.AllDirectories));
            }
            Assert.Empty(Directory.GetFileSystemEntries(unrelated));
        }
    }

    private static AnalysisReport CheckDiscovery(string root, string settings, ProfilePin pin)
    {
        var request = new AnalysisRequest([]) { Discover = [root] };
        var token = TestContext.Current.CancellationToken;
        var inventory = ApplicationInventory.Read(request, null, token);
        var report = inventory.Attach(LinuxInventory.Collect(inventory.WithPaths([]), token));
        Assert.False(report.DatabaseConnectionAttempted);
        Assert.False(report.Applications!.Incomplete);
        var plan = Assert.Single(report.Applications.Plans);
        Assert.Equal(Id, plan.Kind);
        Assert.Equal(pin, plan.Installed);
        Assert.Equal(root, plan.Root);
        Assert.Equal(new AppDatabase("mysql", "127.0.0.1", 3411, "shop"), plan.Database);
        string[] paths = [Path.Combine(root, "config/service.json"), Path.Combine(root, "documents"), Path.Combine(root, settings)];
        Assert.Equal(paths.Order(StringComparer.Ordinal), plan.Paths.Select(p => p.Path).Order(StringComparer.Ordinal));
        var file = Path.Combine(TestPlace.NewFolder("comparison"), "baseline.json");
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(report, AnalysisJson.Default.AnalysisReport));
        return Assert.IsType<AnalysisReport>(ApplicationComparison.Load(file));
    }

    private static async Task Install(ServiceFixture agent, ECDsa key, byte[] source, byte[]? previous)
    {
        var signingKey = key.ExportSubjectPublicKeyInfo();
        string trust = Convert.ToHexString(SHA256.HashData(signingKey));
        var signature = key.SignData(source, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        byte[] package = Encoding.UTF8.GetBytes($$"""
            {"schema":1,"key":"{{Convert.ToBase64String(signingKey)}}","profile":"{{Convert.ToBase64String(source)}}","signature":"{{Convert.ToBase64String(signature)}}"}
            """);
        var request = new ProfileRequest("install", Package: package, Trust: trust);
        var preview = await Submit(request);
        Assert.Equal("preview", preview.State);
        Assert.Equal(source, preview.Source);
        Assert.Equal(previous, preview.Previous);
        Assert.True(ApplicationRequest.ValidDigest(preview.Approval));
        var profile = ProfileReader.Parse(source);
        var entry = Assert.Single(preview.Items!);
        Assert.Equal(new ProfileEntry(Id, profile.Name, profile.Revision, profile.Digest, trust), entry);
        var result = await Submit(request with { Accept = preview.Approval });
        Assert.Equal("installed", result.State);
        Assert.Equal(source, result.Source);
        Assert.Equal(entry, Assert.Single(result.Items!));
        Assert.Null(ProfileCatalog.Find(Id));

        Task<ProfileResponse> Submit(ProfileRequest value) =>
            agent.RequestAsync(ProfileRequest.Method, value, ProfileJson.Default.ProfileRequest, ProfileJson.Default.ProfileResponse);
    }

    private static async Task<TaskDefinition> Approve(ServiceFixture agent, ApplicationRequest request,
        TaskDefinition template, ProfilePin expected)
    {
        var preview = await Send(agent, request);
        Assert.True(Commands.MatchesApplication(request, template, preview));
        Assert.Equal(expected, preview.Profile);
        Assert.Equal("shop", Assert.Single(Assert.Single(preview.Task!.DbServers).Include));
        var targets = template.Destinations.Select(d => (d.Id, d.Path)).ToArray();
        Assert.Equal(2, targets.Length);
        Assert.Equal(targets, preview.Task.Destinations.Select(d => (d.Id, d.Path)));
        var approve = request with { Accept = preview.PlanId };
        var response = await Send(agent, approve);
        Assert.True(Commands.MatchesApplication(approve, template, response));
        var saved = response.Task!;
        Assert.True(saved.Application is { Version: 2, Kind: Id, Capture: "logical" });
        Assert.Equal(targets, saved.Destinations.Select(d => (d.Id, d.Path)));
        Assert.Empty(saved.Sources);
        Assert.Empty(saved.DbServers);
        return saved;
    }

    private static Task<ApplicationResponse> Send(ServiceFixture agent, ApplicationRequest request) =>
        agent.RequestAsync(ApplicationRequest.Method, request, ApplicationJson.Default.ApplicationRequest,
            ApplicationJson.Default.ApplicationResponse);
}
