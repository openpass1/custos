using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Linux.Analysis;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection("Application planner")]
public sealed class StrictApplicationTests
{
    internal sealed class Journal : IRunLog
    {
        public readonly List<string> Lines = [];
        public void Write(RunLogLevel level, string message) => Lines.Add(message);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Lab
    {
        internal readonly TaskDefinition Template = new()
        {
            Name = "Mail",
            Enabled = false,
            DbServers = [new() { Host = "discard" }],
            Sources = [new() { Path = "/unrelated" }],
            Events = new() { Pre = [new() { Command = "ignored" }] },
            Destinations = [new() { Path = TestPlace.NewFolder("target1") }, new() { Path = TestPlace.NewFolder("target2") }],
        };

        internal readonly string Snapshot = TestPlace.NewFolder("snapshot");
        internal readonly Journal Log = new();
        internal readonly MountEntry Root = new(253, 0, "/", "/", "ext4", "/dev/vg/os") { MountId = 1 };
        internal readonly MountEntry Output;
        internal readonly StrictCapturePlan Strict;
        internal readonly string RunId = TaskDefinition.NewId();
        internal int Calls;
        internal int Confirmations;

        internal Lab()
        {
            Output = new MountEntry(8, 1, "/", TestPlace.Root, "xfs", "/dev/vg/out") { MountId = 2 };
            File.WriteAllText(Path.Combine(Snapshot, "mail"), "before");
            var lv = new LogicalVolume("vg", "os", 253, 0, 10000000000, "-wi-ao----", 2000000000, 4194304, "/dev/vg/os");
            Strict = new(new VolumePart(Root, "lvm", lv, null, 128), "uuid", ["/mail"], ["test"], (view, _) =>
            {
                Assert.Equal(Snapshot, view);
                Confirmations++;
            });
        }

        internal PreparedApplication Prepare(MountEntry? disk = null, bool trusted = true, Guid? fsId = null)
        {
            var plan = StrictApplicationPlanner.Prepare(Template, Strict, "layout", new MountTable([Root, disk ?? Output]),
                _ => trusted, _ => fsId ?? Guid.Parse(RunId));
            plan.Task.Application = new("carbonio", plan.Fingerprint);
            return plan;
        }

        internal Task Capture(string output, Action<string> mounted, CancellationToken token)
        {
            Calls++;
            mounted(Snapshot);
            return StrictArchive.WriteAsync(Snapshot, Strict.Roots, output, () => true, token);
        }
    }

    [Fact]
    public void Strict_plans_only_inherit_local_destinations_and_bind_the_actual_volume()
    {
        var lab = new Lab();
        var prepared = lab.Prepare();
        var task = prepared.Task;
        Assert.Empty(task.DbServers);
        Assert.Empty(task.Events.Pre);
        Assert.Equal("/mail", Assert.Single(task.Sources).Path);
        Assert.Equal(ScheduleTypes.Manual, task.Schedule.Type);
        Assert.False(task.Schedule.CatchUp);
        Assert.True(task.Enabled);
        var remounted = lab.Output with { MountId = 7 };
        Assert.Equal(prepared.Fingerprint, lab.Prepare(remounted).Fingerprint);
        Assert.False(StrictApplicationRun.SameMount(prepared, task.Destinations[0].Path, new MountTable([lab.Root, remounted])));
        Assert.NotEqual(prepared.Fingerprint, lab.Prepare(lab.Output with { Source = "/dev/vg/other" }).Fingerprint);
        Assert.NotEqual(prepared.Fingerprint, lab.Prepare(fsId: Guid.NewGuid()).Fingerprint);
        Assert.Throws<ApplicationPlanException>(() => lab.Prepare(fsId: Guid.Empty));
        Assert.Throws<ApplicationPlanException>(() => lab.Prepare(trusted: false));
        Assert.Throws<ApplicationPlanException>(() => lab.Prepare(lab.Output with { FileSystem = "nfs" }));
        Assert.Throws<ApplicationPlanException>(() => lab.Prepare(lab.Output with { Root = "/bind" }));
        Assert.Throws<ApplicationPlanException>(() => lab.Prepare(lab.Output with { Major = lab.Root.Major, Minor = lab.Root.Minor }));
        lab.Template.Destinations[1].Path = lab.Template.Destinations[0].Path;
        Assert.Throws<ApplicationPlanException>(() => lab.Prepare());
    }

    [Fact]
    public void Manual_approval_is_local_and_bound_to_the_exact_queued_revision()
    {
        var lab = new Lab();
        var task = lab.Prepare().Task;
        task.Revision = 1;
        var queued = new QueuedRun { TaskId = task.Id, Trigger = RunTriggers.Manual, StrictApproval = (task.Revision, task.Application!.PlanId) };
        Assert.True(StrictApplicationPlanner.CanStart(task, queued));
        Assert.False(StrictApplicationPlanner.CanStart(task, new QueuedRun { TaskId = task.Id, Trigger = RunTriggers.Manual }));
        queued.Trigger = RunTriggers.Remote;
        Assert.False(StrictApplicationPlanner.CanStart(task, queued));
        queued.Trigger = RunTriggers.Manual;
        task.Revision++;
        Assert.False(StrictApplicationPlanner.CanStart(task, queued));
        task.Application = null;
        Assert.False(StrictApplicationPlanner.CanStart(task, queued));
    }

    [Fact]
    public void A_local_destination_is_usable_offline_but_cannot_be_substituted_for_a_template()
    {
        var request = Cli.Commands.ParseApplication(["plan", "--carbonio", "--name", "Mail", "--to", "/mnt/backups/mail"], out _);
        Assert.NotNull(request);
        Assert.True(request.IsValid());
        Assert.False((request with { TaskId = TaskDefinition.NewId() }).IsValid());
        Assert.False((request with { Remote = true }).IsValid());
        Assert.False((request with { Revision = 2 }).IsValid());
        Assert.False((request with { Action = "check", Kind = null, Name = null }).IsValid());
        var first = StrictApplicationPlanner.LocalTemplate(request.Destination!);
        string id = Assert.Single(first.Destinations).Id;
        Assert.Equal(id, StrictApplicationPlanner.LocalTemplate("/mnt/backups/mail").Destinations[0].Id);
        Assert.NotEqual(id, StrictApplicationPlanner.LocalTemplate("/mnt/other/mail").Destinations[0].Id);
    }

    [Fact]
    public void Strict_shell_roundtrips_with_no_credentials_and_cannot_turn_into_a_scheduled_task()
    {
        var lab = new Lab();
        var plan = lab.Prepare();
        var task = plan.Task;
        task.Sources.Clear();
        task.Application = null;
        var request = new ApplicationRequest("plan", task.Id, 1) { Kind = "carbonio", Name = task.Name };
        task.Id = TaskDefinition.NewId();
        task.Revision = 1;
        var input = new ApprovalInput(request, plan.Fingerprint, null, true, task.Schedule, task.Destinations);
        var status = new ApplicationStatus(Guid.Parse(task.Id), 1, input.Sign(), false, "ready", null, DateTimeOffset.UtcNow,
            [.. task.Destinations.Select(d => new ApplicationDestination(Guid.Parse(d.Id), "unknown", null, null, null, null))]);
        var approval = new ApprovedApplication(input, task, status, []);
        var config = new ConfigStore(TestPlace.NewFolder("strict-config"), new KeyFileProtector());
        config.Load();
        var saved = config.SaveApplication(approval.Shell(), null, config.ConfigRevision, "local:admin", DateTimeOffset.UtcNow).Saved;
        Assert.True(approval.Matches(saved));
        Assert.Null(saved.Application!.CredentialId);
        Assert.False((approval with { Status = status with { Remote = true } }).Matches(saved));
        saved.Schedule.Type = ScheduleTypes.Daily;
        Assert.Throws<ConfigException>(() => config.SaveApplication(saved, 1, config.ConfigRevision, "local:admin", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task An_uninstalled_or_mismatched_profile_cannot_touch_a_strict_destination()
    {
        var lab = new Lab();
        var plan = lab.Prepare();
        string id = plan.Task.Application!.PlanId;
        var retired = ApplicationPolicy.Reference("retired-mail-lab", id, strict: true);
        Assert.True(ApplicationPolicy.IsStrict(retired));
        Assert.True(StrictSet.Supports(plan.Task.Application));
        ApplicationReference[] invalid =
        [
            retired,
            retired with { Kind = "../outside" },
            retired with { Kind = "carbonio" },
            new("wordpress", id),
            new("carbonio", id) { Capture = "logical" },
            new("carbonio", id) { CredentialId = TaskDefinition.NewId() },
        ];
        foreach (var reference in invalid)
        {
            plan.Task.Application = reference;
            var result = await StrictApplicationRun.DeliverAsync(plan, lab.RunId, lab.Log, _ => { }, lab.Capture,
                _ => throw new InvalidOperationException("The destination was checked before validating the profile."), Token);
            Assert.Equal(RunStatuses.Error, result.Status);
        }
        Assert.Equal(0, lab.Calls);
        Assert.All(plan.Task.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
    }

    [Fact]
    public async Task Changed_delivery_fields_are_rejected_before_visiting_any_destination()
    {
        var lab = new Lab();
        var plan = lab.Prepare();
        string other = TestPlace.NewFolder("unapproved");
        Action<List<TaskDestination>>[] changes =
        [
            d => d[0].Path = other,
            d => d[1].Id = TaskDefinition.NewId(),
            d => d[1].Host = "unapproved.example",
            d => d[0].CredentialId = TaskDefinition.NewId(),
            d => d.Reverse(),
            d => d.Clear(),
        ];
        foreach (var change in changes)
        {
            plan.Task.Destinations = plan.Targets.Copy();
            change(plan.Task.Destinations);
            var result = await StrictApplicationRun.DeliverAsync(plan, lab.RunId, lab.Log, _ => { }, lab.Capture,
                _ => throw new InvalidOperationException("The substituted destination was visited."), Token);
            Assert.Equal(RunStatuses.Error, result.Status);
        }
        Assert.Equal(0, lab.Calls);
        Assert.Empty(Directory.GetFileSystemEntries(other));
        Assert.All(plan.Targets.Copy(), d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
    }

    [Fact]
    public async Task A_change_during_capture_cannot_redirect_a_replica()
    {
        var lab = new Lab();
        var plan = lab.Prepare();
        var approved = plan.Targets.Copy();
        string other = TestPlace.NewFolder("unapproved");
        Task Capture(string output, Action<string> mounted, CancellationToken token)
        {
            plan.Task.Destinations[1].Path = other;
            plan.Task.Destinations[1].Id = TaskDefinition.NewId();
            return lab.Capture(output, mounted, token);
        }

        var result = await StrictApplicationRun.DeliverAsync(plan, lab.RunId, lab.Log, _ => { }, Capture,
            path => approved.Exists(d => d.Path == path), Token);
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Empty(Directory.GetFileSystemEntries(other));
        foreach (var destination in approved)
        {
            Assert.Contains(destination.Id, result.ApplicationManifests.Keys);
            Assert.Single(Directory.GetFileSystemEntries(destination.Path));
        }
    }

    [Fact]
    public async Task One_capture_supplies_both_copies_and_never_overwrites_a_published_set()
    {
        var lab = new Lab();
        var plan = lab.Prepare();
        Task<BackupResult> Run() => StrictApplicationRun.DeliverAsync(plan, lab.RunId, lab.Log, _ => { }, lab.Capture, _ => true, Token);
        var result = await Run();
        Assert.True(result.Status == RunStatuses.Success, string.Join("\n", lab.Log.Lines));
        Assert.Equal(1, lab.Calls);
        Assert.Equal(1, lab.Confirmations);
        Assert.Equal(2, result.Verify.Checks.Count);
        Assert.Equal(2, result.ApplicationManifests.Count);
        string digest = Assert.Single(result.ApplicationManifests.Values.Distinct());
        Assert.Equal(RunStatuses.Error, (await Run()).Status);
        foreach (var dest in plan.Task.Destinations)
        {
            string folder = Assert.Single(Directory.GetFileSystemEntries(dest.Path));
            Assert.Equal(result.SetName, Path.GetFileName(folder));
            Assert.Equal("verified", StrictSet.Check(folder, plan.Task.Id, plan.Task.Application!, digest, Token));
        }
    }

    [Fact]
    public async Task Losing_the_second_volume_after_the_first_rename_only_verifies_the_published_copy()
    {
        var lab = new Lab();
        var plan = lab.Prepare();
        var first = plan.Task.Destinations[0];
        var second = plan.Task.Destinations[1];
        string published = Path.Combine(first.Path, "custos-carbonio-" + Guid.Parse(lab.RunId).ToString("N"));
        var result = await StrictApplicationRun.DeliverAsync(plan, lab.RunId, lab.Log, _ => { }, lab.Capture,
            path => path != second.Path || !Directory.Exists(published), Token);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(first.Id, Assert.Single(result.ApplicationManifests).Key);
        Assert.Equal("verified", StrictSet.Check(published, plan.Task.Id, plan.Task.Application!, result.ApplicationManifests[first.Id], Token));
        Assert.Empty(Directory.GetFileSystemEntries(second.Path));
        Assert.Equal(first.Id, Assert.Single(result.Verify.Checks).DestinationId);
        Assert.True(result.Verify.Checks[0].Ok);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("lost")]
    [InlineData("cleanup")]
    [InlineData("corrupt")]
    public async Task No_partial_set_on_cancellation_disappearing_mount_invalid_stream_or_cleanup_failure(string failure)
    {
        var lab = new Lab();
        var plan = lab.Prepare();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bool mounted = true;
        async Task Capture(string output, Action<string> confirm, CancellationToken token)
        {
            await lab.Capture(output, confirm, token);
            switch (failure)
            {
                case "cancel": cancel.Cancel(); break;
                case "lost": mounted = false; break;
                case "cleanup": throw new IOException("cleanup failed");
                case "corrupt": File.WriteAllText(output, "broken"); break;
            }
        }
        var result = await StrictApplicationRun.DeliverAsync(plan, lab.RunId, lab.Log, _ => { }, Capture, _ => mounted, cancel.Token);
        Assert.Equal(failure == "cancel" ? RunStatuses.Aborted : RunStatuses.Error, result.Status);
        Assert.Empty(result.ApplicationManifests);
        Assert.All(plan.Task.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
    }
}
