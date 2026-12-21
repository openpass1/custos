using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Transfer;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>Exercise the Desktop selection before the file picker, then import into a fresh configuration.</summary>
internal static class PortableExportCheck
{
    internal static bool Run()
    {
        var db = new Credential { Kind = CredentialKinds.Db, User = "reader", HasSecret = true };
        var key = new Credential { Kind = CredentialKinds.SshKey, User = "helper", HasSecret = true };
        var app = new Credential { Kind = CredentialKinds.Db, User = "wordpress", HasSecret = true };
        var files = new TaskDefinition
        {
            Name = "Files", Sources = [new TaskSource { Path = "/srv/files" }],
            Destinations = [new TaskDestination { Path = "/backup/files" }],
        };
        var database = new TaskDefinition
        {
            Name = "Database", BackupType = BackupTypes.Full,
            DbServers = [new TaskDatabaseServer { Engine = DbEngines.PostgreSql, BinDir = "/usr/bin", CredentialId = db.Id }],
            Destinations = [new TaskDestination { Path = "/backup/sql" }],
        };
        var helper = new TaskDefinition
        {
            Name = "Snapshot",
            Sources = [new TaskSource { Kind = SourceKinds.Ssh, SnapshotGrantId = Guid.NewGuid().ToString("N"), CredentialId = key.Id }],
        };
        var panel = new TaskDefinition { Name = "Panel", WorkspaceDatabaseId = Guid.NewGuid().ToString("N") };
        var application = new TaskDefinition
        {
            Name = "Application", Application = new ApplicationReference("wordpress", TaskDefinition.NewId()) { CredentialId = app.Id },
        };
        var snapshot = new AgentSnapshot { Credentials = [db, key, app, new Credential { User = "unused", HasSecret = true }] };
        var prompts = new List<string>();
        var notices = new List<string>();
        TasksExportRequest? Select(bool agree)
        {
            prompts.Clear();
            notices.Clear();
            return SnapshotWorkspace.SelectExportAsync(snapshot,
                message => { prompts.Add(message); return Task.FromResult(agree); },
                message => { notices.Add(message); return Task.CompletedTask; }).GetAwaiter().GetResult();
        }

        static bool IncludesProtected(string message) => message.Contains(DesktopStrings.SnapshotExportNote, StringComparison.Ordinal)
            && message.Contains(Strings.Format(DesktopStrings.SnapshotExportHelper, 1), StringComparison.Ordinal)
            && message.Contains(Strings.Format(DesktopStrings.SnapshotExportDatabase, 1), StringComparison.Ordinal)
            && message.Contains(Strings.Format(DesktopStrings.SnapshotExportApplication, 1), StringComparison.Ordinal);

        bool empty = Select(true) is null && prompts.Count == 0 && notices is [var none] && none == Messages.ExportNoTasks;
        snapshot.Tasks = [helper, panel, application];
        bool blocked = Select(true) is null && prompts.Count == 0 && notices is [var notice] && IncludesProtected(notice)
            && notice.Contains(DesktopStrings.SnapshotExportNone, StringComparison.Ordinal);
        snapshot.Tasks = [files, database];
        var full = Select(false);
        // An empty ID list means every task at execution time, including those added after selection.
        snapshot.Tasks.Add(new TaskDefinition { Name = "Added later" });
        bool all = full is { AllAccounts: true } && full.TaskIds.SequenceEqual([files.Id, database.Id])
            && prompts.Count == 0 && notices.Count == 0;
        snapshot.Tasks = [helper, files, panel, database, application];
        bool declined = Select(false) is null && prompts is [var prompt] && IncludesProtected(prompt)
            && prompt.Contains(Strings.Format(DesktopStrings.SnapshotExportConfirm, 2), StringComparison.Ordinal) && notices.Count == 0;
        var request = Select(true);
        bool mixed = request is { AllAccounts: false, Password: null } && request.TaskIds.SequenceEqual([files.Id, database.Id])
            && prompts is [var question] && IncludesProtected(question) && notices.Count == 0;
        bool plain = mixed && RoundTrip(snapshot, request!, db, null);
        bool encrypted = mixed && RoundTrip(snapshot, request!, db, "test export password");
        Console.WriteLine($"Portable export: empty={empty}, protected={blocked}, all={all}, declined={declined}, mixed={mixed}, plain={plain}, encrypted={encrypted}.");
        return empty && blocked && all && declined && mixed && plain && encrypted;
    }

    private static bool RoundTrip(AgentSnapshot snapshot, TasksExportRequest request, Credential db, string? password)
    {
        const string secret = "test-database-password";
        request.Password = password;
        var tasks = snapshot.Tasks.Where(t => request.TaskIds.Contains(t.Id)).ToList();
        string Secret(string id) => id == db.Id ? secret : throw new InvalidOperationException("Unrelated account read.");
        var export = TaskExport.Create(tasks, snapshot.Credentials, password is null ? null : Secret, null,
            request.Password, "source", DemoData.Now, request.AllAccounts);
        var file = TaskExport.Read(TaskExport.Serialize(export));
        if (!file.Tasks.Select(t => t.Id).SequenceEqual(request.TaskIds) || file.Credentials is not [var account]
            || account.Id != db.Id || (file.Secrets is null) != (password is null))
        {
            return false;
        }

        var secrets = password is null ? null : TaskExport.Open(file, password);
        var plan = new TaskImport(file, secrets, [], []);
        var ask = plan.AccountsToAsk(plan.Items);
        if (password is null ? ask is not [var missing] || missing.Credential.Id != db.Id : ask.Count != 0)
        {
            return false;
        }
        var typed = new Dictionary<string, string>();
        if (password is null)
        {
            typed.Add(db.Id, secret);
        }
        var import = plan.Build(plan.Items, typed, new Dictionary<string, string>()).Request;
        var directory = Directory.CreateTempSubdirectory("custos-transfer-");
        try
        {
            var store = new ConfigStore(directory.FullName, new TestProtector());
            store.Load();
            store.Import(import.Tasks, [.. import.Credentials.Select(c => (c.Credential, c.Password))],
                "local:test", DemoData.Now, keepIds: import.KeepIds);
            store.Load();
            var restored = store.GetTasks();
            return restored.Select(t => t.Id).SequenceEqual(request.TaskIds) && restored.All(t => t.Enabled)
                && restored[1].DbServers is [var server] && server.CredentialId == db.Id
                && store.GetCredentials() is [var saved] && saved.Id == db.Id && store.GetPassword(db.Id) == secret;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class TestProtector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => [.. data.Reverse()];
        public byte[] Unprotect(byte[] data) => [.. data.Reverse()];
    }
}
