using System.Text.Json.Nodes;
using Custos.Core.Ipc;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Service;
using Custos.Service.Agent;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

public sealed class PanelTaskTestTests
{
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
