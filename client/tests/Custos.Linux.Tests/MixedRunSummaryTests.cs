using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service;
using Custos.Service.Agent;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

[Collection(DatabasePathCheckGroup.Name)]
public sealed class MixedRunSummaryTests
{
    [Fact]
    public async Task The_capture_warning_stays_with_the_mixed_run_after_the_task_is_edited()
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires the test agent's private database.");
        var token = TestContext.Current.CancellationToken;
        using var agent = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance);
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(TimeSpan.FromSeconds(60), token);
            string source = TestPlace.NewFolder("invoices");
            string destination = TestPlace.NewFolder("copies");
            File.WriteAllText(Path.Combine(source, "invoice.txt"), "order 41");
            var database = new TaskDatabaseServer
            {
                Engine = DbEngines.Sqlite, DatabasePath = DatabaseAssessmentTests.CreateDatabase(TestPlace.NewFolder("orders")),
            };
            var task = ServiceTests.NewTask("Orders", source, destination);
            task.DbServers.Add(database);

            var mixed = await SaveAndRun();
            Assert.True(Assert.Single(mixed.Databases).Ok);
            Assert.Equal("order 41", File.ReadAllText(Assert.Single(Directory.GetFiles(destination, "invoice.txt", SearchOption.AllDirectories))));
            var original = ReadLog(mixed);
            Assert.Equal(Messages.MixedCaptureResult, original[^2]);

            task.DbServers.Clear();
            var files = await SaveAndRun(mixed.RunId);
            Assert.Empty(files.Databases);
            Assert.DoesNotContain(Messages.MixedCaptureResult, ReadLog(files));

            task.Sources.Clear();
            task.DbServers.Add(database);
            var databaseOnly = await SaveAndRun(files.RunId);
            Assert.True(Assert.Single(databaseOnly.Databases).Ok);
            Assert.DoesNotContain(Messages.MixedCaptureResult, ReadLog(databaseOnly));
            Assert.Equal(original, ReadLog(mixed));

            async Task<RunRecord> SaveAndRun(string? previous = null)
            {
                task = agent.SaveTask(new TaskSaveRequest { Task = task, BaseRevision = previous is null ? null : task.Revision }, "lab", null);
                var started = agent.RunTask(new TaskRequest { TaskId = task.Id }, "lab");
                Assert.True(started.Ok, started.Message);
                var snapshot = await ServiceFixture.WaitAsync(() => Task.FromResult(agent.GetSnapshot()),
                    state => state.Current is null && state.States.Single(s => s.TaskId == task.Id).LastRun is { Status: not null } run
                        && run.RunId != previous);
                var result = snapshot.States.Single(s => s.TaskId == task.Id).LastRun!;
                Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
                return result;
            }

            string[] ReadLog(RunRecord run)
            {
                var log = agent.ReadRunLog(new RunLogRequest { RunId = run.RunId });
                Assert.True(log.Found);
                Assert.Contains(run.TaskName, log.Lines[^1].Text, StringComparison.Ordinal);
                return [.. log.Lines.Select(line => line.Text)];
            }
        }
        finally
        {
            await agent.StopAsync(token);
        }
    }
}
