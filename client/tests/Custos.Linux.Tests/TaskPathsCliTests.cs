using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Cli;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class TaskPathsCliTests(ServiceFixture service)
{
    [Fact]
    public async Task Reading_and_repeating_a_setting_keep_the_revision_and_a_change_only_updates_shortening()
    {
        Assert.SkipUnless(service.Hello.IsAdmin, "Changing tasks needs root or a member of sudo.");
        var (source, destination) = ServiceTests.Folders("cli-path-setting");
        var definition = ServiceTests.NewTask("Path setting", source, destination);
        definition.Comment = "Preserve the rest of the task";
        definition.Filters.Exclude.Add("*.cache");
        // A task created on Monitor can have no profile for expanding %HOME%.
        var initial = (await service.RequestAsync(PipeProtocol.Methods.TaskSave,
            new TaskSaveRequest { Task = definition, PreserveUnassignedProfile = true },
            IpcJsonContext.Default.TaskSaveRequest, IpcJsonContext.Default.TaskSaveResult)).Task;
        Assert.Null(initial.ProfileSid);
        Assert.Equal(0, await Commands.RunAsync(["paths", initial.Name]));
        Assert.Equal(0, await Commands.RunAsync(["paths", initial.Id, "--shorten", "off"]));
        Assert.Equal(initial.Revision, (await Saved(initial.Id)).Revision);

        Assert.Equal(0, await Commands.RunAsync(["paths", initial.Name, "--shorten", "on"]));
        var changed = await Saved(initial.Id);
        Assert.True(changed.Layout.ShortenIncompatiblePaths);
        Assert.Equal(initial.Revision + 1, changed.Revision);
        Assert.Null(changed.ProfileSid);
        Assert.Equal(initial.Comment, changed.Comment);
        Assert.Equal(initial.Filters.Exclude, changed.Filters.Exclude);
        Assert.Equal(initial.Destinations.Single().Id, changed.Destinations.Single().Id);
        Assert.Equal(0, await Commands.RunAsync(["paths", initial.Id, "--shorten", "on"]));
        Assert.Equal(changed.Revision, (await Saved(initial.Id)).Revision);

        Assert.Equal(0, await Commands.RunAsync(["paths", initial.Id, "--shorten", "off"]));
        var final = await Saved(initial.Id);
        Assert.False(final.Layout.ShortenIncompatiblePaths);
        Assert.Null(final.ProfileSid);
        Assert.Equal(changed.Revision + 1, final.Revision);
        Assert.Null((await service.SnapshotAsync()).States.Single(s => s.TaskId == initial.Id).LastRun);
    }

    [Theory]
    [InlineData(BackupTypes.Full, ArchiveFormats.Zip)]
    [InlineData(BackupTypes.Full, ArchiveFormats.SevenZip)]
    [InlineData(BackupTypes.Mirror, ArchiveFormats.None)]
    public async Task Inapplicable_modes_refuse_on_and_allow_clearing_an_old_preference(string backupType, string format)
    {
        var (source, destination) = ServiceTests.Folders("cli-path-setting-inactive");
        var definition = ServiceTests.NewTask("Inactive path setting", source, destination);
        definition.BackupType = backupType;
        definition.Archive.Format = format;
        definition.Layout.ShortenIncompatiblePaths = true;
        var task = await service.SaveAsync(definition);
        Assert.Equal(0, await Commands.RunAsync(["paths", task.Id]));
        Assert.Equal(1, await Commands.RunAsync(["paths", task.Id, "--shorten", "on"]));
        Assert.Equal(task.Revision, (await Saved(task.Id)).Revision);
        Assert.Equal(0, await Commands.RunAsync(["paths", task.Id, "--shorten", "off"]));
        Assert.False((await Saved(task.Id)).Layout.ShortenIncompatiblePaths);
    }

    [Fact]
    public async Task An_ambiguous_name_cannot_change_either_task_and_an_ID_selects_one()
    {
        var (source, destination) = ServiceTests.Folders("cli-path-setting-duplicate");
        var task = await service.SaveAsync(ServiceTests.NewTask("Repeated name", source, destination));
        var other = ServiceTests.NewTask("Other", source, destination);
        other.Name = task.Name;
        other = await service.SaveAsync(other);
        Assert.Equal(1, await Commands.RunAsync(["paths", task.Name, "--shorten", "on"]));
        Assert.Equal(1, await Commands.RunAsync(["test", "--status", task.Name]));
        Assert.Equal(1, await Commands.RunAsync(["restore", "list", "--task", task.Name]));
        Assert.Equal(1, await Commands.RunAsync(["run", task.Name]));
        Assert.Equal(1, await Commands.RunAsync(["stop", task.Name]));
        Assert.Equal(task.Revision, (await Saved(task.Id)).Revision);
        Assert.Equal(other.Revision, (await Saved(other.Id)).Revision);
        Assert.Equal(0, await Commands.RunAsync(["paths", other.Id, "--shorten", "on"]));
        Assert.True((await Saved(other.Id)).Layout.ShortenIncompatiblePaths);
        Assert.False((await Saved(task.Id)).Layout.ShortenIncompatiblePaths);
    }

    [Fact]
    public async Task The_program_password_protects_changes_and_allows_read_only_status()
    {
        Assert.SkipWhen(TestPlace.Installed || !Console.IsInputRedirected, "Needs a private service and redirected input.");
        var (source, destination) = ServiceTests.Folders("cli-path-setting-protected");
        var task = await service.SaveAsync(ServiceTests.NewTask("Protected path setting", source, destination));
        await service.RequestAsync(PipeProtocol.Methods.PasswordSet, new PasswordRequest { Password = Guid.NewGuid().ToString("N") },
            IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult);
        try
        {
            Assert.Equal(0, await Commands.RunAsync(["paths", task.Id]));
            Assert.Equal(0, await Commands.RunAsync(["paths", task.Id, "--shorten", "off"]));
            Assert.Equal(1, await Commands.RunAsync(["paths", task.Id, "--shorten", "on"]));
            Assert.Equal(task.Revision, (await Saved(task.Id)).Revision);
        }
        finally
        {
            await service.RequestAsync(PipeProtocol.Methods.PasswordSet, new PasswordRequest(),
                IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult);
        }
    }

    [Fact]
    public async Task Unknown_tasks_and_invalid_arguments_return_a_request_error()
    {
        Assert.Equal(0, await Commands.RunAsync(["paths", "--help"]));
        Assert.Equal(1, await Commands.RunAsync(["paths"]));
        Assert.Equal(1, await Commands.RunAsync(["paths", "a", "--shorten"]));
        Assert.Equal(1, await Commands.RunAsync(["paths", "a", "--shorten", "auto"]));
        Assert.Equal(1, await Commands.RunAsync(["paths", Guid.NewGuid().ToString()]));
    }

    private async Task<TaskDefinition> Saved(string id) =>
        (await service.SnapshotAsync()).Tasks.Single(t => t.Id == id);
}
