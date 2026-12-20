using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;

namespace Custos.Linux.Tests;

public sealed class DatabaseConfigTests
{
    internal const string Ini = "[database]\nDB_TYPE=mysql\nHOST=127.0.0.1:14306\nNAME=custoslab\nPASSWD=private-marker\n";
    internal const string Dotenv = "DB_CONNECTION=mysql\nDB_HOST=127.0.0.1\nDB_PORT=14306\nDB_DATABASE=custoslab\nAPP_KEY=private-marker\nSTORAGE_TYPE=local\n";
    internal static string GitPaths(string root) =>
        $"[server]\nAPP_DATA_PATH={root}/data\n[repository]\nROOT={root}/data/repositories\n";
    internal const string Yaml = "db:\n  type: mariadb\n  host: 127.0.0.1\n  port: 14306\n  db: custoslab\n  pass: private-marker\n";
    internal const string Nested = """{"database":{"client":"mysql","connection":{"host":"127.0.0.1","port":14306,"database":"custoslab","password":"private-marker"}}}""";

    internal static byte[] Source(string name)
    {
        using var stream = typeof(DatabaseConfigTests).Assembly.GetManifestResourceStream("Examples." + name + ".json")!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static AppDatabase? Read(string id, string text, out bool unrelated)
    {
        var profile = ProfileReader.Parse(Source(id));
        return DatabaseConfig.Parse(profile.Discovery, text, profile.Config!.Keys, out unrelated);
    }

    [Theory]
    [InlineData("bookstack", Dotenv + "DESTINATION=/ignore\n")]
    [InlineData("snipeit", Dotenv)]
    [InlineData("gitea", Ini + "[backup]\ndestination=/ignore\n")]
    [InlineData("grafana", "[database]\ntype=mysql\nhost=127.0.0.1:14306\nname=custoslab\n")]
    [InlineData("wikijs", Yaml + "destination: /ignore\n")]
    [InlineData("ghost", Nested)]
    public void The_same_identity_is_read_from_separately_signed_profiles(string id, string text)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] source = Source(id);
        var profile = SignedProfile.Verify(SignedProfileTests.Sign(key, source)).Profile;
        Assert.Equal(id, profile.Id);
        Assert.True(profile.FileRole("config"));
        Assert.False(profile.FileRole("profile_directory"));
        Assert.Null(ProfileCatalog.Find(id));
        Assert.Equal(new AppDatabase("mysql", "127.0.0.1", 14306, "custoslab"), Read(id, text, out bool unrelated));
        Assert.False(unrelated);

        foreach (var item in new[] { "destination", "destinations", "command", "url", "credentials" })
        {
            var json = JsonNode.Parse(source)!;
            json["operations"]![0]![item] = "/private-marker";
            var ex = Assert.Throws<ProfileException>(() => SignedProfile.Verify(SignedProfileTests.Sign(key, JsonSerializer.SerializeToUtf8Bytes(json))));
            Assert.DoesNotContain("private-marker", ex.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("db.host")]
    [InlineData("database..db")]
    [InlineData("a.b.c.d.e.f.db")]
    [InlineData("a.0.name")]
    [InlineData("a[].name")]
    [InlineData("$.db")]
    [InlineData("database.connection.host")]
    [InlineData("database.connection.host.name")]
    [InlineData("app.key")]
    [InlineData("app.secret.name")]
    [InlineData("password.name")]
    [InlineData("APP_KEY")]
    [InlineData("destination")]
    public void Selectors_cannot_use_expressions_credentials_or_overlap(string field)
    {
        var doc = JsonNode.Parse(Source("ghost"))!;
        doc["operations"]![0]!["keys"]!["name"] = field;
        Assert.Throws<ProfileException>(() => ProfileReader.Parse(Encoding.UTF8.GetBytes(doc.ToJsonString())));
    }

    [Theory]
    [InlineData("gitea", Ini, "127.0.0.1:14306", "localhost:14306")]
    [InlineData("gitea", Ini, "127.0.0.1:14306", "127.0.0.1")]
    [InlineData("gitea", Ini, "127.0.0.1:14306", "::1")]
    [InlineData("gitea", Ini, "14306", "14306\nPORT=14307")]
    [InlineData("gitea", Ini, "14306", "014306")]
    [InlineData("bookstack", Dotenv, "14306", "65536")]
    [InlineData("bookstack", Dotenv, "14306", "14306\nDATABASEURL=override")]
    [InlineData("wikijs", Yaml, "14306", "14306\n  connectionURI: 'other'")]
    [InlineData("gitea", Ini, "14306", "14306\ndbURL=override")]
    [InlineData("bookstack", Dotenv, "127.0.0.1", "127.0.0.1:14307")]
    [InlineData("bookstack", Dotenv, "custoslab", "NULL")]
    [InlineData("bookstack", Dotenv, "DB_HOST", "db_host")]
    [InlineData("wikijs", Yaml, "custoslab", "42")]
    [InlineData("wikijs", Yaml, "custoslab", "false")]
    [InlineData("wikijs", Yaml, "14306", "true")]
    [InlineData("wikijs", Yaml, "14306", "0")]
    [InlineData("wikijs", Yaml, "14306", "14306\n  socket: /tmp/other")]
    [InlineData("ghost", Nested, "14306", "14306,\"url\":\"other\"")]
    [InlineData("ghost", Nested, "14306", "14e3")]
    [InlineData("ghost", Nested, "14306", "14306.0")]
    [InlineData("ghost", Nested, "14306", "[14306]")]
    [InlineData("ghost", Nested, "14306", "14306,\"Port\":3306")]
    [InlineData("ghost", Nested, "14306", "14306,\"socketPath\":\"/tmp/socket\"")]
    [InlineData("ghost", Nested, "14306", "14306,\"host\":\"other\"")]
    [InlineData("ghost", Nested, "14306", "14306,\"ho\\u0073t\":\"other\"")]
    [InlineData("ghost", Nested, "\"custoslab\"", "true")]
    [InlineData("ghost", Nested, "connection", "Connection")]
    [InlineData("ghost", Nested, "connection", "connection.host")]
    [InlineData("ghost", Nested, "127.0.0.1", "\u0024{DB_HOST}")]
    public void Partial_and_ambiguous_values_cannot_silently_change_the_endpoint(string id, string valid, string from, string to)
    {
        Assert.Null(Read(id, valid.Replace(from, to, StringComparison.Ordinal), out bool unrelated));
        Assert.False(unrelated);
    }

    [Theory]
    [InlineData("dbURL")]
    [InlineData("db_url")]
    [InlineData("databaseURL")]
    [InlineData("connectionString")]
    public void A_connection_override_prevents_accepting_an_otherwise_complete_mapping(string alias)
    {
        const string input = """
            {"production":{"db":{"dialect":"mariadb","host":"127.0.0.1","port":14306,"database":"custoslab"}}}
            """;
        Assert.Equal(new AppDatabase("mysql", "127.0.0.1", 14306, "custoslab"), Read("hedgedoc", input, out _));
        var json = JsonNode.Parse(input)!;
        json["production"]![alias] = "mysql://other.invalid:3306/other";
        Assert.Null(Read("hedgedoc", json.ToJsonString(), out bool unrelated));
        Assert.False(unrelated);
    }

    [Theory]
    [InlineData("../storage")]
    [InlineData("/tmp")]
    [InlineData("storage/../other")]
    [InlineData("storage-sibling")]
    [InlineData("other")]
    [InlineData(".env")]
    public void A_marker_cannot_grant_access_to_an_extra_source(string path)
    {
        var doc = JsonNode.Parse(Source("bookstack"))!;
        doc["operations"]![1]!["path"] = path;
        Assert.Throws<ProfileException>(() => ProfileReader.Parse(JsonSerializer.SerializeToUtf8Bytes(doc)));
    }

    [Fact]
    public void Marker_is_bounded_and_required_again_when_planning()
    {
        var doc = JsonNode.Parse(Source("bookstack"))!;
        var steps = doc["operations"]!.AsArray();
        steps.Insert(2, steps[1]!.DeepClone());
        Assert.Throws<ProfileException>(() => ProfileReader.Parse(JsonSerializer.SerializeToUtf8Bytes(doc)));
        steps.RemoveAt(1);
        var marker = steps[1]!;
        steps.RemoveAt(1);
        steps.Insert(2, marker);
        Assert.Throws<ProfileException>(() => ProfileReader.Parse(JsonSerializer.SerializeToUtf8Bytes(doc)));

        var profile = ProfileReader.Parse(Source("bookstack"));
        string root = TestPlace.NewFolder("marker");
        File.WriteAllText(Path.Combine(root, ".env"), Dotenv);
        Directory.CreateDirectory(Path.Combine(root, "public"));
        Directory.CreateDirectory(Path.Combine(root, "storage"));
        AppDefinition Read() => ProfileDiscovery.Read(profile, root, new AppFiles(root, TestContext.Current.CancellationToken));
        Assert.Throws<ApplicationPlanException>(Read);
        var path = Path.Combine(root, "storage/uploads/files");
        Directory.CreateDirectory(path);
        var app = Read();
        Assert.Equal(3, app.Paths.Length);
        Assert.DoesNotContain(app.Paths, p => p.Path == path);
        Directory.Delete(path);
        Assert.Throws<ApplicationPlanException>(Read);
    }

    [Fact]
    public void Literal_adapter_and_numeric_port_are_selected_only_from_the_named_environment()
    {
        var doc = JsonNode.Parse(Source("wikijs"))!;
        doc["operations"]![0]!["keys"] = new JsonObject
        {
            ["engine"] = "production.adapter", ["host"] = "production.host",
            ["port"] = "production.port", ["name"] = "production.database",
        };
        var profile = ProfileReader.Parse(JsonSerializer.SerializeToUtf8Bytes(doc));
        const string input = """
            development:
              database: other
            production:
              adapter: mysql2
              database: archive
              host: db.example.org
              port: 3307
            """;
        Assert.Equal(new AppDatabase("mysql", "db.example.org", 3307, "archive"),
            DatabaseConfig.Parse(profile.Discovery, input, profile.Config!.Keys, out _));
    }

    [Fact]
    public void V1_stays_flat_and_port_is_required_except_for_explicit_ini_pairs()
    {
        foreach (string id in new[] { "bookstack", "ghost", "wikijs" })
        {
            var doc = JsonNode.Parse(Source(id))!;
            doc["operations"]![0]!["keys"]!.AsObject().Remove("port");
            Assert.Throws<ProfileException>(() => ProfileReader.Parse(JsonSerializer.SerializeToUtf8Bytes(doc)));
        }
        var flat = JsonNode.Parse(Source("ghost"))!;
        flat["operations"]![0]!["version"] = 1;
        Assert.Throws<ProfileException>(() => ProfileReader.Parse(JsonSerializer.SerializeToUtf8Bytes(flat)));
        Assert.Equal(new AppDatabase("postgresql", "::1", 5433, "custoslab"),
            Read("gitea", Ini.Replace("mysql", "postgres", StringComparison.Ordinal)
                .Replace("127.0.0.1:14306", "[::1]:5433", StringComparison.Ordinal), out _));
    }

    [Theory]
    [InlineData("bookstack", "APP=another")]
    [InlineData("gitea", "[other]\nname=site")]
    [InlineData("ghost", """{"other":{"client":"mysql"}}""")]
    [InlineData("wikijs", "other:\n  host: test\n")]
    public void Only_unrelated_valid_files_without_any_evidence_allow_continued_search(string id, string text)
    {
        Assert.Null(Read(id, text, out bool unrelated));
        Assert.True(unrelated);
        foreach (string invalid in new[] { "", "{", new string('x', 262145) })
        {
            Assert.Null(Read(id, invalid, out bool missing));
            Assert.False(missing);
        }
    }
}
