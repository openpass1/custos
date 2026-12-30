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
    public async Task Panel_heartbeat_create_and_update_cannot_be_reapplied_after_restart()
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires private service data.");
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var token = TestContext.Current.CancellationToken;
        using var stream = typeof(PanelTemplateRestartTests).Assembly.GetManifestResourceStream("Panel.template-delivery.json")!;
        using var sample = JsonDocument.Parse(stream);
        Assert.Equal(2, sample.RootElement.GetArrayLength());

        // The panel test supplies the commands portion of each heartbeat. Keep its exact wire payload.
        MonitorCommand Delivery(int baseRevision)
        {
            var answer = sample.RootElement[baseRevision].Deserialize(MonitorJsonContext.Default.HeartbeatAnswer);
            Assert.NotNull(answer);
            var command = Assert.Single(answer.Commands);
            Assert.Equal(CommandKinds.TaskUpsert, command.Kind);
            Assert.NotEmpty(command.Id);
            Assert.True(command.Payload.GetProperty("require_base_revision").GetBoolean());
            Assert.Equal(baseRevision, command.Payload.GetProperty("base_revision").GetInt32());
            return command;
        }

        var create = Delivery(0);
        var update = Delivery(1);
        Assert.NotEqual(create.Id, update.Id);
        var original = create.Payload.GetProperty("task");
        string? id = original.GetProperty("id").GetString();
        Assert.True(Guid.TryParse(id, out _));
        Assert.Equal(id, update.Payload.GetProperty("task").GetProperty("id").GetString());
        TaskDefinition Current(AgentSnapshot snapshot)
        {
            const string name = "Panel template contract";
            var task = Assert.Single(snapshot.Tasks, t => t.Id == id || t.Name == name);
            Assert.Equal(id, task.Id);
            Assert.Equal(name, task.Name);
            Assert.Equal("server:admin", task.UpdatedBy);
            Assert.False(task.Enabled);
            Assert.Equal(ScheduleTypes.Manual, task.Schedule.Type);
            var source = Assert.Single(task.Sources);
            var destination = Assert.Single(task.Destinations);
            Assert.Equal(original.GetProperty("sources")[0].GetProperty("id").GetString(), source.Id);
            Assert.Equal(original.GetProperty("destinations")[0].GetProperty("id").GetString(), destination.Id);
            Assert.Equal("/srv/custos-fixture/source", source.Path);
            Assert.Equal("/srv/custos-fixture/destination", destination.Path);
            Assert.DoesNotContain(snapshot.Queue, queued => queued.TaskId == id);
            return task;
        }

        long revision = 0;
        string saved = string.Empty;
        await WithAgentAsync(async agent =>
        {
            var host = (IMonitorHost)agent;
            long before = agent.GetSnapshot().ConfigRevision;
            Assert.Equal(CommandOutcome.Done(), await host.ExecuteAsync(create, token));
            var first = agent.GetSnapshot();
            Assert.Equal(before + 1, first.ConfigRevision);
            var installed = Current(first);
            Assert.Equal(1, installed.Revision);
            Assert.Equal("First revision", installed.Comment);

            Assert.Equal(CommandOutcome.Done(), await host.ExecuteAsync(update, token));
            var second = agent.GetSnapshot();
            revision = second.ConfigRevision;
            Assert.Equal(first.ConfigRevision + 1, revision);
            var changed = Current(second);
            Assert.Equal(2, changed.Revision);
            Assert.Equal("Second revision", changed.Comment);
            saved = JsonSerializer.Serialize(changed, ConfigJsonContext.Default.TaskDefinition);
        });

        await WithAgentAsync(async agent =>
        {
            void Unchanged()
            {
                var snapshot = agent.GetSnapshot();
                Assert.Equal(revision, snapshot.ConfigRevision);
                Assert.Equal(saved, JsonSerializer.Serialize(Current(snapshot), ConfigJsonContext.Default.TaskDefinition));
            }

            Unchanged();
            foreach (var delivery in new[] { create, update })
            {
                Assert.Equal(CommandOutcome.Rejected(ServerTaskRevision.Conflict), await ((IMonitorHost)agent).ExecuteAsync(delivery, token));
                Unchanged();
            }
        });
    }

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
