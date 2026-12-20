using System.Text;
using System.Text.Json.Nodes;
using Custos.Linux.Cli;
using Custos.Linux.Profiles;

namespace Custos.Linux.Tests;

public sealed class ProfileReaderTests
{
    internal static string Example()
    {
        using var stream = typeof(ProfileReaderTests).Assembly.GetManifestResourceStream("Examples.office.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void Embedded_profiles_have_unique_ids_and_exact_versions()
    {
        Assert.Equal(["carbonio", "dovecot", "nextcloud", "wordpress"], ProfileCatalog.All.Select(p => p.Id));
        Assert.Distinct(ProfileOperations.All.Select(o => (o.Id, o.Version)));
        foreach (var profile in ProfileCatalog.All)
        {
            var bytes = ProfileCatalog.Source(profile.Id);
            var parsed = ProfileReader.Parse(bytes);
            Assert.Equal(profile.Pin, parsed.Pin);
            Assert.Equal(profile.Id == "carbonio", parsed.IsStrict);
            bytes[0] = 0;
            Assert.NotEqual(0, ProfileCatalog.Source(profile.Id)[0]);
        }
    }

    [Fact]
    public void Nextcloud_requires_a_pin_and_treats_the_config_tree_as_a_directory()
    {
        var profile = ProfileCatalog.Find("nextcloud");
        Assert.NotNull(profile);
        Assert.Equal("Nextcloud", profile.Name);
        Assert.Equal(1, profile.Revision);
        Assert.False(ProfileCatalog.Matches(profile.Id, null));
        Assert.True(ProfileCatalog.Matches(profile.Id, profile.Pin));
        Assert.Equal(ProfileStep.NextcloudConfig, ProfileOperations.Resolve("nextcloud.config", 1));
        Assert.Equal(ProfileStep.NextcloudConfig, profile.Discovery);
        Assert.Equal(ProfileStep.LogicalCapture, profile.Capture);
        Assert.Null(profile.Config);
        Assert.Empty(profile.Includes);
        Assert.True(profile.FileRole("version"));
        Assert.False(profile.FileRole("config"));
        Assert.False(profile.FileRole("data"));
        Assert.NotEmpty(profile.RestoreRu);
        Assert.NotEmpty(profile.RestoreEn);
    }

    [Fact]
    public void Nextcloud_cannot_be_aliased_redefined_or_extended_with_parameters_or_paths()
    {
        Check((doc, _) => doc["id"] = "cloud-copy");
        Check((_, steps) => steps[0]!["op"] = "wordpress.config");
        Check((_, steps) => steps[0]!["version"] = 2);
        Check((_, steps) => steps[0]!["path"] = "other/config.php");
        Check((_, steps) => steps[1]!["destination"] = "other");
        Check((_, steps) => steps[1]!["op"] = "capture.lvm");
        Check((_, steps) => steps[1]!["version"] = 2);
        foreach (string op in new[] { "include.file", "include.directory" })
        {
            Check((_, steps) => steps.Insert(1, new JsonObject { ["op"] = op, ["version"] = 1, ["path"] = "extra" }));
        }

        static void Check(Action<JsonNode, JsonArray> mutate)
        {
            var doc = JsonNode.Parse(ProfileCatalog.Source("nextcloud"))!;
            mutate(doc, doc["operations"]!.AsArray());
            Reject(doc);
        }
    }

    [Fact]
    public void Creating_a_description_is_separate_from_enabling_it()
    {
        var bytes = Encoding.UTF8.GetBytes(Example());
        var profile = ProfileReader.Parse(bytes);
        Assert.Equal("office-example", profile.Id);
        Assert.Equal(ProfileStep.JsonDatabase, profile.Discovery);
        Assert.Equal("config/service.json", profile.Config!.Path);
        Assert.Equal(2, profile.Includes.Count);
        Assert.False(profile.Includes[0].IsFile);
        Assert.True(profile.Includes[1].IsFile);
        Assert.NotEmpty(profile.RestoreRu);
        Assert.NotEmpty(profile.RestoreEn);
        Assert.NotEqual(profile.Pin, ProfileReader.Parse([.. bytes, 32]).Pin);
        Assert.Null(ProfileCatalog.Find(profile.Id));
        // The CLI can pass a syntactically valid ID to the agent but cannot activate a file.
        Assert.NotNull(Commands.ParseApplication(["plan", "--profile", profile.Id, "--root", "/srv/site",
            "--name", "App", "--from", "base"], out _));
        Assert.Null(ProfileCatalog.Resolve(profile.Id));
        Assert.False(ProfileCatalog.Matches(profile.Id, profile.Pin));
    }

    [Theory]
    [InlineData("../private")]
    [InlineData("data/..")]
    [InlineData("./data")]
    [InlineData("data//user")]
    [InlineData("/etc")]
    [InlineData("config/service.json")]
    [InlineData("office.ini")]
    [InlineData("folder/*")]
    [InlineData("$HOME")]
    [InlineData("dir\\subdir")]
    [InlineData("dir%2fother")]
    [InlineData("test\u202e")]
    public void Include_paths_are_relative_literals_and_cannot_repeat(string path)
    {
        var root = JsonNode.Parse(Example())!;
        root["operations"]![1]!["path"] = path;
        Assert.Throws<ProfileException>(() => ProfileReader.Parse(Encoding.UTF8.GetBytes(root.ToJsonString())));
    }

    [Theory]
    [InlineData("\"schema\": 1", "\"schema\": 2")]
    [InlineData("\"revision\": 1", "\"revision\": 0")]
    [InlineData("\"revision\": 1", "\"revision\": 1.5")]
    [InlineData("\"revision\": 1", "\"revision\": \"1\"")]
    [InlineData("\"revision\": 1", "\"revision\": 1, \"revis\\u0069on\": 2")]
    [InlineData("\"revision\": 1", "\"revision\": 1, \"url\": \"secret\"")]
    [InlineData("\"schema\": 1", "\"schema\": 1, \"remote\": true")]
    [InlineData("office-example", "Office")]
    [InlineData("office-example", "invalid/id")]
    [InlineData("office-example", "-flag")]
    [InlineData("office-example", "bad--id")]
    [InlineData("\"en\":", "\"ignored\":")]
    [InlineData("\"name\": \"dbname\"", "\"name\": \"dbhost\"")]
    [InlineData("\"name\": \"dbname\"", "\"name\": \"DBHOST\"")]
    [InlineData("\"name\": \"dbname\"", "\"name\": \"db_password\"")]
    [InlineData("\"name\": \"dbname\"", "\"name\": \"dbname\", \"sql\": \"secret\"")]
    [InlineData("database.json", "shell")]
    [InlineData("include.directory", "database.json")]
    [InlineData("include.directory", "capture.logical")]
    [InlineData("\"version\": 1", "\"version\": 2")]
    [InlineData("\"version\": 1", "\"version\": 1, \"exec\": \"secret\"")]
    [InlineData("capture.logical", "capture.lvm")]
    [InlineData("capture.logical", "dovecot.config")]
    [InlineData("\"path\": \"documents\"", "\"path\": \"documents\", \"path\": \"private\"")]
    public void A_malformed_or_incompatible_recipe_cannot_compile(string before, string after)
    {
        string example = Example();
        Assert.Contains(before, example, StringComparison.Ordinal);
        string changed = example.Replace(before, after, StringComparison.Ordinal);
        var error = Assert.Throws<ProfileException>(() => ProfileReader.Parse(Encoding.UTF8.GetBytes(changed)));
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Incomplete_extra_or_incompatible_steps_do_not_degrade_to_a_weaker_capture()
    {
        var doc = JsonNode.Parse(ProfileCatalog.Source("carbonio"))!;
        var steps = doc["operations"]!.AsArray();
        steps[1]!["op"] = "capture.logical";
        Reject(doc);
        steps[1]!["op"] = "capture.lvm";
        steps.Insert(1, JsonNode.Parse("""{"op":"include.file","version":1,"path":"extra"}"""));
        Reject(doc);
        steps.Clear();
        Reject(doc);
        doc = JsonNode.Parse(Example())!;
        steps = doc["operations"]!.AsArray();
        steps.RemoveAt(1);
        steps.RemoveAt(1);
        Reject(doc);
        for (int i = 0; i < 16; ++i)
        {
            steps.Insert(1, new JsonObject { ["op"] = "include.file", ["version"] = 1, ["path"] = $"item{i}" });
        }
        Reject(doc);
    }

    private static void Reject(JsonNode doc) =>
        Assert.Throws<ProfileException>(() => ProfileReader.Parse(Encoding.UTF8.GetBytes(doc.ToJsonString())));

    [Theory]
    [InlineData("wordpress", "--wordpress /srv/site", "--profile wordpress --root /srv/site")]
    [InlineData("dovecot", "--dovecot /etc/dovecot", "--root /etc/dovecot --profile dovecot")]
    [InlineData("carbonio", "--carbonio", "--profile carbonio")]
    public void A_profile_selection_preserves_the_original_request(string id, string previous, string current)
    {
        var old = Commands.ParseApplication(("plan --name Mail --from source " + previous).Split(' '), out _);
        var request = Commands.ParseApplication(("plan --name Mail --from source " + current).Split(' '), out _);
        Assert.NotNull(request);
        Assert.Equal(id, request.Kind);
        Assert.Equal(old, request);
    }
}
