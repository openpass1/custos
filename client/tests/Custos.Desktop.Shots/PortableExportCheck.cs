using Avalonia.Controls;
using Avalonia.VisualTree;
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
    internal static bool Run(Action<Window, string> capture)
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
        var snapshot = new AgentSnapshot { ConfigRevision = 42, Credentials = [db, key, app, new Credential { User = "unused", HasSecret = true }] };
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
            && message.Contains(SnapshotWorkspace.LocalSetupHint, StringComparison.Ordinal)
            && message.Contains(Strings.Format(DesktopStrings.SnapshotExportDatabase, 1), StringComparison.Ordinal)
            && message.Contains(Strings.Format(DesktopStrings.SnapshotExportApplication, 1), StringComparison.Ordinal);

        bool empty = Select(true) is null && prompts.Count == 0 && notices is [var none] && none == Messages.ExportNoTasks;
        snapshot.Tasks = [helper, panel, application];
        bool blocked = Select(true) is null && prompts.Count == 0 && notices is [var notice] && IncludesProtected(notice)
            && notice.Contains(DesktopStrings.SnapshotExportNone, StringComparison.Ordinal);
        snapshot.Tasks = [panel, application];
        blocked &= Select(true) is null && notices is [var local] && !local.Contains(SnapshotWorkspace.LocalSetupHint, StringComparison.Ordinal);
        snapshot.Tasks = [files, database];
        var full = Select(false);
        bool reviewed = Review(snapshot, full!, capture);
        // An empty ID list means every task at execution time, including those added after selection.
        snapshot.Tasks.Add(new TaskDefinition { Name = "Added later" });
        bool all = full is { AllAccounts: false, ExpectedConfigRevision: 42 } && full.TaskIds.SequenceEqual([files.Id, database.Id])
            && prompts.Count == 0 && notices.Count == 0;
        snapshot.Tasks = [helper, files, panel, database, application];
        bool declined = Select(false) is null && prompts is [var prompt] && IncludesProtected(prompt)
            && prompt.Contains(Strings.Format(DesktopStrings.SnapshotExportConfirm, 2), StringComparison.Ordinal) && notices.Count == 0;
        var request = Select(true);
        bool mixed = request is { AllAccounts: false, Password: null, ExpectedConfigRevision: 42 } && request.TaskIds.SequenceEqual([files.Id, database.Id])
            && prompts is [var question] && IncludesProtected(question) && notices.Count == 0;
        var restricted = new TaskTransferDialog(snapshot, request!);
        mixed &= restricted.Extra is null;
        restricted.Close();
        bool plain = mixed && RoundTrip(snapshot, request!, db, null);
        bool encrypted = mixed && RoundTrip(snapshot, request!, db, "test export password");
        Console.WriteLine($"Portable export: empty={empty}, protected={blocked}, all={all}, declined={declined}, mixed={mixed}, review={reviewed}, plain={plain}, encrypted={encrypted}.");
        return empty && blocked && all && declined && mixed && reviewed && plain && encrypted;
    }

    private static bool Review(AgentSnapshot snapshot, TasksExportRequest request, Action<Window, string> capture)
    {
        var export = new TaskTransferDialog(snapshot, request);
        export.Show();
        Program.Pump();
        capture(export, "migration-export");
        bool valid = export.Extra is { On: false } && export.Secrets is { On: false }
            && export.Items.OfType<NoteItem>().Any(item => item.Text == Strings.TransferWarning);
        export.Extra!.On = true;
        export.Secrets!.On = true;
        valid &= export.Items.OfType<NoteItem>().Any(item => item.Text == Strings.ExportSecretsNote);
        export.Close();

        const string password = "test export password";
        var file = TaskExport.Create(snapshot.Tasks, snapshot.Credentials, _ => "test-file-secret", null, password,
            "test", DemoData.Now, allAccounts: true);
        file.Tasks[0].Name = "Imported\nname";
        file.Tasks[0].Events.Pre = [new TaskEvent { Command = "test-program", Args = "private-argument\u202E" }];
        file.Tasks[0].Events.Post = [new TaskEvent { Command = "after-program" }];
        var here = snapshot.Tasks[0].Clone();
        here.Revision = 8;
        var local = new Credential { Id = file.Credentials[0].Id, Kind = file.Credentials[0].Kind, User = "local-reader" };
        var receiver = new AgentSnapshot { Tasks = [here], Credentials = [local], ConfigRevision = 17 };
        var plan = new TaskImport(file, null, receiver.Tasks, receiver.Credentials, receiver.ConfigRevision);
        var review = new TaskTransferDialog(receiver, plan, allowAccounts: true);
        review.Show();
        Program.Pump();
        capture(review, "migration-import");
        var confirm = review.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Strings.ImportButton));
        string Preview() => string.Join("\n", review.Items.OfType<NoteItem>().Where(i => i.IsVisible).Select(i => i.Text));
        valid &= !confirm.IsDefault && !confirm.IsEnabled && review.KeepEnabled is { On: false } && review.Extra is { On: false }
            && Preview().Contains(Strings.Format(Strings.TransferReplace, here.Name, here.Revision), StringComparison.Ordinal)
            && Preview().Contains(Strings.Format(Strings.TransferLocalAccount, file.Credentials[0].DisplayName, local.DisplayName), StringComparison.Ordinal)
            && Preview().Contains(@"Imported\u000Aname", StringComparison.Ordinal) && !Preview().Contains("private-argument", StringComparison.Ordinal);
        review.Details.On = true;
        Program.Pump();
        capture(review, "migration-review");
        valid &= Preview().Contains("test-program", StringComparison.Ordinal) && Preview().Contains("after-program", StringComparison.Ordinal)
            && Preview().Contains(@"private-argument\u202E", StringComparison.Ordinal) && Preview().Contains("/srv/files", StringComparison.Ordinal)
            && Preview().Contains("/usr/bin", StringComparison.Ordinal) && Preview().Contains("/backup/sql", StringComparison.Ordinal)
            && Preview().Contains(Strings.ColumnAccount + " · " + local.Kind + " · " + local.DisplayName, StringComparison.Ordinal);
        review.Details.On = false;
        review.Trust!.On = true;
        valid &= !confirm.IsEnabled && !Preview().Contains("private-argument", StringComparison.Ordinal);
        review.Replace!.On = true;
        valid &= !confirm.IsEnabled && review.BindAccounts is { On: false } && review.Secrets is { On: true };
        review.BindAccounts!.On = true;
        valid &= confirm.IsEnabled && !review.KeepEnabled!.On;
        review.BindAccounts.On = false;
        valid &= !confirm.IsEnabled;
        review.BindAccounts.On = true;
        review.Trust.On = false;
        valid &= !confirm.IsEnabled;
        review.Close();
        var opened = new TaskImport(file, TaskExport.Open(file, password), receiver.Tasks, receiver.Credentials, receiver.ConfigRevision);
        valid &= opened.AccountsToAsk(opened.Items) is [var prompt] && prompt.Credential.DisplayName == local.DisplayName;
        var restricted = new TaskTransferDialog(receiver, plan, allowAccounts: false);
        valid &= restricted.Extra is null && restricted.Secrets is null;
        restricted.Close();

        local.Kind = CredentialKinds.Ftp;
        var incompatible = new TaskImport(file, null, receiver.Tasks, receiver.Credentials, receiver.ConfigRevision);
        var blocked = new TaskTransferDialog(receiver, incompatible, allowAccounts: true);
        blocked.Show();
        Program.Pump();
        blocked.Trust!.On = true;
        blocked.Replace!.On = true;
        valid &= blocked.BindAccounts is null && blocked.Items.OfType<NoteItem>().Any(item => item.Text.Contains(Messages.TransferAccountKind, StringComparison.Ordinal))
            && !blocked.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Strings.ImportButton)).IsEnabled;
        blocked.Close();
        return valid;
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
        if (plan.Build(plan.Items, typed, new Dictionary<string, string>()).Request.Tasks.Any(t => t.Enabled))
        {
            return false;
        }
        var import = plan.Build(plan.Items, typed, new Dictionary<string, string>(), keepEnabled: true).Request;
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
