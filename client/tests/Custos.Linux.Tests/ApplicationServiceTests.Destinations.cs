using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Agent;

namespace Custos.Linux.Tests;

public sealed partial class ApplicationServiceTests
{
    [Fact]
    public async Task A_new_template_path_requires_a_new_preview_and_explicit_replacement()
    {
        var request = await Template(new ApplicationLab());
        var first = await Send(request);
        var shell = (await Send(request with { Accept = first.PlanId })).Task!;
        var replace = request with { ReplaceId = shell.Id, ReplaceRevision = shell.Revision };
        var preview = await Send(replace);
        var template = Assert.Single((await service.SnapshotAsync()).Tasks, t => t.Id == request.TaskId);
        string other = TestPlace.NewFolder("alternate");
        template.Destinations[1].Path = other;
        var updated = await service.SaveAsync(template, template.Revision);

        await Assert.ThrowsAsync<ServiceRequestException>(() => Send(replace with { Accept = preview.PlanId }));
        var revised = replace with { Revision = updated.Revision };
        await Assert.ThrowsAsync<ServiceRequestException>(() => Send(revised with { Accept = preview.PlanId }));
        var next = await Send(revised);
        Assert.NotEqual(preview.PlanId, next.PlanId);
        Assert.Equal(other, next.Task!.Destinations[1].Path);

        // A preview alone cannot change either copy of the previously approved task.
        Assert.Equal(RunStatuses.Success, (await service.RunAsync(shell.Id)).Status);
        Assert.All(shell.Destinations, d => Assert.Single(Directory.GetDirectories(d.Path)));
        Assert.Empty(Directory.GetFileSystemEntries(other));
        var replaced = (await Send(revised with { Accept = next.PlanId })).Task!;
        Assert.Equal(shell.Id, replaced.Id);
        Assert.Equal(shell.Revision + 1, replaced.Revision);
        Assert.Equal(RunStatuses.Success, (await service.RunAsync(replaced.Id)).Status);
        Assert.Equal(2, Directory.GetDirectories(shell.Destinations[0].Path).Length);
        Assert.Single(Directory.GetDirectories(shell.Destinations[1].Path));
        Assert.Single(Directory.GetDirectories(other));
    }

    [Fact]
    public async Task Neither_another_valid_profile_nor_a_direct_task_edit_can_reuse_a_local_approval()
    {
        var lab = new ApplicationLab();
        var request = await Template(lab);
        var planned = await Send(request);
        string other = TestPlace.NewFolder("unapproved");
        var mail = request with { Kind = "dovecot", Root = lab.Mail };
        Assert.NotEqual(planned.PlanId, (await Send(mail)).PlanId);
        await Assert.ThrowsAsync<ServiceRequestException>(() => Send(mail with { Accept = planned.PlanId }));
        await Assert.ThrowsAsync<ServiceRequestException>(() => Send(request with { Accept = planned.PlanId, Destination = other }));
        var shell = (await Send(request with { Accept = planned.PlanId })).Task!;
        var edited = shell.Clone();
        edited.Destinations[1].Path = other;
        Assert.Null(ApplicationVault.Read(edited));
        await Assert.ThrowsAsync<ServiceRequestException>(() => service.SaveAsync(edited, shell.Revision));

        var saved = ApplicationVault.Read(shell)!;
        var swapped = saved.Input with { Profile = ProfileCatalog.Find("dovecot")!.Pin };
        try
        {
            // Simulate an inconsistent local record after a rollback. Keep the outer encryption valid.
            ApplicationVault.Write(shell, saved with { Input = swapped });
            await AssertBlockedAsync(shell);
        }
        finally
        {
            ApplicationVault.Write(shell, saved);
        }

        Assert.Empty(Directory.GetFileSystemEntries(other));
        Assert.Equal(RunStatuses.Success, (await service.RunAsync(shell.Id)).Status);
        Assert.All(shell.Destinations, d => Assert.Single(Directory.GetDirectories(d.Path)));
        Assert.Empty(Directory.GetFileSystemEntries(other));
    }

    [Fact]
    public async Task A_detached_template_cannot_reassign_destination_ids_or_add_delivery_options()
    {
        var request = await Template(new ApplicationLab());
        var shell = (await Send(request with { Accept = (await Send(request)).PlanId })).Task!;
        var saved = ApplicationVault.Read(shell)!;
        Assert.NotSame(saved.Input.Destinations, saved.Template.Destinations);
        Assert.True(saved.Matches(shell));
        string other = TestPlace.NewFolder("unapproved");
        Refuse(d => d[1].Path = other);
        Refuse(d => d[1].Endpoint = "https://example.invalid");
        Refuse(d => d[0].CredentialId = TaskDefinition.NewId());
        Refuse(d => (d[0].Id, d[1].Id) = (d[1].Id, d[0].Id));

        // Reproducing the edited shell must not make it an approved task. The signed destination
        // list is independent of both copies and includes the mapping between IDs and paths.
        void Refuse(Action<List<TaskDestination>> edit)
        {
            var template = saved.Template.Clone();
            edit(template.Destinations);
            var altered = saved with { Template = template };
            Assert.Equal(saved.Status.PlanId, altered.Input.Sign());
            Assert.False(altered.Matches(shell));
            Assert.False(altered.Matches(altered.Shell()));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replacing_the_second_destination_or_its_parent_with_a_link_blocks_both_writes(bool parent)
    {
        var request = await Template(new ApplicationLab());
        var template = Assert.Single((await service.SnapshotAsync()).Tasks, t => t.Id == request.TaskId);
        string root = template.Destinations[1].Path;
        string child = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        template.Destinations[1].Path = child;
        var updated = await service.SaveAsync(template, template.Revision);
        request = request with { Revision = updated.Revision };
        var shell = (await Send(request with { Accept = (await Send(request)).PlanId })).Task!;
        string other = TestPlace.NewFolder("not-selected");
        string redirected = parent ? Directory.CreateDirectory(Path.Combine(other, "data")).FullName : other;
        string link = parent ? root : child;
        string original = link + ".original";
        Directory.Move(link, original);
        try
        {
            Directory.CreateSymbolicLink(link, other);
            await Assert.ThrowsAsync<ServiceRequestException>(() => Send(request));
            await AssertBlockedAsync(shell);
            Assert.Empty(Directory.GetFileSystemEntries(redirected));
            Assert.Empty(Directory.GetFileSystemEntries(parent ? Path.Combine(original, "data") : original));
        }
        finally
        {
            File.Delete(link);
            Directory.Move(original, link);
        }
        Assert.Equal(RunStatuses.Success, (await service.RunAsync(shell.Id)).Status);
        Assert.All(shell.Destinations, d => Assert.Single(Directory.GetDirectories(d.Path)));
        Assert.Empty(Directory.GetFileSystemEntries(redirected));
    }

    private async Task AssertBlockedAsync(TaskDefinition shell)
    {
        var check = await Send(new ApplicationRequest("check", shell.Id, shell.Revision));
        Assert.Equal("blocked", check.Status!.Readiness);
        Assert.Equal(RunStatuses.Error, (await service.RunAsync(shell.Id)).Status);
        Assert.All(shell.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
    }
}
