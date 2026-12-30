using System.Security.Cryptography;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Service.Platform;
using Microsoft.Data.Sqlite;

namespace Custos.Linux.Tests;

/// <summary>One isolated Linux process per peer identity. Only the test service advertises 2.0.0.</summary>
public sealed partial class TemplateInstallationTests
{
    [Fact]
    public Task Only_the_reviewing_administrator_can_install_the_unchanged_selection_once() =>
        WorkspaceAccessIpcTests.WithAgentAsync(Environment.GetEnvironmentVariable("CUSTOS_TEMPLATE_INSTALL_LAB"),
            (client, _, admin, token) => new Session(client, token).ExerciseAsync(admin), serviceVersion: "2.0.0");

    private sealed partial class Session(ServiceClient client, CancellationToken token)
    {
        private static readonly IpcJsonContext Json = IpcJsonContext.Default;

        private Task<AgentSnapshot> Snapshot() => client.RequestAsync(PipeProtocol.Methods.Snapshot,
            EmptyRequest.Instance, Json.EmptyRequest, Json.AgentSnapshot, token);

        private Task<TemplatePreviewResult> Preview(TemplatePreviewRequest request) =>
            client.RequestAsync(PipeProtocol.Methods.TemplatePreview, request,
                Json.TemplatePreviewRequest, Json.TemplatePreviewResult, token);

        private Task<TaskSaveResult> Apply(string confirmation, ServiceClient? peer = null) =>
            (peer ?? client).RequestAsync(PipeProtocol.Methods.TemplateApply, new TemplateApplyRequest(confirmation),
                Json.TemplateApplyRequest, Json.TaskSaveResult, token);

        private static TemplatePreviewRequest Signed(TemplateDefinition template, ECDsa key, TemplateBindings bindings, long revision) =>
            new(TemplatePackage.Sign(TemplateDocument.Write(template), key), TemplatePackage.Publisher(key), bindings, revision);

        private static async Task Refused(Func<Task> action, string code)
        {
            var refusal = await Assert.ThrowsAsync<ServiceRequestException>(action);
            Assert.Equal(code, refusal.Code);
        }

        private async Task<string> Review(TemplatePreviewRequest request, params string[] entries)
        {
            var preview = await Preview(request);
            Assert.False(string.IsNullOrWhiteSpace(preview.Text));
            foreach (string entry in entries)
            {
                Assert.Contains(entry, preview.Text, StringComparison.Ordinal);
            }
            Assert.False(string.IsNullOrWhiteSpace(preview.Confirmation));
            return preview.Confirmation!;
        }

        private static byte[] TasksOnDisk() => File.ReadAllBytes(Path.Combine(DataFolders.Config, ConfigStore.TasksFileName));

        private async Task Unchanged(AgentSnapshot before, byte[] tasks, string destination)
        {
            var after = await Snapshot();
            Assert.Equal(before.ConfigRevision, after.ConfigRevision);
            Assert.Equal(before.Tasks.Select(t => t.Id), after.Tasks.Select(t => t.Id));
            Assert.True(tasks.AsSpan().SequenceEqual(TasksOnDisk()));
            Assert.Empty(after.Credentials);
            Assert.Empty(after.Queue);
            Assert.Null(after.Current);
            Assert.Empty(Directory.GetFileSystemEntries(destination));
        }

        internal async Task ExerciseAsync(bool admin)
        {
            using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var definition = TemplateAuthor.Create("Documents", [new("docs", SourceKinds.Folder, true)], [],
                new TemplateFilters(["*.txt"], [], []));
            string source = TestPlace.NewFolder("documents");
            string target = TestPlace.NewFolder("copies");
            var bindings = new TemplateBindings
            {
                Name = "My documents", Sources = [new("docs", source)], Destinations = [new() { Path = target }],
            };
            var before = await Snapshot();
            Assert.Empty(before.Tasks);
            Assert.True(before.Settings.AllowAllUsersEdit);
            byte[] tasks = TasksOnDisk();
            var request = Signed(definition, signer, bindings, before.ConfigRevision);
            if (!admin)
            {
                // All template calls must be denied even where regular task edits are allowed.
                await Refused(() => Status(request), PipeProtocol.Errors.Forbidden);
                await Refused(() => Preview(request), PipeProtocol.Errors.Forbidden);
                await Refused(() => Apply(Guid.NewGuid().ToString("N")), PipeProtocol.Errors.Forbidden);
                await Unchanged(before, tasks, target);
                return;
            }

            using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Assert.Equal("new", (await Status(request)).State);
            var untrusted = request with { ExpectedPublisher = TemplatePackage.Publisher(stranger) };
            await Refused(() => Status(untrusted), PipeProtocol.Errors.Invalid);
            await Refused(() => Preview(untrusted), PipeProtocol.Errors.Invalid);
            var future = Signed(definition with { MinimumClient = "2.0.1" }, signer, bindings, before.ConfigRevision);
            await Refused(() => Preview(future), PipeProtocol.Errors.Invalid);

            // A valid source folder with no matching files cannot be approved.
            File.WriteAllText(Path.Combine(source, "ignored.log"), "ignored");
            var empty = await Preview(request);
            Assert.True(empty.Confirmation is null);
            File.WriteAllText(Path.Combine(source, "first.txt"), "example");
            string review = await Review(request, "first.txt", target);
            await Unchanged(before, tasks, target);
            await using (var peer = await ServiceClient.ConnectAsync(null, TimeSpan.FromSeconds(15), token))
            {
                var hello = await peer.RequestAsync(PipeProtocol.Methods.Hello,
                    new HelloRequest { Protocol = PipeProtocol.Version, ClientVersion = CustosInfo.Version },
                    Json.HelloRequest, Json.HelloResult, token);
                Assert.True(hello.IsAdmin);
                await Refused(() => Apply(review, peer), PipeProtocol.Errors.Conflict);
            }
            // Use a fresh review so the peer's refusal cannot mask a missing recheck.
            review = await Review(request, "first.txt");
            // Same file count and byte count, different name.
            File.Move(Path.Combine(source, "first.txt"), Path.Combine(source, "other.txt"));
            await Refused(() => Apply(review), PipeProtocol.Errors.Conflict);
            await Unchanged(before, tasks, target);

            review = await Review(request, "other.txt");
            var password = new PasswordRequest { Password = Guid.NewGuid().ToString("N") };
            await client.RequestAsync(PipeProtocol.Methods.PasswordSet, password, Json.PasswordRequest, Json.OkResult, token);
            var protectedState = await Snapshot();
            Assert.True(protectedState.ConfigRevision > before.ConfigRevision);
            Assert.Empty(protectedState.Tasks);
            tasks = TasksOnDisk();
            await Refused(() => Apply(review), PipeProtocol.Errors.Conflict);
            await Refused(() => Status(request), PipeProtocol.Errors.Conflict);
            await Refused(() => Preview(request), PipeProtocol.Errors.Conflict);
            request = request with { ConfigRevision = protectedState.ConfigRevision };
            review = await Review(request, "other.txt");
            await client.RequestAsync(PipeProtocol.Methods.PasswordLock, EmptyRequest.Instance, Json.EmptyRequest, Json.OkResult, token);
            await Refused(() => Status(request), PipeProtocol.Errors.PasswordRequired);
            await Refused(() => Apply(review), PipeProtocol.Errors.PasswordRequired);
            await Refused(() => Preview(request), PipeProtocol.Errors.PasswordRequired);
            await client.RequestAsync(PipeProtocol.Methods.PasswordUnlock, password, Json.PasswordRequest, Json.OkResult, token);
            await Refused(() => Apply(review), PipeProtocol.Errors.Conflict);
            await Unchanged(protectedState, tasks, target);

            review = await Review(request, "other.txt");
            var documents = (await Apply(review)).Task;
            Assert.False(documents.Enabled);
            Assert.Equal(bindings.Name, documents.Name);
            Assert.Equal(source, Assert.Single(documents.Sources).Path);
            Assert.Equal("*.txt", Assert.Single(documents.Filters.Include));
            Assert.Equal(target, Assert.Single(documents.Destinations).Path);
            Assert.Empty(documents.DbServers);
            var installed = await Snapshot();
            Assert.Equal(protectedState.ConfigRevision + 1, installed.ConfigRevision);
            Assert.Equal(documents.Id, Assert.Single(installed.Tasks).Id);
            tasks = TasksOnDisk();
            await Refused(() => Apply(review), PipeProtocol.Errors.Conflict);

            bindings.Name = "Another task";
            bindings.Destinations = [new() { Path = TestPlace.NewFolder("another-target") }];
            await Refused(() => Preview(request with { ConfigRevision = installed.ConfigRevision }), PipeProtocol.Errors.Conflict);
            var next = definition with { Revision = 2 };
            await Refused(() => Preview(Signed(next, signer, bindings, installed.ConfigRevision)), PipeProtocol.Errors.Conflict);
            var otherPublisher = Signed(next, stranger, bindings, installed.ConfigRevision);
            await Refused(() => Status(otherPublisher), PipeProtocol.Errors.Invalid);
            await Refused(() => Preview(otherPublisher), PipeProtocol.Errors.Invalid);
            await Unchanged(installed, tasks, target);
            await CheckUpdates(definition, signer, request, installed);
            await InstallMixed(signer, await Snapshot());
        }

        private async Task InstallMixed(ECDsa signer, AgentSnapshot before)
        {
            string source = TestPlace.NewFolder("attachments");
            File.WriteAllText(Path.Combine(source, "invoice.txt"), "example");
            string target = TestPlace.NewFolder("orders-backup");
            string path = Path.Combine(TestPlace.NewFolder("orders"), "orders.sqlite");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "CREATE TABLE orders(id INTEGER); INSERT INTO orders VALUES (1);";
                command.ExecuteNonQuery();
            }

            var template = TemplateAuthor.Create("Orders", [new("attachments", SourceKinds.Folder, true)],
                [new("orders", DbEngines.Sqlite)], new TemplateFilters([], [], []));
            var bindings = new TemplateBindings
            {
                Name = "Local orders",
                Sources = [new("attachments", source)],
                Databases = [new("orders", new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = path })],
                Destinations = [new() { Path = target }],
            };
            byte[] tasks = TasksOnDisk();
            var request = Signed(template, signer, bindings, before.ConfigRevision);
            await Refused(() => Preview(request), PipeProtocol.Errors.Invalid);
            bindings.QuiesceConfirmed = true;
            string review = await Review(request, "invoice.txt", "db/sqlite/orders.sqlite", Messages.MixedCaptureScope);
            File.Move(path, path + ".away");
            await Refused(() => Apply(review), PipeProtocol.Errors.Conflict);
            Assert.False(File.Exists(path));
            File.Move(path + ".away", path);
            review = await Review(request, "invoice.txt", "db/sqlite/orders.sqlite");
            await Unchanged(before, tasks, target);

            var mixed = (await Apply(review)).Task;
            Assert.False(mixed.Enabled);
            Assert.Equal(ScheduleTypes.Manual, mixed.Schedule.Type);
            Assert.False(mixed.Schedule.CatchUp);
            Assert.Equal(source, Assert.Single(mixed.Sources).Path);
            Assert.Equal(path, Assert.Single(mixed.DbServers).DatabasePath);
            Assert.Equal(target, Assert.Single(mixed.Destinations).Path);
            var after = await Snapshot();
            Assert.Equal(before.ConfigRevision + 1, after.ConfigRevision);
            Assert.Equal(2, after.Tasks.Count);
            Assert.All(after.Tasks, task => Assert.False(task.Enabled));
            Assert.Empty(after.Queue);
            Assert.Null(after.Current);
            Assert.Empty(Directory.GetFileSystemEntries(target));
            await CheckMixedUpdate(template, signer, mixed, after);
        }
    }
}
