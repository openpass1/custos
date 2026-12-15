using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;

namespace Custos.Linux.Tests;

[Collection("Application planner")]
public sealed class ProfileDestinationTests
{
    private static readonly string[] FormatProfiles = ["gitea", "grafana", "bookstack", "snipeit", "ghost", "wikijs", "redmine", "hedgedoc", "firefly", "kuma", "invoice"];

    [Theory]
    [InlineData("destination")]
    [InlineData("destinations")]
    [InlineData("Destination")]
    [InlineData("target")]
    [InlineData("to")]
    [InlineData("output")]
    [InlineData("endpoint")]
    [InlineData("bucket")]
    [InlineData("credential_id")]
    [InlineData("script")]
    [InlineData("command")]
    [InlineData("exec")]
    [InlineData("args")]
    [InlineData("shell")]
    [InlineData("events")]
    [InlineData("pre")]
    [InlineData("post")]
    public void No_profile_object_accepts_delivery_or_execution_fields(string field)
    {
        foreach (byte[] bytes in ProfileCatalog.All.Select(p => ProfileCatalog.Source(p.Id))
            .Append(Encoding.UTF8.GetBytes(ProfileReaderTests.Example()))
            .Concat(FormatProfiles.Select(DatabaseConfigTests.Source)))
        {
            var document = JsonNode.Parse(bytes)!;
            foreach (var obj in Objects(document))
            {
                obj.Add(field, "untrusted-value");
                var error = Assert.Throws<ProfileException>(() => Parse(document));
                Assert.Equal("invalid_profile", error.Code);
                Assert.DoesNotContain("untrusted-value", error.ToString(), StringComparison.Ordinal);
                obj.Remove(field);
            }
        }

        static IEnumerable<JsonObject> Objects(JsonNode root)
        {
            yield return root.AsObject();
            yield return root["restore"]!.AsObject();
            foreach (var step in root["operations"]!.AsArray())
            {
                var item = step!.AsObject();
                yield return item;
                if (item["keys"] is JsonObject keys)
                {
                    yield return keys;
                }
            }
        }
    }

    [Theory]
    [InlineData("destination.local")]
    [InlineData("destination.s3")]
    [InlineData("run.script")]
    [InlineData("shell")]
    public void No_operation_position_accepts_delivery_or_execution(string op)
    {
        var document = JsonNode.Parse(ProfileReaderTests.Example())!;
        foreach (var step in document["operations"]!.AsArray())
        {
            var item = step!.AsObject();
            string original = item["op"]!.GetValue<string>();
            item["op"] = op;
            Assert.Throws<ProfileException>(() => Parse(document));
            item["op"] = original;
        }
    }

    [Fact]
    public void Descriptive_text_changes_the_pin_but_never_instructions_or_targets()
    {
        var lab = new ApplicationLab();
        string other = TestPlace.NewFolder("unselected");
        var doc = JsonNode.Parse(ProfileCatalog.Source("wordpress"))!;
        doc["name"] = "Example --to " + other;
        doc["restore"]!["en"] = "Restore to " + other + ". Example: {\"destination\":\"elsewhere\"}";
        doc["restore"]!["ru"] = "Проверьте поля script, command, pre и post.";
        var profile = Parse(doc);
        Assert.False(ProfileCatalog.Matches("wordpress", profile.Pin));

        var template = TwoTargets();
        var expected = template.Clone().Destinations;
        var prepared = ApplicationPlanner.Build(profile, lab.Site, template, new Probe(), _ => null, TestContext.Current.CancellationToken);
        var task = prepared.Task;
        Assert.True(prepared.Targets.Matches(expected));
        Assert.True(prepared.Targets.Matches(task.Destinations));
        // A caller editing either list after discovery cannot redirect the approved copies.
        template.Destinations.Clear();
        task.Destinations[1].Path = other;
        Assert.False(prepared.Targets.Matches(task.Destinations));
        Assert.True(prepared.Targets.Matches(expected));
        Assert.Empty(task.Events.Pre);
        Assert.Empty(task.Events.Post);
        Assert.All(expected, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
        Assert.Empty(Directory.GetFileSystemEntries(other));
        Assert.False(File.Exists(Path.Combine(lab.Root, "executed")));
    }

    [Theory]
    [InlineData("gitea", DatabaseConfigTests.Ini + "[backup]\ndestination=MARKER\n")]
    [InlineData("bookstack", DatabaseConfigTests.Dotenv + "DESTINATION=MARKER\n")]
    [InlineData("wikijs", DatabaseConfigTests.Yaml + "destination: MARKER\n")]
    [InlineData("ghost", """{"destination":"MARKER","database":{"client":"mysql","connection":{"host":"127.0.0.1","port":14306,"database":"custoslab"}}}""")]
    public void No_configuration_value_can_change_a_target_even_during_database_inspection(string id, string contents)
    {
        var root = TestPlace.NewFolder("example");
        var other = TestPlace.NewFolder("unselected");
        var profile = ProfileReader.Parse(DatabaseConfigTests.Source(id));
        foreach (var item in profile.Includes) Directory.CreateDirectory(Path.Combine(root, item.Path));
        if (profile.Config!.MarkerDirectory is { } directory) Directory.CreateDirectory(Path.Combine(root, directory));
        string marker = Path.Combine(root, profile.Config.Path);
        string text = contents.Replace("MARKER", other, StringComparison.Ordinal).Replace("14306", "3411", StringComparison.Ordinal)
            .Replace("custoslab", "shop", StringComparison.Ordinal);
        if (id == "gitea") text += DatabaseConfigTests.GitPaths(root);
        File.WriteAllText(marker, text);
        var template = TwoTargets();
        template.DbServers[0].Host = "127.0.0.1";
        template.DbServers[0].AllDatabases = false;
        template.DbServers[0].Include = ["shop"];
        var expected = template.Clone().Destinations;
        PreparedApplication Build(Probe probe) => ApplicationPlanner.Build(profile, root, template, probe, _ => null,
            TestContext.Current.CancellationToken);

        var prepared = Build(new Probe());
        Assert.True(prepared.Targets.Matches(expected));
        Assert.True(prepared.Targets.Matches(prepared.Task.Destinations));
        Assert.Empty(prepared.Task.Events.Pre);
        Assert.Empty(prepared.Task.Events.Post);
        Assert.Throws<ApplicationPlanException>(() => Build(new Probe(() =>
            File.WriteAllText(marker, text.Replace("shop", "other", StringComparison.Ordinal)))));
        Assert.True(prepared.Targets.Matches(template.Destinations));
        Assert.All(expected, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
        Assert.Empty(Directory.GetFileSystemEntries(other));
    }

    [Fact]
    public void A_storage_override_blocks_before_the_database_probe_and_never_redirects_the_approved_targets()
    {
        var token = TestContext.Current.CancellationToken;
        string root = TestPlace.NewFolder("example");
        string decoy = TestPlace.NewFolder("not-a-target");
        var profile = ProfileReader.Parse(DatabaseConfigTests.Source("bookstack"));
        Directory.CreateDirectory(Path.Combine(root, "public"));
        Directory.CreateDirectory(Path.Combine(root, profile.Config!.MarkerDirectory!));
        string marker = Path.Combine(root, ".env");
        string local = DatabaseConfigTests.Dotenv.Replace("14306", "3411", StringComparison.Ordinal)
            .Replace("custoslab", "shop", StringComparison.Ordinal) + $"DESTINATION={decoy}\n";
        string remote = local + "STORAGE_ATTACHMENT_TYPE=private-s3-marker\n";
        var template = TwoTargets();
        template.DbServers[0].Host = "127.0.0.1";
        template.DbServers[0].AllDatabases = false;
        template.DbServers[0].Include = ["shop"];
        var approved = template.Clone().Destinations;
        int probes = 0;
        PreparedApplication Build(Action? action = null) =>
            ApplicationPlanner.Build(profile, root, template, new Probe(() =>
            {
                probes++;
                action?.Invoke();
            }), _ => null, token);

        File.WriteAllText(marker, remote);
        var refused = Assert.Throws<ApplicationPlanException>(() => Build());
        Assert.Equal("storage", refused.Reason);
        Assert.DoesNotContain("private-s3-marker", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, probes);
        File.WriteAllText(marker, local);
        var initial = Build();
        Assert.Equal(["storage_review"], initial.Notices);
        Assert.NotNull(initial.Guard);
        initial.Guard(token);
        Assert.Throws<ApplicationPlanException>(() => Build(() => File.WriteAllText(marker, remote)));
        Assert.Throws<BackupException>(() => initial.Guard(token));
        File.WriteAllText(marker, local + "STORAGE_ATTACHMENT_TYPE=local\n");
        var changed = Build();
        Assert.NotEqual(initial.Fingerprint, changed.Fingerprint);
        Assert.True(changed.Targets.Matches(approved));
        Assert.True(initial.Targets.Matches(changed.Task.Destinations));
        Assert.True(initial.Targets.Matches(template.Destinations));
        Assert.All(approved, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
        Assert.Empty(Directory.GetFileSystemEntries(decoy));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Changing_an_id_or_limit_during_database_inspection_invalidates_the_plan(bool changeId)
    {
        var lab = new ApplicationLab();
        var template = TwoTargets();
        var probe = new Probe(() =>
        {
            if (changeId)
            {
                template.Destinations[1].Id = TaskDefinition.NewId();
            }
            else
            {
                template.Destinations[0].SpeedLimitKbps++;
            }
        });
        var error = Assert.Throws<ApplicationPlanException>(() => ApplicationPlanner.Build(
            "wordpress", lab.Site, template, probe, _ => null, TestContext.Current.CancellationToken));
        Assert.Equal("plan_changed", error.Reason);
        Assert.All(template.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
    }

    [Fact]
    public void Local_plan_requests_cannot_supply_a_replacement_destination_list_or_code()
    {
        var request = new ApplicationRequest("plan", TaskDefinition.NewId(), 1)
        {
            Kind = "wordpress", Name = "Site", Root = "/srv/site",
        };
        Assert.True(request.IsValid());
        Assert.False((request with { Destination = "/unapproved" }).IsValid());
        var type = ApplicationJson.Default.ApplicationRequest;
        foreach (string field in new[] { "destinations", "events", "script", "profile", "operations" })
        {
            var doc = JsonSerializer.SerializeToNode(request, type)!;
            doc[field] = JsonNode.Parse("""[{"path":"/unapproved","command":"ignored"}]""");
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(doc.ToJsonString(), type));
        }
    }

    private static ApplicationProfile Parse(JsonNode document) =>
        ProfileReader.Parse(Encoding.UTF8.GetBytes(document.ToJsonString()));

    private static TaskDefinition TwoTargets()
    {
        string bin = TestPlace.NewFolder("profile-tools");
        foreach (string tool in new[] { "mariadb", "mariadb-dump" })
        {
            string path = Path.Combine(bin, tool);
            File.WriteAllText(path, "");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        return new TaskDefinition
        {
            DbServers = [new() { Engine = DbEngines.MariaDb, Port = 3411, BinDir = bin }],
            Destinations = [new() { Path = TestPlace.NewFolder("first") }, new() { Path = TestPlace.NewFolder("second") }],
        };
    }

    private sealed class Probe(Action? inspected = null) : LocalBackupPlatform, IDbClient
    {
        public override IDbClient CreateDbClient(TaskDatabaseServer server, DbAccount? account) => this;
        public DbServerInfo Inspect(CancellationToken cancellationToken)
        {
            inspected?.Invoke();
            return new("11.4-MariaDB", ["shop"], null);
        }

        public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
    }
}
