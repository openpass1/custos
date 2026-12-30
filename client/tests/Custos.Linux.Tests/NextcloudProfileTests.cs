using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

// TreeDigest needs a stable mount table while other Linux suites mount and unmount test volumes.
[Collection("Application planner")]
public sealed class NextcloudProfileTests
{
    [Fact]
    public void Logical_capture_needs_a_local_approval_for_this_revision_and_plan()
    {
        var task = new TaskDefinition
        {
            Name = "Cloud", Enabled = true, Revision = 2,
            Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false },
            Application = ApplicationPolicy.Reference("nextcloud", new string('A', 64), strict: false),
        };
        var run = new QueuedRun { TaskId = task.Id, Trigger = RunTriggers.Manual };
        Assert.False(StrictApplicationPlanner.CanStart(task, run));
        run = new QueuedRun { TaskId = task.Id, Trigger = RunTriggers.Manual, StrictApproval = (task.Revision, task.Application.PlanId) };
        Assert.True(StrictApplicationPlanner.CanStart(task, run));
        run.Trigger = RunTriggers.Remote;
        Assert.False(StrictApplicationPlanner.CanStart(task, run));
        run.Trigger = RunTriggers.Manual;
        task.Schedule.CatchUp = true;
        Assert.False(StrictApplicationPlanner.CanStart(task, run));
        task.Schedule.CatchUp = false;
        task.Revision++;
        Assert.False(StrictApplicationPlanner.CanStart(task, run));
        run = new QueuedRun { TaskId = task.Id, Trigger = RunTriggers.Manual, StrictApproval = (task.Revision, new string('B', 64)) };
        Assert.False(StrictApplicationPlanner.CanStart(task, run));
    }

    [Fact]
    public void Nextcloud_accepts_only_the_administrators_template()
    {
        string[] plan = ["plan", "--profile", "nextcloud", "--root", "/srv/site", "--name", "Cloud"];
        var request = Commands.ParseApplication([.. plan, "--from", "Office"], out _);
        Assert.NotNull(request);
        Assert.Null(request.Destination);
        Assert.Null(Commands.ParseApplication([.. plan, "--from", "Office", "--monitor"], out _));
        Assert.Null(Commands.ParseApplication([.. plan, "--to", "/srv/other"], out _));
        Assert.Null(Commands.ParseApplication([.. plan, "--from", "Office", "--to", "/srv/other"], out _));
        Assert.False((request with { TaskId = TaskDefinition.NewId(), Destination = "/srv/other" }).IsValid());
    }

    [Fact]
    public void Distribution_digest_includes_link_text_but_never_reads_its_target()
    {
        string root = TestPlace.NewFolder("stock");
        string apps = Path.Combine(root, "apps");
        var folder = Directory.CreateDirectory(Path.Combine(apps, "dir"));
        File.WriteAllText(Path.Combine(folder.FullName, "document"), "bytes");
        string link = Path.Combine(apps, ".license");
        File.CreateSymbolicLink(link, "../outside");
        string outside = Path.Combine(root, "outside");
        File.WriteAllText(outside, "first");
        string Digest() => new AppFiles(root, TestContext.Current.CancellationToken).TreeDigest(apps);
        const string expected = "19FEB9667BA4DAE53D67A42266259DAB1733F1934C4B6DD9DE706214E589FDEC";
        Assert.Equal(expected, Digest());
        File.WriteAllText(outside, "other");
        Assert.Equal(expected, Digest());
        File.Delete(link);
        File.CreateSymbolicLink(link, "../missing");
        Assert.NotEqual(expected, Digest());
        File.Delete(link);
        File.CreateSymbolicLink(link, "../outside");
        File.WriteAllText(Path.Combine(apps, ".hidden"), "");
        Assert.NotEqual(expected, Digest());
    }
}

[Collection(ServiceGroup.Name)]
public sealed class NextcloudServiceTests(ServiceFixture service)
{
    [Fact]
    public async Task Live_site_cannot_be_approved_through_the_agent()
    {
        string root = TestPlace.NewFolder("cloud-site");
        string config = Directory.CreateDirectory(Path.Combine(root, "config")).FullName;
        File.WriteAllText(Path.Combine(config, "config.php"),
            "<?php $CONFIG = ['installed'=>true,'secret'=>'private','passwordsalt'=>'private','instanceid'=>'oc1234567890','maintenance'=>false];");
        File.WriteAllText(Path.Combine(root, "version.php"), "<?php");
        var template = service.Hello.IsAdmin ? await ApplicationServiceTests.CreateTemplate(service, new ApplicationLab())
            : new ApplicationRequest("plan", TaskDefinition.NewId(), 1);
        var plan = template with { Kind = "nextcloud", Root = root, Name = "Cloud" };
        Assert.True(plan.IsValid());
        var denied = await Assert.ThrowsAsync<ServiceRequestException>(() =>
            service.RequestAsync(ApplicationRequest.Method, plan, ApplicationJson.Default.ApplicationRequest,
                ApplicationJson.Default.ApplicationResponse));
        Assert.Equal(service.Hello.IsAdmin ? PipeProtocol.Errors.Invalid : PipeProtocol.Errors.Forbidden, denied.Code);
        Assert.DoesNotContain("private", denied.Message);
    }
}
