using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Storage;
using Custos.Service.Platform;
using Microsoft.Data.Sqlite;

namespace Custos.Linux.Tests;

/// <summary>Each identity gets a fresh service, history database and Unix socket.</summary>
public sealed class RecoveryReceiptTests
{
    [Fact]
    public Task Only_an_administrator_can_export_and_restore_the_recorded_copy_for_each_date_and_destination() =>
        WorkspaceAccessIpcTests.WithAgentAsync(Environment.GetEnvironmentVariable("CUSTOS_RECOVERY_RECEIPT_LAB"),
            (client, _, admin, token) => new Session(client, token).ExerciseAsync(admin));

    private sealed class Session(ServiceClient client, CancellationToken token)
    {
        private static readonly IpcJsonContext Json = IpcJsonContext.Default;
        private static string PrivateLogs => Path.Combine(DataFolders.RunLogs, "applications");
        private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        private Task<AgentSnapshot> Snapshot() => client.RequestAsync(PipeProtocol.Methods.Snapshot,
            EmptyRequest.Instance, Json.EmptyRequest, Json.AgentSnapshot, token);

        private Task<RecoveryExportResult> Export(RecoveryExportRequest request) =>
            client.RequestAsync(PipeProtocol.Methods.RecoveryExport, request, Json.RecoveryExportRequest,
                Json.RecoveryExportResult, token);

        private Task<RecoveryPreviewResult> Preview(RecoveryRequest request) =>
            client.RequestAsync(PipeProtocol.Methods.RecoveryPreview, request, Json.RecoveryRequest,
                Json.RecoveryPreviewResult, token);

        private Task<RestoreStartResult> Start(RecoveryRequest request) =>
            client.RequestAsync(PipeProtocol.Methods.RecoveryStart, request, Json.RecoveryRequest,
                Json.RestoreStartResult, token);

        private Task<RestoreStatusResult> Status() => client.RequestAsync(PipeProtocol.Methods.RestoreStatus,
            EmptyRequest.Instance, Json.EmptyRequest, Json.RestoreStatusResult, token);

        private Task<RunLogResult> ReadLog(string id, long? offset = null) => client.RequestAsync(PipeProtocol.Methods.RunLog,
            new RunLogRequest { RunId = id, Offset = offset }, Json.RunLogRequest, Json.RunLogResult, token);

        private static async Task Refused(Func<Task> action, string code)
        {
            var refusal = await Assert.ThrowsAsync<ServiceRequestException>(action);
            Assert.Equal(code, refusal.Code);
        }

        private async Task CheckAccess(bool admin)
        {
            var password = new PasswordRequest { Password = Guid.NewGuid().ToString("N") };
            if (admin)
            {
                await client.RequestAsync(PipeProtocol.Methods.PasswordSet, password, Json.PasswordRequest, Json.OkResult, token);
                await client.RequestAsync(PipeProtocol.Methods.PasswordLock, EmptyRequest.Instance, Json.EmptyRequest, Json.OkResult, token);
            }
            // Even malformed input must be refused before the service opens the source or consults history.
            string denied = admin ? PipeProtocol.Errors.PasswordRequired : PipeProtocol.Errors.Forbidden;
            var ids = new RecoveryExportRequest(TaskDefinition.NewId(), TaskDefinition.NewId(), TaskDefinition.NewId());
            string target = EmptyTarget();
            var request = new RecoveryRequest(new RestoreStartRequest
            {
                Folder = TestPlace.NewFolder("absent"), Location = "missing", SetRunId = ids.RunId, TargetFolder = target,
            }, []);
            await Refused(() => Export(ids), denied);
            await Refused(() => Preview(request), denied);
            await Refused(() => Start(request), denied);
            Assert.Empty(Directory.GetFileSystemEntries(target));
            if (admin)
            {
                await client.RequestAsync(PipeProtocol.Methods.PasswordUnlock, password, Json.PasswordRequest, Json.OkResult, token);
                await Refused(() => Export(ids), PipeProtocol.Errors.NotFound);
            }
        }

        internal async Task ExerciseAsync(bool admin)
        {
            await CheckAccess(admin);
            if (!admin)
            {
                await CheckPrivateLogHidden();
                return;
            }

            string source = TestPlace.NewFolder("attachments");
            string database = Path.Combine(TestPlace.NewFolder("database"), "orders.sqlite");
            string invoice = Path.Combine(source, "invoice.txt");
            WriteOrder(database, invoice, "alpha");
            var task = ServiceTests.NewTask("Orders", source, TestPlace.NewFolder("first"));
            task.Enabled = false;
            task.DbServers = [new() { Engine = DbEngines.Sqlite, DatabasePath = database }];
            task.Destinations.Add(new TaskDestination { Path = TestPlace.NewFolder("second") });
            task.Verify.EveryRuns = 1;
            task = (await client.RequestAsync(PipeProtocol.Methods.TaskSave, new TaskSaveRequest { Task = task },
                Json.TaskSaveRequest, Json.TaskSaveResult, token)).Task;
            await ServiceFixture.WaitAsync(Snapshot, state =>
                state.States.Single(s => s.TaskId == task.Id).SourceVolume is { Checking: false, Queued: false });
            var first = await Capture(task.Id, null);
            WriteOrder(database, invoice, "bravo");
            var second = await Capture(task.Id, first.RunId);
            Directory.Move(source, source + ".offline");
            File.Move(database, database + ".offline");

            // The service must be able to issue all four receipts without opening either destination.
            foreach (var destination in task.Destinations)
            {
                Directory.Move(destination.Path, destination.Path + ".offline");
            }
            var receipts = new Dictionary<RecoveryExportRequest, byte[]>();
            foreach (var run in new[] { first, second })
            {
                foreach (var destination in task.Destinations)
                {
                    var key = new RecoveryExportRequest(task.Id, run.RunId, destination.Id);
                    receipts.Add(key, (await Export(key)).Receipt);
                    Assert.False(Directory.Exists(destination.Path));
                }
            }

            // Model a pre-upgrade history row. The real set is available again, but it cannot vouch for itself.
            Assert.False(TestPlace.Installed);
            Assert.Equal(Path.Combine(TestPlace.Data, "db", "custos.db"), DataFolders.DatabaseFile);
            new AgentDatabase(DataFolders.DatabaseFile).SaveRun(first);
            foreach (var destination in task.Destinations)
            {
                Directory.Move(destination.Path + ".offline", destination.Path);
                var older = new RecoveryExportRequest(task.Id, first.RunId, destination.Id);
                var newer = older with { RunId = second.RunId };
                await Refused(() => Export(older), PipeProtocol.Errors.NotFound);
                byte[] reissued = (await Export(newer)).Receipt;
                Assert.True(receipts[newer].AsSpan().SequenceEqual(reissued));

                var list = await client.RequestAsync(PipeProtocol.Methods.RestoreList,
                    new RestoreListRequest { Folder = destination.Path }, Json.RestoreListRequest, Json.RestoreListResult, token);
                Assert.Empty(list.Problems);
                Assert.Equal(2, list.Sets.Count);
                var early = await Recover(destination.Path, list, older, receipts[older], "alpha");
                var late = await Recover(destination.Path, list, newer, receipts[newer], "bravo");
                if (destination.Id == task.Destinations[0].Id)
                {
                    await CheckRejections(destination.Path, early, receipts[older], receipts[newer]);
                    await CheckTampering(destination.Path, late, receipts[newer]);
                }
                Directory.Move(destination.Path, destination.Path + ".offline");
            }
        }

        private async Task CheckPrivateLogHidden()
        {
            // This peer cannot start a real restore. Seed its isolated service with a discoverable private log.
            Directory.CreateDirectory(PrivateLogs, OwnerOnly);
            var job = Guid.NewGuid();
            using var log = RunLogFile.Create(PrivateLogs, Messages.RestoreLogName, job.ToString("N"), DateTimeOffset.UtcNow);
            log.Write(RunLogLevel.Info, "invoice.txt");
            // Restore sends N, while the history lookup uses D. Both have the same on-disk prefix.
            Assert.Equal(log.Path, RunLogFile.Find(DataFolders.RunLogs, job.ToString("D")));
            foreach (string id in new[] { job.ToString("N"), job.ToString("D") })
            {
                var excerpt = await ReadLog(id);
                Assert.False(excerpt.Found);
                Assert.Null(excerpt.Path);
                Assert.Empty(excerpt.Lines);
                var download = await ReadLog(id, 0);
                Assert.False(download.Found);
                Assert.Null(download.LogBytes);
                Assert.Null(download.FileLength);
            }
        }

        private async Task<RunRecord> Capture(string taskId, string? previous)
        {
            var start = await client.RequestAsync(PipeProtocol.Methods.TaskRun, new TaskRequest { TaskId = taskId },
                Json.TaskRequest, Json.OkResult, token);
            Assert.True(start.Ok);
            var snapshot = await ServiceFixture.WaitAsync(Snapshot, state => state.Current is null && state.Queue.Count == 0
                && state.States.Single(s => s.TaskId == taskId).LastRun is { Status: not null } run && run.RunId != previous);
            var saved = snapshot.States.Single(s => s.TaskId == taskId).LastRun!;
            Assert.Equal(RunStatuses.Success, saved.Status);
            Assert.True(saved.Verify?.Ok);
            Assert.True(Assert.Single(saved.Databases).Ok);
            Assert.Equal(2, saved.Destinations.Count);
            Assert.All(saved.Destinations, d => Assert.Equal(RunStatuses.Success, d.Status));
            return saved;
        }

        private static void WriteOrder(string database, string invoice, string revision)
        {
            File.WriteAllText(invoice, revision);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS orders (id INTEGER PRIMARY KEY, attachment TEXT, revision TEXT);
                INSERT OR REPLACE INTO orders VALUES (1, 'invoice.txt', $revision);
                """;
            command.Parameters.AddWithValue("$revision", revision);
            command.ExecuteNonQuery();
        }

        private static void CheckOrder(string path, string revision)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly,
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", command.ExecuteScalar());
            command.CommandText = "SELECT revision FROM orders WHERE id = 1 AND attachment = 'invoice.txt'";
            Assert.Equal(revision, command.ExecuteScalar());
        }

        private static string EmptyTarget()
        {
            string target = TestPlace.NewFolder("recovered");
            File.SetUnixFileMode(target, OwnerOnly);
            return target;
        }

        private static RecoveryRequest FromFolder(string folder, RestoreSetInfo set, byte[] receipt) => new(new RestoreStartRequest
        {
            Folder = folder, Location = set.Location, Where = set.Where, SetRunId = set.Header.RunId,
            ExpectedIncomplete = set.IsIncomplete, TargetFolder = EmptyTarget(),
        }, receipt);

        private async Task<RestoreResult> RunRecovery(RecoveryRequest request)
        {
            var job = await Start(request);
            Assert.True(job.Ok);
            Assert.False(string.IsNullOrEmpty(job.JobId));
            var completed = await ServiceFixture.WaitAsync(Status, s => s.JobId == job.JobId && !s.Running);
            Assert.Equal(job.LogFile, completed.LogFile);
            Assert.StartsWith(PrivateLogs + Path.DirectorySeparatorChar, job.LogFile, StringComparison.Ordinal);
            Assert.Equal(OwnerOnly, File.GetUnixFileMode(PrivateLogs));
            var log = await ReadLog(Guid.Parse(job.JobId).ToString("D"));
            Assert.True(log.Found);
            Assert.Equal(job.LogFile, log.Path);
            return Assert.IsType<RestoreResult>(completed.Result);
        }

        private async Task<RestoreSetInfo> Recover(string folder, RestoreListResult list, RecoveryExportRequest ids,
            byte[] receipt, string revision)
        {
            var set = Assert.Single(list.Sets, s => s.Header.RunId == ids.RunId);
            Assert.False(set.IsIncomplete);
            Assert.Null(set.DestinationId);
            var record = Assert.Single(RecoveryFile.Read(receipt).Sets);
            Assert.Equal(ids.TaskId, record.TaskId);
            Assert.Equal(ids.RunId, record.RunId);
            Assert.Equal(ids.DestinationId, record.DestinationId);
            Assert.Equal(set.Header.SetName, record.SetName);
            Assert.Equal("folder", record.Storage);
            Assert.Null(record.PreviousRunId);
            string manifest = Path.Combine(set.Location, SetManifest.FileName);
            string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(manifest)));
            Assert.Equal(digest, record.ManifestSha256, ignoreCase: true);
            var history = await client.RequestAsync(PipeProtocol.Methods.HistoryGet, new HistoryRequest { TaskId = ids.TaskId },
                Json.HistoryRequest, Json.HistoryResult, token);
            Assert.Contains(history.Runs, r => r.RunId == ids.RunId);
            string publicHistory = JsonSerializer.Serialize(history, Json.HistoryResult);
            Assert.False(publicHistory.Contains("recovery_receipts", StringComparison.OrdinalIgnoreCase));
            Assert.False(publicHistory.Contains(digest, StringComparison.OrdinalIgnoreCase));
            Assert.False(JsonSerializer.Serialize(await Snapshot(), Json.AgentSnapshot).Contains(digest, StringComparison.OrdinalIgnoreCase));

            var request = FromFolder(folder, set, receipt);
            string target = request.Restore.TargetFolder!;
            var preview = await Preview(request);
            Assert.Contains(Messages.RecoveryGuideVerified, preview.Text, StringComparison.Ordinal);
            Assert.Contains(target, preview.Text, StringComparison.Ordinal);
            Assert.Contains("invoice.txt", preview.Text, StringComparison.Ordinal);
            Assert.Contains("orders.sqlite", preview.Text, StringComparison.Ordinal);
            Assert.Contains(Messages.ReadmeSqlite, preview.Text, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(target));
            var result = await RunRecovery(request);
            Assert.Equal(RunStatuses.Success, result.Status);
            Assert.False(result.SourceIncomplete);
            Assert.Equal(0, result.FilesFailed);
            Assert.Equal(0, result.FilesSkipped);
            string invoice = Assert.Single(Directory.GetFiles(target, "invoice.txt", SearchOption.AllDirectories));
            Assert.Equal(revision, File.ReadAllText(invoice));
            var dump = Assert.Single(set.Header.Databases);
            Assert.NotNull(dump.File);
            CheckOrder(Path.Combine(target, dump.File), revision);
            Assert.True(File.Exists(Path.Combine(target, "db", "README.txt")));
            return set;
        }

        private async Task CheckRejections(string folder, RestoreSetInfo set, byte[] receipt, byte[] otherDate)
        {
            var request = FromFolder(folder, set, receipt);
            string target = request.Restore.TargetFolder!;
            var uncheckedPlan = await Preview(request with { Receipt = null });
            Assert.Contains(Messages.RecoveryGuideUnchecked, uncheckedPlan.Text, StringComparison.Ordinal);
            await Refused(() => Start(request with { Receipt = null }), PipeProtocol.Errors.Invalid);
            await Refused(() => Start(request with { Receipt = [] }), PipeProtocol.Errors.Invalid);
            await Refused(() => Start(request with { Receipt = otherDate }), PipeProtocol.Errors.Invalid);
            File.SetUnixFileMode(target, OwnerOnly | UnixFileMode.OtherWrite);
            await Refused(() => Preview(request), PipeProtocol.Errors.Invalid);
            await Refused(() => Start(request), PipeProtocol.Errors.Invalid);
            File.SetUnixFileMode(target, OwnerOnly);
            request.Restore.Existing = RestoreExisting.Overwrite;
            await Refused(() => Start(request), PipeProtocol.Errors.Invalid);
            request.Restore.Existing = RestoreExisting.Skip;
            request.Restore.DumpsFolder = EmptyTarget();
            await Refused(() => Start(request), PipeProtocol.Errors.Invalid);
            Assert.Empty(Directory.GetFileSystemEntries(request.Restore.DumpsFolder));
            Assert.Empty(Directory.GetFileSystemEntries(target));
            request.Restore.DumpsFolder = null;
            string existing = Path.Combine(target, "keep.txt");
            File.WriteAllText(existing, "keep");
            await Refused(() => Preview(request), PipeProtocol.Errors.Invalid);
            Assert.Equal(existing, Assert.Single(Directory.GetFileSystemEntries(target)));
            Assert.Equal("keep", File.ReadAllText(existing));
        }

        private async Task CheckTampering(string folder, RestoreSetInfo set, byte[] receipt)
        {
            // Extra whitespace leaves the JSON and its run ID valid. The receipt commits to the original bytes.
            var request = FromFolder(folder, set, receipt);
            await Preview(request);
            string manifest = Path.Combine(set.Location, SetManifest.FileName);
            byte[] original = File.ReadAllBytes(manifest);
            File.AppendAllText(manifest, " ");
            var rejected = await RunRecovery(request);
            Assert.Equal(RunStatuses.Error, rejected.Status);
            Assert.Empty(Directory.GetFileSystemEntries(request.Restore.TargetFolder!));
            File.WriteAllBytes(manifest, original);

            // A valid receipt authenticates the manifest only. Each payload still has to pass its own hash.
            foreach (string name in new[] { "invoice.txt", "orders.sqlite" })
            {
                request = FromFolder(folder, set, receipt);
                await Preview(request);
                string file = Assert.Single(Directory.GetFiles(set.Location, name, SearchOption.AllDirectories));
                original = File.ReadAllBytes(file);
                byte[] damaged = [.. original];
                damaged[^1] ^= 1;
                File.WriteAllBytes(file, damaged);
                var result = await RunRecovery(request);
                Assert.Equal(RunStatuses.Error, result.Status);
                Assert.Empty(Directory.GetFiles(request.Restore.TargetFolder!, name, SearchOption.AllDirectories));
                Assert.False(File.Exists(Path.Combine(request.Restore.TargetFolder!, "db", "README.txt")));
                File.WriteAllBytes(file, original);
            }
        }
    }
}
