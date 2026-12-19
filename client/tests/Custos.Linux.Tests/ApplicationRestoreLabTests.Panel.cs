using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Linux.Analysis;
using Custos.Service;
using Custos.Service.Agent;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

public sealed partial class ApplicationRestoreLabTests
{
    // Same live site and database. Only the HTTPS transport of the control panel is simulated.
    private static async Task CheckPanelWizard(TaskDefinition template, string root, CancellationToken token)
    {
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
            var snapshot = agent.GetSnapshot();
            var local = Assert.Single(snapshot.Tasks, t => t.Application is not null);
            snapshot.Settings.CheckUpdates = false;
            agent.SaveSettings(snapshot.Settings, "lab", isAdmin: true);
            List<string> targets = [.. template.Destinations.Select(d => d.Path)];
            agent.ConnectServer(FakeMonitorServer.Url, server.Code, "lab", targets,
                workspaceApplications: [template.Name], applicationRoots: [root]);
            await panel.WaitForGrantAsync();
            WorkspaceTests.VerifyLegacyApplicationReconnect(agent, server.Code, targets[0]);

            var discovery = new ApplicationWizardRequest { Action = "discover" };
            var scan = (await panel.ApplicationAsync(discovery)).Discovery!;
            Assert.Equal(root, Assert.Single(scan.Roots));
            Assert.Empty(scan.Tasks); // A local approval is not editable through the panel.
            var site = Assert.Single(scan.Sites);
            Assert.Equal("wordpress", site.Kind);
            Assert.Equal(root, site.Root);
            var source = Assert.Single(scan.Templates);
            Assert.Equal(template.Id, source.Id);
            Assert.Equal(template.Name, source.Name);
            var selection = new ApplicationWizardRequest
            {
                Action = "plan", Kind = site.Kind, Root = site.Root, Name = "Panel transfer",
                TemplateId = source.Id, TemplateRevision = source.Revision,
            };

            // An application setting must not authorize reading the adjacent mail store or disclose its path.
            string config = Path.Combine(root, "wp-config.php");
            string original = File.ReadAllText(config);
            try
            {
                File.WriteAllText(config, original.Replace("<?php", $"<?php\ndefine('WP_CONTENT_DIR', '{Lab}/mail');", StringComparison.Ordinal));
                var outside = (await panel.ApplicationAsync(selection)).Plan!;
                Assert.Equal("outside", outside.Blocked);
                Assert.Null(outside.Confirmation);
                Assert.Empty(outside.Sources);
            }
            finally
            {
                File.WriteAllText(config, original);
            }

            var plan = (await panel.ApplicationAsync(selection)).Plan!;
            Assert.Null(plan.Blocked);
            Assert.NotNull(plan.Confirmation);
            Assert.Equal(root, Assert.Single(plan.Sources));
            Assert.Equal("shop", plan.Database);
            Assert.Equal(targets, plan.Destinations);
            var save = new ApplicationWizardRequest { Action = "save", Confirmation = plan.Confirmation };
            var saved = await panel.ApplicationAsync(save);
            Assert.NotNull(saved.TaskId);
            await panel.ApplicationAsync(save, "expired");
            var remote = Assert.Single(agent.GetSnapshot().Tasks, t => t.Id == saved.TaskId);
            Assert.NotEqual(local.Id, remote.Id);
            Assert.True(ApplicationVault.Read(remote)!.Status.Remote);
            Assert.Equal(template.Destinations.Select(d => (d.Id, d.Path)), remote.Destinations.Select(d => (d.Id, d.Path)));

            var replacement = selection with { ReplaceId = remote.Id, ReplaceRevision = remote.Revision, Name = "Updated transfer" };
            var pending = (await panel.ApplicationAsync(replacement)).Plan!;
            Assert.NotNull(pending.Confirmation);
            // Keep the storage grant but explicitly withdraw application access before confirmation.
            agent.ConnectServer(FakeMonitorServer.Url, server.Code, "lab", targets, workspaceApplications: [], applicationRoots: []);
            await panel.VerifyRevokedAsync(save with { Confirmation = pending.Confirmation });
            await panel.VerifyRevokedAsync(selection);
            var after = agent.GetSnapshot();
            Assert.Equal(remote.Revision, Assert.Single(after.Tasks, t => t.Id == remote.Id).Revision);
            Assert.Equal(2, after.Tasks.Count(t => t.Application is not null));
            Assert.Null(after.Current);
            Assert.Empty(after.Queue);
            Assert.Null(Assert.Single(after.States, s => s.TaskId == remote.Id).LastRun);

            // Re-authorize the very same panel, source and template. An old task is visible for
            // comparison, but neither a pending confirmation nor the prior execution grant survives.
            var reconnected = new WorkspaceLabPanel(server, "application", token);
            agent.ConnectServer(FakeMonitorServer.Url, server.Code, "lab", targets,
                workspaceApplications: [template.Name], applicationRoots: [root]);
            await reconnected.WaitForGrantAsync();
            await reconnected.ApplicationAsync(save with { Confirmation = pending.Confirmation }, "expired");
            var previous = Assert.Single((await reconnected.ApplicationAsync(discovery)).Discovery!.Tasks);
            Assert.Equal(remote.Id, previous.Id);
            var check = new ApplicationRequest("check", previous.Id, previous.Revision);
            var blocked = (await agent.ApplicationAsync(check, "lab", token)).Status!;
            Assert.Equal("blocked", blocked.Readiness);
            Assert.Equal("plan_changed", blocked.Reason);
            var review = (await reconnected.ApplicationAsync(replacement with { Name = previous.Name })).Plan!;
            Assert.Contains("settings", review.Changes);
            Assert.Equal(root, Assert.Single(review.PreviousSources!));
            Assert.Equal(targets, review.Destinations);
            Assert.NotNull(review.Confirmation);
            var updated = await reconnected.ApplicationAsync(save with { Confirmation = review.Confirmation });
            Assert.Equal(remote.Id, updated.TaskId);
            var refreshed = Assert.Single(agent.GetSnapshot().Tasks, t => t.Id == remote.Id);
            Assert.Equal(remote.Revision + 1, refreshed.Revision);
            var renewed = new ApplicationRequest("check", refreshed.Id, refreshed.Revision);
            Assert.Equal("ready", (await agent.ApplicationAsync(renewed, "lab", token)).Status!.Readiness);
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
        }
    }
}
