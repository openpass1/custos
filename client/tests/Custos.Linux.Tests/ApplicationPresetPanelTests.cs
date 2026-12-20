using System.Globalization;
using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Linux.Analysis;
using Custos.Service;
using Custos.Service.Agent;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

public sealed class ApplicationPresetPanelTests
{
    [Fact]
    public async Task Signed_first_application_uses_only_the_enrolled_preset_and_stops_after_local_revocation()
    {
        string? mode = Environment.GetEnvironmentVariable("CUSTOS_PANEL_PRESET_LAB");
        Assert.SkipUnless(mode is "1" or "mariadb", "Requires its own service data directory.");
        Assert.False(TestPlace.Installed);
        var token = TestContext.Current.CancellationToken;
        string root, search, mail;
        ApplicationPresetSpec source;
        if (mode == "mariadb")
        {
            // The offline transfer worker seeds the actual WordPress site and both SQL databases.
            Assert.False(TestPlace.IsRoot);
            root = search = "/tmp/fixture/site";
            mail = "/tmp/fixture/config";
            source = new("Shop", DbEngines.MariaDb, "127.0.0.1", 14306, "shop",
                [TestPlace.NewFolder("first"), TestPlace.NewFolder("second")], BinDir: "/usr/bin");
        }
        else
        {
            var site = new ApplicationLab();
            root = site.Site;
            search = site.Sites;
            mail = site.Mail;
            File.WriteAllText(Path.Combine(root, "wp-config.php"),
                "<?php define('DB_HOST','127.0.0.1:3411'); define('DB_NAME','shop'); define('DB_PASSWORD','wp-secret');");
            Directory.Delete(Path.Combine(root, "media"));
            Directory.CreateDirectory(Path.Combine(root, "wp-content", "uploads"));
            source = ApplicationPresetTests.Spec();
        }
        var server = new FakeMonitorServer { Status = "approved" };
        var panel = new WorkspaceLabPanel(server, "application", token);
        using var agent = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance)
        {
            TestMonitorClient = new MonitorClient(server),
        };
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(token);
            var settings = agent.GetSnapshot().Settings;
            settings.CheckUpdates = false;
            settings.AllowRemoteEdit = true;
            agent.SaveSettings(settings, "lab", isAdmin: true);
            var account = agent.SaveCredential(new()
            {
                Credential = new() { Kind = CredentialKinds.Db, User = "copier" }, Password = "backup-fixture",
            });
            var spec = source with { AccountId = account.Id };
            var registered = await agent.ApplicationPresetAsync(new("add") { Spec = spec }, token);
            Assert.True(registered.Ok, registered.Code);
            var preset = Assert.Single(registered.Presets);
            var other = Assert.Single((await agent.ApplicationPresetAsync(new("add") { Spec = spec with { Name = "Private" } }, token)).Presets);
            var local = new ApplicationRequest("plan", preset.Id, preset.Revision)
            {
                Preset = true, Kind = "wordpress", Root = root, Name = "CLI preview",
            };
            var preview = await agent.ApplicationAsync(local, "lab", token);
            Assert.Equal(spec.Folders, preview.Task!.Destinations.Select(d => d.Path));
            Assert.Equal("shop", Assert.Single(preview.Task.DbServers).Include.Single());
            Assert.Empty(agent.GetSnapshot().Tasks);
            Assert.Throws<AgentRequestException>(() => agent.ConnectServer(FakeMonitorServer.Url, server.Code, "lab",
                [spec.Folders[0]], workspaceApplications: [preset.Id], applicationRoots: [search]));
            agent.ConnectServer(FakeMonitorServer.Url, server.Code, "lab", [.. spec.Folders],
                workspaceApplications: [preset.Name], applicationRoots: [search]);
            await panel.WaitForGrantAsync();
            var discovery = await panel.ApplicationAsync(new() { Action = "discover" });
            Assert.Equal(preset, Assert.Single(discovery.Discovery!.Templates));
            Assert.Empty(discovery.Discovery.Tasks);
            var hit = Assert.Single(discovery.Discovery.Sites);
            var request = new ApplicationWizardRequest
            {
                Action = "plan", TemplateId = preset.Id, TemplateRevision = preset.Revision,
                Root = hit.Root, Kind = hit.Kind, Name = "First application",
            };
            var wrong = await agent.ApplicationWizardAsync(request with { Root = mail, Kind = "dovecot" }, "lab", token);
            Assert.Equal("database", wrong.Plan!.Blocked);
            Assert.Null(wrong.Plan.Confirmation);
            await panel.ApplicationAsync(request with { TemplateId = other.Id }, "changed");
            await panel.ApplicationAsync(new() { Action = "discover", IncludePresetSchedules = true }, "bad_request");
            await panel.ApplicationAsync(request with { PresetSchedule = "02:00" }, "bad_request");
            var result = await panel.ApplicationAsync(request);
            var plan = Assert.IsType<ApplicationWizardPlan>(result.Plan);
            Assert.Null(plan.Blocked);
            Assert.Equal("manual", plan.Schedule);
            Assert.Null(plan.PresetSchedule);
            Assert.Equal(spec.Folders, plan.Destinations);
            foreach (var step in new[] { discovery, result })
            {
                string json = JsonSerializer.Serialize(step, ApplicationWizardJson.Default.ApplicationWizardResult);
                foreach (string forbidden in new[] { account.Id, account.User, spec.Host, spec.BinDir!, "secret", "backup-fixture", "wp-fixture", other.Name })
                {
                    Assert.DoesNotContain(forbidden, json, StringComparison.Ordinal);
                }
            }

            var save = new ApplicationWizardRequest { Action = "save", Confirmation = plan.Confirmation };
            var saved = await panel.ApplicationAsync(save);
            var task = Assert.Single(agent.GetSnapshot().Tasks);
            Assert.Equal(saved.TaskId, task.Id);
            Assert.NotEqual(preset.Id, task.Id);
            Assert.Empty(task.DbServers);
            Assert.Empty(task.Sources);
            Assert.Equal(spec.Folders, task.Destinations.Select(d => d.Path));
            Assert.All(spec.Folders, folder => Assert.Empty(Directory.GetFileSystemEntries(folder)));
            var check = new ApplicationRequest("check", task.Id, task.Revision);
            Assert.Equal("ready", (await agent.ApplicationAsync(check, "lab", token)).Status!.Readiness);
            var run = agent.RunTask(new() { TaskId = task.Id }, "lab", isAdmin: true);
            Assert.True(run.Ok, run.Message);
            var after = await ServiceFixture.WaitAsync(() => Task.FromResult(agent.GetSnapshot()),
                state => state.Current is null && state.Queue.Count == 0 && state.States.Single().LastRun is not null);
            Assert.Equal(RunStatuses.Success, after.States.Single().LastRun!.Status);
            Assert.All(spec.Folders, folder => Assert.Single(Directory.GetDirectories(folder)));

            // Sharing a preset must not let a panel operator take over a task
            // approved locally or implicitly reset its daily slot to manual.
            string slot = DateTime.Now.AddHours(6).ToString("HH:mm", CultureInfo.InvariantCulture);
            var daily = await agent.ApplicationWizardAsync(request with { Name = "Local daily", PresetSchedule = slot }, "lab", token);
            Assert.Equal(slot, daily.Plan!.PresetSchedule);
            var localSave = await agent.ApplicationWizardAsync(save with { Confirmation = daily.Plan.Confirmation }, "lab", token);
            var localTask = Assert.Single(agent.GetSnapshot().Tasks, t => t.Id == localSave.TaskId);
            var remoteScan = await panel.ApplicationAsync(new() { Action = "discover" });
            Assert.DoesNotContain(remoteScan.Discovery!.Tasks, t => t.Id == localTask.Id);
            await panel.ApplicationAsync(request with { ReplaceId = localTask.Id, ReplaceRevision = localTask.Revision }, "changed");
            var unchanged = Assert.Single(agent.GetSnapshot().Tasks, t => t.Id == localTask.Id);
            Assert.Equal(localTask.Revision, unchanged.Revision);
            Assert.Equal(ScheduleTypes.Daily, unchanged.Schedule.Type);
            Assert.Equal(slot, Assert.Single(unchanged.Schedule.Times));

            var pending = (await agent.ApplicationWizardAsync(request with { Name = "Local preview" }, "lab", token)).Plan!;
            Assert.NotNull(pending.Confirmation);
            Assert.True((await agent.ApplicationPresetAsync(new("remove") { Id = preset.Id }, token)).Ok);
            var expired = await agent.ApplicationWizardAsync(save with { Confirmation = pending.Confirmation }, "lab", token);
            Assert.Equal("changed", expired.Code);
            await panel.VerifyRevokedAsync(request, "stale_revision");
            Assert.Equal("blocked", (await agent.ApplicationAsync(check, "lab", token)).Status!.Readiness);
            Assert.All(spec.Folders, folder => Assert.Single(Directory.GetDirectories(folder)));
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
        }
    }
}
