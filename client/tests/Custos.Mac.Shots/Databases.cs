using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Desktop;
using Custos.Gui;
using Custos.Mac.Gui;

namespace Custos.Mac.Shots;

internal static partial class Program
{
    private static void Databases()
    {
        var main = Open();
        try
        {
            NewDatabaseTask(main);
            ExistingDatabase(main);
            RestrictedDatabases(main);
            Console.WriteLine("Database editor: engines, file, account, failed test, cancellation, Helper and managed tasks.");
        }
        finally
        {
            Close(main);
        }
    }

    private static void NewDatabaseTask(MainWindow main)
    {
        var task = new TaskDefinition { Name = "SQLite" };
        var editor = new TaskEditorWindow(main.ViewModel.Monitor, task, isNew: true, Strings.PageDatabases);
        editor.Show(main);
        Pump();
        Click(editor, DesktopStrings.DbAdd);
        var dialog = editor.OwnedWindows.OfType<DbServerDialog>().Single();
        var find = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is ButtonItem { Icon: "search" });
        find.Command!.Execute(null);
        Pump();
        var finder = dialog.OwnedWindows.OfType<DbFindDialog>().Single();
        finder.ShowFound(new DbFindResult
        {
            Servers =
            [
                new DbCandidate { Engine = DbEngines.MySql, BinDir = "/usr/local/mysql/bin" },
                new DbCandidate { Engine = DbEngines.MariaDb, BinDir = "/opt/homebrew/bin", Running = true, Port = 3307 },
            ],
        });
        Pump();
        finder.GetVisualDescendants().OfType<RadioButton>().Last().IsChecked = true;
        Click(finder, Strings.ButtonOk);
        if (dialog.Build() is not { Engine: DbEngines.MariaDb, BinDir: "/opt/homebrew/bin", Port: 3307 })
        {
            Failures.Add("database: the selected discovery result did not reach the editor");
        }
        var host = dialog.Items.OfType<RowItem>().SelectMany(r => r.Items).OfType<TextItem>().Single(t => !t.HasAction);
        host.Text = "db server";
        if (dialog.Check() != Strings.ErrorDbHostRequired)
        {
            Failures.Add("database: invalid host accepted before account save");
        }
        host.Text = "127.0.0.1";
        if (dialog.Check(testing: true) != Strings.ErrorPasswordRequired)
        {
            Failures.Add("database: an empty password needs explicit consent");
        }
        dialog.Items.OfType<CheckItem>().Single(i => i.IsVisible).On = true;
        if (dialog.Check(testing: true) is not null)
        {
            Failures.Add("database: explicit passwordless test blocked");
        }

        var engines = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
        if (engines.ItemCount != DbEngines.LocalEngines.Count || engines.ItemCount != 8)
        {
            Failures.Add("database: the macOS editor should list all eight supported engines");
        }

        foreach (string engine in DbEngines.LocalEngines)
        {
            engines.SelectedIndex = DbEngines.LocalEngines.ToList().IndexOf(engine);
            Pump();
            if (dialog.Build().Engine != engine)
            {
                Failures.Add($"database: engine selector did not switch to {engine}");
            }
        }

        engines.SelectedIndex = DbEngines.LocalEngines.ToList().IndexOf(DbEngines.Sqlite);
        Pump();
        var file = dialog.GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible);
        if (!dialog.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && b.DataContext is TextItem { HasAction: true } && b.Command is not null))
        {
            Failures.Add("database: no local file picker");
        }

        file.Text = "relative.db";
        Click(dialog, Strings.ButtonOk);
        if (!dialog.IsVisible || dialog.Check() is null)
        {
            throw new InvalidOperationException("database: accepted a relative SQLite file");
        }
        const string path = "/Users/Shared/office.sqlite";
        file.Text = path;
        Pump();
        Save(dialog, "11-baza-sqlite");
        Click(dialog, Strings.ButtonOk);
        if (dialog.Server is not { Engine: DbEngines.Sqlite, DatabasePath: path, CredentialId: null, BinDir: "" })
        {
            Failures.Add("database: adding SQLite retained another provider's fields");
        }

        Click(editor, Strings.ButtonEdit);
        var reopened = editor.OwnedWindows.OfType<DbServerDialog>().Single();
        reopened.GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible).Text = "/Users/Shared/cancelled.sqlite";
        Click(reopened, Strings.ButtonCancel);
        Click(editor, Strings.ButtonEdit);
        var retained = editor.OwnedWindows.OfType<DbServerDialog>().Single();
        if (retained.Build().DatabasePath != path || retained.Build().Id != dialog.Server.Id)
        {
            Failures.Add("database: a cancelled change replaced the SQLite connection");
        }
        Click(retained, Strings.ButtonCancel);
        Click(editor, Strings.ButtonRemove);
        if (editor.GetVisualDescendants().OfType<ListBox>().Single(l => l != Nav(editor)).ItemCount != 0)
        {
            Failures.Add("database: remove left the connection on the page");
        }
        Click(editor, Strings.ButtonCancel);
        if (task.DbServers.Count != 0)
        {
            Failures.Add("database: cancelling the task changed its sources");
        }
    }

    private static void ExistingDatabase(MainWindow main)
    {
        var monitor = main.ViewModel.Monitor;
        var account = new Credential { Kind = CredentialKinds.Db, User = "postgres", HasSecret = true };
        monitor.Snapshot!.Credentials.Add(account);
        var original = new TaskDatabaseServer
        {
            Engine = DbEngines.PostgreSql, CredentialId = account.Id, BinDir = "/opt/homebrew/bin",
            AllDatabases = false, Include = ["office"], Exclude = ["logs"], Port = 5454,
        };
        var task = new TaskDefinition { Name = "PostgreSQL", DbServers = [original] };
        var restricted = new DatabasesPage(new EditorContext(main, monitor, task));
        if (restricted.Check() is not null || restricted.View.GetLogicalDescendants().OfType<Button>().Count(b => !b.IsEnabled) != 2)
        {
            Failures.Add("database: an ordinary editor must retain the saved account but cannot edit or remove its connection");
        }
        var context = new EditorContext(main, monitor, task) { CanManageDatabaseAccounts = true };
        var dialog = new DbServerDialog(context, original, isNew: false);
        dialog.Show(main);
        Pump();
        var password = dialog.GetVisualDescendants().OfType<TextBox>().Single(t => t.DataContext is TextItem { Secret: true });
        if (!password.IsEffectivelyVisible || password.PasswordChar == '\0' || !string.IsNullOrEmpty(password.Text))
        {
            Failures.Add("database: the password must be blank and masked");
        }
        dialog.ShowTest(new DbTestResult { Ok = false, Error = "offline" });
        if (dialog.Build() is not { Port: 5454, Include: ["office"], Exclude: ["logs"] } || dialog.Build().CredentialId != account.Id)
        {
            Failures.Add("database: failed test discarded a stored selection or account");
        }

        dialog.ShowTest(new DbTestResult { Ok = true, Version = "17", Databases = ["office", "shop"], DataDir = "/opt/homebrew/var/postgresql" });
        Pump();
        var shop = dialog.GetVisualDescendants().OfType<CheckBox>().Single(c => c.DataContext is CheckItem { Tag: "shop" });
        shop.IsChecked = true;
        Pump();
        Save(dialog, "12-bazy-postgresql");
        Click(dialog, Strings.ButtonOk);
        if (dialog.Server is not { Port: 5454, Include: ["office", "shop"], Exclude: ["logs"] }
            || dialog.Server.CredentialId != account.Id || context.DatabaseAccounts.Find(account.Id) is not null)
        {
            Failures.Add("database: changing the list should keep the existing account and hidden exclusions");
        }

        var cancelled = new DbServerDialog(context, dialog.Server, isNew: false);
        cancelled.Show(main);
        Pump();
        var typed = cancelled.Items.OfType<TextItem>().Single(t => t.Secret);
        typed.Text = "discard";
        Click(cancelled, Strings.ButtonCancel);
        if (typed.Text.Length != 0 || dialog.Server.CredentialId != account.Id)
        {
            Failures.Add("database: a cancelled password was retained");
        }

        var edit = new DbServerDialog(context, dialog.Server, isNew: false);
        edit.Show(main);
        Pump();
        var user = edit.Items.OfType<TextItem>().Single(t => t.Text == account.User);
        user.Text = "reporting";
        Click(edit, Strings.ButtonOk);
        if (!edit.IsVisible || edit.Check() != Strings.ErrorPasswordRequired)
        {
            throw new InvalidOperationException("database: login changed without an explicit password");
        }
        edit.Items.OfType<TextItem>().Single(t => t.Secret).Text = "fixture";
        Click(edit, Strings.ButtonOk);
        if (edit.Server.CredentialId == account.Id || context.DatabaseAccounts.Find(edit.Server.CredentialId) is not
            { Credential.User: "reporting", Password: "fixture" } || original.CredentialId != account.Id || account.User != "postgres")
        {
            Failures.Add("database: changing the login must stage a separate credential");
        }
        context.DatabaseAccounts.Clear();

        account.HasSecret = false;
        var passwordless = new DbServerDialog(context, original, isNew: false);
        var none = passwordless.Items.OfType<CheckItem>().Single(i => i.IsVisible);
        none.On = false;
        if (passwordless.Check() != Strings.ErrorPasswordRequired || passwordless.Check(testing: true) != Strings.ErrorPasswordRequired)
        {
            Failures.Add("database: disabled passwordless login silently retained");
        }
        passwordless.Close();
    }

    private static void RestrictedDatabases(MainWindow main)
    {
        var task = new TaskDefinition { DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = "/tmp/site.db" }] };
        var context = new EditorContext(main, main.ViewModel.Monitor, task);
        var page = new DatabasesPage(context);
        context.SetSources([new TaskSource { Kind = SourceKinds.Ssh, SnapshotGrantId = "test" }]);
        if (page.Check() != DesktopStrings.SnapshotNoDatabases || !context.HasDatabases)
        {
            Failures.Add("database: mixed local and Helper sources");
        }
        context.SetSources([new TaskSource { Kind = SourceKinds.Ssh }]);
        if (page.Check() is null)
        {
            Failures.Add("database: mixed local and SSH sources");
        }
        context.SetSources([]);
        page.Save(task);
        if (page.Check() is not null || task.DbServers.Single().DatabasePath != "/tmp/site.db")
        {
            Failures.Add("database: local source was lost after removing SSH");
        }
        task.DbServers[0].CredentialId = "missing";
        if (page.Check() != MacStrings.DbAccountMissing)
        {
            Failures.Add("database: missing credential silently dropped");
        }
        task.DbServers[0].CredentialId = null;
        task.DbServers[0].Engine = "future";
        if (page.Check() is null || task.DbServers[0].Engine != "future")
        {
            Failures.Add("database: unknown engine silently replaced");
        }
        task.DbServers[0].WorkspaceInstanceId = "test";
        if (!ConfigStore.IsWorkspaceDatabaseTask(task) || new DatabasesPage(context).Check() != MacStrings.DbManaged)
        {
            Failures.Add("database: workspace database exposed in the ordinary editor");
        }
    }
}
