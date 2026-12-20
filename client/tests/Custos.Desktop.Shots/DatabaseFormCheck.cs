using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>Drive the real editor, including switching engines while editing an existing account.</summary>
internal static class DatabaseFormCheck
{
    internal static bool Run(ServiceMonitor monitor)
    {
        var context = new EditorContext(monitor);
        var account = new Credential { Kind = CredentialKinds.Db, User = "postgres", HasSecret = true };
        context.RememberCredential(account);
        string folder = Path.GetTempPath();
        var original = new TaskDatabaseServer
        {
            Engine = DbEngines.PostgreSql, CredentialId = account.Id, BinDir = folder, Port = 5454,
            AllDatabases = false, Include = ["legacy_data"],
        };
        var dialog = new DbServerDialog(context, original, isNew: false);
        try
        {
            var choice = dialog.Items.OfType<ChoiceItem>().Single();
            var bin = dialog.Items.OfType<RowItem>().SelectMany(r => r.Items).OfType<TextItem>().Single(f => f.HasAction);
            var port = dialog.Items.OfType<RowItem>().SelectMany(r => r.Items).OfType<NumberItem>().Single();
            var list = dialog.Items.OfType<CheckListItem>().Single();
            var user = dialog.Items.OfType<TextItem>().Single(f => f.Label == Strings.DbUser.TrimEnd(':', ' '));
            var password = dialog.Items.OfType<TextItem>().Single(f => f.Secret);
            TextItem Field(string label) => dialog.Items.OfType<TextItem>().Single(i => i.Label == label && i.IsVisible);
            void Select(string engine) => choice.Selected = choice.Options.ToList().IndexOf(DbEngines.Title(engine));

            password.Text = "fixture";
            Select(DbEngines.Sqlite);
            string file = Path.Combine(folder, "local db.sqlite");
            var path = Field(DesktopStrings.DbFile);
            path.Text = "relative.db";
            bool relative = dialog.Check() is not null;
            path.Text = file;
            var sqliteServer = dialog.Build();
            var sqliteTask = new TaskDefinition { DbServers = [sqliteServer] };
            bool sqlite = relative && dialog.Check() is null && !user.IsVisible && !password.IsVisible && password.Text.Length == 0
                && !list.IsVisible && sqliteServer is { BinDir: "", Port: null, CredentialId: null, AllDatabases: true, Include.Count: 0 }
                && sqliteServer.DatabasePath == file && Describe.Databases(sqliteTask) == "SQLite " + file
                && (!OperatingSystem.IsLinux() || !LinuxEditorPaths.HasUnsupportedPath(sqliteTask));

            Select(DbEngines.SqlServer);
            bin.Text = folder;
            Field(DesktopStrings.DbBackupFolder).Text = folder;
            bool sql = dialog.Check() is null && port.Value == 1433 && !user.IsVisible
                && dialog.Build() is { DatabasePath: null, CredentialId: null, BackupDirectory: not null };
            dialog.Items.OfType<CheckItem>().Single(i => i.IsVisible).On = false;
            sql &= user.IsVisible && dialog.Check() == Strings.ErrorUserRequired;

            Select(DbEngines.Oracle);
            bin.Text = folder;
            user.Text = "operator";
            password.Text = "fixture";
            Field(DesktopStrings.DbBackupFolder).Text = folder;
            Field(DesktopStrings.DbService).Text = "work";
            Field(DesktopStrings.DbDirectoryObject).Text = "EXPORT_DIR";
            bool oracle = dialog.Check(testing: true) is null && dialog.Check() == DesktopStrings.DbSelectSchema && port.Value == 1521;
            dialog.ShowTest(new DbTestResult { Ok = true, Version = "19", Databases = ["APP", "OTHER"] });
            list.Items.First().On = true;
            oracle &= dialog.Check() is null && dialog.Build() is
                { ServiceName: "work", DirectoryObject: "EXPORT_DIR", Include: ["APP"], AllDatabases: false, CredentialId: null };

            Select(DbEngines.MongoDb);
            bin.Text = folder;
            bool mongo = dialog.Check() is null && port.Value == 27017 && !list.IsVisible && list.Items.Count == 0
                && dialog.Build() is { CredentialId: null, BackupDirectory: null, ServiceName: null, DirectoryObject: null };

            dialog.ShowTest(new DbTestResult { Ok = true, Version = "8", Databases = ["archive"] });
            mongo &= list.IsVisible && list.Items.Single().On;
            Select(DbEngines.Firebird);
            bin.Text = folder;
            Field(DesktopStrings.DbFirebirdPath).Text = "books";
            user.Text = "operator";
            bool needsPassword = dialog.Check(testing: true) == Strings.ErrorPasswordRequired;
            password.Text = "fixture";
            bool firebird = needsPassword && dialog.Check() is null && !list.IsVisible && port.Value == 3050
                && dialog.Build() is { DatabasePath: "books", AllDatabases: true, CredentialId: null };

            Select(DbEngines.PostgreSql);
            bool originalKept = dialog.Check() is null && dialog.Build() is { Include: ["legacy_data"], Port: 5454, DatabasePath: null }
                && dialog.Build().CredentialId == account.Id && user.Text == "postgres" && password.Text.Length == 0;
            bool passwordRequired = MissingPassword(context, folder);
            Console.WriteLine($"Database forms: SQLite={sqlite}, SQL Server={sql}, Oracle={oracle}, MongoDB={mongo}, Firebird={firebird}, "
                + $"original={originalKept}, password required={passwordRequired}.");
            return choice.Options.Count == 8 && sqlite && sql && oracle && mongo && firebird && originalKept && passwordRequired
                && RemoteInventory(context);
        }
        finally
        {
            dialog.Close();
        }
    }

    private static bool RemoteInventory(EditorContext context)
    {
        var source = new TaskSource { Helper = new RemoteHelperSettings { Roots = ["/srv"], DbEngines = [DbEngines.MariaDb] } };
        var dialog = new RemoteSourceDialog(context, source);
        try
        {
            var list = dialog.Items.OfType<CheckListItem>().Single();
            var result = new RemoteTestResult
            {
                Error = Core.Messages.RemoteDbListPartial,
                Databases = [new RemoteDatabases { Engine = DbEngines.MariaDb, Names = ["site_db"], Error = Core.Messages.RemoteDbListPartial }],
            };
            dialog.ShowTest(result);
            var status = dialog.Items.OfType<NoteItem>().Single(n => n.Text == Strings.Format(Strings.RemoteTestFailed, result.Error));
            bool failed = status.IsVisible && status.IsError && list.Items.Single().On;

            // Older services could return a positive connection result with an unreadable database list.
            result.Ok = true;
            result.Error = null;
            result.Databases[0].Error = "PRIVATE";
            dialog.ShowTest(result);
            failed &= status.IsError && !status.Text.Contains("PRIVATE", StringComparison.Ordinal);

            result.Databases[0].Error = null;
            result.Warnings = Core.Messages.Format(Core.Messages.RemoteDbNamesSkipped, "MariaDB");
            dialog.ShowTest(result);
            return failed && status.IsCaution && status.Text.Contains(result.Warnings, StringComparison.Ordinal)
                && list.Items.Count == 1;
        }
        finally
        {
            dialog.Close();
        }
    }

    private static bool MissingPassword(EditorContext context, string folder)
    {
        var account = new Credential { Kind = CredentialKinds.Db, User = "imported", HasSecret = false };
        context.RememberCredential(account);
        var server = new TaskDatabaseServer { Engine = DbEngines.MongoDb, BinDir = folder, CredentialId = account.Id };
        var dialog = new DbServerDialog(context, server, isNew: false);
        try
        {
            var password = dialog.Items.OfType<TextItem>().Single(f => f.Secret);
            bool required = dialog.Check() == Strings.ErrorPasswordRequired && password.IsEnabled && password.IsVisible;
            password.Text = "fixture";
            return required && dialog.Check() is null;
        }
        finally
        {
            dialog.Close();
        }
    }
}
