using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Gui;

#if CUSTOS_MAC
using Custos.Desktop;
using Custos.Mac.Gui;
namespace Custos.Mac.Shots;
#else
namespace Custos.Desktop.Shots;
#endif

/// <summary>Exercise the actual Avalonia buttons. The fake local executor creates no keys or files.</summary>
internal static class SnapshotFormCheck
{
    internal static bool Run(ServiceMonitor monitor, Action<Window, string> capture)
    {
        monitor.SimulateSnapshot(new AgentSnapshot { Version = 1, ComputerName = "OFFICE-PC" });
        var old = new TaskSource
        {
            Kind = SourceKinds.Ssh, Host = "files.example.org", Port = 2222, HostKeySha256 = "old", CredentialId = "old",
            User = "custos", Preset = RemotePresets.Custom,
            Helper = new RemoteHelperSettings
            {
                Roots = ["/srv/reports", "/srv/projects", "/srv/wiki"],
                Excludes = ["/srv/reports/logs", "/srv/projects/*/cache", "/srv/projects/tmp", "/srv/wiki/*.bak"],
                DbEngines = [DbEngines.MariaDb],
            },
            Databases = new RemoteDatabaseChoice
            {
                AllDatabases = false,
                Include = ["mariadb/alpha", "mariadb/bravo", "mariadb/charlie", "mariadb/delta", "mariadb/echo"],
            },
        };
#if !CUSTOS_MAC
        if (!BashRoundTrip(monitor, old))
        {
            Console.WriteLine("Bash source: list or database selection changed.");
            return false;
        }
#endif
        var expected = new SnapshotScope([.. old.Helper.Roots], [.. old.Helper.Excludes], DbEngines.MariaDb, 3306,
            ["alpha", "bravo", "charlie", "delta", "echo"]);
        bool scopeControls = ScopeControls(old);
        bool masks = MigrationMasks();
        bool oldService = RejectPartialReply(old);
        var connection = new HelperConnection
        {
            Id = Guid.NewGuid().ToString("N"), Host = old.Host, Port = 2222, Root = "/srv/reports",
            Scope = SnapshotScope.Decode(expected.Encode()),
            CredentialId = TaskDefinition.NewId(), User = "custos2-c7d816482ac741399dba187", Mount = "/srv", FileSystem = "ext4",
        };
        var actions = new List<HelperRequest>();
        const string key = "SHA256:0rGeWzJxoNfIBHF42A0zY5PFSjLKHdMiZf8HG+ri1bM";
        Task<HelperResult> Send(HelperRequest request)
        {
            actions.Add(request);
            if (request.Action == "confirm")
            {
                if (actions.Count(a => a.Action == "confirm") == 1)
                {
                    throw new ServiceUnavailableException("Not ready");
                }
                connection.CheckedUtc = new DateTimeOffset(2026, 12, 15, 10, 30, 0, TimeSpan.Zero);
                connection.Confirmed = true;
                connection.HostKeySha256 = request.HostKeySha256;
            }
            return Task.FromResult(new HelperResult
            {
                Ok = true, Connection = connection, InstallBlock = "fixture", HostKeySha256 = key,
            });
        }

        var dialog = new SnapshotSourceDialog([], old, Send);
        dialog.Show();
        Program.Pump();
        string counts = Strings.Format(DesktopStrings.SnapshotMigrationScope, 3, 4,
            Strings.Format(DesktopStrings.SnapshotMigrationSelected, 5));
        string migration = string.Join(Environment.NewLine, counts, DesktopStrings.SnapshotMigrationMasks, DesktopStrings.SnapshotMigration);
        bool Warned(SnapshotSourceDialog form, bool sql) => form.Items.OfType<NoteItem>().Any(item => item.IsVisible
            && item.Text == (sql ? migration + Environment.NewLine + DesktopStrings.SnapshotMigrationAccounts : migration));
        var root = dialog.Items.OfType<TextItem>().Single(t => t.Label == DesktopStrings.SnapshotRoot);
        bool partial = Warned(dialog, false) && root.Text == string.Join(Environment.NewLine, expected.Roots);
        capture(dialog, "50-helper-connection");
        Press(dialog);
        partial &= Warned(dialog, true) && ShowsSelection(dialog, expected);
        Press(dialog);
        partial &= actions.Count == 0 && dialog.IsVisible && dialog.Source is null;
        dialog.Items.OfType<CheckItem>().Single(c => c.Title == DesktopStrings.SnapshotMigrationConsent).On = true;
        var issuer = dialog.Items.OfType<TextItem>().Single(t => t.Label == DesktopStrings.SnapshotPublisher);
        issuer.Text = "123";
        Press(dialog);
        bool hash = actions.Count == 0 && issuer.HasError && !issuer.Secret;
        issuer.Text = new string('A', 64);
        dialog.Items.OfType<CheckItem>().Single(c => c.Title == DesktopStrings.SnapshotOffline).On = true;
        Press(dialog);
        bool install = actions is [{ Action: "prepare", Host: "files.example.org", Port: 2222, Root: "/srv/reports",
            Offline: true, HostKeySha256: "", Task: null }] && expected.SameAs(actions[0].Scope)
            && dialog.Items.OfType<TextItem>().Single() is { ReadOnly: true, Text: "fixture" };
        Press(dialog);
        capture(dialog, "51-helper-fingerprint");
        Press(dialog);
        bool separateTrust = actions.Count == 2 && actions[1].Action == "probe" && dialog.Source is null;
        dialog.Items.OfType<CheckItem>().Single().On = true;
        Press(dialog);
        bool blocked = dialog.IsVisible && dialog.Source is null && actions[2].HostKeySha256 == key;
        Press(dialog);
        var retry = dialog.Items.OfType<CheckItem>().Single();
        blocked &= !retry.On;
        retry.On = true;
        Press(dialog);
        capture(dialog, "52-helper-ready");
        partial &= ShowsSelection(dialog, expected);
        Press(dialog);
        bool ordered = !dialog.IsVisible && actions.Select(a => a.Action).SequenceEqual(["prepare", "probe", "confirm", "probe", "confirm"])
            && actions.Skip(1).All(a => a.ConnectionId == connection.Id);
        if (dialog.Source is not { } source)
        {
            return false;
        }
        bool migrated = partial && source.CredentialId == connection.CredentialId && source.Id != old.Id && source.Path == ""
            && source.Helper is null && source.Databases is null && source.HostKeySha256 == key
            && old is { CredentialId: "old", HostKeySha256: "old", Helper.Roots.Count: 3, Helper.Excludes.Count: 4,
                Databases.AllDatabases: false, Databases.Include.Count: 5 };

        actions.Clear();
        source.Id = TaskDefinition.NewId();
        var existing = new SnapshotSourceDialog([connection], source, Send);
        existing.Show();
        Program.Pump();
        Press(existing);
        Press(existing);
        bool reuse = actions is [{ Action: "check" }] && existing.Source?.Id == source.Id && !existing.IsVisible;
        var migrateExisting = new SnapshotSourceDialog([connection], old, Send);
        migrateExisting.Show();
        Program.Pump();
        migrateExisting.Items.OfType<ChoiceItem>().Single().Selected = 1;
        Press(migrateExisting);
        Press(migrateExisting);
        reuse &= migrateExisting.IsVisible && migrateExisting.Source is null && ShowsSelection(migrateExisting, expected)
            && Warned(migrateExisting, true);
        migrateExisting.Close();
        reuse &= old is { CredentialId: "old", HostKeySha256: "old", Helper.Roots.Count: 3, Helper.Excludes.Count: 4, Databases.Include.Count: 5 };
        bool editor = dialog.Selected is { } selected && Editor(monitor, selected, capture);
        bool review = Review(connection, capture);
        bool retention = Retention(connection, capture);
        bool sqlite = SqliteWorkflow(monitor, capture);
        Console.WriteLine($"Helper forms: scope={scopeControls}, masks={masks}, SQLite={sqlite}, old service={oldService}, key={hash}, offline={install}, trust={separateTrust}, retry={blocked}, "
            + $"steps={ordered}, migrate={migrated}, reuse={reuse}, editor={editor}, review={review}, retention={retention}.");
        return scopeControls && masks && sqlite && oldService && hash && install && separateTrust && blocked && ordered && migrated && reuse && editor && review && retention;
    }

    private static bool ShowsSelection(FormDialog dialog, SnapshotScope scope)
    {
        var cards = dialog.Items.OfType<InfoItem>().ToList();
        bool sqlite = scope.Engine == DbEngines.Sqlite;
        string title = sqlite ? Strings.Format(DesktopStrings.SnapshotSqliteDetails, scope.Databases.Length)
            : Strings.Format(DesktopStrings.SnapshotDatabaseDetails, DbEngines.Title(scope.Engine), scope.Port, scope.Databases.Length);
        string timing = sqlite ? DesktopStrings.SnapshotSqliteTiming : DesktopStrings.SnapshotTiming;
        return cards.Any(c => c.Detail == string.Join(Environment.NewLine, scope.Roots))
            && cards.Any(c => c.Detail == string.Join(Environment.NewLine, scope.Excludes))
            && cards.Any(c => c.Detail == string.Join(Environment.NewLine, scope.Databases) && c.Title == title)
            && dialog.Items.OfType<NoteItem>().Any(n => n.IsVisible && n.Text == timing)
            && (!sqlite || !dialog.Items.OfType<NoteItem>().Any(n => n.IsVisible && n.Text == DesktopStrings.SnapshotTiming));
    }

    private static bool SqliteWorkflow(ServiceMonitor monitor, Action<Window, string> capture)
    {
        var expected = new SnapshotScope(["/srv/wiki", "/srv/notes"], ["/srv/wiki/cache", "/srv/notes/*.tmp"],
            DbEngines.Sqlite, 0, ["/srv/wiki/data/main.sqlite", "/srv/notes/main.sqlite"]);
        var connection = new HelperConnection
        {
            Id = Guid.NewGuid().ToString("N"), Host = "docs.example.org", Port = 22, Root = expected.Roots[0],
            Scope = SnapshotScope.Decode(expected.Encode()), CredentialId = TaskDefinition.NewId(),
            User = "custos2-c7d816482ac741399dba187", Mount = "/srv", FileSystem = "ext4",
        };
        var actions = new List<HelperRequest>();
        var dialog = new SnapshotSourceDialog([], null, request =>
        {
            actions.Add(request);
            if (request.Action == "confirm")
            {
                connection.CheckedUtc = new DateTimeOffset(2026, 12, 15, 10, 30, 0, TimeSpan.Zero);
                connection.Confirmed = true;
                connection.HostKeySha256 = request.HostKeySha256;
            }
            return Task.FromResult(new HelperResult
            {
                Ok = true, Connection = connection, InstallBlock = "fixture",
                Applications = request.Action == "inspect" ? [new("excluded"), new("excluded")] : null,
                HostKeySha256 = "SHA256:0rGeWzJxoNfIBHF42A0zY5PFSjLKHdMiZf8HG+ri1bM",
            });
        });
        dialog.Show();
        Program.Pump();
        var rows = dialog.Items.OfType<RowItem>().ToArray();
        rows[0].Items.OfType<TextItem>().Single().Text = connection.Host;
        var engine = rows[1].Items.OfType<ChoiceItem>().Single();
        var port = rows[1].Items.OfType<NumberItem>().Single();
        var roots = dialog.Items.OfType<TextItem>().Single(t => t.Label == DesktopStrings.SnapshotRoot);
        var paths = dialog.Items.OfType<TextItem>().Single(t => t.Label == DesktopStrings.SnapshotNames);
        roots.Text = string.Join(Environment.NewLine, expected.Roots);
        dialog.Items.OfType<TextItem>().Single(t => t.Label == DesktopStrings.SnapshotExcludes).Text =
            string.Join(Environment.NewLine, expected.Excludes);
        engine.Selected = engine.Options.ToList().IndexOf("SQLite");
        paths.Text = string.Join(Environment.NewLine, expected.Databases);
        Program.Pump();
        capture(dialog, "55-helper-sqlite");
        paths.Text = "/srv/other/main.sqlite";
        Press(dialog);
        bool restricted = actions.Count == 0 && paths.Error == DesktopStrings.SnapshotBadSqlite
            && roots.Text == string.Join(Environment.NewLine, expected.Roots) && !port.IsVisible;
        paths.Text = string.Join(Environment.NewLine, expected.Databases);
        Press(dialog);
        bool reviewed = ShowsSelection(dialog, expected);
        dialog.Items.OfType<TextItem>().Single(t => t.Label == DesktopStrings.SnapshotPublisher).Text = new string('A', 64);
        Press(dialog);
        Press(dialog);
        dialog.Items.OfType<CheckItem>().Single().On = true;
        Press(dialog);
        reviewed &= ShowsSelection(dialog, expected);
        dialog.Items.OfType<ButtonItem>().Single(b => b.Text == DesktopStrings.SnapshotInspectWordPress).Press();
        Program.Pump();
        reviewed &= ShowsSelection(dialog, expected) && expected.SameAs(connection.Scope)
            && dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible
                && item.Text.Contains(DesktopStrings.SnapshotWpSqlite, StringComparison.Ordinal)
                && item.Text.Contains(DesktopStrings.SnapshotWpExcluded, StringComparison.Ordinal));
        Press(dialog);
        return restricted && reviewed && actions is [{ Action: "prepare", Port: 22, Root: "/srv/wiki" },
            { Action: "probe", Scope: null }, { Action: "confirm", Scope: null },
            { Action: "inspect", Scope: null, Task: null }] && actions[3].ConnectionId == connection.Id && expected.SameAs(actions[0].Scope)
            && dialog.Source is { Databases: null } && dialog.Selected is { } selected && Editor(monitor, selected, capture);
    }

    private static bool ScopeControls(TaskSource old)
    {
        var selection = new SnapshotScopeForm();
        var fields = new List<FormItem>();
        selection.AddTo(fields);
        TextItem Field(string label) => fields.OfType<TextItem>().Single(i => i.Label == label);
        var roots = Field(DesktopStrings.SnapshotRoot);
        var excludes = Field(DesktopStrings.SnapshotExcludes);
        var names = Field(DesktopStrings.SnapshotNames);
        var row = fields.OfType<RowItem>().Single().Items;
        var engine = row.OfType<ChoiceItem>().Single();
        var port = row.OfType<NumberItem>().Single();
        void Select(string kind) => engine.Selected = engine.Options.ToList().IndexOf(DbEngines.Title(kind));
        roots.Text = "/srv/data";
        bool original = selection.Read(out string root, out var scope) is null && root == roots.Text && scope is null;
        excludes.Text = "/srv/data/*.tmp";
        original &= selection.Read(out _, out scope) is null && scope is
            { Roots: ["/srv/data"], Excludes: ["/srv/data/*.tmp"], Databases.Length: 0 };
        excludes.Text = "";
        Select(DbEngines.MariaDb);
        names.Text = "shop";
        original &= selection.Read(out _, out scope) is null && scope is
            { Roots: ["/srv/data"], Excludes.Length: 0, Engine: DbEngines.MariaDb, Port: 3306, Databases: ["shop"] };
        engine.Selected = 0;
        roots.Text += "\n/srv/data/nested";
        bool rejects = selection.Read(out _, out _) is not null && roots.HasError;
        roots.Text = "/srv/data\r\n/srv/wiki\n";
        excludes.Text = "/outside/*";
        rejects &= selection.Read(out _, out _) is not null && excludes.HasError;
        excludes.Text = "/srv/wiki/*.tmp";
        Select(DbEngines.PostgreSql);
        port.Value = 5444;
        rejects &= selection.Read(out _, out _) is not null && names.HasError;
        names.Text = "shop\nshop";
        rejects &= selection.Read(out _, out _) is not null;
        names.Text = "Проект парка\r\nsite.db";
        bool pg = selection.Read(out _, out scope) is null && scope is
            { Roots: ["/srv/data", "/srv/wiki"], Engine: DbEngines.PostgreSql, Port: 5444, Databases: ["Проект парка", "site.db"] };
        Select(DbEngines.Sqlite);
        bool sqlite = !port.IsVisible && names.Text == "" && names.Label == DesktopStrings.SnapshotSqliteFiles
            && names.Help == DesktopStrings.SnapshotSqliteHint && fields.OfType<NoteItem>().Any(n =>
                n.IsVisible && n.Text == DesktopStrings.SnapshotSqliteTiming);
        foreach (string invalid in new[] { "", "shop", "/srv/data", "/srv/data-old/db", "/srv/wiki/*.db", "/srv/wiki/main.tmp",
            "/srv/wiki/main.tmp/db", "/srv/wiki/main-WAL", "/srv/data/main-shm", "/srv/data/main-journal",
            "/srv/data/site.db\n/srv/data/site.db", "/srv/data/site.db\n/srv/data/site.db/child" })
        {
            names.Text = invalid;
            sqlite &= selection.Read(out _, out scope) is not null && scope is null && names.Error == DesktopStrings.SnapshotBadSqlite;
        }
        names.Text = "/srv/data/База 1.sqlite";
        sqlite &= selection.Read(out _, out scope) is null && scope is
            { Engine: DbEngines.Sqlite, Port: 0, Databases: ["/srv/data/База 1.sqlite"] };
        Select(DbEngines.MySql);
        bool cleared = names.Text == "" && names.Label == DesktopStrings.SnapshotNames && names.Help == DesktopStrings.SnapshotNamesHint
            && port.IsVisible && port.Value == 3306 && !port.IsEnabled;
        names.Text = "shop";
        engine.Selected = 0;
        cleared &= !names.IsVisible && names.Text == "" && selection.Read(out _, out scope) is null
            && scope is { Engine: "", Port: 0, Databases.Length: 0 };

        var all = new TaskSource { Helper = old.Helper };
        string warning = selection.Prefill(all);
        var filesOnly = fields.OfType<CheckItem>().Single();
        bool explicitFiles = warning.Contains(DesktopStrings.SnapshotMigrationManual, StringComparison.Ordinal)
            && filesOnly.IsVisible && selection.Read(out _, out _) == DesktopStrings.SnapshotConsent;
        filesOnly.On = true;
        explicitFiles &= selection.Read(out _, out scope) is null && scope is { Databases.Length: 0, Roots.Length: 3, Excludes.Length: 4 };
        var mixed = new TaskSource
        {
            Helper = new RemoteHelperSettings { Roots = ["/srv/mixed"], DbEngines = [DbEngines.PostgreSql, DbEngines.MariaDb] },
            Databases = new RemoteDatabaseChoice { AllDatabases = false, Include = ["mariadb/shop", "postgresql/catalog"] },
        };
        bool manual = selection.Prefill(mixed).Contains(DesktopStrings.SnapshotMigrationManual, StringComparison.Ordinal)
            && names.Text == "" && !filesOnly.On && selection.Read(out _, out _) == DesktopStrings.SnapshotConsent;
        mixed.Databases.Include = ["mariadb/shop"];
        mixed.Helper.DbDefaultsFile = "/srv/test.cnf";
        manual &= selection.Prefill(mixed).Contains(DesktopStrings.SnapshotMigrationManual, StringComparison.Ordinal)
            && names.Text == "";
        return original && rejects && pg && sqlite && cleared && explicitFiles && manual;
    }

    private static bool MigrationMasks()
    {
        var selection = new SnapshotScopeForm();
        var helper = new RemoteHelperSettings { Roots = ["/site"] };
        var bash = new TaskSource { Helper = helper };
        bool Preserved(string mask, bool warn)
        {
            helper.Excludes = [mask];
            string note = selection.Prefill(bash);
            return note.Contains(DesktopStrings.SnapshotMigrationMasks, StringComparison.Ordinal) == warn
                && selection.Read(out _, out var scope) is null && scope?.Excludes is [var copied] && copied == mask;
        }

        // Show the nested file in the example, but never add it to the selection automatically.
        const string pattern = "/site/*.tmp";
        const string nested = "/site/sub/skip.tmp";
        bool preserved = DesktopStrings.SnapshotMigrationMasks.Contains(pattern, StringComparison.Ordinal)
            && DesktopStrings.SnapshotMigrationMasks.Contains(nested, StringComparison.Ordinal)
            && Preserved(pattern, warn: true) && Preserved("/site/file?.log", warn: true) && Preserved(nested, warn: false);
        helper.Excludes = ["/site/**/*.tmp"];
        selection.Prefill(bash);
        return preserved && selection.Read(out _, out var invalid) == DesktopStrings.SnapshotInvalidScope && invalid is null;
    }

    private static bool RejectPartialReply(TaskSource old)
    {
        int calls = 0;
        var restricted = new TaskSource
        {
            Kind = old.Kind, Host = old.Host, Port = old.Port, Helper = old.Helper, Databases = old.Databases, OfficeIp = "203.0.113.8",
        };
        var dialog = new SnapshotSourceDialog([], restricted, request =>
        {
            calls++;
            return Task.FromResult(new HelperResult
            {
                Ok = true, InstallBlock = "unsafe partial install",
                Connection = new HelperConnection { Id = Guid.NewGuid().ToString("N"), Host = request.Host, Port = request.Port, Root = request.Root },
            });
        });
        dialog.Show();
        Program.Pump();
        Press(dialog);
        dialog.Items.OfType<TextItem>().Single(t => t.Label == DesktopStrings.SnapshotPublisher).Text = new string('A', 64);
        Press(dialog);
        bool warned = calls == 0 && dialog.Items.OfType<NoteItem>().Any(item =>
            item.IsVisible && item.Text.Contains(DesktopStrings.SnapshotMigrationIp, StringComparison.Ordinal));
        dialog.Items.OfType<CheckItem>().Single(c => c.Title == DesktopStrings.SnapshotMigrationIpConsent).On = true;
        Press(dialog);
        bool refused = warned && calls == 1 && dialog.IsVisible && dialog.Source is null
            && dialog.Items.OfType<TextItem>().All(t => t.Text != "unsafe partial install");
        dialog.Close();
        return refused && restricted.OfficeIp == "203.0.113.8";
    }

#if !CUSTOS_MAC
    // Re-open the Bash editor, refresh its inventory (including a new, unselected DB), then save via OK.
    private static bool BashRoundTrip(ServiceMonitor monitor, TaskSource original)
    {
        var context = new EditorContext(monitor);
        var account = new Credential
        {
            Id = original.CredentialId!, Kind = CredentialKinds.SshKey, HasSecret = true,
            PublicKey = SshKeys.PublicKeyLine(SshKeys.NewSeed(), "fixture"),
        };
        context.RememberCredential(account);
        var dialog = new RemoteSourceDialog(context, original);
        dialog.Show();
        Program.Pump();
        dialog.ShowTest(new RemoteTestResult
        {
            Ok = true,
            Databases = [new RemoteDatabases
            {
                Engine = DbEngines.MariaDb, Names = ["alpha", "bravo", "charlie", "delta", "echo", "other"],
            }],
        });
        var databases = dialog.Items.OfType<CheckListItem>().Single().Items;
        bool checkedNames = databases.Select(d => d.On).SequenceEqual([true, true, true, true, true, false]);
        bool configured = dialog.BlockText.ReplaceLineEndings("\n").Contains(
            HelperSetup.Config(original.Helper!, RemotePresets.Custom), StringComparison.Ordinal);
        Press(dialog);
        bool saved = !dialog.IsVisible;
        if (!saved)
        {
            dialog.Close();
        }
        return checkedNames && configured && saved && dialog.Source is
            { SnapshotGrantId: null, Helper: { } settings, Databases: { AllDatabases: false } choice }
            && settings.Roots.SequenceEqual(original.Helper!.Roots)
            && settings.Excludes.SequenceEqual(original.Helper.Excludes)
            && settings.DbEngines.SequenceEqual(original.Helper.DbEngines)
            && choice.Include.SequenceEqual(original.Databases!.Include);
    }
#endif

    private static bool Editor(ServiceMonitor monitor, HelperConnection connection, Action<Window, string> capture)
    {
        var draft = connection.CreateDraft("Проекты мастерской");
#if CUSTOS_MAC
        var context = new EditorContext(new Window(), monitor, draft) { IsNew = true };
        bool separate = !draft.Enabled && draft.Destinations.Count == 0;
        draft.Destinations.Add(new TaskDestination { Path = Path.Combine(Path.GetTempPath(), "{task}") });
        bool fixedPath = new DestinationsPage(context).Check() == DesktopStrings.SnapshotDestinationPath;
#else
        var empty = new EditorModel(monitor, draft, isNew: true);
        bool separate = !draft.Enabled && draft.Destinations.Count == 0 && empty.Collect() is null && empty.Page is DestinationsPage;
        draft.Destinations.Add(new TaskDestination { Path = Path.Combine(Path.GetTempPath(), "{task}") });
        var dynamicPath = new EditorModel(monitor, draft, isNew: true);
        bool fixedPath = dynamicPath.Collect() is null && dynamicPath.Problem == DesktopStrings.SnapshotDestinationPath;

#endif
        string path = OperatingSystem.IsWindows() ? @"D:\Backup\Projects" : "/mnt/backup/projects";
        draft.Destinations[0].Path = path;
        draft.Schedule = new ScheduleOptions { Times = ["23:00"] };
        draft.BackupType = BackupTypes.Incremental;
        draft.Archive.Format = ArchiveFormats.SevenZip;
        draft.Retention.Mode = RetentionModes.Count;
        draft.Verify.EveryRuns = 0;
        draft.Filters = new TaskFilters();
#if CUSTOS_MAC
        var task = draft.Clone();
        var pages = new EditorPage[] { new BasicPage(context), new SourcesPage(context), new DestinationsPage(context),
            new ArchivePage(context), new RetentionPage(context), new EventsPage(context) };
        foreach (var page in pages)
        {
            page.Save(task);
        }
#else
        var model = new EditorModel(monitor, draft, isNew: true);
        if (model.Collect() is not { } task)
        {
            Console.WriteLine(model.Problem);
            return false;
        }
        var context = model.Context;
#endif
        bool forced = task is { BackupType: BackupTypes.Full, Archive.Format: ArchiveFormats.Zip, Retention.Mode: RetentionModes.None,
            Verify.EveryRuns: 1, Filters: { SkipTemp: false, SkipSystem: false, Exclude.Count: 0 } }
            && task.Destinations.Single().Path == path;
        task.Destinations.Add(new TaskDestination { Kind = DestinationKinds.S3, Bucket = "office", Path = "projects", Endpoint = "https://s3.example.org" });
        var plan = new HelperResult { Confirmation = "local-token", Connection = connection, Task = task };
        var dialog = SnapshotDecisionDialog.Plan(context, plan);
        bool shown = ShowsSelection(dialog, connection.Scope!) && dialog.Items.OfType<InfoItem>().Any(s => s.Detail == path)
            && dialog.Items.OfType<InfoItem>().Any(s => s.Detail?.Contains("https://s3.example.org", StringComparison.Ordinal) == true);
        bool consent = Consent(dialog, capture, connection.Scope?.Engine == DbEngines.Sqlite ? "56-helper-sqlite-plan" : "53-helper-plan");
        draft.Events.Post.Add(new TaskEvent());
#if CUSTOS_MAC
        bool eventsBlocked = new EventsPage(context).Check() == DesktopStrings.SnapshotNoEvents;
        context.Window.Close();
#else
        var events = new EditorModel(monitor, draft, isNew: true);
        bool eventsBlocked = events.Collect() is null && events.Page is EventsPage;
#endif
        return separate && fixedPath && forced && shown && consent && eventsBlocked;
    }

    private static bool Review(HelperConnection connection, Action<Window, string> capture)
    {
        var task = connection.CreateDraft("Проекты мастерской");
        var result = new HelperResult
        {
            Confirmation = "one-use",
            Review = new HelperReview
            {
                Added = 3, Changed = 14, Removed = 192, PreviousBytes = 15032385536, CurrentBytes = 8589934592, Rollback = true,
                Examples = ["− projects/2026/park/model.dwg", "− projects/2026/park/report.pdf", "Δ projects/index.csv", "↗ projects/current", "+ projects/archive/notes.txt"],
            },
        };
        var dialog = SnapshotDecisionDialog.Review(task, result);
        var example = dialog.Items.OfType<TextItem>().Single();
        bool literal = example.ReadOnly && example.Text.Contains("projects/index.csv", StringComparison.Ordinal)
            && SnapshotWorkspace.Literal("file\n<test>\u202e.txt") == @"file\u000A<test>\u202E.txt";
        return Consent(dialog, capture, "54-helper-review") && literal;
    }

    private static bool Retention(HelperConnection connection, Action<Window, string> capture)
    {
        var task = connection.CreateDraft("Проекты мастерской");
        task.Revision = 8;
#if CUSTOS_MAC
        task.Destinations = [new TaskDestination { Path = "/Volumes/Copies" }];
#else
        task.Destinations = [new TaskDestination { Path = @"D:\Copies" }];
#endif
        var requests = new List<HelperRequest>();
        string first = TaskDefinition.NewId(), second = TaskDefinition.NewId();
        var date = new DateTimeOffset(2026, 12, 12, 17, 0, 0, TimeSpan.Zero);
        SnapshotRotationDialog Open(bool allowed = true, bool loseReply = false)
        {
            requests.Clear();
            var dialog = new SnapshotRotationDialog(task, request =>
            {
                requests.Add(request);
                if (request.Action != "rotation-plan")
                {
                    if (loseReply && request.Action == "rotation-remove")
                    {
                        throw new ServiceUnavailableException(Strings.ProblemNoAnswer);
                    }
                    return Task.FromResult(new HelperResult { Ok = true });
                }
                return Task.FromResult(new HelperResult
                {
                    Ok = true, Confirmation = allowed ? "ticket" : "",
                    Rotation = new HelperRotation
                    {
                        CanRemove = allowed, KeepFull = request.KeepFull, Reason = allowed ? "" : Messages.RotationPlatform,
                        Items =
                        [
                            new() { RunId = first, StartedAt = date, Candidate = true, Bytes = 1048576, Reason = Messages.RotationEligible },
                            new() { RunId = second, StartedAt = date, Candidate = true, Bytes = 1048576, Reason = Messages.RotationEligible },
                            new() { RunId = TaskDefinition.NewId(), StartedAt = date.AddDays(1), Bytes = 1260000, Reason = Messages.RotationProtected },
                            new() { RunId = TaskDefinition.NewId(), StartedAt = date.AddDays(2), Bytes = 1400000, Reason = Messages.RotationLatest },
                            new() { RunId = TaskDefinition.NewId(), StartedAt = date.AddDays(3), Bytes = 1590000, Reason = Messages.RotationLatest },
                        ],
                    },
                });
            });
            dialog.Show();
            Program.Pump();
            return dialog;
        }

        static Button RemoveButton(Window window) => window.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, DesktopStrings.SnapshotRetentionRemove));

        var view = Open(allowed: false);
        var count = view.Items.OfType<TextItem>().Single();
        count.Text = "2.5";
        Press(view);
        bool valid = count.HasError && requests.Count == 0;
        count.Text = "2";
        Press(view);
        valid &= requests is [{ Action: "rotation-plan", KeepFull: 2, BaseRevision: 8, Task: null }]
            && view.Items.OfType<NoteItem>().Any(item => item.Text == Messages.RotationPlatform)
            && view.Items.OfType<InfoItem>().Any(item => item.Detail?.Contains(Messages.RotationProtected, StringComparison.Ordinal) == true)
            && !view.Items.OfType<RadioItem>().Any() && !view.Items.OfType<CheckItem>().Any();
        capture(view, "59-helper-retention-read-only");
        view.Close();
        valid &= view.CancelPlanAsync().IsCompletedSuccessfully && requests.Count == 1;

        var cancel = Open();
        Press(cancel);
        var radios = cancel.Items.OfType<RadioItem>().ToArray();
        valid &= radios.Length == 2 && radios.All(item => !item.On);
        Press(cancel);
        valid &= !cancel.Items.OfType<CheckItem>().Any() && requests.Count == 1;
        radios[0].On = true;
        radios[1].On = true;
        valid &= !radios[0].On && radios[1].On;
        Program.Pump();
#if !CUSTOS_MAC
        // Both builds exercise this simulated Windows service reply. Only the desktop can offer removal.
        capture(cancel, "57-helper-retention");
#endif
        Press(cancel);
        var remove = RemoveButton(cancel);
        valid &= !remove.IsDefault && !remove.IsEnabled && cancel.Items.OfType<InfoItem>().Any(info => info.Detail == second);
#if !CUSTOS_MAC
        capture(cancel, "58-helper-confirm-removal");
#endif
        cancel.Close();
        valid &= cancel.CancelPlanAsync().IsCompletedSuccessfully && cancel.CancelPlanAsync().IsCompletedSuccessfully
            && requests is [_, { Action: "rotation-cancel", Confirmation: "ticket", Confirmed: false, RunId.Length: 0 }];

        foreach (bool loseReply in new[] { false, true })
        {
            var dialog = Open(loseReply: loseReply);
            Press(dialog);
            dialog.Items.OfType<RadioItem>().Last().On = true;
            Press(dialog);
            dialog.Items.OfType<CheckItem>().Single().On = true;
            var button = RemoveButton(dialog);
            valid &= button.IsEnabled && requests.Count == 1;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Program.Pump();
            valid &= requests is [_, { Action: "rotation-remove", Confirmation: "ticket", Confirmed: true, Task: null }]
                && requests[1].TaskId == task.Id && requests[1].RunId == second && dialog.IsVisible == loseReply;
            if (dialog.IsVisible)
            {
                valid &= !button.IsVisible && dialog.Items.OfType<NoteItem>().Any(item => item.Text == DesktopStrings.SnapshotRetentionUnknown);
                dialog.Close();
            }
            valid &= dialog.CancelPlanAsync().IsCompletedSuccessfully && requests.Count == 2;
        }
        return valid && task.Retention.Mode == RetentionModes.None;
    }

    private static bool Consent(SnapshotDecisionDialog dialog, Action<Window, string> capture, string name)
    {
        dialog.Show();
        Program.Pump();
        capture(dialog, name);
        Press(dialog);
        bool stayed = dialog.IsVisible;
        dialog.Items.OfType<CheckItem>().Single().On = true;
        Press(dialog);
        return stayed && !dialog.IsVisible;
    }

    private static void Press(Window window)
    {
        var ok = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsDefault);
        ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Program.Pump();
    }
}
