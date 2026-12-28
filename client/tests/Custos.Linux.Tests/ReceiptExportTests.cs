using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Storage;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service.Agent;
using Custos.Service.Platform;
using Microsoft.Data.Sqlite;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class ReceiptExportTests(ServiceFixture service)
{
    [Fact]
    public void Receipt_requires_two_exact_ids_and_returns_only_a_digest_for_a_logical_task()
    {
        string run = TaskDefinition.NewId(), target = TaskDefinition.NewId();
        string[] args = ["receipt", "Site", "--set", run, "--destination", target];
        var parsed = Assert.IsType<ApplicationRequest>(Commands.ParseApplication(args, out bool json));
        Assert.False(json);
        Assert.Equal(run, parsed.SetRunId);
        Assert.Equal(target, parsed.DestinationId);
        Assert.Equal(parsed, Commands.ParseApplication(["receipt", "Site", "--destination", target, "--set", run], out _));
        Assert.Null(Commands.ParseApplication([.. args, "--json"], out _));
        Assert.Null(Commands.ParseApplication(args[..4], out _));
        Assert.Null(Commands.ParseApplication(["receipt", "Site", "--set", run, "--set", target], out _));
        var task = new TaskDefinition { Application = ApplicationPolicy.Reference("wordpress", new string('A', 64), false) };
        var request = parsed with { TaskId = task.Id };
        Assert.True(request.IsValid());
        Assert.False((request with { Action = "check" }).IsValid());
        Assert.False((request with { Remote = true }).IsValid());
        Assert.False((request with { SetRunId = "../copy" }).IsValid());
        Assert.False((request with { DestinationId = Guid.Empty.ToString() }).IsValid());
        var response = new ApplicationResponse("receipt", ManifestSha256: new string('F', 64));
        Assert.True(Commands.MatchesApplication(request, task, response));
        Assert.False(Commands.MatchesApplication(request, task, response with { Task = task }));
        Assert.False(Commands.MatchesApplication(request, task, response with { ManifestSha256 = "broken" }));
        task.Application = ApplicationPolicy.Reference("carbonio", new string('A', 64), true);
        Assert.False(Commands.MatchesApplication(request, task, response));
    }

    [Fact]
    public async Task Export_is_bound_to_the_run_and_destination_even_after_a_newer_backup_and_loss_of_the_store()
    {
        if (!service.Hello.IsAdmin)
        {
            var denied = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(new("receipt", TaskDefinition.NewId(), 1)
            {
                SetRunId = TaskDefinition.NewId(), DestinationId = TaskDefinition.NewId(),
            }));
            Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            return;
        }

        var lab = new ApplicationLab();
        var template = await ApplicationServiceTests.CreateTemplate(service, lab);
        var task = (await Send(template with { Accept = (await Send(template)).PlanId })).Task!;
        var first = await Capture("one");
        var second = await Capture("two");
        Assert.NotEqual(first[0].Digest, second[0].Digest);
        string snapshot = JsonSerializer.Serialize(await service.SnapshotAsync(), IpcJsonContext.Default.AgentSnapshot);
        foreach (var (request, file, digest) in first.Concat(second))
        {
            Assert.DoesNotContain(digest, snapshot, StringComparison.OrdinalIgnoreCase);
            File.Delete(file);
            Assert.Equal(new ApplicationResponse("receipt", ManifestSha256: digest), await Send(request));
        }

        var latest = second[0].Request;
        string[] command = ["application", "receipt", task.Name, "--set", latest.SetRunId!, "--destination", latest.DestinationId!];
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(second[0].Digest + Environment.NewLine, await CliProcess.RunAsync(0, command, cancellationToken: token));
        await Missing(latest with { SetRunId = TaskDefinition.NewId() });
        await Missing(latest with { DestinationId = TaskDefinition.NewId() });
        if (TestPlace.Installed)
        {
            return;
        }

        // Change only the disposable agent's password and rows. No password on stdin can grant this access.
        string password = Guid.NewGuid().ToString("N");
        await ChangePassword(password);
        try
        {
            string denied = await CliProcess.RunAsync(1, command, password + "\n", cancellationToken: token);
            Assert.Contains(LinuxStrings.CliUpdatePasswordNeedsTerminal, denied, StringComparison.Ordinal);
            Assert.DoesNotContain(second[0].Digest, denied, StringComparison.Ordinal);
            Assert.DoesNotContain(password, denied, StringComparison.Ordinal);
        }
        finally
        {
            await ChangePassword(null);
        }

        var db = new AgentDatabase(DataFolders.DatabaseFile);
        var previous = first[0].Request;
        string older = Assert.IsType<string>(db.GetApplicationReceipts(task.Id, previous.SetRunId!).ProtectedReceipts);
        string current = Assert.IsType<string>(db.GetApplicationReceipts(task.Id, latest.SetRunId!).ProtectedReceipts);
        Assert.DoesNotContain(current, snapshot, StringComparison.Ordinal);
        Assert.False(db.GetApplicationReceipts(template.TaskId, latest.SetRunId!).Found);
        Assert.Null(ApplicationRunReceipts.Read(current, Guid.NewGuid(), Guid.Parse(latest.SetRunId!), Guid.Parse(latest.DestinationId!)));
        var runs = db.GetHistory(task.Id, 2);
        var latestRun = Assert.Single(runs, r => r.RunId == latest.SetRunId);
        var earlierRun = Assert.Single(runs, r => r.RunId == previous.SetRunId);
        db.SaveRun(latestRun, older);
        await Missing(latest);
        byte[] damaged = Convert.FromBase64String(current);
        damaged[^1] ^= 1;
        db.SaveRun(latestRun, Convert.ToBase64String(damaged));
        await Missing(latest);
        db.SaveRun(latestRun, "broken");
        await Missing(latest);
        // A pre-upgrade row has no protected column. Only the matching last receipt survives in the vault.
        db.SaveRun(earlierRun);
        db.SaveRun(latestRun);
        await Missing(previous);
        Assert.Equal(second[0].Digest, (await Send(latest)).ManifestSha256);

        // A failed migration must leave the only old receipt accessible. This connection is
        // strictly confined to the test agent and the failure applies only to the new column.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DataFolders.DatabaseFile }.ToString()))
        {
            connection.Open();
            using var trigger = connection.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER reject_receipt BEFORE UPDATE OF application_receipts ON runs
                BEGIN SELECT RAISE(FAIL, 'test receipt storage failure'); END;
                """;
            trigger.ExecuteNonQuery();
            try
            {
                var failed = await service.RunAsync(task.Id);
                Assert.Equal(RunStatuses.Error, failed.Status);
                Assert.Equal(LinuxStrings.AppReceiptImportFailed, failed.ErrorMessage);
                Assert.Equal(second[0].Digest, (await Send(latest)).ManifestSha256);
            }
            finally
            {
                trigger.CommandText = "DROP TRIGGER reject_receipt";
                trigger.ExecuteNonQuery();
            }
        }

        // A scheduled backup can run immediately after upgrading, before an operator can export anything.
        await Capture("after-upgrade");
        await Missing(previous);
        Assert.NotNull(db.GetApplicationReceipts(task.Id, latest.SetRunId!).ProtectedReceipts);
        foreach (var (request, _, digest) in second)
        {
            Assert.Equal(digest, (await Send(request)).ManifestSha256);
        }

        async Task<(ApplicationRequest Request, string File, string Digest)[]> Capture(string text)
        {
            File.WriteAllText(Path.Combine(lab.Media, "revision.txt"), text);
            var run = await service.RunAsync(task.Id);
            Assert.True(run.Status == RunStatuses.Success, run.ErrorMessage);
            var receipts = ApplicationVault.Read(task)!.Receipts;
            Assert.Equal(2, receipts.Count);
            return task.Destinations.Select(d =>
            {
                var receipt = Assert.Single(receipts, r => r.DestinationId == Guid.Parse(d.Id));
                string path = Path.Combine(d.Path, receipt.SetName, SetManifest.FileName);
                var request = new ApplicationRequest("receipt", task.Id, task.Revision) { SetRunId = run.RunId, DestinationId = d.Id };
                return (request, path, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
            }).ToArray();
        }

        async Task Missing(ApplicationRequest request)
        {
            var error = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(request));
            Assert.Equal(PipeProtocol.Errors.NotFound, error.Code);
        }
    }

    [Fact]
    public void Existing_history_upgrades_in_place_and_retention_also_expires_the_receipt()
    {
        string path = Path.Combine(TestPlace.NewFolder("receipt-history"), "old.db");
        var db = new AgentDatabase(path);
        var run = new RunRecord
        {
            RunId = TaskDefinition.NewId(), TaskId = TaskDefinition.NewId(), TaskName = "Site", BackupType = BackupTypes.Full,
            Trigger = RunTriggers.Schedule, StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow, Status = RunStatuses.Success,
        };
        db.SaveRun(run);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE runs DROP COLUMN application_receipts; PRAGMA user_version=9;";
            command.ExecuteNonQuery();
        }
        var upgraded = new AgentDatabase(path);
        var row = upgraded.GetApplicationReceipts(run.TaskId, run.RunId);
        Assert.True(row.Found);
        Assert.Null(row.ProtectedReceipts);
        upgraded.ImportApplicationReceipts(TaskDefinition.NewId(), run.RunId, "another task");
        Assert.Null(upgraded.GetApplicationReceipts(run.TaskId, run.RunId).ProtectedReceipts);
        upgraded.ImportApplicationReceipts(run.TaskId, run.RunId, "protected");
        upgraded.ImportApplicationReceipts(run.TaskId, run.RunId, "duplicate");
        Assert.Equal("protected", upgraded.GetApplicationReceipts(run.TaskId, run.RunId).ProtectedReceipts);
        Assert.Equal(run.RunId, Assert.Single(upgraded.GetHistory(run.TaskId, 10)).RunId);
        Assert.Equal(1, upgraded.DeleteRunsBefore(run.StartedAt.AddDays(1)));
        upgraded.ImportApplicationReceipts(run.TaskId, run.RunId, "expired");
        Assert.False(upgraded.GetApplicationReceipts(run.TaskId, run.RunId).Found);
    }

    private Task<OkResult> ChangePassword(string? password) =>
        service.RequestAsync(PipeProtocol.Methods.PasswordSet, new PasswordRequest { Password = password },
            IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult);

    private Task<ApplicationResponse> Send(ApplicationRequest request) =>
        service.RequestAsync(ApplicationRequest.Method, request, ApplicationJson.Default.ApplicationRequest,
            ApplicationJson.Default.ApplicationResponse);
}
