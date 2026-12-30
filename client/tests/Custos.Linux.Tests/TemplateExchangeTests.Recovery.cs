using System.Globalization;
using System.Text;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Microsoft.Data.Sqlite;

namespace Custos.Linux.Tests;

public sealed partial class TemplateExchangeTests
{
    private static async Task RestoreAsync(ServiceClient client, string user, int version, string store,
        TaskDestination source, CancellationToken token)
    {
        // The only evidence available on this machine is the selected administrator's receipt.
        byte[] receipt = RecoveryFile.ReadLocal(Receipt(user, version, store));
        var item = Assert.Single(RecoveryFile.Read(receipt).Sets);
        Assert.Null(item.PreviousRunId);
        var history = await client.RequestAsync(PipeProtocol.Methods.HistoryGet, new HistoryRequest { TaskId = item.TaskId },
            Json.HistoryRequest, Json.HistoryResult, token);
        Assert.Empty(history.Runs);
        Assert.Equal(store, source.Kind);
        var location = store == DestinationKinds.Local ? new RestoreListRequest { Folder = source.Path }
            : new RestoreListRequest { Destination = source };
        if (store == DestinationKinds.Sftp)
        {
            // The Linux fixture can also see the path locally. Prove that the service actually checks the SSH host.
            string? fingerprint = source.ServerFingerprint;
            source.ServerFingerprint = "SHA256:" + new string('A', 43);
            var rejected = await client.RequestAsync(PipeProtocol.Methods.RestoreList, location,
                Json.RestoreListRequest, Json.RestoreListResult, token);
            Assert.Empty(rejected.Sets);
            Assert.NotEmpty(rejected.Problems);
            source.ServerFingerprint = fingerprint;
        }
        var list = await client.RequestAsync(PipeProtocol.Methods.RestoreList, location,
            Json.RestoreListRequest, Json.RestoreListResult, token);
        Assert.Empty(list.Problems);
        Assert.Equal(2, list.Sets.Count);
        // Both runs can have the same timestamp at the precision of the destination.
        var chosen = Assert.Single(list.Sets, set => set.Header.RunId == item.RunId);
        var other = Assert.Single(list.Sets, set => set.Header.RunId != item.RunId);
        Assert.NotEqual(chosen.Location, other.Location);
        Assert.Equal(item.SetName, chosen.Header.SetName);
        Assert.Equal(item.Storage, chosen.Storage);
        Assert.All(list.Sets, set =>
        {
            Assert.Null(set.DestinationId);
            Assert.Equal(item.TaskId, set.Header.TaskId);
            Assert.Equal(BackupTypes.Full, set.Header.BackupType);
            Assert.False(set.IsIncomplete);
            Assert.Equal(DbEngines.Sqlite, Assert.Single(set.Header.Databases).Engine);
        });
        Assert.Equal((long)version, chosen.Header.SetFileCount);
        Assert.Equal(3L - version, other.Header.SetFileCount);

        string target = TestPlace.NewFolder("recovery");
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(target, ownerOnly);
        RecoveryRequest Select(RestoreSetInfo set) => new(new RestoreStartRequest
        {
            Folder = location.Folder, Destination = location.Destination, Location = set.Location, Where = set.Where,
            SetRunId = set.Header.RunId, ExpectedIncomplete = set.IsIncomplete, TargetFolder = target,
        }, receipt);
        Task<RecoveryPreviewResult> Preview(RecoveryRequest request) =>
            client.RequestAsync(PipeProtocol.Methods.RecoveryPreview, request, Json.RecoveryRequest, Json.RecoveryPreviewResult, token);
        Task<RestoreStartResult> Start(RecoveryRequest request) =>
            client.RequestAsync(PipeProtocol.Methods.RecoveryStart, request, Json.RecoveryRequest, Json.RestoreStartResult, token);
        Task<RestoreStatusResult> Status() =>
            client.RequestAsync(PipeProtocol.Methods.RestoreStatus, EmptyRequest.Instance, Json.EmptyRequest, Json.RestoreStatusResult, token);

        var request = Select(chosen);
        await RecoveryRefusedAsync(() => Preview(Select(other)));
        await RecoveryRefusedAsync(() => Start(Select(other)));
        await RecoveryRefusedAsync(() => Start(request with { Receipt = receipt[..^1] }));
        Assert.Null((await Status()).JobId);
        Assert.Empty(Directory.GetFileSystemEntries(target));

        // Change just one hex digit. The receipt is well formed and still identifies this exact run.
        // The worker must check the manifest again even if a successful preview preceded the start.
        string hash = item.ManifestSha256;
        var altered = item with { ManifestSha256 = (hash[0] == '0' ? "1" : "0") + hash[1..] };
        var corrupted = request with { Receipt = RecoveryFile.Write(new RecoveryBundle(1, [altered])) };
        await RecoveryRefusedAsync(() => Preview(corrupted));
        var preview = await Preview(request);
        Assert.Contains(Messages.RecoveryGuideVerified, preview.Text, StringComparison.Ordinal);
        Assert.Contains(item.SetName, preview.Text, StringComparison.Ordinal);
        Assert.Contains(target, preview.Text, StringComparison.Ordinal);
        Assert.Contains("invoice.txt", preview.Text, StringComparison.Ordinal);
        Assert.Equal(version == 2, preview.Text.Contains("invoice.pdf", StringComparison.Ordinal));
        Assert.DoesNotContain("skip.bin", preview.Text, StringComparison.Ordinal);
        Assert.Contains("orders.sqlite", preview.Text, StringComparison.Ordinal);
        Assert.Contains(Messages.ReadmeSqlite, preview.Text, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(target));

        var refused = await Run(corrupted);
        Assert.Equal(RunStatuses.Error, refused.Status);
        Assert.Equal(Messages.RecoveryUnverified, refused.ErrorMessage);
        Assert.Equal(0, refused.FilesRestored);
        Assert.Empty(Directory.GetFileSystemEntries(target));

        var result = await Run(request);
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.False(result.SourceIncomplete);
        Assert.Equal(0, result.FilesFailed);
        Assert.Equal(0, result.FilesSkipped);
        Assert.Equal(0, result.Warnings);
        Assert.Equal(version + 1L, result.FilesRestored);
        Assert.Equal(ownerOnly, File.GetUnixFileMode(target));
        string marker = user + "-" + version.ToString(CultureInfo.InvariantCulture);
        RecoveryCheckContents(target, marker, version, Assert.Single(chosen.Header.Databases));

        async Task<RestoreResult> Run(RecoveryRequest input)
        {
            var job = await Start(input);
            Assert.True(job.Ok);
            Assert.NotEmpty(job.JobId);
            var finished = await ServiceFixture.WaitAsync(Status, status => status.JobId == job.JobId && !status.Running);
            Assert.Equal(target, finished.Target);
            Assert.Equal(item.SetName, finished.SetName);
            Assert.Equal(job.LogFile, finished.LogFile);
            return Assert.IsType<RestoreResult>(finished.Result);
        }
    }

    private static async Task RecoveryRefusedAsync(Func<Task> action)
    {
        var refusal = await Assert.ThrowsAsync<ServiceRequestException>(action);
        Assert.Equal(PipeProtocol.Errors.Invalid, refusal.Code);
    }

    private static void RecoveryCheckContents(string target, string marker, int version, ManifestDatabase dump)
    {
        // Check the actual restored bytes, independently of counts, paths and strings in the preview.
        string[] files = Directory.GetFiles(target, "*", SearchOption.AllDirectories);
        byte[] expected = Encoding.UTF8.GetBytes(marker + "/invoice.txt");
        Assert.Equal(expected, File.ReadAllBytes(Assert.Single(files, path => Path.GetFileName(path) == "invoice.txt")));
        if (version == 2)
        {
            Assert.Equal(Encoding.UTF8.GetBytes(marker + "/invoice.pdf"),
                File.ReadAllBytes(Assert.Single(files, path => Path.GetFileName(path) == "invoice.pdf")));
        }
        else
        {
            Assert.DoesNotContain(files, path => path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        }
        Assert.DoesNotContain(files, path => path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(Path.Combine(target, "db", "README.txt"), files);
        Assert.NotNull(dump.File);
        string database = Path.Combine(target, dump.File);
        Assert.Contains(database, files);
        Assert.Equal(version + 2, files.Length);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", command.ExecuteScalar());
        command.CommandText = "SELECT marker, attachment FROM orders";
        using var rows = command.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal(marker, rows.GetString(0));
        Assert.Equal("invoice.txt", rows.GetString(1));
        Assert.False(rows.Read());
    }
}
