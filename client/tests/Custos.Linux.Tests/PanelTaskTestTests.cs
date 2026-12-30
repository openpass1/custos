using System.Text.Json;
using System.Text.Json.Nodes;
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

public sealed class PanelTaskTestTests
{
    private static AgentService CreateAgent(FakeMonitorServer? server = null) =>
        new(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance)
        {
            TestMonitorClient = new MonitorClient(server ?? new FakeMonitorServer()),
        };

    [Fact]
    public async Task Template_delivery_rechecks_the_current_cloud_account_before_saving()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_PANEL_TASK_LAB") == "1", "Requires its own service data directory.");
        Assert.False(TestPlace.Installed);
        var token = TestContext.Current.CancellationToken;
        // A new installation creates the agent identity before saving credentials. Reversing
        // the order simulates a partial restore with a missing agent.key.
        string fingerprint;
        using (var first = CreateAgent())
        {
            await first.StartAsync(token);
            try
            {
                await first.Ready.WaitAsync(token);
                fingerprint = Assert.IsType<string>(first.GetSnapshot().Server.AgentFingerprint);
            }
            finally
            {
                await first.StopAsync(token);
            }
        }
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        Assert.Empty(config.Problems);
        var drive = config.SaveCloudAccount(null, CredentialKinds.Dropbox, "alice@example.test", "old-token", "lab");
        var task = new TaskDefinition
        {
            Name = "Cloud template", Enabled = false,
            Destinations = [new TaskDestination { Kind = drive.Kind, CredentialId = drive.Id }],
        };
        string json = JsonSerializer.Serialize(task, ConfigJsonContext.Default.TaskDefinition);
        string Binding(string hash) => "\"cloud_bindings\":{\"" + drive.Id + "\":\"" + hash + "\"}";
        string old = Binding(MonitorCrypto.Sha256Hex("alice@example.test"u8));
        config.SaveCloudAccount(drive.Id, drive.Kind, "bob@example.test", "new-token", "lab");
        string current = Binding(MonitorCrypto.Sha256Hex("bob@example.test"u8));
        using var agent = CreateAgent();
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(token);
            var snapshot = agent.GetSnapshot();
            Assert.Empty(snapshot.Problems);
            Assert.Equal(fingerprint, snapshot.Server.AgentFingerprint);
            async Task<CommandOutcome> Apply(string fields)
            {
                using var body = JsonDocument.Parse($$"""{"task":{{json}},"base_revision":0,"require_base_revision":true,{{fields}}}""");
                var command = new MonitorCommand { Kind = CommandKinds.TaskUpsert, Id = Guid.NewGuid().ToString(), Payload = body.RootElement };
                return (await ((IMonitorHost)agent).ExecuteAsync(command, token))!;
            }
            var conflict = CommandOutcome.Rejected(ServerTaskRevision.Conflict);
            Assert.Equal(conflict, await Apply(old));
            Assert.Equal(conflict, await Apply(old + "," + current));
            Assert.DoesNotContain(agent.GetSnapshot().Tasks, item => item.Id == task.Id);
            Assert.Equal(CommandOutcome.Done(), await Apply(current));
            Assert.Contains(agent.GetSnapshot().Tasks, item => item.Id == task.Id);
        }
        finally
        {
            await agent.StopAsync(token);
        }
    }

    [Fact]
    public async Task Stored_commands_cannot_run_or_mutate_a_replacement_with_the_same_id()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_PANEL_TASK_LAB") == "1", "Requires its own service data directory.");
        Assert.False(TestPlace.Installed);
        var token = TestContext.Current.CancellationToken;
        using var agent = CreateAgent();
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(token);
            var (source, destination) = ServiceTests.Folders("panel-revision");
            var task = agent.SaveTask(new TaskSaveRequest { Task = ServiceTests.NewTask("Panel run", source, destination) }, "lab", null);
            TaskDefinition Current() => agent.GetSnapshot().Tasks.Single(t => t.Id == task.Id);
            Task<AgentSnapshot> Snapshot() => Task.FromResult(agent.GetSnapshot());
            async Task<CommandOutcome> Send(string kind, string fields = "", string? id = null)
            {
                using var body = JsonDocument.Parse($$"""{"task_id":"{{id ?? task.Id}}"{{fields}}}""");
                var command = new MonitorCommand { Kind = kind, Id = Guid.NewGuid().ToString(), Payload = body.RootElement };
                return (await ((IMonitorHost)agent).ExecuteAsync(command, token))!;
            }
            static string Revision(int revision) => FormattableString.Invariant($",\"base_revision\":{revision}");

            // Legacy panels can still control an ordinary task, but cannot supply an obsolete revision.
            Assert.Equal(CommandOutcome.Done(), await Send(CommandKinds.TaskDisable));
            Assert.False(Current().Enabled);
            var conflict = CommandOutcome.Rejected(ServerTaskRevision.Conflict);
            Assert.Equal(conflict, await Send(CommandKinds.TaskEnable, Revision(task.Revision)));
            var before = Current();
            agent.Import(new TasksImportRequest { Tasks = [before], KeepIds = true }, "lab", null);
            var replaced = Current();
            Assert.True(replaced.Revision > before.Revision);
            string valid = Revision(replaced.Revision);
            foreach (string fields in new[] { "", Revision(before.Revision), Revision(-1), Revision(0), Revision(replaced.Revision + 1),
                         ",\"base_revision\":null", ",\"base_revision\":\"3\"", ",\"base_revision\":3.5",
                         ",\"base_revision\":2147483648", Revision(before.Revision) + valid })
            {
                foreach (string kind in new[] { CommandKinds.TaskEnable, CommandKinds.TaskDisable, CommandKinds.TaskDelete, CommandKinds.TaskRun })
                {
                    Assert.Equal(conflict, await Send(kind, fields));
                }
            }
            Assert.Equal(replaced.Revision, Current().Revision);
            Assert.False(Current().Enabled);
            Assert.Equal(CommandOutcome.Failed("schedule_revision_conflict"),
                await Send(CommandKinds.TaskSchedule, Revision(before.Revision) + ",\"times\":[]"));
            Assert.Empty(Directory.GetFileSystemEntries(destination));
            Assert.Equal(CommandOutcome.Done(), await Send(CommandKinds.TaskEnable, valid));
            Assert.True(Current().Enabled);
            Assert.Equal(CommandOutcome.Done(), await Send(CommandKinds.TaskDisable, Revision(Current().Revision)));

            // Hold the runner until a local edit invalidates a run that the agent already accepted.
            var busy = ServiceTests.NewTask("Hold the queue", source, TestPlace.NewFolder("busy-target"));
            busy.Events.Pre.Add(new TaskEvent { Kind = TaskEventKinds.Run, Command = "/bin/sleep", Args = "30" });
            busy = agent.SaveTask(new TaskSaveRequest { Task = busy }, "lab", null);
            Assert.True(agent.RunTask(new TaskRequest { TaskId = busy.Id }, "lab").Ok);
            await ServiceFixture.WaitAsync(Snapshot, state => state.Current?.TaskId == busy.Id);
            var edited = Current();
            Assert.Equal(CommandOutcome.Done(), await Send(CommandKinds.TaskRun, Revision(edited.Revision)));
            Assert.Contains(agent.GetSnapshot().Queue, item => item.TaskId == edited.Id);
            edited.Comment = "changed while queued";
            agent.SaveTask(new TaskSaveRequest { Task = edited, BaseRevision = edited.Revision }, "lab", null);
            Assert.DoesNotContain(agent.GetSnapshot().Queue, item => item.TaskId == edited.Id);
            Assert.Equal(conflict, await Send(CommandKinds.TaskRun, Revision(edited.Revision)));
            int current = Current().Revision;
            Assert.Equal(CommandOutcome.Done(), await Send(CommandKinds.TaskRun, Revision(current)));
            Assert.Contains(agent.GetSnapshot().Queue, item => item.TaskId == edited.Id && item.PanelRevision == current);
            Assert.Equal(CommandOutcome.Done(), await Send(CommandKinds.TaskStop));
            Assert.Equal(CommandOutcome.Done(), await Send(CommandKinds.TaskStop, id: busy.Id));
            var idle = await ServiceFixture.WaitAsync(Snapshot, state => state.Current is null && state.Queue.Count == 0);
            Assert.Null(idle.States.Single(s => s.TaskId == task.Id).LastRun);
            Assert.Empty(Directory.GetFileSystemEntries(destination));
            valid = Revision(Current().Revision);
            Assert.Equal(CommandOutcome.Done(), await Send(CommandKinds.TaskRun, valid));
            await ServiceFixture.WaitAsync(Snapshot, state => state.Current is null && state.Queue.Count == 0
                && state.States.Single(s => s.TaskId == task.Id).LastRun?.Status == RunStatuses.Success);
            Assert.Equal(CommandOutcome.Done(), await Send(CommandKinds.TaskDelete, valid));
            Assert.DoesNotContain(agent.GetSnapshot().Tasks, item => item.Id == task.Id);
        }
        finally
        {
            await agent.StopAsync(token);
        }
    }

    [Fact]
    public async Task Signed_check_uses_only_the_saved_filter_and_reports_counts_without_creating_a_set()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_PANEL_TASK_LAB") == "1", "Requires its own service data directory.");
        Assert.False(TestPlace.Installed);
        var token = TestContext.Current.CancellationToken;
        string source = TestPlace.NewFolder("check-private");
        string destination = TestPlace.NewFolder("check-target");
        File.WriteAllText(Path.Combine(source, "private.txt"), "hello");
        File.WriteAllText(Path.Combine(source, "unrelated.dat"), "ignored");
        var server = new FakeMonitorServer { Status = "approved" };
        using var agent = CreateAgent(server);
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(token);
            var settings = agent.GetSnapshot().Settings;
            settings.CheckUpdates = false;
            settings.AllowRemoteEdit = true;
            agent.SaveSettings(settings, "lab", isAdmin: true);
            var definition = ServiceTests.NewTask("Saved check", source, destination);
            definition.Filters.Include = ["*.txt"];
            var task = agent.SaveTask(new TaskSaveRequest { Task = definition }, "lab", null);
            JsonObject Payload(int revision) => new() { ["task_id"] = task.Id, ["task_revision"] = revision };
            var expires = DateTimeOffset.UtcNow.AddMinutes(4);
            var extra = Payload(task.Revision);
            extra["destination"] = "/outside";
            var invalid = server.Command(CommandKinds.TaskTest, extra, expires);
            var stale = server.Command(CommandKinds.TaskTest, Payload(task.Revision + 1), expires);
            var tooLong = server.Command(CommandKinds.TaskTest, Payload(task.Revision), expires.AddMinutes(10));
            var check = server.Command(CommandKinds.TaskTest, Payload(task.Revision), expires);
            agent.ConnectServer(FakeMonitorServer.Url, server.Code, "lab");
            foreach (var command in new[] { invalid, stale, tooLong, check })
            {
                string path = $"agent/commands/{command.Id}/result";
                await Waiting.Until(() => server.To(path).Any(), "signed command result");
                var reply = server.To(path).First();
                Assert.True(reply.SignatureValid);
                Assert.Equal(command == check ? "done" : "rejected", reply.Json["status"]!.GetValue<string>());
            }
            JsonNode? Latest() => server.To("agent/heartbeat").LastOrDefault()?.Json["task_tests"]?.AsArray().SingleOrDefault();
            await Waiting.Until(() => Latest()?["state"]?.GetValue<string>() == "complete", "completed check on the next heartbeat");
            var result = Latest()!;
            Assert.Equal(check.Id, result["command_id"]!.GetValue<string>());
            Assert.Equal(task.Revision, result["task_revision"]!.GetValue<int>());
            Assert.Equal(1, result["selected_files"]!.GetValue<long>());
            Assert.Equal(5, result["selected_bytes"]!.GetValue<long>());
            Assert.DoesNotContain("private", result.ToJsonString(), StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(destination));
            Assert.Null(agent.GetSnapshot().States.Single(s => s.TaskId == task.Id).LastRun);
        }
        finally
        {
            await agent.StopAsync(token);
        }
    }
}
