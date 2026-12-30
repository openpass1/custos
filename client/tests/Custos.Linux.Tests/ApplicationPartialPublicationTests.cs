using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Storage;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class ApplicationPartialPublicationTests(ServiceFixture service)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_second_rename_preserves_the_first_receipt_and_a_retry_keeps_both_earlier_dates(bool fromPreview)
    {
        Assert.SkipWhen(TestPlace.Installed, "Reads the disposable service's local verification database.");
        var lab = new ApplicationLab();
        var request = await ApplicationServiceTests.CreateTemplate(service, lab);
        var template = Assert.Single((await service.SnapshotAsync()).Tasks, t => t.Id == request.TaskId);
        string bin = Assert.Single(template.DbServers).BinDir;
        InstallExporter(bin);
        var task = (await Send(request with { Accept = (await Send(request)).PlanId })).Task!;
        var first = task.Destinations[0];
        var second = task.Destinations[1];
        var baseline = await Run("initial", RunStatuses.Success);

        // History counts distinct names. Reserve the first target's next name throughout
        // the fixture's three-minute timeout so that two positive checks cannot look like one.
        var now = DateTimeOffset.UtcNow;
        for (int minute = 0; minute <= 3; minute++)
        {
            string name = SetNaming.Expand(task.Layout.NameTemplate, task.Name, now.AddMinutes(minute).LocalDateTime,
                Environment.MachineName, BackupTypes.Full);
            File.WriteAllText(Path.Combine(first.Path, SetNaming.MakeUnique(first.Path, name)), "reserved");
        }

        string trigger = Path.Combine(bin, "collide");
        Directory.CreateSymbolicLink(trigger, second.Path);
        var split = await Run("interrupted", RunStatuses.Error);
        File.Delete(trigger);
        string occupied = Assert.Single(Directory.GetFiles(second.Path));
        Assert.Equal("occupied", File.ReadAllText(occupied));
        var published = Assert.Single(split.Destinations, d => d.DestinationId == first.Id);
        var failed = Assert.Single(split.Destinations, d => d.DestinationId == second.Id);
        Assert.Equal(RunStatuses.Success, published.Status);
        Assert.NotEqual(Path.GetFileName(occupied), published.SetName);
        Assert.Equal(RunStatuses.Error, failed.Status);
        Assert.Null(failed.SetName);
        Assert.Single(Directory.GetDirectories(second.Path));
        await CheckStatus(split.RunId, baseline.RunId);
        var history = new AgentDatabase(DataFolders.DatabaseFile);
        var checks = history.GetSetChecks(task.Id);
        TestContext.Current.TestOutputHelper?.WriteLine($"Partial run summary ok={split.Verify?.Ok}, sets={split.Verify?.SetsChecked}, " +
            $"positive rows={checks.Count(c => c.Value.RunId == split.RunId && c.Value.Ok)}");
        var verified = Assert.Single(checks, c => c.Value.RunId == split.RunId && c.Value.Ok);
        Assert.Equal(Guid.Parse(first.Id), Guid.Parse(verified.Key.DestinationId));
        Assert.Equal(published.SetName, verified.Key.SetName);
        Assert.NotNull(split.Verify);
        Assert.True(split.Verify.Ok);
        Assert.Equal(1, split.Verify.SetsChecked);

        if (fromPreview)
        {
            // 2.0.0 kept only the latest verified receipt per destination in the vault.
            // Here the first destination has the partial run and the second still has the baseline.
            history.SaveRun(baseline);
            history.SaveRun(split);
            Assert.Null(history.GetApplicationReceipts(task.Id, baseline.RunId).ProtectedReceipts);
            Assert.Null(history.GetApplicationReceipts(task.Id, split.RunId).ProtectedReceipts);
        }
        string digest = await CheckEarlierDates();
        var retry = await Run("retry", RunStatuses.Success);
        await CheckStatus(retry.RunId, retry.RunId);
        Assert.Equal("occupied", File.ReadAllText(occupied));
        foreach (var destination in task.Destinations)
        {
            await CheckCopy(destination, retry.RunId, "retry");
        }
        Assert.Equal(digest, await CheckEarlierDates());
        Assert.NotNull(history.GetApplicationReceipts(task.Id, baseline.RunId).ProtectedReceipts);
        Assert.NotNull(history.GetApplicationReceipts(task.Id, split.RunId).ProtectedReceipts);

        async Task<RunRecord> Run(string revision, string expected)
        {
            File.WriteAllText(Path.Combine(lab.Media, "revision.txt"), revision);
            var run = await service.RunAsync(task.Id);
            Assert.True(run.Status == expected, run.ErrorMessage);
            return run;
        }

        async Task CheckStatus(string latest, string verifiedSecond)
        {
            var status = (await Send(new("check", task.Id, task.Revision))).Status!;
            Assert.Equal(Guid.Parse(latest), status.LastAttempt!.RunId);
            Assert.Equal(latest == verifiedSecond ? RunStatuses.Success : RunStatuses.Error, status.LastAttempt.Status);
            var a = Assert.Single(status.Destinations, d => d.DestinationId == Guid.Parse(first.Id));
            var b = Assert.Single(status.Destinations, d => d.DestinationId == Guid.Parse(second.Id));
            Assert.Equal(Guid.Parse(latest), a.RunId);
            Assert.Equal(a.RunId, a.VerifiedRunId);
            Assert.Equal("verified", a.State);
            Assert.Equal(a.RunId, b.RunId);
            Assert.Equal(Guid.Parse(verifiedSecond), b.VerifiedRunId);
            Assert.Equal(latest == verifiedSecond ? "verified" : "unknown", b.State);
        }

        ApplicationRequest Receipt(TaskDestination destination, string runId) =>
            new("receipt", task.Id, task.Revision) { SetRunId = runId, DestinationId = destination.Id };

        async Task<string> CheckEarlierDates()
        {
            if (fromPreview)
            {
                await MissingReceipt(first, baseline.RunId);
            }
            else
            {
                await CheckCopy(first, baseline.RunId, "initial");
            }
            await CheckCopy(second, baseline.RunId, "initial");
            await MissingReceipt(second, split.RunId);
            return await CheckCopy(first, split.RunId, "interrupted");
        }

        async Task MissingReceipt(TaskDestination destination, string runId)
        {
            var error = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(Receipt(destination, runId)));
            Assert.Equal(PipeProtocol.Errors.NotFound, error.Code);
        }

        async Task<string> CheckCopy(TaskDestination destination, string runId, string revision)
        {
            var set = Assert.Single(SetCatalog.Scan(destination.Path, task.Id), s => s.Header.RunId == runId);
            string file = Assert.Single(Directory.GetFiles(set.Location, "revision.txt", SearchOption.AllDirectories));
            Assert.Equal(revision, File.ReadAllText(file));
            string digest = Assert.IsType<string>((await Send(Receipt(destination, runId))).ManifestSha256);
            Assert.Equal("verified", ApplicationSetCheck.Check(set.Location, task.Id, task.Application!, digest,
                TestContext.Current.CancellationToken));
            return digest;
        }
    }

    // Both .partial folders exist when the dump runs. Reserve only the second final name,
    // leaving the staged files untouched so that verification succeeds before rename fails.
    private static void InstallExporter(string bin)
    {
        string tool = Path.Combine(bin, "mariadb-dump");
        File.Move(tool, Path.Combine(bin, "dump"));
        File.WriteAllText(tool, """
            #!/bin/sh
            set -euC
            cd "${0%/*}"
            for arg do
                [ "$arg" = shop ] && [ -d collide ] || continue
                for stage in collide/*.partial; do
                    [ -d "$stage" ]
                    printf occupied > "${stage%.partial}"
                done
            done
            exec ./dump "$@"
            """);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    private Task<ApplicationResponse> Send(ApplicationRequest request) =>
        service.RequestAsync(ApplicationRequest.Method, request, ApplicationJson.Default.ApplicationRequest,
            ApplicationJson.Default.ApplicationResponse);
}
