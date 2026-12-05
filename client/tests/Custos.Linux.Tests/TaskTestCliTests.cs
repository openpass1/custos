using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Cli;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class TaskTestCliTests(ServiceFixture service)
{
    [Fact]
    public async Task Test_waits_for_a_fresh_report_and_status_reads_it_without_running_a_backup()
    {
        var (source, destination) = ServiceTests.Folders("cli-paths");
        var task = await service.SaveAsync(ServiceTests.NewTask("CLI path check", source, destination));
        Assert.Equal(0, await Commands.RunAsync(["test", task.Name]));
        var before = (await service.SnapshotAsync()).States.Single(s => s.TaskId == task.Id);
        var report = Assert.IsType<PathCheckInfo>(before.SourceVolume?.PathCheck);
        Assert.True(File.Exists(report.ReportPath));
        Assert.False(report.Incomplete);

        Assert.Equal(0, await Commands.RunAsync(["test", "--status", task.Id]));
        var after = (await service.SnapshotAsync()).States.Single(s => s.TaskId == task.Id);
        Assert.Equal(report.CheckedAt, after.SourceVolume!.PathCheck!.CheckedAt);
        Assert.Null(after.LastRun);
        Assert.Empty(Directory.GetFileSystemEntries(destination));

        // A fresh check must report the changed filesystem, even if the previous saved result was clean.
        Directory.Delete(destination);
        File.WriteAllText(destination, "a file cannot hold a backup");
        Assert.Equal(2, await Commands.RunAsync(["test", task.Id]));
        var failed = (await service.SnapshotAsync()).States.Single(s => s.TaskId == task.Id);
        Assert.True(failed.SourceVolume?.PathCheck?.CheckFailed);
        Assert.True(failed.SourceVolume?.PathCheck?.CheckedAt > report.CheckedAt);
        Assert.Equal(2, await Commands.RunAsync(["test", "--status", task.Name]));
        Assert.Null(failed.LastRun);
        Assert.Equal("a file cannot hold a backup", File.ReadAllText(destination));
    }

    [Fact]
    public async Task A_queued_check_stops_waiting_if_its_saved_task_changes()
    {
        var (source, destination) = ServiceTests.Folders("cli-paths-queue");
        var task = await service.SaveAsync(ServiceTests.NewTask("Queued check", source, destination));
        Assert.Equal(0, await Commands.RunAsync(["test", task.Id]));
        var busy = ServiceTests.NewTask("Holds the scan queue", source, TestPlace.NewFolder("other-dst"));
        busy.Events.Pre.Add(new TaskEvent { Kind = TaskEventKinds.Run, Command = "/bin/sleep", Args = "30" });
        busy = await service.SaveAsync(busy);
        await service.RequestAsync(PipeProtocol.Methods.TaskRun, new TaskRequest { TaskId = busy.Id },
            IpcJsonContext.Default.TaskRequest, IpcJsonContext.Default.OkResult);
        try
        {
            await ServiceFixture.WaitAsync(service.SnapshotAsync, s => s.Current?.TaskId == busy.Id);
            var pending = Commands.RunAsync(["test", task.Id]);
            await ServiceFixture.WaitAsync(service.SnapshotAsync, s => s.States.Single(t => t.TaskId == task.Id).SourceVolume?.Queued == true);
            Assert.Equal(3, await Commands.RunAsync(["test", "--status", task.Name]));
            task.Comment = "Changed while queued";
            await service.SaveAsync(task, task.Revision);
            Assert.Equal(1, await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        }
        finally
        {
            await service.RequestAsync(PipeProtocol.Methods.RunStop, new RunControlRequest { TaskId = busy.Id },
                IpcJsonContext.Default.RunControlRequest, IpcJsonContext.Default.OkResult);
            await ServiceFixture.WaitAsync(service.SnapshotAsync, s => s.Current?.TaskId != busy.Id);
        }
    }

    [Fact]
    public async Task A_missing_task_or_argument_returns_a_request_error()
    {
        Assert.Equal(1, await Commands.RunAsync(["test"]));
        Assert.Equal(1, await Commands.RunAsync(["test", "--status"]));
        Assert.Equal(1, await Commands.RunAsync(["test", Guid.NewGuid().ToString()]));
    }
}
