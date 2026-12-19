using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Custos.Core.Monitor;
using Custos.Core.Storage;
using Custos.Core.Tests;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class RestoreExportFilesTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Only_a_signed_affirmative_reply_allows_the_job_to_be_published(bool authentic, bool permitted, bool expected)
    {
        var token = TestContext.Current.CancellationToken;
        var (job, _, target, exporter) = Create();
        string approval = Assert.IsType<string>(exporter.Approval());
        var snapshot = RestoreExportFiles.Inventory(job, token: token);
        string folder = TestPlace.NewFolder("restore-panel");
        var server = new FakeMonitorServer { Status = "approved" };
        using var client = new MonitorClient(server);
        var store = new LinkStore(folder, new XorProtector());
        store.Load();
        var host = new FakeMonitorHost { LinuxProfileLab = true, RestoreExport = approval };
        var database = new AgentDatabase(Path.Combine(folder, "agent.db"));
        using var link = new ServerLink(store, database, host, client);
        link.Connect(server.Code, newServer: true);
        await link.StepAsync(token);
        var command = server.Command(CommandKinds.RestoreExport, new JsonObject
        {
            ["task_id"] = Guid.NewGuid().ToString("D"), ["job_id"] = job.ToString("D"), ["task_revision"] = 1, ["approval"] = approval,
        }, DateTimeOffset.UtcNow.AddMinutes(5));
        string path = $"agent/commands/{command.Id}";
        server.Reply = request => request.Path == path + "/restore-export"
            ? new FakeMonitorServer.Answer(200, permitted ? """{"permitted":true}""" : """{"permitted":false}""", authentic)
            : null;
        host.AsyncExecute = async (operation, cancellation) =>
        {
            try
            {
                var result = await exporter.PublishAsync(job, snapshot, operation.OfferedRestoreExport!,
                    ct => link.ConfirmRestoreExportAsync(operation, ct), () => true, cancellation);
                return CommandOutcome.Done() with { Restore = new MonitorRestoreResult { Export = result } };
            }
            catch (UnauthorizedAccessException)
            {
                return CommandOutcome.Rejected("denied");
            }
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var execution = link.RunAsync(stop.Token);
        try
        {
            await Waiting.Until(() => server.To(path + "/result").Any(), "signed restore export receipt");
        }
        finally
        {
            await stop.CancelAsync();
            await execution;
        }
        var confirmation = Assert.Single(server.To(path + "/restore-export"));
        Assert.True(confirmation.SignatureValid);
        Assert.Equal(command.Payload.GetRawText(), confirmation.Body);
        var response = Assert.Single(server.To(path + "/result"));
        Assert.True(response.SignatureValid);
        Assert.Equal(expected, File.Exists(target));
        Assert.Equal(expected, response.Json["status"]!.GetValue<string>() == "done");
        Assert.DoesNotContain("test.sql", response.Body, StringComparison.Ordinal);
    }

    private static (Guid Job, string FilePath, string Target, RestoreExportFiles Exporter) Create()
    {
        Assert.SkipWhen(TestPlace.Installed, "Only use the test service directory.");
        Directory.CreateDirectory(DataFolders.Database, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Guid job = Guid.NewGuid();
        MonitorRestoreFiles.Reserve(job);
        string sub = Directory.CreateDirectory(Path.Combine(MonitorRestoreFiles.Output(job), "данные")).FullName;
        string file = Path.Combine(sub, "test.sql");
        File.WriteAllText(file, "SELECT 1;");
        File.SetUnixFileMode(sub, (UnixFileMode)0x1c0);
        File.SetUnixFileMode(file, (UnixFileMode)0x180);
        string outbox = TestPlace.NewFolder("restore-pickup");
        File.SetUnixFileMode(outbox, (UnixFileMode)0x1e8);
        var exporter = new RestoreExportFiles(outbox, Native.Stat(outbox)!.Value.Gid);
        return (job, file, Path.Combine(outbox, $"{job:D}.zip"), exporter);
    }

    [Fact]
    public async Task Pickup_appears_only_after_separate_consent_and_the_archive_matches_the_receipt()
    {
        var (job, _, target, exporter) = Create();
        var snapshot = RestoreExportFiles.Inventory(job, token: TestContext.Current.CancellationToken);
        string directory = Path.GetDirectoryName(target)!;
        string approval = Assert.IsType<string>(exporter.Approval());
        bool confirmed = false;
        var receipt = await exporter.PublishAsync(job, snapshot, approval, _ =>
        {
            Assert.Empty(Directory.GetFileSystemEntries(directory));
            confirmed = true;
            return Task.FromResult(true);
        }, () => true, TestContext.Current.CancellationToken);
        Assert.True(confirmed);
        Assert.Equal(target, Assert.Single(Directory.GetFiles(directory)));
        Assert.Equal((UnixFileMode)0x1a0, File.GetUnixFileMode(target));
        Assert.Equal(Native.Stat(directory)!.Value.Gid, Native.Stat(target)!.Value.Gid);
        Assert.Equal(job.ToString("D"), receipt.JobId);
        Assert.Equal(new FileInfo(target).Length, receipt.Bytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(target))), receipt.Sha256);
        using var zip = ZipFile.OpenRead(target);
        using var reader = new StreamReader(zip.GetEntry("данные/test.sql")!.Open());
        Assert.Equal("SELECT 1;", reader.ReadToEnd());
        await Assert.ThrowsAsync<IOException>(() => exporter.PublishAsync(job, snapshot, exporter.Approval()!,
            _ => Task.FromResult(true), () => true, TestContext.Current.CancellationToken));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(target))), receipt.Sha256);
    }

    [Fact]
    public async Task A_changed_tree_existing_symlink_or_withdrawn_privilege_never_publishes_files()
    {
        var (job, file, target, exporter) = Create();
        var snapshot = RestoreExportFiles.Inventory(job, token: TestContext.Current.CancellationToken);
        string directory = Path.GetDirectoryName(target)!;
        string approval = Assert.IsType<string>(exporter.Approval());
        await Assert.ThrowsAsync<InsufficientExportSpaceException>(() => exporter.PublishAsync(job, snapshot with { RequiredBytes = long.MaxValue },
            approval, _ => Task.FromResult(true), () => true, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => exporter.PublishAsync(job, snapshot, approval,
            _ => Task.FromResult(false), () => true, TestContext.Current.CancellationToken));
        bool valid = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => exporter.PublishAsync(job, snapshot, approval,
            _ => { valid = false; return Task.FromResult(true); }, () => valid, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => exporter.PublishAsync(job, snapshot, approval,
            _ => { File.SetUnixFileMode(directory, (UnixFileMode)0x1c0); return Task.FromResult(true); }, () => true, TestContext.Current.CancellationToken));
        Assert.Null(exporter.Approval());
        Assert.Empty(Directory.GetFileSystemEntries(directory));
        File.SetUnixFileMode(directory, (UnixFileMode)0x1e8);
        File.CreateSymbolicLink(target, file);
        await Assert.ThrowsAsync<IOException>(() => exporter.PublishAsync(job, snapshot, exporter.Approval()!,
            _ => Task.FromResult(true), () => true, TestContext.Current.CancellationToken));
        Assert.Equal(file, new FileInfo(target).LinkTarget);
        Assert.Equal("SELECT 1;", File.ReadAllText(file));
        File.Delete(target);
        File.WriteAllText(file, "changed");
        await Assert.ThrowsAsync<IOException>(() => exporter.PublishAsync(job, snapshot, exporter.Approval()!,
            _ => Task.FromResult(true), () => true, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFileSystemEntries(directory));
    }

    [Fact]
    public void Refuse_special_files_hard_links_and_untrusted_permissions()
    {
        var (job, file, target, exporter) = Create();
        string directory = Path.GetDirectoryName(target)!;
        File.SetUnixFileMode(directory, (UnixFileMode)0x1f8);
        Assert.Null(exporter.Approval());
        string other = file + ".link";
        File.CreateSymbolicLink(other, file);
        Assert.Throws<IOException>(() => RestoreExportFiles.Inventory(job, token: TestContext.Current.CancellationToken));
        File.Delete(other);
        Directory.CreateSymbolicLink(other, directory);
        Assert.Throws<IOException>(() => RestoreExportFiles.Inventory(job, token: TestContext.Current.CancellationToken));
        Directory.Delete(other);
        Assert.Equal(0, Tool.Run("ln", [file, other]).ExitCode);
        Assert.Throws<IOException>(() => RestoreExportFiles.Inventory(job, token: TestContext.Current.CancellationToken));
        File.Delete(other);
        Assert.Equal(0, Tool.Run("mkfifo", [other]).ExitCode);
        Assert.Throws<IOException>(() => RestoreExportFiles.Inventory(job, token: TestContext.Current.CancellationToken));
        File.Delete(other);
        File.SetUnixFileMode(file, (UnixFileMode)0x1b6);
        Assert.Throws<IOException>(() => RestoreExportFiles.Inventory(job, token: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void The_export_receipt_must_be_a_private_local_file_without_links()
    {
        var (job, file, _, _) = Create();
        string record = Path.Combine(MonitorRestoreFiles.RecordFolder(job), "job.json");
        File.CreateSymbolicLink(record, file);
        Assert.Throws<IOException>(() => MonitorRestoreFiles.OpenExportRecord(job));
        File.Delete(record);
        Assert.Equal(0, Tool.Run("ln", [file, record]).ExitCode);
        Assert.Throws<IOException>(() => MonitorRestoreFiles.OpenExportRecord(job));
        File.Delete(record);
        File.WriteAllText(record, "{}");
        File.SetUnixFileMode(record, (UnixFileMode)0x180);
        using var reader = new StreamReader(MonitorRestoreFiles.OpenExportRecord(job));
        Assert.Equal("{}", reader.ReadToEnd());
    }

    [Fact]
    public void No_old_incomplete_or_unbound_receipt_can_authorize_pickup()
    {
        Guid task = Guid.NewGuid();
        Guid job = Guid.NewGuid();
        var result = new MonitorRestoreJob(job.ToString("D"), "success")
        {
            FilesRestored = 1, FilesSkipped = 0, FilesFailed = 0, Warnings = 0, ExportTaskRevision = 1,
        };
        var old = new MonitorRestoreRecord("binding", task.ToString("D"), result);
        var record = old with { TaskRevision = 1, WorkspaceRevision = "grant", DestinationId = "storage", Inventory = new RestoreInventory("stamp", 1) };
        bool CanExport(MonitorRestoreRecord r) => r.CanExport("binding", "grant", task, job, 1);
        Assert.True(CanExport(record));
        Assert.False(CanExport(old));
        Assert.False(CanExport(record with { Binding = "different" }));
        Assert.False(CanExport(record with { WorkspaceRevision = "revoked" }));
        Assert.False(CanExport(record with { TaskId = Guid.NewGuid().ToString("D") }));
        Assert.False(CanExport(record with { TaskRevision = 2 }));
        Assert.False(CanExport(record with { Job = result with { State = "running" } }));
        Assert.False(CanExport(record with { Job = result with { FilesFailed = 1 } }));
    }
}
