using System.Text;
using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Storage;
using Custos.Core.Tests;
using Custos.Linux.Analysis;
using Custos.Service;
using Custos.Service.Agent;
using Custos.Service.Ipc;
using Custos.Service.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

// These tests restart the agent on the same socket and restore its disposable SQLite database.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ApplicationRestartGroup
{
    public const string Name = "Application restart";
}

[Collection(ApplicationRestartGroup.Name)]
public sealed class ApplicationInterruptedAttemptTests
{
    private const string FirstRename = "first rename";
    private const string BothRenames = "both renames";
    private const string VaultWritten = "vault written";

    [Theory]
    [InlineData(FirstRename, false)]
    [InlineData(FirstRename, true)]
    [InlineData(BothRenames, false)]
    [InlineData(BothRenames, true)]
    [InlineData(VaultWritten, false)]
    [InlineData(VaultWritten, true)]
    public async Task Restart_reports_the_interrupted_attempt_separately_and_retry_keeps_each_verified_copy(
        string point, bool withPrevious)
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires the test agent's private database and socket.");
        Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
        var lab = new ApplicationLab();
        string marker = Path.Combine(lab.Media, "revision.txt");
        var (task, previous, interrupted) = await PrepareInterruption(lab, marker, point, withPrevious);
        var db = new AgentDatabase(DataFolders.DatabaseFile);
        var pending = db.GetLastRuns()[task.Id];
        Assert.Equal(interrupted.RunId, pending.RunId);
        Assert.Null(pending.Status);
        Assert.Null(pending.FinishedAt);
        CheckCommittedState(db, task, point == FirstRename ? previous : interrupted);

        var token = TestContext.Current.CancellationToken;
        var info = new ServiceInfo(RunMode.Console);
        var events = new AgentEvents();
        using var agent = new AgentService(info, events, NullLogger<AgentService>.Instance);
        using var pipe = new PipeServer(info, agent, events, NullLogger<PipeServer>.Instance);
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(TimeSpan.FromSeconds(60), token);
            await pipe.StartAsync(token);
            var aborted = db.GetLastRuns()[task.Id];
            Assert.Equal(interrupted.RunId, aborted.RunId);
            Assert.Equal(RunStatuses.Aborted, aborted.Status);
            Assert.Equal(previous?.RunId, db.GetLastSuccessfulRuns().GetValueOrDefault(task.Id)?.RunId);
            Assert.Null(db.GetApplicationReceipts(task.Id, aborted.RunId).ProtectedReceipts);
            Assert.DoesNotContain(db.GetSetChecks(task.Id), entry => entry.Value.RunId == aborted.RunId && entry.Value.Ok);
            Assert.NotEmpty(aborted.ErrorMessage!);
            string overview = await CliProcess.RunAsync(0, ["status"], cancellationToken: token);
            Assert.Contains(aborted.ErrorMessage!, Assert.Single(overview.Split('\n'),
                line => line.Contains(task.Name, StringComparison.Ordinal)), StringComparison.Ordinal);

            bool pinned = point == VaultWritten;
            await CheckReports(agent, task, aborted, pinned ? interrupted : previous);
            await CheckCopies(task, previous, interrupted, pinned);

            File.WriteAllText(marker, "retry");
            await CliProcess.RunAsync(0, ["run", task.Id], cancellationToken: token);
            var after = await ServiceFixture.WaitAsync(() => Task.FromResult(agent.GetSnapshot()),
                state => state.Current is null && state.Queue.Count == 0
                    && state.States.Single(s => s.TaskId == task.Id).LastRun is { Status: not null } run
                    && run.RunId != aborted.RunId);
            var retry = after.States.Single(s => s.TaskId == task.Id).LastRun!;
            var copy = Completed(task, retry, "retry");
            CheckCommittedState(db, task, copy);
            await CheckReports(agent, task, retry, copy);
            await CheckCopies(task, previous, interrupted, pinned, copy);
            Assert.Equal(RunStatuses.Aborted, Assert.Single(db.GetHistory(task.Id, 3), r => r.RunId == aborted.RunId).Status);
            Assert.Equal(pinned, db.GetApplicationReceipts(task.Id, aborted.RunId).ProtectedReceipts is not null);
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await pipe.StopAsync(timeout.Token);
            }
            finally
            {
                await agent.StopAsync(timeout.Token);
            }
        }
    }

    private sealed record Copy(string RunId, string Marker, List<ApplicationReceipt> Receipts)
    {
        internal ApplicationReceipt Receipt(TaskDestination destination) =>
            Assert.Single(Receipts, r => r.DestinationId == Guid.Parse(destination.Id));
    }

    private static Copy Completed(TaskDefinition task, RunRecord run, string marker)
    {
        Assert.True(run.Status == RunStatuses.Success, run.ErrorMessage);
        var receipts = ApplicationVault.Read(task)!.Receipts;
        Assert.Equal(2, receipts.Count);
        return new(run.RunId, marker, receipts);
    }

    private static void CheckCommittedState(AgentDatabase db, TaskDefinition task, Copy? copy)
    {
        Assert.Equal(copy?.RunId, db.GetBackupState(task.Id).LastRunId);
        var files = db.LoadFileState(task.Id, baseFull: false);
        if (copy is null)
        {
            Assert.Empty(files);
            return;
        }
        var marker = Assert.Single(files, f => Path.GetFileName(f.Key) == "revision.txt");
        Assert.Equal((long)Encoding.UTF8.GetByteCount(copy.Marker), marker.Value.Size);
    }

    private static async Task<JsonElement> CheckJson(TaskDefinition task, ApplicationAttempt expected)
    {
        string json = await CliProcess.RunAsync(0, ["application", "check", task.Id, "--json"],
            cancellationToken: TestContext.Current.CancellationToken);
        var status = JsonElement.Parse(json).GetProperty("status");
        var attempt = status.GetProperty("last_attempt");
        Assert.Equal(expected.RunId, attempt.GetProperty("run_id").GetGuid());
        Assert.Equal(expected.StartedAt, attempt.GetProperty("started_at").GetDateTimeOffset());
        Assert.Equal(expected.Status, attempt.GetProperty("status").GetString());
        var destinations = status.GetProperty("destinations");
        Assert.Equal(2, destinations.GetArrayLength());
        return destinations;
    }

    private static async Task CheckReports(IMonitorHost agent, TaskDefinition task, RunRecord latest, Copy? verified)
    {
        // The panel must know about the interruption even before the first local application check.
        var beat = Assert.Single(agent.DescribeState().ApplicationChecks!, status => status.TaskId == Guid.Parse(task.Id));
        var expected = new ApplicationAttempt(Guid.Parse(latest.RunId), latest.StartedAt, latest.Status!);
        Assert.Equal(expected, beat.LastAttempt);
        Assert.Equal(task.Revision, beat.TaskRevision);
        Assert.Equal(task.Application!.PlanId, beat.PlanId);

        var token = TestContext.Current.CancellationToken;
        string text = await CliProcess.RunAsync(0, ["application", "check", task.Id], cancellationToken: token);
        string[] lines = text.Split('\n');
        string attemptLine = Assert.Single(lines, line => line.StartsWith(LinuxStrings.AppTaskLastAttempt, StringComparison.Ordinal));
        Assert.Contains(latest.RunId, attemptLine, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(latest.Status == RunStatuses.Aborted, text.Contains(LinuxStrings.AppTaskInterrupted, StringComparison.Ordinal));
        Assert.Equal(verified is not null && verified.RunId != latest.RunId,
            text.Contains(LinuxStrings.AppTaskDifferentRun, StringComparison.Ordinal));
        var destinations = await CheckJson(task, expected);
        foreach (var target in task.Destinations)
        {
            Guid id = Guid.Parse(target.Id);
            var summary = Assert.Single(beat.Destinations, d => d.DestinationId == id);
            var destination = Assert.Single(destinations.EnumerateArray(), d => d.GetProperty("destination_id").GetGuid() == id);
            var line = Assert.Single(lines, value => value.StartsWith(target.Path, StringComparison.Ordinal));
            string state = verified is null ? "unknown" : "verified";
            Assert.Equal(state, summary.State);
            Assert.Equal(state, destination.GetProperty("state").GetString());
            if (verified is null)
            {
                Assert.Contains(LinuxStrings.AppTaskNoVerifiedSet, line, StringComparison.Ordinal);
                Assert.Null(summary.RunId);
                Assert.Null(summary.VerifiedRunId);
                Assert.False(destination.TryGetProperty("run_id", out _));
                Assert.False(destination.TryGetProperty("verified_run_id", out _));
            }
            else
            {
                Assert.Contains(LinuxStrings.AppTaskVerified, line, StringComparison.Ordinal);
                Assert.Contains(verified.RunId, line, StringComparison.OrdinalIgnoreCase);
                Guid checkedId = Guid.Parse(verified.RunId);
                Assert.Equal(checkedId, summary.RunId);
                Assert.Equal(checkedId, summary.VerifiedRunId);
                Assert.Equal(checkedId, destination.GetProperty("run_id").GetGuid());
                Assert.Equal(checkedId, destination.GetProperty("verified_run_id").GetGuid());
            }
        }
    }

    private static async Task CheckCopies(TaskDefinition task, Copy? previous, Copy interrupted, bool pinned, Copy? retry = null)
    {
        var token = TestContext.Current.CancellationToken;
        foreach (var target in task.Destinations)
        {
            if (previous is not null)
            {
                await Check(previous);
            }
            if (pinned)
            {
                await Check(interrupted);
            }
            else
            {
                string error = await Export(interrupted, 1);
                Assert.Contains(LinuxStrings.AppReceiptMissing, error, StringComparison.Ordinal);
                Assert.DoesNotContain(interrupted.Receipt(target).ManifestSha256, error, StringComparison.OrdinalIgnoreCase);
            }
            if (retry is not null)
            {
                await Check(retry);
            }

            Task<string> Export(Copy copy, int exit) => CliProcess.RunAsync(exit,
                ["application", "receipt", task.Id, "--set", copy.RunId, "--destination", target.Id], cancellationToken: token);

            async Task Check(Copy copy)
            {
                string digest = (await Export(copy, 0)).Trim();
                Assert.Equal(copy.Receipt(target).ManifestSha256, digest, ignoreCase: true);
                var set = Assert.Single(SetCatalog.Scan(target.Path, task.Id), s => s.Header.RunId == copy.RunId);
                Assert.Equal("verified", ApplicationSetCheck.Check(set.Location, task.Id, task.Application!, digest, token));
                string file = Assert.Single(Directory.GetFiles(set.Location, "revision.txt", SearchOption.AllDirectories));
                Assert.Equal(copy.Marker, File.ReadAllText(file));
            }
        }
    }

    // Let the real agent create both sets and their independent receipts. Reassemble the durable
    // state at each interruption boundary while it is stopped. No crash hooks or timing races.
    private static async Task<(TaskDefinition Task, Copy? Previous, Copy Interrupted)> PrepareInterruption(
        ApplicationLab lab, string marker, string point, bool withPrevious)
    {
        using var snapshot = point == FirstRename ? new SqliteConnection("Data Source=:memory:") : null;
        snapshot?.Open();
        TaskDefinition task;
        AgentDatabase db;
        RunRecord pending;
        Copy? previous = null;
        Copy interrupted;
        ApprovedApplication before;
        await using (var first = new ServiceFixture())
        {
            await first.InitializeAsync();
            var request = await ApplicationServiceTests.CreateTemplate(first, lab);
            var template = Assert.Single((await first.SnapshotAsync()).Tasks, t => t.Id == request.TaskId);
            string bin = Assert.Single(template.DbServers).BinDir;
            InstallExporter(bin);
            Task<ApplicationResponse> Send(ApplicationRequest value) =>
                first.RequestAsync(ApplicationRequest.Method, value, ApplicationJson.Default.ApplicationRequest,
                    ApplicationJson.Default.ApplicationResponse);
            task = (await Send(request with { Accept = (await Send(request)).PlanId })).Task!;
            Assert.Equal(2, task.Destinations.Count);
            db = new AgentDatabase(DataFolders.DatabaseFile);
            if (withPrevious)
            {
                File.WriteAllText(marker, "previous");
                previous = Completed(task, await first.RunAsync(task.Id), "previous");
            }

            File.WriteAllText(marker, "interrupted");
            string hold = Path.Combine(bin, "hold");
            File.WriteAllText(hold, "");
            var capture = first.RunAsync(task.Id);
            try
            {
                string exporting = Path.Combine(bin, "exporting");
                await Waiting.Until(() => File.Exists(exporting) || capture.IsCompleted, "application export");
                Assert.True(File.Exists(exporting));
                pending = db.GetLastRuns()[task.Id];
                Assert.Null(pending.Status);
                Assert.Null(pending.FinishedAt);
                var running = new ApplicationAttempt(Guid.Parse(pending.RunId), pending.StartedAt, ApplicationAttempt.Running);
                Assert.Equal(running, db.GetLastApplicationAttempts([task])[task.Id]);
                await CheckJson(task, running);
                before = ApplicationVault.Read(task)!;
                if (snapshot is not null)
                {
                    using var live = OpenDatabase();
                    live.BackupDatabase(snapshot);
                }
            }
            finally
            {
                File.Delete(hold);
            }
            interrupted = Completed(task, await capture, "interrupted");
            Assert.Equal(pending.RunId, interrupted.RunId);
        }

        using var stopped = OpenDatabase();
        if (snapshot is not null)
        {
            // After only one rename the engine has not committed change tracking yet.
            snapshot.BackupDatabase(stopped);
        }
        else
        {
            // The engine has committed task_state and file_state. Undo only the service's
            // subsequent history and verification writes for this specific attempt.
            db.SaveRun(pending, applicationTask: task);
            using var checks = stopped.CreateCommand();
            checks.CommandText = "DELETE FROM set_checks WHERE task_id = $task AND run_id = $run";
            checks.Parameters.AddWithValue("$task", task.Id);
            checks.Parameters.AddWithValue("$run", pending.RunId);
            Assert.Equal(task.Destinations.Count, checks.ExecuteNonQuery());
        }
        if (point != VaultWritten)
        {
            ApplicationVault.Write(task, before);
        }
        if (point == FirstRename)
        {
            var second = task.Destinations[1];
            string path = Path.Combine(second.Path, interrupted.Receipt(second).SetName);
            Directory.Move(path, path + SetCatalog.PartialSuffix);
        }
        foreach (var destination in task.Destinations)
        {
            bool published = point != FirstRename || destination == task.Destinations[0];
            Assert.Equal(published, SetCatalog.Scan(destination.Path, task.Id).Exists(s => s.Header.RunId == interrupted.RunId));
        }
        return (task, previous, interrupted);
    }

    private static SqliteConnection OpenDatabase()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DataFolders.DatabaseFile, Mode = SqliteOpenMode.ReadWrite, Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    // Pause only the simulated dump, after the agent has persisted the run start and preflight.
    private static void InstallExporter(string bin)
    {
        string tool = Path.Combine(bin, "mariadb-dump");
        File.Move(tool, Path.Combine(bin, "dump"));
        File.WriteAllText(tool, """
            #!/bin/sh
            set -eu
            cd "${0%/*}"
            if [ -f hold ]; then
                : > exporting
                remaining=1800
                while [ -f hold ]; do
                    [ "$remaining" -gt 0 ] || exit 1
                    remaining=$((remaining - 1))
                    sleep 0.05
                done
            fi
            exec ./dump "$@"
            """);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }
}
