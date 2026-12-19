using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Cli;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class TaskPauseCliTests(ServiceFixture service)
{
    [Fact]
    public async Task Pause_and_resume_target_only_the_selected_running_task()
    {
        var (source, destination) = ServiceTests.Folders("cli-pause");
        var other = await service.SaveAsync(ServiceTests.NewTask("Other", source, TestPlace.NewFolder("other-pause-dst")));
        var definition = ServiceTests.NewTask("CLI pause", source, destination);
        // Keep the real run open while the CLI and the fixture use separate connections.
        string gate = Path.Combine(TestPlace.NewFolder("cli-pause-gate"), "wait.sh");
        File.WriteAllText(gate, "while [ ! -f \"$0.ready\" ]; do sleep 0.05; done\n");
        definition.Events.Pre.Add(new TaskEvent { Command = "/bin/sh", Args = $"\"{gate}\"", TimeoutS = 30 });
        var task = await service.SaveAsync(definition);
        Assert.Equal(0, await Commands.RunAsync(["run", task.Id]));
        try
        {
            var started = await ServiceFixture.WaitAsync(service.SnapshotAsync, s => s.Current?.TaskId == task.Id);
            Assert.Equal(1, await Commands.RunAsync(["pause", other.Name]));
            Assert.False((await service.SnapshotAsync()).Current!.Paused);
            Assert.Equal(0, await Commands.RunAsync(["pause", task.Id]));
            Assert.Equal(1, await Commands.RunAsync(["pause", task.Name]));
            Assert.Equal(1, await Commands.RunAsync(["resume", other.Id]));
            Assert.True((await service.SnapshotAsync()).Current!.Paused);
            Assert.Equal(0, await Commands.RunAsync(["resume", task.Name]));
            var resumed = (await service.SnapshotAsync()).Current!;
            Assert.Equal(started.Current!.RunId, resumed.RunId);
            Assert.False(resumed.Paused);
            File.WriteAllText(gate + ".ready", "");
            var finished = await ServiceFixture.WaitAsync(service.SnapshotAsync,
                s => s.States.Single(t => t.TaskId == task.Id).LastRun?.RunId == resumed.RunId && s.Current is null);
            var result = finished.States.Single(t => t.TaskId == task.Id).LastRun!;
            Assert.Equal(RunStatuses.Success, result.Status);
            Assert.True(result.FilesProcessed > 0);
            Assert.Equal(1, await Commands.RunAsync(["resume", task.Id]));
        }
        finally
        {
            File.WriteAllText(gate + ".ready", "");
            if ((await service.SnapshotAsync()).Current?.TaskId == task.Id)
            {
                await service.RequestAsync(PipeProtocol.Methods.RunStop, new RunControlRequest { TaskId = task.Id },
                    IpcJsonContext.Default.RunControlRequest, IpcJsonContext.Default.OkResult);
                await ServiceFixture.WaitAsync(service.SnapshotAsync, s => s.Current?.TaskId != task.Id);
            }
        }
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    public async Task A_single_task_is_required(string command)
    {
        Assert.Equal(0, await Commands.RunAsync([command, "--help"]));
        Assert.Equal(1, await Commands.RunAsync([command]));
        Assert.Equal(1, await Commands.RunAsync([command, "--all"]));
        Assert.Equal(1, await Commands.RunAsync([command, Guid.NewGuid().ToString()]));
    }
}
