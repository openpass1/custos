using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed partial class ApplicationServiceTests(ServiceFixture service)
{
    private Task<ApplicationResponse> Send(ApplicationRequest request) =>
        service.RequestAsync(ApplicationRequest.Method, request, ApplicationJson.Default.ApplicationRequest,
            ApplicationJson.Default.ApplicationResponse);

    private Task<ApplicationRequest> Template(ApplicationLab lab, bool mail = false) => CreateTemplate(service, lab, mail);

    internal static async Task<ApplicationRequest> CreateTemplate(ServiceFixture agent, ApplicationLab lab, bool mail = false)
    {
        string bin = TestPlace.NewFolder("application-tools");
        Tool("mariadb", "printf '11.4-MariaDB\\tNULL\\t3411\\t0\\nshop\\nmail\\nother\\n'");
        Tool("mariadb-dump", "printf 'SELECT 1;\\n-- Dump completed on 2026-11-01 10:00:00\\n'");
        var template = await agent.SaveAsync(new TaskDefinition
        {
            Name = "DB " + Path.GetFileName(lab.Root),
            Enabled = false,
            Schedule = new() { Type = ScheduleTypes.Manual },
            DbServers = [new() { Engine = DbEngines.MariaDb, Port = 3411, BinDir = bin }],
            Destinations = [new() { Path = TestPlace.NewFolder("first") }, new() { Path = TestPlace.NewFolder("second") }],
        });
        return new("plan", template.Id, template.Revision)
        {
            Kind = mail ? "dovecot" : "wordpress", Name = "App " + Path.GetFileName(lab.Root), Root = mail ? lab.Mail : lab.Site,
        };

        void Tool(string name, string command)
        {
            string path = Path.Combine(bin, name);
            File.WriteAllText(path, "#!/bin/sh\n" + command + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task Only_local_admin_can_approve_the_exact_preview_and_replace_its_current_revision()
    {
        if (!service.Hello.IsAdmin)
        {
            var denied = await Assert.ThrowsAsync<ServiceRequestException>(() =>
                Send(new("check", TaskDefinition.NewId(), 1)));
            Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            return;
        }

        var request = await Template(new ApplicationLab());
        var preview = await Send(request);
        Assert.Equal("preview", preview.State);
        var profile = Assert.IsType<ProfilePin>(preview.Profile);
        Assert.Equal(ProfileCatalog.Find(request.Kind)!.Pin, profile);
        Assert.Equal(preview.PlanId, (await Send(request)).PlanId);
        Assert.Equal("shop", Assert.Single(Assert.Single(preview.Task!.DbServers).Include));
        var accepted = request with { Accept = preview.PlanId };
        await Assert.ThrowsAsync<ServiceRequestException>(() => Send(accepted with { Remote = true }));
        await Assert.ThrowsAsync<ServiceRequestException>(() => Send(accepted with { Name = "different" }));
        var shell = (await Send(accepted)).Task!;
        Assert.Empty(shell.Sources);
        Assert.Empty(shell.DbServers);
        var stored = ApplicationVault.Read(shell)!;
        Assert.False(stored.Status.Remote);
        Assert.Equal(profile, stored.Input.Profile);
        var different = stored.Input with { Profile = profile with { Revision = profile.Revision + 1 } };
        Assert.NotEqual(preview.PlanId, different.Sign());
        await Assert.ThrowsAsync<ServiceRequestException>(() => Send(accepted with { Accept = different.Sign() }));
        var stale = AgentService.CurrentStatus(stored with { Input = different });
        Assert.Equal("blocked", stale.Readiness);
        Assert.Equal("plan_changed", stale.Reason);
        Assert.Same(stored.Status.Destinations, stale.Destinations);
        var ordinary = shell.Clone();
        ordinary.Application = null;
        await Assert.ThrowsAsync<ServiceRequestException>(() => service.SaveAsync(ordinary, ordinary.Revision));
        await Assert.ThrowsAsync<ServiceRequestException>(() => service.SaveAsync(shell, shell.Revision));

        var replace = request with { ReplaceId = shell.Id, ReplaceRevision = shell.Revision, Remote = true };
        var approved = replace with { Accept = (await Send(replace)).PlanId };
        var updated = (await Send(approved)).Task!;
        Assert.Equal(shell.Id, updated.Id);
        Assert.Equal(shell.Revision + 1, updated.Revision);
        Assert.NotEqual(preview.PlanId, updated.Application!.PlanId);
        Assert.Null(ApplicationVault.Read(shell));
        Assert.True(ApplicationVault.Read(updated)!.Status.Remote);
        Assert.Null((await Send(new("check", updated.Id, updated.Revision))).Status!.LastAttempt);
        await Assert.ThrowsAsync<ServiceRequestException>(() => Send(approved));
        await Assert.ThrowsAsync<ServiceRequestException>(() => Send(new("check", shell.Id, shell.Revision)));

        string path = Directory.GetFiles(Path.Combine(DataFolders.Config, "applications"), "*-" + approved.Accept + ".bin").Single();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        var data = File.ReadAllBytes(path);
        data[^1] ^= 1;
        File.WriteAllBytes(path, data);
        Assert.Null(ApplicationVault.Read(updated));
        Assert.Equal("approval", (await Send(new("check", updated.Id, updated.Revision))).Status!.Reason);
        Assert.Equal(RunStatuses.Error, (await service.RunAsync(updated.Id)).Status);
        Assert.All(updated.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Independent_receipts_survive_a_blocked_preflight_and_detect_loss_on_one_target(bool mail)
    {
        var lab = new ApplicationLab();
        File.WriteAllText(Path.Combine(mail ? lab.Archive : lab.Media, "evidence.txt"), "keep this file");
        var request = await Template(lab, mail);
        var shell = (await Send(request with { Accept = (await Send(request)).PlanId })).Task!;
        var check = new ApplicationRequest("check", shell.Id, shell.Revision);
        Assert.All((await Send(check)).Status!.Destinations, d => Assert.Equal("unknown", d.State));
        var run = await service.RunAsync(shell.Id);
        Assert.True(run.Status == RunStatuses.Success, run.ErrorMessage ?? string.Join("\n", await service.RunLogAsync(run.RunId)));
        var good = (await Send(check)).Status!;
        Assert.Equal(Guid.Parse(run.RunId), good.LastAttempt!.RunId);
        Assert.Equal(RunStatuses.Success, good.LastAttempt.Status);
        Assert.Null(ApplicationVault.Read(shell)!.Status.LastAttempt);
        Assert.Equal("ready", good.Readiness);
        Assert.Equal(2, good.Destinations.Count);
        Assert.All(good.Destinations, d =>
        {
            Assert.Equal("verified", d.State);
            Assert.Equal(Guid.Parse(run.RunId), d.VerifiedRunId);
        });

        File.Delete(Directory.GetFiles(shell.Destinations[1].Path, "evidence.txt", SearchOption.AllDirectories).Single());
        var split = (await Send(check)).Status!;
        Assert.Equal("ready", split.Readiness);
        Assert.Equal("verified", split.Destinations[0].State);
        Assert.Equal("incomplete", split.Destinations[1].State);
        Assert.Equal(good.Destinations[1].VerifiedAt, split.Destinations[1].VerifiedAt);
        File.Delete(mail ? Path.Combine(lab.Mail, "dovecot.conf") : Path.Combine(lab.Site, "wp-config.php"));
        var refused = await service.RunAsync(shell.Id);
        Assert.Equal(RunStatuses.Error, refused.Status);
        Assert.Equal("blocked", ApplicationVault.Read(shell)!.Status.Readiness);
        var blocked = (await Send(check)).Status!;
        Assert.Equal(Guid.Parse(refused.RunId), blocked.LastAttempt!.RunId);
        Assert.Equal(RunStatuses.Error, blocked.LastAttempt.Status);
        Assert.All(blocked.Destinations, d => Assert.Equal(Guid.Parse(run.RunId), d.VerifiedRunId));
        Assert.Equal("blocked", blocked.Readiness);
        Assert.Equal("verified", blocked.Destinations[0].State);
        Assert.Equal("incomplete", blocked.Destinations[1].State);
        Assert.All(shell.Destinations, d => Assert.Single(Directory.GetDirectories(d.Path)));
    }

    [Fact]
    public async Task Disappearing_nested_mount_blocks_the_next_backup_until_explicit_reapproval()
    {
        Assert.SkipUnless(TestPlace.IsRoot, "Real bind mount on a disposable test host.");
        var lab = new ApplicationLab();
        string nested = Directory.CreateDirectory(Path.Combine(lab.Media, "disk")).FullName;
        var request = await Template(lab);
        TaskDefinition task;
        string disk = TestPlace.NewFolder("mounted");
        File.WriteAllText(Path.Combine(disk, "original.txt"), "first");
        Disks.Run("mount", "--bind", disk, nested);
        try
        {
            task = (await Send(request with { Accept = (await Send(request)).PlanId })).Task!;
            var first = await service.RunAsync(task.Id);
            Assert.True(first.Status == RunStatuses.Success, first.ErrorMessage);
            Assert.All(task.Destinations, d => Assert.Single(Directory.GetFiles(d.Path, "original.txt", SearchOption.AllDirectories)));
        }
        finally
        {
            Disks.Run("umount", nested);
        }
        Assert.Equal(RunStatuses.Error, (await service.RunAsync(task.Id)).Status);
        Assert.Equal("plan_changed", ApplicationVault.Read(task)!.Status.Reason);
        Assert.All(task.Destinations, d => Assert.Single(Directory.GetDirectories(d.Path)));

        File.WriteAllText(Path.Combine(nested, "replacement.txt"), "second");
        var replace = request with { ReplaceId = task.Id, ReplaceRevision = task.Revision };
        var next = (await Send(replace with { Accept = (await Send(replace)).PlanId })).Task!;
        Assert.NotEqual(task.Application!.PlanId, next.Application!.PlanId);
        var second = await service.RunAsync(next.Id);
        Assert.True(second.Status == RunStatuses.Success, second.ErrorMessage);
        Assert.All(next.Destinations, d =>
        {
            Assert.Equal(2, Directory.GetDirectories(d.Path).Length);
            Assert.Single(Directory.GetFiles(d.Path, "original.txt", SearchOption.AllDirectories));
            Assert.Single(Directory.GetFiles(d.Path, "replacement.txt", SearchOption.AllDirectories));
        });
    }
}
