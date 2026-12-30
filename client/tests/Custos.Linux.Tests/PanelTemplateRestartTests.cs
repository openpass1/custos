using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Service;
using Custos.Service.Agent;
using Custos.Service.Platform;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

[Collection(ApplicationRestartGroup.Name)]
public sealed class PanelTemplateRestartTests
{
    [Fact]
    public async Task Repeated_template_delivery_after_restart_cannot_duplicate_a_task_or_overwrite_a_local_edit()
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires private service data.");
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var token = TestContext.Current.CancellationToken;
        var (source, destination) = ServiceTests.Folders("panel-template");
        var template = ServiceTests.NewTask("Panel template", source, destination);
        template.Enabled = false;
        var create = Upsert(template, 0);
        var conflict = CommandOutcome.Rejected(ServerTaskRevision.Conflict);
        TaskDefinition Current(AgentSnapshot snapshot) =>
            Assert.Single(snapshot.Tasks, t => t.Id == template.Id || t.Name == template.Name);

        await WithAgentAsync(async agent =>
        {
            Assert.Equal(CommandOutcome.Done(), await ((IMonitorHost)agent).ExecuteAsync(create, token));
            var installed = Current(agent.GetSnapshot());
            Assert.Equal(template.Id, installed.Id);
            Assert.Equal(1, installed.Revision);
            Assert.False(installed.Enabled);
        });

        // The new agent has no in-memory record of the command id. Replay the very same payload.
        await WithAgentAsync(async agent =>
        {
            var host = (IMonitorHost)agent;
            var before = agent.GetSnapshot();
            Assert.Equal(conflict, await host.ExecuteAsync(create, token));
            var repeated = agent.GetSnapshot();
            Assert.Equal(before.ConfigRevision, repeated.ConfigRevision);
            var local = Current(repeated);
            Assert.Equal(1, local.Revision);

            template.Priority = 7;
            var stale = Upsert(template, local.Revision);
            local.Comment = "Keep my schedule";
            local.Schedule = new ScheduleOptions { Type = ScheduleTypes.Daily, Times = ["03:45"], CatchUp = false };
            var edited = agent.SaveTask(new TaskSaveRequest { Task = local, BaseRevision = local.Revision }, "lab", "operator");
            long revision = agent.GetSnapshot().ConfigRevision;
            Assert.Equal(conflict, await host.ExecuteAsync(stale, token));
            var refused = agent.GetSnapshot();
            Assert.Equal(revision, refused.ConfigRevision);
            var unchanged = Current(refused);
            Assert.Equal(edited.Revision, unchanged.Revision);
            Assert.Equal(0, unchanged.Priority);
            Assert.Equal("Keep my schedule", unchanged.Comment);
            Assert.Equal("03:45", Assert.Single(unchanged.Schedule.Times));
            Assert.Equal("operator", unchanged.ProfileSid);

            // A reviewed update includes the local edits. Only the agent supplies the local profile.
            var reviewed = edited.Clone();
            reviewed.Priority = template.Priority;
            reviewed.ProfileSid = null;
            var update = Upsert(reviewed, edited.Revision);
            Assert.Equal(CommandOutcome.Done(), await host.ExecuteAsync(update, token));
            Assert.Equal(conflict, await host.ExecuteAsync(update, token));
            var after = agent.GetSnapshot();
            Assert.Equal(revision + 1, after.ConfigRevision);
            var saved = Current(after);
            Assert.Equal(template.Id, saved.Id);
            Assert.Equal(edited.Revision + 1, saved.Revision);
            Assert.Equal(7, saved.Priority);
            Assert.Equal(edited.Comment, saved.Comment);
            Assert.Equal("operator", saved.ProfileSid);
            Assert.False(saved.Enabled);
            Assert.DoesNotContain(after.Queue, queued => queued.TaskId == template.Id);
        });
    }

    private static MonitorCommand Upsert(TaskDefinition task, int revision)
    {
        string json = JsonSerializer.Serialize(task, ConfigJsonContext.Default.TaskDefinition);
        using var body = JsonDocument.Parse(FormattableString.Invariant(
            $$"""{"task":{{json}},"base_revision":{{revision}},"require_base_revision":true}"""));
        return new MonitorCommand { Kind = CommandKinds.TaskUpsert, Id = TaskDefinition.NewId(), Payload = body.RootElement.Clone() };
    }

    private static async Task WithAgentAsync(Func<AgentService, Task> test)
    {
        var token = TestContext.Current.CancellationToken;
        using var agent = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance)
        {
            TestMonitorClient = new MonitorClient(new FakeMonitorServer()),
        };
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(TimeSpan.FromSeconds(60), token);
            await test(agent);
        }
        finally
        {
            await agent.StopAsync(token);
        }
    }
}
