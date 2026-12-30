using Custos.Core.Agent;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Storage;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service;
using Custos.Service.Agent;
using Custos.Service.Platform;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

[Collection(ApplicationRestartGroup.Name)]
public sealed class InterruptedSnapshotTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Published_snapshot_needs_an_independent_receipt_even_after_a_restart(bool pinned)
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires the test agent's private database.");
        string destination = TestPlace.NewFolder("strict-destination");
        var plan = CreatePlan(destination);
        string runId = TaskDefinition.NewId();
        string name = $"custos-carbonio-{Guid.Parse(runId):N}";
        string set = Directory.CreateDirectory(Path.Combine(destination, name)).FullName;
        var token = TestContext.Current.CancellationToken;
        string source = TestPlace.NewFolder("strict-source");
        File.WriteAllText(Path.Combine(source, "mail"), "before");
        await StrictArchive.WriteAsync(source, ["/mail"], Path.Combine(set, StrictSet.ArchiveName), () => true, token);
        var metadata = new StrictMetadata("carbonio", plan.Template.Id, plan.Status.PlanId, runId,
            DateTimeOffset.UtcNow, "lv-uuid", "ext4", ["/mail"], ["test"]);
        string digest = StrictSet.Seal(set, metadata, token);
        await CheckAfterRestart(plan, runId, name, pinned ? digest : null);
    }

    // The full LVM lab also passes its real archive through this restart check. Model a retired
    // profile so a new capture is blocked and no production layout is probed on the test host.
    internal static ApprovedApplication CreatePlan(string destination)
    {
        Assert.False(TestPlace.Installed);
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var template = new TaskDefinition
        {
            Name = "Snapshot " + Path.GetFileName(destination), Revision = 1, BackupType = BackupTypes.Full,
            Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false },
            Vss = new() { Enabled = true, OnFailure = VssFailureActions.Abort },
            Destinations = [new() { Path = destination }],
        };
        var request = new ApplicationRequest("plan", "", 0) { Name = template.Name, Kind = "carbonio", Destination = destination };
        var input = new ApprovalInput(request, "layout", null, true, template.Schedule, template.Destinations)
        {
            Profile = new(1, new string('A', 64)),
        };
        var target = new ApplicationDestination(Guid.Parse(template.Destinations[0].Id), "unknown", null, null, null, null);
        var status = new ApplicationStatus(Guid.Parse(template.Id), 1, input.Sign(), false, "ready", null, null, [target]);
        return new(input, template, status, []);
    }

    internal static async Task CheckAfterRestart(ApprovedApplication plan, string runId, string name, string? capturedDigest)
    {
        var now = DateTimeOffset.UtcNow;
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var task = config.SaveApplication(plan.Shell(), null, config.ConfigRevision, "local:admin", now).Saved;
        var db = new AgentDatabase(DataFolders.DatabaseFile);
        db.SaveRun(new RunRecord
        {
            TaskId = task.Id, TaskName = task.Name, RunId = runId, StartedAt = now,
            BackupType = BackupTypes.Full, Trigger = RunTriggers.Manual,
        }, applicationTask: task);
        var id = Guid.Parse(runId);
        if (capturedDigest is not null)
        {
            var target = Assert.Single(plan.Status.Destinations);
            plan.Status.Destinations[0] = new(target.DestinationId, "verified", now, id, now, id);
            plan.Receipts.Add(new(target.DestinationId, name, capturedDigest));
        }
        ApplicationVault.Write(task, plan);
        var token = TestContext.Current.CancellationToken;
        using var agent = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance);
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(TimeSpan.FromSeconds(60), token);
            var beat = Assert.Single(((IMonitorHost)agent).DescribeState().ApplicationChecks!, x => x.TaskId == plan.Status.TaskId);
            Assert.Equal(RunStatuses.Aborted, beat.LastAttempt!.Status);
            Assert.Equal(id, beat.LastAttempt.RunId);
            Assert.False(beat.Remote);
            var check = await agent.ApplicationAsync(new("check", task.Id, task.Revision), "lab", token);
            Assert.Equal(beat.LastAttempt, check.Status!.LastAttempt);
            Assert.Equal("plan_changed", check.Status.Reason);
            Assert.Equal(2, Commands.ApplicationExit(check.Status));
            var result = Assert.Single(check.Status.Destinations);
            Assert.Equal(capturedDigest is null ? "unknown" : "verified", result.State);
            Assert.Equal(capturedDigest is null ? null : (Guid?)id, result.VerifiedRunId);
            Assert.Equal(capturedDigest is null ? 0 : 1, ApplicationVault.Read(task)!.Receipts.Count);
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await agent.StopAsync(timeout.Token);
        }
    }
}
