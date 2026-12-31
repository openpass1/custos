using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Custos.Core;
using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>Exercise the author dialog with a temporary key, simulated permissions and no service or native picker.</summary>
internal static class TemplateAuthorCheck
{
    internal static bool Run(Action<Window, string> capture)
    {
        using var offline = new MainViewModel(new ServiceMonitor(), demo: false);
        using var demo = new MainViewModel(new ServiceMonitor(), demo: true);
        demo.Monitor.SimulateSnapshot(DemoData.Snapshot());
        bool access = !offline.CanAuthorTemplate && !demo.CanAuthorTemplate;
        bool selection = FromTask(capture);
        bool draft = FromScratch(capture);
        bool revision = NewRevision();
        Console.WriteLine($"Template author: access={access}, selected rules only={selection}, draft, consent, revocation and publication={draft}, revision={revision}.");
        return access && selection && draft && revision;
    }

    private static bool FromTask(Action<Window, string> capture)
    {
        var task = new TaskDefinition
        {
            Name = "private-task", Comment = "private-note",
            Sources =
            [
                new TaskSource { Path = "/private-folder" },
                new TaskSource { Kind = SourceKinds.File, Path = "/private-file.txt", Recursive = false },
            ],
            DbServers =
            [
                new TaskDatabaseServer { Engine = DbEngines.MySql },
                new TaskDatabaseServer
                {
                    Engine = DbEngines.PostgreSql, Host = "private-host", CredentialId = "private-account",
                    BinDir = "/private-tools", AllDatabases = false, Include = ["private-database"],
                },
            ],
            Filters = new TaskFilters { Include = ["*.csv"], Exclude = ["*.bak"], ExcludeDirs = ["cache"], SkipHidden = true },
            Destinations = [new TaskDestination { Path = "/private-destination" }],
        };
        task.Events.Pre.Add(new TaskEvent { Command = "private-command" });
        var helper = new TaskDefinition
        {
            Name = "Snapshot",
            Sources = [new TaskSource { Kind = SourceKinds.Ssh, SnapshotGrantId = Guid.NewGuid().ToString("N"),
                Host = "private-host", CredentialId = "private-key" }],
        };
        var bash = new TaskDefinition { Name = "Bash", Sources = [new TaskSource { Kind = SourceKinds.Ssh }] };
        var dialog = new TemplateAuthorDialog([task, helper, bash], task.Id, () => true, (_, _) => Task.FromResult<string?>(null));
        dialog.Show();
        Program.Pump();
        try
        {
            var title = dialog.Items.OfType<TextItem>().Single();
            var lists = dialog.Items.OfType<CheckListItem>().ToList();
            var filters = dialog.Items.OfType<CheckItem>().Single();
            bool explicitChoice = title.Text.Length == 0 && dialog.Items.OfType<ChoiceItem>().Single().Selected == 1
                && lists.Count == 2 && lists.All(list => list.Items.Count == 2 && list.Items.All(item => !item.On))
                && !filters.On && !filters.IsEnabled;
            title.Text = "Data for reports";
            Click(dialog.Next);
            explicitChoice &= Error(dialog, DesktopStrings.TemplateSelection);
            foreach (var list in lists)
            {
                list.Items[1].On = true;
            }
            explicitChoice &= filters.IsEnabled && !filters.On;
            Click(dialog.Next);
            Click(dialog.Next);
            var first = Review(dialog);
            bool selected = first is
            {
                Title: "Data for reports", Sources: [{ Kind: SourceKinds.File, Recursive: false }],
                Databases: [{ Engine: DbEngines.PostgreSql }], Filters: { Include: [], Exclude: [], ExcludeDirs: [], SkipHidden: false },
            };

            Click(dialog.Back);
            Click(dialog.Back);
            filters.On = true;
            Click(dialog.Next);
            Click(dialog.Next);
            var copied = Review(dialog);
            Click(dialog.Back);
            Click(dialog.Back);
            var basis = dialog.Items.OfType<ChoiceItem>().Single();
            basis.Selected = 2;
            Program.Pump();
            capture(dialog, "template-helper-local");
            bool blocked = !dialog.Next.IsEnabled && lists.All(list => !list.IsVisible && list.Items.Count == 0)
                && !filters.On && !filters.IsVisible && dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible
                    && item.Tone == Tone.Warning && item.Text == SnapshotWorkspace.LocalSetupHint
                    && item.Text.Contains(Strings.PageSources, StringComparison.Ordinal)
                    && item.Text.Contains(DesktopStrings.SnapshotAdd, StringComparison.Ordinal));
            basis.Selected = 3;
            Program.Pump();
            blocked &= !dialog.Next.IsEnabled && dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible
                && item.Text == DesktopStrings.TemplateUnsupported);
            basis.Selected = 1;
            Program.Pump();
            blocked &= dialog.Next.IsEnabled && lists.All(list => list.Items.All(item => !item.On))
                && !dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Tone == Tone.Warning);
            return blocked && explicitChoice && selected && copied.Filters is
                { Include: ["*.csv"], Exclude: ["*.bak"], ExcludeDirs: ["cache"], SkipHidden: true }
                && task.Sources.Count == 2 && task.DbServers.Count == 2 && task.Name == "private-task";

            TemplateDefinition Review(TemplateAuthorDialog window)
            {
                string json = Preview(window);
                if (json.Contains("private-", StringComparison.Ordinal) || json.Contains(task.Id, StringComparison.Ordinal)
                    || json.Contains(task.Sources[1].Id, StringComparison.Ordinal) || json.Contains(task.DbServers[1].Id, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("The template preview contains local task data.");
                }
                return TemplateDocument.Read(Encoding.UTF8.GetBytes(json));
            }
        }
        finally
        {
            dialog.Close();
        }
    }

    private static bool FromScratch(Action<Window, string> capture)
    {
        var folder = Directory.CreateTempSubdirectory("custos-author-");
        string keyPath = Path.Combine(folder.FullName, "author" + TemplateFiles.KeyExtension);
        string packagePath = Path.Combine(folder.FullName, "reports" + TemplateFiles.PackageExtension);
        bool admin = true;
        bool revoke = true;
        var choices = new List<(bool Key, bool Create)>();
        Task<string?> Pick(bool key, bool create)
        {
            choices.Add((key, create));
            if (!key && revoke)
            {
                admin = false; // Permission lost while the save dialog was open.
            }
            return Task.FromResult<string?>(key ? keyPath : packagePath);
        }

        TemplateAuthorDialog? window = null;
        try
        {
            var dialog = new TemplateAuthorDialog([], null, () => admin, Pick);
            window = dialog;
            dialog.Show();
            Program.Pump();
            var title = dialog.Items.OfType<TextItem>().Single();
            Click(dialog.Next);
            bool blank = title.HasError && dialog.Items.OfType<ChoiceItem>().Single().Selected == 0;
            title.Text = "Reports";
            Click(dialog.Next);
            FileSlot().Text = "reports";
            Include().Text = "*.csv";
            Rows().OfType<ButtonItem>().Single(item => item.Text == DesktopStrings.TemplateAddDatabase).Press();
            Program.Pump();
            var database = Rows().OfType<TextItem>().Single(item => item.Label == DesktopStrings.TemplateDbSlot);
            database.Text = "reports";
            Click(dialog.Next);
            bool validation = Error(dialog, DesktopStrings.TemplateUnique) && Include().Text == "*.csv";
            database.Text = "metrics";
            Include().Text = "/private-folder/*.csv";
            Click(dialog.Next);
            validation &= Error(dialog, Strings.Format(DesktopStrings.TemplateInvalidMasks, TemplateDocument.MaxMasks))
                && FileSlot().Text == "reports";
            Include().Text = "*.csv";
            Click(dialog.Next);
            Click(dialog.Back);
            capture(dialog, "template-rules"); // Only the rules page. No key or password has been requested.
            Click(dialog.Next);
            string original = Preview(dialog);
            var draft = TemplateDocument.Read(Encoding.UTF8.GetBytes(original));
            bool rules = draft is
            {
                Title: "Reports", Sources: [{ Slot: "reports", Kind: SourceKinds.Folder }], Databases: [{ Slot: "metrics" }],
                Filters.Include: ["*.csv"], Consistency: "quiesce",
            } && choices.Count == 0;

            string password = Guid.NewGuid().ToString("N");
            if (!ConfirmKey(dialog, password, create: true))
            {
                return false;
            }
            bool consent = Preview(dialog) == original && choices is [(true, true)] && File.Exists(keyPath) && !File.Exists(packagePath);
            var allow = dialog.Items.OfType<CheckItem>().Single();
            allow.On = true;
            consent &= dialog.Next.IsEnabled;
            Click(dialog.Back);
            consent &= dialog.Items.OfType<TextItem>().Where(item => item.Secret).All(item => item.Text.Length == 0);
            Click(dialog.Back);
            rules &= FileSlot().Text == "reports" && Include().Text == "*.csv";
            Include().Text = "*.pdf";
            Click(dialog.Next);
            string revised = Preview(dialog);
            rules &= revised != original && TemplateDocument.Read(Encoding.UTF8.GetBytes(revised)).Filters.Include is ["*.pdf"];
            if (!ConfirmKey(dialog, password, create: false))
            {
                return false;
            }
            consent &= Preview(dialog) == revised && choices is [(true, true), (true, false)];
            dialog.Items.OfType<CheckItem>().Single().On = true;
            Click(dialog.Next);
            bool denied = choices is [(true, true), (true, false), (false, true)]
                && Error(dialog, DesktopStrings.TemplateAccess) && !dialog.Next.IsEnabled && !File.Exists(packagePath);

            // With access restored, open the key afresh and explicitly approve the revised preview.
            admin = true;
            revoke = false;
            Click(dialog.Back);
            if (!ConfirmKey(dialog, password, create: false) || Preview(dialog) != revised)
            {
                return false;
            }
            string? publisher = dialog.Items.OfType<InfoItem>().Single(item => item.Title == DesktopStrings.ProfilesPublisher).Detail;
            dialog.Items.OfType<CheckItem>().Single().On = true;
            Click(dialog.Next);
            WaitForWork(dialog);
            if (dialog.Next.IsVisible || !File.Exists(packagePath))
            {
                return false;
            }
            var saved = Inspect(File.ReadAllBytes(packagePath));
            return blank && validation && rules && consent && denied && saved.Publisher == publisher
                && saved.Digest == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(revised)))
                && saved.Definition is { Title: "Reports", Sources: [{ Slot: "reports" }], Databases: [{ Slot: "metrics" }], Filters.Include: ["*.pdf"] };

            IEnumerable<FormItem> Rows() => dialog.Items.OfType<RowItem>().SelectMany(row => row.Items);
            TextItem FileSlot() => Rows().OfType<TextItem>().Single(item => item.Label == DesktopStrings.TemplateFileSlot);
            TextItem Include() => dialog.Items.OfType<TextItem>().Single(item => item.Label == Strings.FilterInclude.TrimEnd(':'));
        }
        finally
        {
            window?.Close();
            folder.Delete(recursive: true);
        }
    }

    // Development assemblies may still carry a pre-2.0 version.
    private static TemplateInspection Inspect(byte[] package) =>
        Version.TryParse(CustosInfo.Version, out var installed) && installed >= new Version(2, 0, 0)
            ? TemplateReader.Inspect(package) : TemplateReader.Inspect(package, "2.0.0");

    private static bool NewRevision()
    {
        var folder = Directory.CreateTempSubdirectory("custos-revision-");
        TemplateAuthorDialog? window = null;
        try
        {
            string originalPath = Path.Combine(folder.FullName, "original" + TemplateFiles.PackageExtension);
            string nextPath = Path.Combine(folder.FullName, "next" + TemplateFiles.PackageExtension);
            string key = Path.Combine(folder.FullName, "author" + TemplateFiles.KeyExtension);
            string foreign = Path.Combine(folder.FullName, "other" + TemplateFiles.KeyExtension);
            string password = Guid.NewGuid().ToString("N");
            // Both keys open with the same password. Only the original publisher can revise this template.
            File.WriteAllBytes(key, TemplateSigningKey.Create(password));
            File.WriteAllBytes(foreign, TemplateSigningKey.Create(password));
            var original = TemplateAuthor.Create("Office reports",
                [new TemplateSource("reports", SourceKinds.Folder, true), new TemplateSource("notes", SourceKinds.Folder, false)],
                [new TemplateDatabase("ledger", DbEngines.MySql)], new TemplateFilters(["*.csv"], [], [])) with { Revision = 7 };
            // Start from an already published revision, not just revision one.
            byte[] previous;
            using (var signer = TemplateSigningKey.Open(File.ReadAllBytes(key), password))
            {
                previous = TemplatePackage.Sign(TemplateDocument.WriteForReview(original), signer);
            }
            File.WriteAllBytes(originalPath, previous);
            var prior = Inspect(previous);
            string publisher = prior.Publisher;
            string? source = null;
            string selectedKey = foreign;
            string? output = null;
            int opened = 0, keys = 0, saves = 0;
            Task<string?> Pick(bool signingKey, bool create)
            {
                if (signingKey)
                {
                    keys++;
                    return Task.FromResult<string?>(create ? null : selectedKey);
                }
                if (create)
                {
                    saves++;
                    return Task.FromResult<string?>(output);
                }
                opened++;
                return Task.FromResult<string?>(source);
            }

            var dialog = new TemplateAuthorDialog([], null, () => true, Pick, inspect: Inspect);
            window = dialog;
            dialog.Show();
            Program.Pump();
            Title().Text = "Unfinished draft";
            OpenRevision();
            bool cancelled = opened == 1 && Title().Text == "Unfinished draft" && keys == 0 && saves == 0;
            source = originalPath;
            OpenRevision();
            bool loaded = opened == 2 && Title().Text == original.Title
                && dialog.Items.OfType<InfoItem>().Any(item => item.Title == DesktopStrings.TemplatePublisher && item.Detail == publisher)
                && dialog.Items.OfType<InfoItem>().Any(item => item.Title == DesktopStrings.TemplateDigest && item.Detail == prior.Digest);
            Title().Text = "Quarterly reports";
            Click(dialog.Next);
            var masks = dialog.Items.OfType<TextItem>().Single(item => item.Label == Strings.FilterInclude.TrimEnd(':'));
            loaded &= masks.Text == "*.csv";
            masks.Text = "*.pdf";
            // Reverse the order of the two named folders and change recursion on both. Both bindings still fit.
            var files = dialog.Items.OfType<RowItem>().SelectMany(row => row.Items).OfType<TextItem>()
                .Where(field => field.Label == DesktopStrings.TemplateFileSlot).ToList();
            (files[0].Text, files[1].Text) = (files[1].Text, files[0].Text);
            Click(dialog.Next);
            string reviewed = Preview(dialog);
            Click(dialog.Back);
            Click(dialog.Next);
            var draft = TemplateDocument.Read(Encoding.UTF8.GetBytes(reviewed));
            bool stable = Preview(dialog) == reviewed && draft.Id == original.Id && draft.Revision == original.Revision + 1
                && draft.MinimumClient == original.MinimumClient && draft is { Title: "Quarterly reports", Filters.Include: ["*.pdf"] }
                && draft.Sources is [{ Slot: "notes", Recursive: true }, { Slot: "reports", Recursive: false }]
                && !dialog.Items.OfType<SegmentsItem>().Any(item => item.IsVisible)
                && dialog.Items.OfType<InfoItem>().Any(item => item.Title == original.Title)
                && dialog.Items.OfType<InfoItem>().Any(item => item.Title == draft.Title);

            OpenKey();
            bool rejected = keys == 1 && Error(dialog, DesktopStrings.TemplateWrongPublisher) && Password().Text.Length == 0
                && saves == 0 && !File.Exists(nextPath);
            selectedKey = key;
            OpenKey();
            bool confirmed = keys == 2 && Preview(dialog) == reviewed && !dialog.Next.IsEnabled
                && dialog.Items.OfType<InfoItem>().Any(item => item.Title == DesktopStrings.ProfilesPublisher && item.Detail == publisher);
            Save();
            cancelled &= saves == 1 && !dialog.Next.IsEnabled && !File.Exists(nextPath);
            output = originalPath;
            Save();
            bool protectedFile = saves == 2 && Error(dialog, DesktopStrings.TemplateExists) && !dialog.Next.IsEnabled
                && File.ReadAllBytes(originalPath).SequenceEqual(previous);
            output = nextPath;
            Save();
            if (dialog.Next.IsVisible || !File.Exists(nextPath))
            {
                return false;
            }
            var saved = Inspect(File.ReadAllBytes(nextPath));
            bool published = saves == 3 && saved.Publisher == publisher && saved.Digest != prior.Digest
                && saved.Definition.Id == original.Id
                && saved.Definition.Revision == original.Revision + 1 && saved.Definition.MinimumClient == original.MinimumClient
                && saved.Digest == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reviewed)))
                && File.ReadAllBytes(originalPath).SequenceEqual(previous);
            Console.WriteLine($"Template revision: cancelled={cancelled}, loaded={loaded}, stable={stable}, other key rejected={rejected}, confirmed={confirmed}, previous protected={protectedFile}, published={published}.");
            dialog.Close();
            window = null;
            bool separate = StructuralChanges(originalPath, prior, foreign, password);
            return cancelled && loaded && stable && rejected && confirmed && protectedFile && published && separate;

            TextItem Title() => dialog.Items.OfType<TextItem>().Single(item => item.Label == DesktopStrings.TemplateTitle);
            TextItem Password() => dialog.Items.OfType<TextItem>().Single(item => item.Secret && item.IsVisible);
            void OpenRevision()
            {
                var open = dialog.Items.OfType<ButtonItem>().Single(item => item.Text == DesktopStrings.TemplateNewRevision);
                open.Press();
                WaitForWork(dialog, open);
                Program.Pump();
            }
            void OpenKey()
            {
                Password().Text = password;
                Click(dialog.Next);
                WaitForWork(dialog);
            }
            void Save()
            {
                var consent = dialog.Items.OfType<CheckItem>().Single(item => item.Title == DesktopStrings.TemplateConsent);
                confirmed &= !consent.On && !dialog.Next.IsEnabled && Preview(dialog) == reviewed;
                consent.On = true;
                Click(dialog.Next);
                WaitForWork(dialog);
            }
        }
        finally
        {
            window?.Close();
            folder.Delete(recursive: true);
        }
    }

    private static bool StructuralChanges(string source, TemplateInspection prior, string otherKey, string password)
    {
        string output = Path.Combine(Path.GetDirectoryName(source)!, "independent" + TemplateFiles.PackageExtension);
        byte[] previous = File.ReadAllBytes(source);
        int keys = 0, saves = 0;
        Task<string?> Pick(bool key, bool create)
        {
            if (key)
            {
                keys++;
                return Task.FromResult<string?>(create ? null : otherKey);
            }
            if (create)
            {
                saves++;
            }
            return Task.FromResult<string?>(create ? output : source);
        }

        var dialog = new TemplateAuthorDialog([], null, () => true, Pick, inspect: Inspect);
        try
        {
            dialog.Show();
            Program.Pump();
            var open = dialog.Items.OfType<ButtonItem>().Single(item => item.Text == DesktopStrings.TemplateNewRevision);
            open.Press();
            WaitForWork(dialog, open);
            dialog.Items.OfType<TextItem>().Single(item => item.Label == DesktopStrings.TemplateTitle).Text = "Independent reports";
            Click(dialog.Next);
            var masks = dialog.Items.OfType<TextItem>().Single(item => item.Label == Strings.FilterInclude.TrimEnd(':'));
            masks.Text = "*.txt";
            var kind = Row("reports").Items.OfType<ChoiceItem>().Single();
            kind.Selected = 1;
            bool blocked = Decline();
            kind.Selected = 0;
            var engine = Row("ledger").Items.OfType<ChoiceItem>().Single();
            engine.Selected = 1;
            blocked &= Decline();
            engine.Selected = 0;
            var add = dialog.Items.OfType<RowItem>().SelectMany(row => row.Items).OfType<ButtonItem>()
                .Single(item => item.Text == DesktopStrings.TemplateAddSource);
            add.Press();
            blocked &= Decline();
            Row("files-1").Items.OfType<ButtonItem>().Single().Press();
            Row("notes").Items.OfType<ButtonItem>().Single().Press();
            blocked &= Decline();
            add.Press();
            Row("files-1").Items.OfType<TextItem>().Single().Text = "notes";
            Row("reports").Items.OfType<TextItem>().Single().Text = "finance";
            Click(dialog.Next);
            blocked &= RequiresConsent();
            Consent().On = true;
            Click(dialog.Next);
            string reviewed = Preview(dialog);
            var draft = TemplateDocument.Read(Encoding.UTF8.GetBytes(reviewed));
            bool distinct = draft.Id != prior.Definition.Id && draft.Revision == 1
                && draft is { Title: "Independent reports", Filters.Include: ["*.txt"], Sources: [{ Slot: "finance" }, { Slot: "notes" }] }
                && dialog.Items.OfType<InfoItem>().Any(item => item.Title == draft.Title
                    && item.Detail?.Contains(draft.Id.ToString(), StringComparison.OrdinalIgnoreCase) == true);
            Click(dialog.Back);
            blocked &= RequiresConsent();
            Consent().On = true;
            Click(dialog.Next);
            if (!ConfirmKey(dialog, password, create: false) || Preview(dialog) != reviewed)
            {
                return false;
            }
            dialog.Items.OfType<CheckItem>().Single().On = true;
            Click(dialog.Next);
            WaitForWork(dialog);
            if (!File.Exists(output))
            {
                return false;
            }
            var saved = Inspect(File.ReadAllBytes(output));
            bool published = keys == 1 && saves == 1 && saved.Publisher != prior.Publisher
                && saved.Definition.Id == draft.Id && saved.Definition.Revision == 1
                && saved.Digest == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reviewed)))
                && File.ReadAllBytes(source).SequenceEqual(previous);
            Console.WriteLine($"Separate template: structural changes gated={blocked}, new ID shown={distinct}, different key and original preserved={published}.");
            return blocked && distinct && published;

            RowItem Row(string slot) => dialog.Items.OfType<RowItem>().Single(row => row.Items.OfType<TextItem>().Any(t => t.Text == slot));
            CheckItem Consent() => dialog.Items.OfType<CheckItem>().Single(item => item.Title == DesktopStrings.TemplateRevisionFork);
            bool RequiresConsent() => keys == 0 && saves == 0 && !dialog.Next.IsEnabled && !Consent().On
                && dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Text == DesktopStrings.TemplateRevisionStructure)
                && !dialog.Items.OfType<TextItem>().Any(item => item.Secret);
            bool Decline()
            {
                Click(dialog.Next);
                bool refused = RequiresConsent();
                Click(dialog.Back);
                return refused && dialog.Items.Contains(masks) && masks.Text == "*.txt";
            }
        }
        finally
        {
            dialog.Close();
        }
    }

    private static bool ConfirmKey(TemplateAuthorDialog dialog, string password, bool create)
    {
        dialog.Items.OfType<SegmentsItem>().Single().Selected = create ? 0 : 1;
        Program.Pump();
        var fields = dialog.Items.OfType<TextItem>().Where(item => item.IsVisible && item.Secret).ToList();
        bool hidden = fields.Count == (create ? 2 : 1) && fields.All(field => dialog.GetVisualDescendants().OfType<TextBox>()
            .Any(box => ReferenceEquals(box.DataContext, field) && box.PasswordChar != '\0'));
        foreach (var field in fields)
        {
            field.Text = password;
        }
        Click(dialog.Next);
        WaitForWork(dialog);
        return hidden && dialog.Back.IsEnabled && !dialog.Next.IsDefault && !dialog.Next.IsEnabled
            && dialog.Items.OfType<InfoItem>().Any(item => item.Title == DesktopStrings.ProfilesPublisher && !string.IsNullOrEmpty(item.Detail))
            && dialog.Items.OfType<CheckItem>().Single() is { On: false };
    }

    // Key handling runs on a worker. Let its continuation return to the headless UI.
    private static void WaitForWork(TemplateAuthorDialog dialog, ButtonItem? opening = null)
    {
        var clock = Stopwatch.StartNew();
        while ((!dialog.Back.IsEnabled || opening?.IsBusy == true) && clock.Elapsed < TimeSpan.FromSeconds(60))
        {
            Thread.Sleep(20);
            Program.Pump();
        }
    }

    private static string Preview(TemplateAuthorDialog dialog) =>
        dialog.Items.OfType<TextItem>().Single(item => item.ReadOnly && item.Mono && item.Multiline).Text;

    private static bool Error(TemplateAuthorDialog dialog, string text) =>
        dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Tone == Tone.Error && item.Text == text);

    private static void Click(Button button)
    {
        if (!button.IsEnabled || !button.IsVisible)
        {
            throw new InvalidOperationException("The template wizard cannot advance or return to the previous step.");
        }
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Program.Pump();
    }
}
