using System.Globalization;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Storage;
using Custos.Core.Tests;
using Custos.Linux.Analysis;
using Custos.Service;
using Custos.Service.Agent;
using Custos.Service.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

[Collection(ApplicationRestartGroup.Name)]
public sealed class ScheduledRestartTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Set(DateTimeOffset now) => Interlocked.Exchange(ref _ticks, now.UtcTicks);
    }

    private static TaskDefinition SaveMonthly(ConfigStore config, string name, DateTimeOffset due, int priority = 0, bool catchUp = true)
    {
        var (source, destination) = ServiceTests.Folders(name);
        var task = ServiceTests.NewTask(name, source, destination);
        var local = due.ToLocalTime();
        task.Priority = priority;
        task.Schedule = new()
        {
            Type = ScheduleTypes.Monthly, DaysOfMonth = [local.Day], CatchUp = catchUp,
            Times = [local.ToString("HH:mm", CultureInfo.InvariantCulture)],
        };
        return config.SaveTask(task, null, "local:test", due.AddHours(-2)).Saved;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_monthly_slot_survives_a_clock_rollback_without_running_early_or_blocking_other_work(bool stopAll)
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires private service data.");
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var token = TestContext.Current.CancellationToken;
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var db = new AgentDatabase(DataFolders.DatabaseFile);
        var due = new DateTimeOffset(DateTime.Now.Date.AddHours(12));
        var clock = new Clock(due.AddMinutes(-1));

        var monthly = SaveMonthly(config, "monthly", due, 50);
        var cancelled = SaveMonthly(config, "cancelled", due, 50);
        var changed = SaveMonthly(config, "changed", due, 50);
        var revoked = ApprovedTask(config, monthly.Schedule, due);
        var (source, destination) = ServiceTests.Folders("other");
        var other = config.SaveTask(ServiceTests.NewTask("other", source, destination), null, "local:test", due.AddHours(-2)).Saved;
        // The previous service accepted these slots at noon. Its replacement sees 11:59.
        foreach (var task in new[] { monthly, cancelled, changed, revoked })
        {
            Assert.True(db.QueueScheduledRun(ScheduledRun.For(task, RunTriggers.Schedule, due, due)));
        }

        using (var service = StartWith(NullLogger<AgentService>.Instance, clock))
        {
            await service.StartAsync(token);
            try
            {
                await service.Ready.WaitAsync(token);
                Assert.Contains(db.PendingScheduledRuns(), p => p.TaskId == monthly.Id && p.ScheduledFor == due);
                Assert.True(service.RunTask(new TaskRequest { TaskId = other.Id }, "test").Ok);
                await Waiting.Until(() => db.GetHistory(other.Id, 1).SingleOrDefault()?.Status == RunStatuses.Success, "lower priority backup");
                Assert.Empty(db.GetHistory(monthly.Id, 1));
                Assert.Contains(service.GetSnapshot().Queue, q => q.TaskId == monthly.Id && q.ScheduledFor == due);
                Assert.Contains(service.GetSnapshot().Queue, q => q.TaskId == revoked.Id);
                Assert.NotNull(ApplicationVault.Read(revoked));
                Assert.True(service.Stop(cancelled.Id, "test").Ok);
                changed.Comment = "another revision";
                service.SaveTask(new TaskSaveRequest { Task = changed, BaseRevision = changed.Revision }, "test", null);
                ApplicationVault.Forget(revoked);
                if (stopAll)
                {
                    Assert.True(service.StopAll("test").Ok);
                }

                clock.Set(due);
                var ids = new[] { monthly.Id, cancelled.Id, changed.Id, revoked.Id };
                await Waiting.Until(() =>
                {
                    var state = service.GetSnapshot();
                    return !state.Queue.Any(q => ids.Contains(q.TaskId)) && (state.Current is null || !ids.Contains(state.Current.TaskId));
                }, "due slots");
                Assert.DoesNotContain(db.PendingScheduledRuns(), slot => ids.Contains(slot.TaskId));
                Assert.Equal(due, db.GetLastSlot(monthly.Id));
                Assert.Equal(stopAll ? 0 : 1, db.GetHistory(monthly.Id, 2).Count);
            }
            finally
            {
                await service.StopAsync(token);
            }
        }

        using var restart = StartWith(NullLogger<AgentService>.Instance, clock);
        await restart.StartAsync(token);
        try
        {
            await restart.Ready.WaitAsync(token);
            Assert.True(restart.RunTask(new TaskRequest { TaskId = other.Id }, "test").Ok);
            await Waiting.Until(() => db.GetHistory(other.Id, 2).Count(run => run.Status == RunStatuses.Success) == 2, "restart after due time");
            if (stopAll)
            {
                Assert.Empty(db.GetHistory(monthly.Id, 1));
            }
            else
            {
                var run = Assert.Single(db.GetHistory(monthly.Id, 2));
                Assert.Equal(RunStatuses.Success, run.Status);
                Assert.Equal(due, run.StartedAt);
                Assert.Equal(due, run.ScheduledFor);
                Assert.Equal(RunTriggers.Schedule, run.Trigger);
            }
            foreach (var task in new[] { cancelled, changed, revoked })
            {
                Assert.Empty(db.GetHistory(task.Id, 1));
            }
        }
        finally
        {
            await restart.StopAsync(token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovered_future_slots_check_lateness_once_even_while_another_backup_runs(bool catchUp)
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires private service data.");
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var token = TestContext.Current.CancellationToken;
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var db = new AgentDatabase(DataFolders.DatabaseFile);
        var corrected = new DateTimeOffset(DateTime.Now.Date.AddHours(12).AddMinutes(10));
        var limit = catchUp ? TimeSpan.FromDays(7) : TimeSpan.FromMinutes(5);
        var expiredAt = catchUp ? corrected.AddDays(-7).AddMinutes(-1) : corrected.AddMinutes(-10);
        var start = expiredAt.AddMinutes(-1);
        var clock = new Clock(start);

        TaskDefinition Pending(string name, DateTimeOffset due)
        {
            var task = SaveMonthly(config, name, due, catchUp: catchUp);
            Assert.True(db.QueueScheduledRun(ScheduledRun.For(task, RunTriggers.Schedule, due, due)));
            return task;
        }

        var first = Pending("first", start);
        var ordinary = Pending("already-due", start);
        var boundary = Pending("boundary", corrected - limit);
        var expired = Pending("expired", expiredAt);
        using var block = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var service = StartWith(new HoldFirstRun(block.Token), clock);
        await service.StartAsync(token);
        try
        {
            await service.Ready.WaitAsync(token);
            await Waiting.Until(() => db.GetHistory(first.Id, 1).Count != 0, "blocking backup");
            Assert.Contains(service.GetSnapshot().Queue, q => q.TaskId == expired.Id);
            clock.Set(corrected);
            // A configuration notification wakes the scheduler while the runner is occupied.
            var wake = ServiceTests.NewTask("wake", TestPlace.NewFolder("manual"), TestPlace.NewFolder("target"));
            service.SaveTask(new TaskSaveRequest { Task = wake }, "test", null);
            string reason = Messages.Format(catchUp ? Messages.MissedTooOld : Messages.MissedNoCatchUp,
                expired.Name, expiredAt.ToLocalTime().ToString("g", Messages.FormatCulture));
            await Waiting.Until(() => service.GetRecentLog().Any(line => line.TaskId == expired.Id
                && line.Text.Contains(reason, StringComparison.Ordinal)), "reason for skipping the expired slot");
            Assert.DoesNotContain(db.PendingScheduledRuns(), slot => slot.TaskId == expired.Id);
            Assert.Equal(expiredAt, db.GetLastSlot(expired.Id));

            // Crossing the threshold while waiting for the runner must not invalidate accepted work.
            clock.Set(corrected.AddMinutes(10));
            await block.CancelAsync();
            foreach (var task in new[] { ordinary, boundary })
            {
                await Waiting.Until(() => db.GetHistory(task.Id, 1).SingleOrDefault()?.Status == RunStatuses.Success, task.Name);
                Assert.Single(db.GetHistory(task.Id, 2));
            }
            Assert.Empty(db.GetHistory(expired.Id, 1));
        }
        finally
        {
            await block.CancelAsync();
            await service.StopAsync(token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_expiry_delete_blocks_only_its_own_slot_and_retries_the_refusal(bool lateAtStartup)
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires private service data.");
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var token = TestContext.Current.CancellationToken;
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var db = new AgentDatabase(DataFolders.DatabaseFile);
        var due = new DateTimeOffset(DateTime.Now.Date.AddHours(12));
        var clock = new Clock(due.AddMinutes(lateAtStartup ? 10 : -1));

        var expired = SaveMonthly(config, "failed-delete", due, 50, catchUp: false);
        var other = SaveMonthly(config, "still-due", due.AddMinutes(10), 1, catchUp: false);
        db.SetLastSlot(other.Id, due.AddMinutes(-1));
        var pending = ScheduledRun.For(expired, RunTriggers.Schedule, due, due);
        Assert.True(db.QueueScheduledRun(pending));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DataFolders.DatabaseFile, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TRIGGER reject_expiry BEFORE DELETE ON scheduled_runs
            WHEN OLD.task_id = '{Guid.Parse(expired.Id)}' BEGIN SELECT RAISE(ABORT, 'unavailable'); END;
            """;
        command.ExecuteNonQuery();
        using var service = StartWith(NullLogger<AgentService>.Instance, clock);
        try
        {
            await service.StartAsync(token);
            await service.Ready.WaitAsync(token);
            Assert.Contains(service.GetSnapshot().Queue, q => q.TaskId == expired.Id);
            clock.Set(due.AddMinutes(10));
            var manual = ServiceTests.NewTask("manual", TestPlace.NewFolder("manual"), TestPlace.NewFolder("target"));
            manual = service.SaveTask(new TaskSaveRequest { Task = manual }, "test", null);
            Assert.True(service.RunTask(new TaskRequest { TaskId = manual.Id }, "test").Ok);
            foreach (var task in new[] { manual, other })
            {
                await Waiting.Until(() => db.GetHistory(task.Id, 1).SingleOrDefault()?.Status == RunStatuses.Success, task.Name);
            }
            Assert.Contains(db.PendingScheduledRuns(), slot => slot.TaskId == expired.Id && slot.Expired);
            Assert.Empty(db.GetHistory(expired.Id, 1));

            // A second correction must not turn a refused slot back into an on-time one.
            clock.Set(due);
            command.CommandText = "DROP TRIGGER reject_expiry";
            command.ExecuteNonQuery();
            service.SaveTask(new TaskSaveRequest { Task = manual, BaseRevision = manual.Revision }, "test", null);
            string reason = Messages.Format(Messages.MissedNoCatchUp, expired.Name, due.ToString("g", Messages.FormatCulture));
            await Waiting.Until(() => service.GetRecentLog().Any(line => line.TaskId == expired.Id
                && line.Text.Contains(reason, StringComparison.Ordinal)), "retried expiry");
            Assert.DoesNotContain(db.PendingScheduledRuns(), slot => slot.TaskId == expired.Id);
            Assert.Equal(due, db.GetLastSlot(expired.Id));
            Assert.Empty(db.GetHistory(expired.Id, 1));
        }
        finally
        {
            try
            {
                await service.StopAsync(token);
            }
            finally
            {
                command.CommandText = "DROP TRIGGER IF EXISTS reject_expiry";
                command.ExecuteNonQuery();
                db.CancelScheduledRun(pending);
            }
        }
    }

    [Fact]
    public async Task An_expired_monthly_slot_cannot_revive_after_a_failed_delete_restart_and_clock_rollback()
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires private service data.");
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var token = TestContext.Current.CancellationToken;
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var db = new AgentDatabase(DataFolders.DatabaseFile);
        var due = new DateTimeOffset(DateTime.Now.Date.AddHours(12));
        var clock = new Clock(due.AddMinutes(10));
        var expired = SaveMonthly(config, "expiry-restart", due, 50, catchUp: false);
        var pending = ScheduledRun.For(expired, RunTriggers.Schedule, due, due);
        var (source, destination) = ServiceTests.Folders("after-expiry");
        var other = config.SaveTask(ServiceTests.NewTask("after-expiry", source, destination), null, "local:test", due).Saved;

        async Task RunService(bool restarted)
        {
            using var service = StartWith(NullLogger<AgentService>.Instance, clock);
            await service.StartAsync(token);
            try
            {
                await service.Ready.WaitAsync(TimeSpan.FromSeconds(60), token);
                if (!restarted)
                {
                    Assert.Contains(service.GetSnapshot().Queue, q => q.TaskId == expired.Id && q.ScheduledFor == due);
                    return;
                }

                // A lower priority run proves the runner has had a chance to process the recovered slot.
                Assert.True(service.RunTask(new TaskRequest { TaskId = other.Id }, "test").Ok);
                await Waiting.Until(() => db.GetHistory(other.Id, 1).SingleOrDefault()?.Status == RunStatuses.Success, "backup after clock rollback");
                Assert.DoesNotContain(service.GetSnapshot().Queue, q => q.TaskId == expired.Id);
                string reason = Messages.Format(Messages.MissedNoCatchUp, expired.Name, due.ToString("g", Messages.FormatCulture));
                Assert.Contains(service.GetRecentLog(), line => line.TaskId == expired.Id && line.Text.Contains(reason, StringComparison.Ordinal));
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DataFolders.DatabaseFile, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TRIGGER reject_expiry_restart BEFORE DELETE ON scheduled_runs
            WHEN OLD.task_id = '{Guid.Parse(expired.Id)}' BEGIN SELECT RAISE(ABORT, 'unavailable'); END;
            """;
        command.ExecuteNonQuery();
        try
        {
            Assert.True(db.QueueScheduledRun(pending));
            await RunService(restarted: false);
            Assert.Contains(db.PendingScheduledRuns(), slot => slot.TaskId == expired.Id && slot.Expired);
            Assert.Empty(db.GetHistory(expired.Id, 1));

            command.CommandText = "DROP TRIGGER reject_expiry_restart";
            command.ExecuteNonQuery();
            clock.Set(due.AddMinutes(1));
            await RunService(restarted: true);
            Assert.DoesNotContain(db.PendingScheduledRuns(), slot => slot.TaskId == expired.Id);
            Assert.Equal(due, db.GetLastSlot(expired.Id));
            Assert.Empty(db.GetHistory(expired.Id, 1));
        }
        finally
        {
            command.CommandText = "DROP TRIGGER IF EXISTS reject_expiry_restart";
            command.ExecuteNonQuery();
            db.CancelScheduledRun(pending);
        }
    }

    [Fact]
    public async Task A_failed_monthly_start_survives_restart_and_runs_once_after_the_database_recovers()
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires private service data.");
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var token = TestContext.Current.CancellationToken;
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var db = new AgentDatabase(DataFolders.DatabaseFile);
        var due = new DateTimeOffset(DateTime.Now.Date.AddHours(12));
        var clock = new Clock(due);
        var monthly = SaveMonthly(config, "failed-start", due, TaskDefinition.PriorityLimit);
        var pending = ScheduledRun.For(monthly, RunTriggers.Schedule, due, due);
        ScheduledRun? neighbour = null;

        async Task WithAgent(ILogger<AgentService> logger, Func<AgentService, Task> test)
        {
            using var service = StartWith(logger, clock);
            await service.StartAsync(token);
            try
            {
                await service.Ready.WaitAsync(TimeSpan.FromSeconds(60), token);
                await test(service);
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }
        }

        void CheckPending()
        {
            Assert.Contains(pending, db.PendingScheduledRuns());
            Assert.Equal(due, db.GetLastSlot(monthly.Id));
            Assert.Empty(db.GetHistory(monthly.Id, 1));
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DataFolders.DatabaseFile, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        // The start transaction has already deleted the pending row when this write fails.
        command.CommandText = $"""
            CREATE TRIGGER reject_monthly_start BEFORE INSERT ON runs
            WHEN NEW.task_id = '{Guid.Parse(monthly.Id)}' AND NEW.status IS NULL
            BEGIN SELECT RAISE(ABORT, 'monthly start unavailable'); END;
            """;
        command.ExecuteNonQuery();
        try
        {
            Assert.True(db.QueueScheduledRun(pending));
            var first = new StartFailureLog();
            await WithAgent(first, _ => Waiting.Until(() => first.Failures > 0, "first failed monthly start"));
            CheckPending();

            // Both slots are ready when the replacement service starts. The lower priority one
            // must start between the first failure and the next retry, with the trigger still active.
            config.Load();
            var other = SaveMonthly(config, "neighbour", due, TaskDefinition.PriorityLimit - 1);
            neighbour = ScheduledRun.For(other, RunTriggers.Schedule, due, due);
            Assert.True(db.QueueScheduledRun(neighbour));
            var restarted = new StartFailureLog(other.Name);
            await WithAgent(restarted, async service =>
            {
                await Waiting.Until(() => db.GetHistory(other.Id, 1).SingleOrDefault()?.Status == RunStatuses.Success, "neighbouring backup");
                Assert.Equal(1, restarted.FailuresAtOtherStart);
                Assert.Contains(service.GetSnapshot().Queue, q => q.TaskId == monthly.Id && q.ScheduledFor == due);
                CheckPending();
                command.CommandText = "DROP TRIGGER reject_monthly_start";
                command.ExecuteNonQuery();
                await Waiting.Until(() => db.GetHistory(monthly.Id, 1).SingleOrDefault()?.Status == RunStatuses.Success, "monthly retry");
            });

            // A lower priority manual run lets the restarted runner process any spurious replay first.
            await WithAgent(NullLogger<AgentService>.Instance, async service =>
            {
                Assert.True(service.RunTask(new TaskRequest { TaskId = other.Id }, "test").Ok);
                await Waiting.Until(() => db.GetHistory(other.Id, 3).Any(r => r.Trigger == RunTriggers.Manual
                    && r.Status == RunStatuses.Success), "restart after retry");
            });
            Assert.Single(db.GetHistory(other.Id, 3), r => r.Trigger == RunTriggers.Schedule);
            Assert.DoesNotContain(db.PendingScheduledRuns(), slot => slot.TaskId == monthly.Id || slot.TaskId == other.Id);
            Assert.Equal(due, db.GetLastSlot(monthly.Id));
            var run = Assert.Single(db.GetHistory(monthly.Id, 2));
            Assert.Equal(RunStatuses.Success, run.Status);
            Assert.Equal(RunTriggers.Schedule, run.Trigger);
            Assert.Equal(due, run.ScheduledFor);
        }
        finally
        {
            command.CommandText = "DROP TRIGGER IF EXISTS reject_monthly_start";
            command.ExecuteNonQuery();
            db.CancelScheduledRun(pending);
            if (neighbour is not null)
            {
                db.CancelScheduledRun(neighbour);
            }
        }
    }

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
            var task = SaveMonthly(config, name, due, priority);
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

    private static AgentService StartWith(ILogger<AgentService> logger, TimeProvider? clock = null) =>
        new(new ServiceInfo(RunMode.Console), new AgentEvents(), logger) { ScheduleClock = clock ?? TimeProvider.System };

    private sealed class StartFailureLog(string? other = null) : ILogger<AgentService>
    {
        private int _failures;
        private int _atOtherStart;
        public int Failures => Volatile.Read(ref _failures);
        public int FailuresAtOtherStart => Volatile.Read(ref _atOtherStart);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is SqliteException ex && ex.Message.Contains("monthly start unavailable", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _failures);
            }
            else if (other is not null && eventId.Id == CustosEventIds.TaskStarted && formatter(state, exception).Contains(other, StringComparison.Ordinal))
            {
                Volatile.Write(ref _atOtherStart, Failures);
            }
        }
    }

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
