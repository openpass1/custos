using System.Globalization;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Storage;
using Custos.Linux.Analysis;
using Custos.Service;
using Custos.Service.Agent;
using Custos.Service.Platform;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

[Collection(ApplicationRestartGroup.Name)]
public sealed class ScheduledRestartTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Monthly_backup_waiting_behind_a_long_run_survives_restart_once_unless_cancelled(bool stopAll)
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires private service data.");
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var db = new AgentDatabase(DataFolders.DatabaseFile);
        // Avoid local DST transitions and crossing a minute boundary during the test.
        var due = new DateTimeOffset(DateTime.Now.Date.AddDays(-1).AddHours(12));

        TaskDefinition Monthly(string name, int priority)
        {
            var (source, destination) = ServiceTests.Folders(name);
            var task = ServiceTests.NewTask(name, source, destination);
            task.Priority = priority;
            task.Schedule = new()
            {
                Type = ScheduleTypes.Monthly, DaysOfMonth = [due.Day],
                Times = [due.ToString("HH:mm", CultureInfo.InvariantCulture)],
            };
            task = config.SaveTask(task, null, "local:test", due.AddHours(-2)).Saved;
            db.SetLastSlot(task.Id, due.AddHours(-1));
            return task;
        }

        var first = Monthly("long", 50);
        var monthly = Monthly("monthly", 10);
        var cancelled = Monthly("cancelled", 1);
        var changed = Monthly("changed", 1);
        var disabled = Monthly("disabled", 1);
        var replaced = Monthly("replaced", 1);
        var revoked = ApprovedTask(config, monthly.Schedule, due);
        db.SetLastSlot(revoked.Id, due.AddHours(-1));
        var manual = ServiceTests.NewTask("manual", TestPlace.NewFolder("manual"), TestPlace.NewFolder("target"));
        manual = config.SaveTask(manual, null, "local:test", due).Saved;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromMinutes(2));
        var token = lifetime.Token;
        using (var block = CancellationTokenSource.CreateLinkedTokenSource(token))
        using (var service = StartWith(new HoldFirstRun(block.Token)))
        {
            await service.StartAsync(block.Token);
            try
            {
                await service.Ready.WaitAsync(token);
                while (db.GetLastSlot(revoked.Id) != due || db.GetHistory(first.Id, 1).Count == 0)
                {
                    await Task.Delay(20, token);
                }
                Assert.Contains(service.GetSnapshot().Queue, q => q.TaskId == monthly.Id && q.ScheduledFor == due);
                Assert.Empty(db.GetHistory(monthly.Id, 1));
                Assert.True(service.Stop(cancelled.Id, "test").Ok);
                Assert.True(service.RunTask(new TaskRequest { TaskId = manual.Id }, "test").Ok);
                changed.Comment = "unreviewed revision";
                service.SaveTask(new TaskSaveRequest { Task = changed, BaseRevision = changed.Revision }, "test", null);
                service.EnableTasks(new TasksEnableRequest { TaskIds = [disabled.Id], Enabled = false }, "test");
                Assert.DoesNotContain(service.GetSnapshot().Queue, q => q.TaskId == changed.Id || q.TaskId == disabled.Id);
                Assert.True(service.RunTask(new TaskRequest { TaskId = changed.Id }, "test").Ok);
                if (stopAll)
                {
                    Assert.True(service.StopAll("test").Ok);
                }
            }
            finally
            {
                await block.CancelAsync();
                await service.StopAsync(token);
            }
        }

        Assert.Empty(db.GetHistory(monthly.Id, 1));
        Assert.Equal(due, db.GetLastSlot(monthly.Id));
        var pending = db.PendingScheduledRuns();
        Assert.Equal(stopAll ? [] : new[] { monthly.Id, replaced.Id, revoked.Id }, pending.Select(p => p.TaskId));
        Assert.NotNull(ApplicationVault.Read(revoked));
        ApplicationVault.Forget(revoked);
        Assert.Null(ApplicationVault.Read(revoked));
        // Simulate replacing a saved task without asking the running service to clean up its queue.
        config.Load();
        replaced.Destinations[0].Path = TestPlace.NewFolder("new-target");
        config.SaveTask(replaced, replaced.Revision, "local:test", DateTimeOffset.UtcNow);
        using var restart = StartWith(NullLogger<AgentService>.Instance);
        await restart.StartAsync(token);
        try
        {
            await restart.Ready.WaitAsync(token);
            while (restart.GetSnapshot().Queue.Count > 0 || restart.GetSnapshot().Current is not null)
            {
                await Task.Delay(50, token);
            }
            Assert.Empty(db.PendingScheduledRuns());
            if (stopAll)
            {
                Assert.Empty(db.GetHistory(monthly.Id, 1));
            }
            else
            {
                var run = Assert.Single(db.GetHistory(monthly.Id, 3));
                Assert.Equal(due, run.ScheduledFor);
                Assert.Equal(RunTriggers.CatchUp, run.Trigger);
                Assert.Equal(RunStatuses.Success, run.Status);
            }
            Assert.Single(db.GetHistory(first.Id, 3));
            foreach (var task in new[] { cancelled, changed, disabled, replaced, manual, revoked })
            {
                Assert.Empty(db.GetHistory(task.Id, 1));
                Assert.DoesNotContain(restart.GetSnapshot().Queue, q => q.TaskId == task.Id);
            }
        }
        finally
        {
            await restart.StopAsync(token);
        }
    }

    private static TaskDefinition ApprovedTask(ConfigStore config, ScheduleOptions schedule, DateTimeOffset due)
    {
        var template = new TaskDefinition
        {
            Name = "Revocable " + TaskDefinition.NewId(), Revision = 1, BackupType = BackupTypes.Full,
            Schedule = schedule, Destinations = [new() { Path = TestPlace.NewFolder("target") }],
            DbServers = [new() { Engine = DbEngines.MariaDb, AllDatabases = false, Include = ["site"] }],
        };
        var request = new ApplicationRequest("plan", template.Id, 1)
        {
            Kind = "wordpress", Name = template.Name, Root = TestPlace.NewFolder("site"),
        };
        var input = new ApprovalInput(request, "layout", null, true, schedule, template.Destinations);
        var destination = new ApplicationDestination(Guid.Parse(template.Destinations[0].Id), "unknown", null, null, null, null);
        var status = new ApplicationStatus(Guid.Parse(template.Id), 1, input.Sign(), false, "ready", null, null, [destination]);
        var plan = new ApprovedApplication(input, template, status, []);
        var task = config.SaveApplication(plan.Shell(), null, config.ConfigRevision, "local:test", due.AddHours(-2)).Saved;
        ApplicationVault.Write(task, plan);
        return task;
    }

    private static AgentService StartWith(ILogger<AgentService> logger) => new(new ServiceInfo(RunMode.Console), new AgentEvents(), logger);

    // Hold the runner after it records the first start. The real scheduler, database and shutdown still run.
    private sealed class HoldFirstRun(CancellationToken token) : ILogger<AgentService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == CustosEventIds.TaskStarted)
            {
                token.WaitHandle.WaitOne();
            }
        }
    }
}
