using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class DiscoveryServiceTests(ServiceFixture service)
{
    private Task<AnalysisReport> Query(AnalysisRequest request) =>
        service.RequestAsync(AnalysisRequest.Method, request, AnalysisJson.Default.AnalysisRequest, AnalysisJson.Default.AnalysisReport);

    [Fact]
    public async Task Discovery_requires_a_local_administrator_and_rejects_an_unbounded_root()
    {
        var request = new AnalysisRequest([]) { Discover = [TestPlace.NewFolder("discover-empty")] };
        if (!service.Hello.IsAdmin)
        {
            var denied = await Assert.ThrowsAsync<ServiceRequestException>(() => Query(request));
            Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            return;
        }

        var invalid = await Assert.ThrowsAsync<ServiceRequestException>(() => Query(request with { Discover = ["/"] }));
        Assert.Equal(PipeProtocol.Errors.Invalid, invalid.Code);
        var report = await Query(request);
        Assert.Empty(report.Applications!.Plans);
        Assert.False(report.Applications.Incomplete);
        Assert.False(report.DatabaseConnectionAttempted);
    }

    [Fact]
    public async Task Two_instances_with_the_same_database_name_can_only_use_the_saved_endpoint_on_explicit_check()
    {
        Assert.SkipUnless(service.Hello.IsAdmin, "Saving the fixture and inspecting local applications requires an administrator.");
        string parent = TestPlace.NewFolder("discover");
        string first = Site(parent, "team", "127.0.0.1:3306");
        string other = Site(parent, "archive", "127.0.0.2:3412");
        string bin = TestPlace.NewFolder("discover-tools");
        string target = TestPlace.NewFolder("discover-target");
        string calls = Path.Combine(bin, "calls");
        // A synthetic client never opens a socket. Record one marker per invocation, never its arguments or password.
        Install("mariadb", """
            for arg do
                case "$arg" in
                    --host=*) host=$arg ;;
                    --port=*) port=$arg ;;
                    --user=*) user=$arg ;;
                esac
            done
            test "$host" = --host=127.0.0.1 && test "$port" = --port=3306 &&
                test "$user" = --user=saved-reader && test "$MYSQL_PWD" = saved-fixture-password || exit 1
            printf '11.4-MariaDB\tNULL\t3306\t0\ncloud\nunrelated-catalog-entry\n'
            """);
        Install("mariadb-dump", "exit 1");
        var account = await service.RequestAsync(PipeProtocol.Methods.CredentialSave,
            new CredentialInput { Credential = new() { Kind = CredentialKinds.Db, User = "saved-reader" }, Password = "saved-fixture-password" },
            IpcJsonContext.Default.CredentialInput, IpcJsonContext.Default.CredentialSaveResult);
        var task = await service.SaveAsync(new TaskDefinition
        {
            Name = "Discovery template", Enabled = false,
            DbServers = [new() { Engine = DbEngines.MariaDb, Host = "127.0.0.1", Port = 3306, BinDir = bin,
                CredentialId = account.Credential.Id, AllDatabases = false, Include = ["cloud"] }],
            Destinations = [new() { Path = target }],
        });
        var before = await service.SnapshotAsync();
        var request = new AnalysisRequest([]) { Discover = [parent], TaskId = task.Id, Revision = task.Revision };
        var passive = await Query(request);
        Check(passive, active: false);
        if (TestPlace.Installed)
        {
            var result = Tool.Run("/usr/local/bin/custos", ["analyze", "--discover", parent, "--task", task.Id, "--json"],
                out string output, TimeSpan.FromSeconds(60));
            Assert.True(result.ExitCode == 0, result.Output);
            Redacted(result.Output);
            Check(JsonSerializer.Deserialize(output, AnalysisJson.Default.AnalysisReport)!, active: false);
        }
        Assert.False(File.Exists(calls));
        var active = await Query(request with { CheckDatabases = true });
        Check(active, active: true);
        Assert.Equal("mariadb", Assert.Single(File.ReadAllLines(calls)));
        var after = await service.SnapshotAsync();
        Assert.Equal(before.ConfigRevision, after.ConfigRevision);
        Assert.Equal(before.Tasks.Select(t => (t.Id, t.Revision)), after.Tasks.Select(t => (t.Id, t.Revision)));
        Assert.Equal(before.States.Select(t => t.LastRun?.RunId), after.States.Select(t => t.LastRun?.RunId));
        Assert.Equal(before.Queue.Select(q => q.TaskId), after.Queue.Select(q => q.TaskId));
        Assert.Equal(before.Current?.RunId, after.Current?.RunId);
        Assert.Empty(Directory.GetFileSystemEntries(target));
        Assert.False(File.Exists(Path.Combine(parent, "executed")));

        void Check(AnalysisReport report, bool active)
        {
            Assert.Equal(active, report.DatabaseConnectionAttempted);
            Assert.False(report.SnapshotCreated);
            Assert.Equal(task.Revision, report.Databases.TaskRevision);
            Assert.Equal(active ? "verified" : "not_checked", Assert.Single(report.Databases.Sources!).Readiness.Connection);
            var review = Assert.IsType<ApplicationReview>(report.Applications);
            Assert.False(review.Incomplete);
            Assert.Equal(2, review.Plans.Length);
            var matched = Assert.Single(review.Plans, p => p.Kind == "nextcloud" && p.Root == first);
            Assert.Contains("config/config.php", matched.Evidence!);
            Assert.Equal("cloud", matched.Database?.Name);
            Assert.Equal("configured", matched.Binding?.Endpoint);
            Assert.Equal(1, matched.Binding?.Source);
            Assert.Equal("selected", matched.Binding?.Selection);
            Assert.Equal(active ? "visible" : "not_checked", matched.Binding?.Visibility);
            var unmatched = Assert.Single(review.Plans, p => p.Kind == "nextcloud" && p.Root == other);
            Assert.Equal("cloud", unmatched.Database?.Name);
            Assert.Equal("no_match", unmatched.Binding?.Endpoint);
            Assert.Null(unmatched.Binding?.Source);
            Assert.Equal("not_checked", unmatched.Binding?.Visibility);
            Redacted(JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport));
        }

        void Redacted(string output)
        {
            foreach (string value in new[] { "saved-reader", "saved-fixture-password", "site-login", "site-password",
                "site-secret", "unrelated-catalog-entry", account.Credential.Id, target })
            {
                Assert.DoesNotContain(value, output, StringComparison.Ordinal);
            }
        }

        void Install(string name, string command)
        {
            string path = Path.Combine(bin, name);
            File.WriteAllText(path, $"#!/bin/sh\necho {name} >> '{calls}'\n{command}\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }

    private static string Site(string parent, string name, string endpoint)
    {
        string site = Path.Combine(parent, name);
        foreach (string folder in new[] { "config", "data", "themes", "apps", "custom_apps" })
        {
            Directory.CreateDirectory(Path.Combine(site, folder));
        }
        File.WriteAllText(Path.Combine(site, "data", ".ncdata"), "# Nextcloud data directory\n");
        File.WriteAllText(Path.Combine(site, "occ"), $"<?php file_put_contents('{parent}/executed', 'never');");
        File.WriteAllText(Path.Combine(site, "version.php"), "<?php $OC_VersionCanBeUpgradedFrom = array ('nextcloud' => array ());");
        File.WriteAllText(Path.Combine(site, "config", "config.php"), $$"""
            <?php
            $CONFIG = array (
              'installed' => true,
              'maintenance' => true,
              'datadirectory' => '{{site}}/data',
              'dbtype' => 'mysql',
              'dbhost' => '{{endpoint}}',
              'dbport' => '',
              'dbname' => 'cloud',
              'dbuser' => 'site-login',
              'dbpassword' => 'site-password',
              'secret' => 'site-secret',
            );
            """);
        return site;
    }
}
