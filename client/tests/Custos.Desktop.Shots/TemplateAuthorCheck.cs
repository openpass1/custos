using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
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
        bool selection = FromTask();
        bool draft = FromScratch(capture);
        Console.WriteLine($"Template author: access={access}, selected rules only={selection}, draft, consent, revocation and publication={draft}.");
        return access && selection && draft;
    }

    private static bool FromTask()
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
        var dialog = new TemplateAuthorDialog([task], task.Id, () => true, (_, _) => Task.FromResult<string?>(null));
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
            return explicitChoice && selected && copied.Filters is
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
            var saved = TemplatePackage.Inspect(File.ReadAllBytes(packagePath), new Version(2, 0, 0));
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
    private static void WaitForWork(TemplateAuthorDialog dialog)
    {
        var clock = Stopwatch.StartNew();
        while (!dialog.Back.IsEnabled && clock.Elapsed < TimeSpan.FromSeconds(60))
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
