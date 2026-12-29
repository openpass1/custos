using System.Globalization;
using System.Security.Cryptography;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;
using Microsoft.Data.Sqlite;

namespace Custos.Linux.Tests;

public sealed partial class TemplateExchangeTests
{
    private static async Task InstallAsync(ServiceClient client, string user, TaskDestination local, TaskDestination remote,
        CancellationToken token)
    {
        Task<AgentSnapshot> Snapshot() => client.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance,
            Json.EmptyRequest, Json.AgentSnapshot, token);
        Task<TemplateStatusResult> Status(TemplateStatusRequest request) =>
            client.RequestAsync(PipeProtocol.Methods.TemplateStatus, request, Json.TemplateStatusRequest, Json.TemplateStatusResult, token);
        Task<TemplatePreviewResult> Preview(TemplatePreviewRequest request) =>
            client.RequestAsync(PipeProtocol.Methods.TemplatePreview, request, Json.TemplatePreviewRequest, Json.TemplatePreviewResult, token);
        async Task Refuse(TemplatePreviewRequest request, string code)
        {
            var error = await Assert.ThrowsAsync<ServiceRequestException>(() => Preview(request));
            Assert.Equal(code, error.Code);
        }

        string folder = TestPlace.NewFolder(user + "-attachments");
        string database = Path.Combine(TestPlace.NewFolder(user + "-orders"), "orders.sqlite");
        var bindings = new TemplateBindings
        {
            Name = "Orders " + user, QuiesceConfirmed = true,
            Sources = [new("attachments", folder)],
            Databases = [new("orders", new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = database })],
            Destinations = [local, remote],
        };
        string publisher = File.ReadAllText(PublisherFile);
        using var outsider = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        TaskDefinition? previous = null;
        string? lastRun = null;
        for (int version = 1; version <= 2; version++)
        {
            RecipientWriteOrder(folder, database, user + "-" + version.ToString(CultureInfo.InvariantCulture));
            var before = await Snapshot();
            byte[] package = await TemplateReader.ReadAsync(Package(version), token);
            var rules = TemplateReader.Inspect(package, "2.0.0").Trust(publisher).Definition;
            var statusRequest = new TemplateStatusRequest(package, publisher, before.ConfigRevision);
            var status = await Status(statusRequest);
            Assert.Equal(previous is null ? "new" : "update", status.State);
            var request = new TemplatePreviewRequest(package, publisher, bindings, before.ConfigRevision);
            if (previous is not null)
            {
                Assert.Equal(previous.Id, status.TaskId);
                Assert.Equal(previous.Revision, status.TaskRevision);
                Assert.Empty(status.Conflicts!);
                request = request with
                {
                    Bindings = new(),
                    Change = new(previous.Id, previous.Revision, Rollback: false, AcceptChanges: true, QuiesceConfirmed: true),
                };
            }

            await Refuse(request with { Package = RecipientDamagedSignature(package) }, PipeProtocol.Errors.Invalid);
            // Even explicitly trusting a different signer cannot transfer ownership of the installed template.
            await Refuse(request with
            {
                Package = TemplatePackage.Sign(TemplateDocument.Write(rules), outsider),
                ExpectedPublisher = previous is null ? publisher : TemplatePackage.Publisher(outsider),
            }, PipeProtocol.Errors.Invalid);
            var preview = await Preview(request);
            Assert.Contains("invoice.txt", preview.Text, StringComparison.Ordinal);
            Assert.Contains("db/sqlite/orders.sqlite", preview.Text, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(preview.Confirmation));
            Assert.Equal(before.ConfigRevision, (await Snapshot()).ConfigRevision);
            var saved = await client.RequestAsync(PipeProtocol.Methods.TemplateApply, new TemplateApplyRequest(preview.Confirmation!),
                Json.TemplateApplyRequest, Json.TaskSaveResult, token);
            var task = saved.Task;
            var after = await Snapshot();
            Assert.Equal(before.ConfigRevision + 1, after.ConfigRevision);
            Assert.Equal(task.Id, Assert.Single(after.Tasks).Id);
            var installed = await Status(statusRequest with { ConfigRevision = after.ConfigRevision });
            Assert.Equal("installed", installed.State);
            Assert.Equal(version, installed.Revision);
            Assert.Equal(task.Id, installed.TaskId);
            RecipientCheckBindings(task, previous, bindings, installed, version);
            await Refuse(new TemplatePreviewRequest(package, publisher, bindings, after.ConfigRevision), PipeProtocol.Errors.Conflict);

            var started = await client.RequestAsync(PipeProtocol.Methods.TaskRun, new TaskRequest { TaskId = task.Id },
                Json.TaskRequest, Json.OkResult, token);
            Assert.True(started.Ok);
            var finished = await ServiceFixture.WaitAsync(Snapshot, state => state.Current is null && state.Queue.Count == 0
                && state.States.Single(s => s.TaskId == task.Id).LastRun is { Status: not null } run && run.RunId != lastRun);
            Assert.False(Assert.Single(finished.Tasks).Enabled);
            var run = finished.States.Single(s => s.TaskId == task.Id).LastRun!;
            Assert.Equal(RunStatuses.Success, run.Status);
            Assert.Equal(RunTriggers.Manual, run.Trigger);
            Assert.Equal(BackupTypes.Full, run.BackupType);
            Assert.True(run.Verify?.Ok);
            Assert.True(Assert.Single(run.Databases).Ok);
            Assert.Equal(2, run.Destinations.Count);
            foreach (var target in task.Destinations)
            {
                var copy = Assert.Single(run.Destinations, d => d.DestinationId == target.Id);
                Assert.Equal(RunStatuses.Success, copy.Status);
                var ids = new RecoveryExportRequest(task.Id, run.RunId, target.Id);
                var exported = await client.RequestAsync(PipeProtocol.Methods.RecoveryExport, ids,
                    Json.RecoveryExportRequest, Json.RecoveryExportResult, token);
                var record = Assert.Single(RecoveryFile.Read(exported.Receipt).Sets);
                Assert.Equal(task.Id, record.TaskId);
                Assert.Equal(run.RunId, record.RunId);
                Assert.Equal(target.Id, record.DestinationId);
                Assert.Equal(copy.SetName, record.SetName);
                await File.WriteAllBytesAsync(Receipt(user, version, target.Kind), exported.Receipt, token);
            }
            lastRun = run.RunId;
            previous = task;
        }
    }

    private static void RecipientCheckBindings(TaskDefinition task, TaskDefinition? previous, TemplateBindings bindings,
        TemplateStatusResult installed, int version)
    {
        Assert.False(task.Enabled);
        Assert.Equal(bindings.Name, task.Name);
        Assert.Equal(ScheduleTypes.Manual, task.Schedule.Type);
        Assert.False(task.Schedule.CatchUp);
        string[] masks = version == 1 ? ["*.txt"] : ["*.txt", "*.pdf"];
        Assert.Equal(masks, task.Filters.Include);
        Assert.Empty(task.Filters.Exclude);
        Assert.Empty(task.Filters.ExcludeDirs);
        var source = Assert.Single(task.Sources);
        Assert.Equal(bindings.Sources[0].Path, source.Path);
        Assert.True(source.Recursive);
        var database = Assert.Single(task.DbServers);
        Assert.Equal(DbEngines.Sqlite, database.Engine);
        Assert.Equal(bindings.Databases[0].Server.DatabasePath, database.DatabasePath);
        Assert.Equal(source.Id, installed.SlotIds!["attachments"]);
        Assert.Equal(database.Id, installed.SlotIds["orders"]);
        if (previous is not null)
        {
            Assert.Equal(previous.Id, task.Id);
            Assert.Equal(previous.Revision + 1, task.Revision);
            Assert.Equal(previous.Sources[0].Id, source.Id);
            Assert.Equal(previous.DbServers[0].Id, database.Id);
        }

        Assert.Equal(2, task.Destinations.Count);
        foreach (var binding in bindings.Destinations)
        {
            var target = Assert.Single(task.Destinations, d => d.Kind == binding.Kind);
            Assert.Equal(binding.Path, target.Path);
            Assert.Equal(binding.Host, target.Host);
            Assert.Equal(binding.Port, target.Port);
            Assert.True(binding.CredentialId == target.CredentialId && binding.ServerFingerprint == target.ServerFingerprint);
            if (previous is not null)
            {
                Assert.Equal(Assert.Single(previous.Destinations, d => d.Kind == binding.Kind).Id, target.Id);
            }
        }
    }

    private static byte[] RecipientDamagedSignature(byte[] package)
    {
        // Keep the JSON, base64 and signed payload valid. Change one character within the signature.
        byte[] copy = [.. package];
        ReadOnlySpan<byte> prefix = "\"signature\":\""u8;
        int start = copy.AsSpan().IndexOf(prefix);
        Assert.True(start >= 0);
        int position = start + prefix.Length + 12;
        copy[position] = copy[position] == 'A' ? (byte)'B' : (byte)'A';
        return copy;
    }

    private static void RecipientWriteOrder(string folder, string database, string marker)
    {
        foreach (string name in new[] { "invoice.txt", "invoice.pdf", "skip.bin" })
        {
            File.WriteAllText(Path.Combine(folder, name), marker + "/" + name);
        }
        // No writers or pooled connections survive the explicit quiescence confirmation.
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS orders (marker TEXT, attachment TEXT);
            DELETE FROM orders;
            INSERT INTO orders VALUES ($marker, 'invoice.txt');
            """;
        command.Parameters.AddWithValue("$marker", marker);
        command.ExecuteNonQuery();
    }
}
