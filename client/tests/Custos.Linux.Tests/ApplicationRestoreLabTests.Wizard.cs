using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Linux.Tests;

public sealed partial class ApplicationRestoreLabTests
{
    // This is the actual task used for backup and cross-container recovery, not a second preview-only fixture.
    private static async Task<TaskDefinition> CreateWordPressViaWizard(ServiceFixture agent, TaskDefinition template, string root)
    {
        var discovery = new ApplicationWizardRequest { Action = "discover", Roots = [root] };
        var scan = await Discover();
        var site = Assert.Single(scan.Sites, s => s.Kind == "wordpress" && s.Root == root);
        Assert.True(site.Ready);
        Assert.False(site.External);
        var source = Assert.Single(scan.Templates, t => t.Id == template.Id);
        Assert.Equal(template.Revision, source.Revision);
        Assert.Empty(scan.Tasks);

        // A separate administrator changes the template while the first operator is reviewing it.
        var stale = await Preview(source.Revision);
        var edit = template.Clone();
        string other = TestPlace.NewFolder("unapproved");
        edit.Destinations[1].Path = other;
        var moved = await agent.SaveAsync(edit, template.Revision);
        await Refuse(stale, "changed");
        var restored = await agent.SaveAsync(template, moved.Revision);
        Assert.Equal(restored.Id, Assert.Single((await agent.SnapshotAsync()).Tasks).Id);

        string config = Path.Combine(root, "wp-config.php");
        string original = File.ReadAllText(config);
        const string uploads = "define('UPLOADS', 'wp-content/uploads');";
        if (!original.Contains(uploads, StringComparison.Ordinal)) Assert.Fail("Unexpected WordPress fixture.");
        var changed = await Preview(restored.Revision);
        try
        {
            // Both directories exist under the same source. Only re-reading the plan can detect the change.
            File.WriteAllText(config, original.Replace(uploads, "define('UPLOADS', 'wp-content/themes');", StringComparison.Ordinal));
            await Refuse(changed, "changed");
            // The very same account can read both live databases. Only shop was approved in this template.
            File.WriteAllText(config, original.Replace("'DB_NAME', 'shop'", "'DB_NAME', 'mail'", StringComparison.Ordinal));
            await Preview(restored.Revision, blocked: "database");
        }
        finally
        {
            File.WriteAllText(config, original);
        }
        await Refuse(changed, "expired");
        Assert.Empty((await Discover()).Tasks);

        var fresh = await Preview(restored.Revision);
        var created = await Save(fresh);
        Assert.True(created.Ok, created.Code);
        await Refuse(fresh, "expired");
        var approved = Assert.Single((await Discover()).Tasks);
        Assert.Equal(created.TaskId, approved.Id);
        Assert.Equal(template.Id, approved.TemplateId);
        Assert.Equal(site.Root, approved.Root);

        // Compare an extra content directory, then revert the site before confirming replacement.
        string content = TestPlace.NewFolder("content");
        ApplicationWizardPlan comparison;
        try
        {
            File.WriteAllText(config, original.Replace(uploads, $"define('WP_CONTENT_DIR', '{content}');\n{uploads}", StringComparison.Ordinal));
            comparison = await Preview(restored.Revision, approved);
            Assert.Contains("sources", comparison.Changes);
            Assert.Equal(root, Assert.Single(comparison.PreviousSources!));
            Assert.Equal("shop", comparison.PreviousDatabase);
            Assert.Contains(content, comparison.Sources);
        }
        finally
        {
            File.WriteAllText(config, original);
        }
        await Refuse(comparison, "changed");
        var snapshot = await agent.SnapshotAsync();
        Assert.Null(snapshot.Current);
        Assert.Empty(snapshot.Queue);
        var task = Assert.Single(snapshot.Tasks, t => t.Application is not null);
        Assert.Equal(approved.Id, task.Id);
        Assert.Equal(approved.Revision, task.Revision);
        Assert.Empty(task.Sources);
        Assert.Empty(task.DbServers);
        Assert.Empty(Directory.GetFileSystemEntries(other));
        Assert.All(template.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
        return task;

        async Task<ApplicationWizardDiscovery> Discover()
        {
            var result = await Send(discovery);
            Assert.True(result.Ok, result.Code);
            return Assert.IsType<ApplicationWizardDiscovery>(result.Discovery);
        }

        async Task<ApplicationWizardPlan> Preview(int revision, ApplicationWizardTask? replace = null, string? blocked = null)
        {
            var result = await Send(new()
            {
                Action = "plan", Kind = site.Kind, Root = site.Root, Name = "Transfer",
                TemplateId = source.Id, TemplateRevision = revision,
                ReplaceId = replace?.Id, ReplaceRevision = replace?.Revision,
            });
            Assert.True(result.Ok, result.Code);
            var plan = Assert.IsType<ApplicationWizardPlan>(result.Plan);
            Assert.Equal(blocked, plan.Blocked);
            if (blocked is not null)
            {
                Assert.Null(plan.Confirmation);
                return plan;
            }
            Assert.NotNull(plan.Confirmation);
            Assert.Equal("shop", plan.Database);
            Assert.Equal(DbEngines.MariaDb, plan.Engine);
            Assert.Equal(template.Destinations.Select(d => d.Path), plan.Destinations);
            if (replace is null)
            {
                Assert.Contains("new", plan.Changes);
                Assert.Equal(root, Assert.Single(plan.Sources));
            }
            return plan;
        }

        Task<ApplicationWizardResult> Save(ApplicationWizardPlan plan) =>
            Send(new() { Action = "save", Confirmation = plan.Confirmation });

        async Task Refuse(ApplicationWizardPlan plan, string expected)
        {
            var result = await Save(plan);
            Assert.False(result.Ok);
            Assert.Equal(expected, result.Code);
            Assert.Null(result.TaskId);
        }

        Task<ApplicationWizardResult> Send(ApplicationWizardRequest request) => Wizard(agent, request);
    }

    // Review tasks approved through the older CLI, including an independently signed profile.
    // Neither task may be upgraded to a schedule or replaced after settings change.
    private static async Task CheckManualReview(ServiceFixture agent, TaskDefinition source, TaskDefinition task, string root, string kind)
    {
        bool cloud = kind == "nextcloud";
        var selection = new ApplicationWizardRequest
        {
            Action = "plan", Kind = kind, Root = root, Name = task.Name, TemplateId = source.Id,
            TemplateRevision = source.Revision, ReplaceId = task.Id, ReplaceRevision = task.Revision,
        };
        var review = await Wizard(agent, selection);
        Assert.True(review.Ok, review.Code);
        var plan = review.Plan!;
        Assert.Null(plan.Blocked);
        Assert.NotNull(plan.Confirmation);
        Assert.True(plan.Manual);
        Assert.Equal("manual", plan.Schedule);
        Assert.Equal(!cloud, plan.External);
        Assert.Equal(cloud ? "cloud" : "shop", plan.PreviousDatabase);
        Assert.Equal(plan.PreviousDatabase, plan.Database);
        Assert.Equal(source.Destinations.Select(d => d.Path), plan.Destinations);
        Assert.Contains(cloud ? CloudData : root, plan.Sources);

        string config = Path.Combine(root, cloud ? "config/config.php" : "wp-config.php");
        string original = File.ReadAllText(config);
        string modified = cloud
            ? original.Replace("'maintenance' => true", "'maintenance' => false", StringComparison.Ordinal)
            : original.Replace("'DB_NAME', 'shop'", "'DB_NAME', 'mail'", StringComparison.Ordinal);
        if (modified == original) Assert.Fail("Unexpected application fixture.");
        try
        {
            File.WriteAllText(config, modified);
            var stale = await Wizard(agent, new() { Action = "save", Confirmation = plan.Confirmation });
            Assert.False(stale.Ok);
            Assert.Equal("changed", stale.Code);
            var blocked = await Wizard(agent, selection);
            Assert.True(blocked.Ok, blocked.Code);
            Assert.Equal(cloud ? "unavailable" : "database", blocked.Plan!.Blocked);
            Assert.Null(blocked.Plan.Confirmation);
            Assert.Equal(plan.Database, blocked.Plan.PreviousDatabase);
        }
        finally
        {
            File.WriteAllText(config, original);
        }
        Assert.Equal(task.Revision, Assert.Single((await agent.SnapshotAsync()).Tasks, t => t.Id == task.Id).Revision);
    }

    private static async Task<ApplicationWizardResult> Wizard(ServiceFixture agent, ApplicationWizardRequest request)
    {
        var result = await agent.RequestAsync(ApplicationWizardRequest.Method, request,
            ApplicationWizardJson.Default.ApplicationWizardRequest, ApplicationWizardJson.Default.ApplicationWizardResult);
        string reply = JsonSerializer.Serialize(result, ApplicationWizardJson.Default.ApplicationWizardResult);
        if (reply.Contains("wp-fixture", StringComparison.Ordinal) || reply.Contains("backup-fixture", StringComparison.Ordinal)
            || reply.Contains("app-fixture", StringComparison.Ordinal))
        {
            Assert.Fail("The application wizard disclosed a fixture password.");
        }
        return result;
    }
}
