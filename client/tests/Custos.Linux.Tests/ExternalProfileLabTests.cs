using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

// A single unmodified agent for separately installed applications across all supported formats.
// Only the lab knows the expected source lists, independently of the files it signs.
public sealed class ExternalProfileLabTests
{
    private const string Root = "/work/site";
    private const string Database = "custoslab";

    [Fact]
    public async Task Transfer_an_application_between_clean_servers()
    {
        string? kind = Environment.GetEnvironmentVariable("CUSTOS_EXTERNAL_LAB");
        Assert.SkipWhen(string.IsNullOrEmpty(kind), "Run tools/profile-lab/run.sh in a disposable Docker environment.");
        Assert.False(TestPlace.IsRoot || TestPlace.Installed);
        Assert.Null(ProfileCatalog.Resolve(kind));
        string? phase = Environment.GetEnvironmentVariable("CUSTOS_EXTERNAL_PHASE");
        Assert.True(phase is "backup" or "restore");
        // Both Ghost fixtures declare the mysql driver. The lab selects the actual dump provider.
        string provider = Environment.GetEnvironmentVariable("LAB_ENGINE") switch
        {
            "mysql" => DbEngines.MariaDb,
            "mysql8" when kind == "ghost" => DbEngines.MySql,
            "postgres" => DbEngines.PostgreSql,
            _ => throw new InvalidOperationException("Unsupported lab database engine."),
        };
        (string marker, string[] paths) = kind switch
        {
            "directus" or "hedgedoc" => ("config.json", new[] { "config.json", "uploads" }),
            "erpnext" => ("site_config.json", new[] { "site_config.json", "private", "public" }),
            "classicpress" => ("wp-config.php", new[] { "site" }),
            "gitea" => ("app.ini", new[] { "app.ini", "data" }),
            "grafana" => ("grafana.ini", new[] { "grafana.ini", "data" }),
            "bookstack" or "snipeit" => (".env", new[] { ".env", "public", "storage" }),
            "ghost" => ("config.production.json", new[] { "config.production.json", "content" }),
            "wikijs" => ("config.yml", new[] { "config.yml", "content" }),
            "redmine" => ("database.yml", new[] { "database.yml", "files" }),
            "firefly" or "invoice" => (".env", new[] { ".env", "storage" }),
            "kuma" => ("db-config.json", new[] { "db-config.json", "upload" }),
            _ => throw new InvalidOperationException(),
        };
        bool site = kind == "classicpress";
        var token = TestContext.Current.CancellationToken;
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var platform = new LinuxBackupPlatform(config, new ShadowCopies(DataFolders.PendingShadowsFile));
        if (phase == "restore")
        {
            Assert.False(File.Exists("/profile.json"));
            Assert.Empty(config.GetCredentials());
            Assert.Empty(Directory.GetFileSystemEntries(Root));
            string target = Directory.CreateDirectory("/work/recovery").FullName;
            var header = ApplicationRestoreLabTests.RestoreInto(kind, Database, target, "/work", platform, token);
            string users = $"db/{provider}/_users.sql";
            Assert.All(header.Databases, dump =>
            {
                Assert.Equal(provider, dump.Engine);
                Assert.Equal(dump.IsUsers ? users : $"db/{provider}/{Database}.sql", dump.File);
            });
            foreach (string path in paths)
            {
                string to = Path.Combine(site ? "/work" : Root, path);
                if (path == marker) File.Move(Path.Combine(target, path), to);
                else
                {
                    if (site) Directory.Delete(Root); // empty mount-local placeholder, never recursive
                    Directory.Move(Path.Combine(target, path), to);
                }
            }
            // The common DB engine also produces server-wide grants and instructions.
            // Never hand them to the application or import them into the replacement instance.
            string[] ancillary = [Path.Combine(target, "db/README.txt"), Path.Combine(target, users)];
            Assert.Equal(ancillary.Order(StringComparer.Ordinal),
                Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
            foreach (string file in ancillary) File.Delete(file);
            Assert.Null(ProfileCatalog.Resolve(kind));
        }
        else
        {
            var account = await ApplicationRestoreLabTests.SaveDatabaseAccount(config);
            byte[] source = File.ReadAllBytes("/profile.json");
            var parsed = ProfileReader.Parse(source);
            Assert.Equal(kind, parsed.Id);
            await ApplicationRestoreLabTests.InstallProfile(kind, source);
            var expected = paths.Select(path => Path.Combine(site ? "/work" : Root, path)).ToArray();
            bool postgres = provider == DbEngines.PostgreSql;
            var endpoint = new AppDatabase(postgres ? "postgresql" : "mysql", "127.0.0.1", postgres ? 15432 : 14306, Database);
            await Discover(kind, parsed, site, expected, endpoint);
            var template = new TaskDefinition
            {
                Name = "Restricted", Enabled = true,
                DbServers = [new TaskDatabaseServer
                {
                    Engine = provider, Host = endpoint.Host, Port = endpoint.Port,
                    BinDir = postgres ? "/usr/lib/postgresql/15/bin" : "/usr/bin",
                    CredentialId = account.Id, AllDatabases = false, Include = [Database],
                }],
                Destinations = [new() { Path = Directory.CreateDirectory($"/sets/{kind}").FullName },
                    new() { Path = TestPlace.NewFolder("second") }],
            };

            // Imperfect templates and incomplete installations must fail before any write.
            PreparedApplication Plan() => ApplicationPlanner.Build(kind, Root, template, platform, config.GetCredential, token);
            var server = Assert.Single(template.DbServers);
            server.Include = ["other"];
            Assert.Throws<ApplicationPlanException>(() => Plan());
            server.Include = [Database];
            if (!site)
            {
                string folder = expected[^1];
                Directory.Move(folder, folder + ".absent");
                try
                {
                    Assert.Throws<ApplicationPlanException>(() => Plan());
                }
                finally
                {
                    Directory.Move(folder + ".absent", folder);
                }
            }
            Assert.All(template.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
            if (parsed.Config?.Storage is not null)
            {
                ApplicationRestoreLabTests.ChangeConfigWhileCopying(Plan(), kind, Path.Combine(Root, marker), platform, token);
            }
            await ApplicationRestoreLabTests.BackupViaAgent(template, kind, Root, marker, expected);
        }
        File.WriteAllText($"/tmp/{phase}.passed", kind);
    }

    private static async Task Discover(string kind, ApplicationProfile profile, bool site, string[] expected, AppDatabase endpoint)
    {
        await using var agent = new ServiceFixture();
        await agent.InitializeAsync();
        // A different product’s valid configuration in the parent must not shadow the child.
        if (!site)
        {
            string marker = Path.Combine("/work", profile.Config!.Path);
            File.WriteAllText(marker, profile.Discovery switch
            {
                ProfileStep.IniDatabase => "[appearance]\ntheme = green\n",
                ProfileStep.EnvDatabase => "APP_THEME=green\n",
                ProfileStep.YamlDatabase => "theme: green\ncache: true\n",
                _ => """{"theme":"green","cache":true}""",
            });
        }
        var report = await agent.RequestAsync(AnalysisRequest.Method, new AnalysisRequest([]) { Discover = ["/work"] },
            AnalysisJson.Default.AnalysisRequest, AnalysisJson.Default.AnalysisReport);
        Assert.False(report.DatabaseConnectionAttempted || report.SnapshotCreated);
        var review = Assert.IsType<ApplicationReview>(report.Applications);
        Assert.False(review.Incomplete);
        var plan = Assert.Single(review.Plans, p => p.Kind == kind);
        Assert.Equal(Root, plan.Root);
        Assert.Equal(endpoint, plan.Database);
        Assert.Equal(profile.Digest, plan.Installed?.Sha256);
        Assert.Equal(ProfileCatalog.Resolve(kind)!.Pin, plan.Installed);
        Assert.DoesNotContain("Lab-Db-1-local", JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport),
            StringComparison.Ordinal);
        if (site)
        {
            Assert.Equal(2, review.Plans.Length);
            Assert.Contains(review.Plans, p => p.Kind == "wordpress");
            Assert.All(review.Plans, p =>
            {
                Assert.Equal("blocked", p.State);
                Assert.Contains("discovery_ambiguous", p.Issues);
            });
        }
        else
        {
            Assert.Single(review.Plans);
            Assert.Equal("review", plan.State);
            Assert.Equal(expected.Order(StringComparer.Ordinal), plan.Paths.Select(p => p.Path).Order(StringComparer.Ordinal));
        }
    }
}
