using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>Read real signed packages locally. Simulate all service calls and local resource choices.</summary>
internal static partial class TemplateRecipientCheck
{
    private enum Access { Offline, User, Admin }

    private const long Revision = 17;
    private const string Files = "reports";
    private const string Database = "catalog";
    private const string ServerSlot = "ledger";

    internal static bool Run(Action<Window, string> capture)
    {
        using var model = new MainViewModel(new ServiceMonitor(), demo: false);
        bool available = !model.Monitor.IsConnected && model.Monitor.Snapshot is null
            && model.CanOpenTemplate && !model.CanImportTasks && !model.CanAuthorTemplate;
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var definition = TemplateAuthor.Create("Reports and catalog", [new TemplateSource(Files, SourceKinds.Folder, true)],
            [new TemplateDatabase(Database, DbEngines.Sqlite), new TemplateDatabase(ServerSlot, DbEngines.PostgreSql)],
            new TemplateFilters(["*.csv"], [], []));
        byte[] package = TemplatePackage.Sign(TemplateDocument.WriteForReview(definition), signer);
        var inspected = Inspect(package);
        var folder = Directory.CreateTempSubdirectory("custos-recipient-");
        try
        {
            string path = Path.Combine(folder.FullName, "reports" + TemplateFiles.PackageExtension);
            File.WriteAllBytes(path, ChangedSignature(package));
            bool signature = ReadOnly(path, null, Access.Admin);
            File.WriteAllBytes(path, package);
            bool offline = ReadOnly(path, inspected, Access.Offline, capture) && available;
            bool ordinary = ReadOnly(path, inspected, Access.User);
            bool revoked = ReadOnly(path, inspected, Access.Admin);
            bool sftp = SftpDestination();
            bool applied = BindAndApply(path, inspected, package);
            bool changes = CheckChanges(folder.FullName, signer, capture);
            Console.WriteLine($"Template recipient: signature={signature}, offline={offline}, ordinary user={ordinary}, trust and revocation={revoked}, SFTP={sftp}, plan and save={applied}.");
            return signature && offline && ordinary && revoked && sftp && applied && changes;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // The test assembly may have a development version below the supported release.
    private static TemplateInspection Inspect(byte[] package) =>
        Version.TryParse(CustosInfo.Version, out var installed) && installed >= new Version(2, 0, 0)
            ? TemplateReader.Inspect(package) : TemplateReader.Inspect(package, "2.0.0");

    private static byte[] ChangedSignature(byte[] package)
    {
        var changed = JsonNode.Parse(package)!.AsObject();
        byte[] signature = Convert.FromBase64String(changed["signature"]!.GetValue<string>());
        signature[^1] ^= 1;
        changed["signature"] = Convert.ToBase64String(signature);
        return Encoding.UTF8.GetBytes(changed.ToJsonString());
    }

    private static AgentSnapshot Snapshot(long revision = Revision) => new()
    {
        Version = revision - Revision + 1, ConfigRevision = revision, Settings = new AgentSettings { AllowAllUsersEdit = true },
    };

    // Even an ordinary user allowed to edit tasks may only inspect a template.
    private static bool ReadOnly(string path, TemplateInspection? expected, Access access,
        Action<Window, string>? capture = null)
    {
        using var monitor = new ServiceMonitor();
        // The offline case has no snapshot. For the connected roles the service and its permissions are simulated.
        if (access != Access.Offline)
        {
            monitor.SimulateSnapshot(Snapshot());
        }
        bool IsAdmin() => access == Access.Admin && monitor.Snapshot is not null;
        int calls = 0;
        Task<T> Unexpected<T>()
        {
            calls++;
            throw new InvalidOperationException("The read-only template view requested local access.");
        }
        var dialog = new TemplateRecipientDialog(monitor, IsAdmin, Unexpected<bool>, _ => Unexpected<TemplatePreviewResult>(),
            _ => Unexpected<TaskSaveResult>(), () => Task.FromResult<string?>(path), Inspect,
            (_, _, _) => Unexpected<string?>(), (_, _) => Unexpected<TaskDestination?>(), status: _ => Unexpected<TemplateStatusResult>());
        try
        {
            Open(dialog);
            if (expected is null)
            {
                return Error(dialog, DesktopStrings.TemplateBadPackage) && calls == 0
                    && !dialog.Items.OfType<TextItem>().Any(item => item.Label == DesktopStrings.TemplateExpectedPublisher);
            }
            bool summary = dialog.Items.OfType<InfoItem>().Any(item => item.IsVisible && item.Title == expected.Definition.Title)
                && dialog.Items.OfType<InfoItem>().Any(item => item.Title == Strings.FiltersHeading
                    && item.Detail?.Contains("*.csv", StringComparison.Ordinal) == true)
                && dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Text == DesktopStrings.TemplateQuiesce)
                && Field(dialog, DesktopStrings.TemplatePublisher) is { ReadOnly: true } key && key.Text == expected.Publisher
                && Field(dialog, DesktopStrings.TemplateDigest) is { ReadOnly: true } digest && digest.Text == expected.Digest;
            if (access != Access.Admin)
            {
                capture?.Invoke(dialog, "template-offline");
                return summary && calls == 0 && !dialog.Next.IsVisible && dialog.SavedId is null
                    && !dialog.Items.OfType<TextItem>().Any(item => item.IsVisible && !item.ReadOnly);
            }

            // The digest of the package content must not substitute for the publisher fingerprint.
            var trust = Field(dialog, DesktopStrings.TemplateExpectedPublisher);
            bool empty = trust.Text.Length == 0;
            trust.Text = expected.Digest;
            Click(dialog, dialog.Next);
            bool refused = Error(dialog, DesktopStrings.TemplateUntrusted) && calls == 0;
            trust.Text = expected.Publisher;
            access = Access.User;
            dialog.RevokeAccess();
            Program.Pump();
            return summary && empty && refused && calls == 0 && dialog.SavedId is null
                && Error(dialog, DesktopStrings.TemplateRecipientAccess) && (!dialog.Next.IsVisible || !dialog.Next.IsEnabled);
        }
        finally
        {
            dialog.Close();
        }
    }

    // No connection test in the template editor. The entered server key belongs to a single host.
    private static bool SftpDestination()
    {
        using var monitor = new ServiceMonitor();
        var target = new TaskDestination { Kind = DestinationKinds.Sftp, Host = "one.invalid", Path = "/backup" };
        var dialog = new DestinationDialog(new EditorContext(monitor), target, isNew: true, forTemplate: true);
        try
        {
            dialog.Show();
            Program.Pump();
            var host = dialog.Items.OfType<RowItem>().SelectMany(row => row.Items).OfType<TextItem>()
                .Single(item => item.Label == Strings.DestinationHost.TrimEnd(':', ' '));
            var key = dialog.Items.OfType<TextItem>().Single(item => item.Label == Strings.DestinationServerKey.TrimEnd(':', ' '));
            bool manual = key.IsVisible && !key.ReadOnly && key.Text.Length == 0
                && !dialog.Items.OfType<ButtonItem>().Any(item => item.Text == Strings.ButtonTestAccess);
            key.Text = "SHA256:" + new string('A', 43);
            bool bound = dialog.Build().ServerFingerprint == key.Text;
            host.Text = "two.invalid";
            return manual && bound && key.Text.Length == 0 && dialog.Build() is { Host: "two.invalid", ServerFingerprint: null };
        }
        finally
        {
            dialog.Close();
        }
    }

    private static bool BindAndApply(string path, TemplateInspection inspected, byte[] package)
    {
        using var monitor = new ServiceMonitor();
        string accountId = TaskDefinition.NewId();
        void ChangeRevision(long revision)
        {
            // A replacement secret can leave both the account ID and its displayed login unchanged.
            var snapshot = Snapshot(revision);
            snapshot.Credentials.Add(new Credential { Id = accountId, Kind = CredentialKinds.Db, User = "local-user", HasSecret = true });
            monitor.SimulateSnapshot(snapshot);
        }
        ChangeRevision(Revision);
        string root = Path.GetDirectoryName(path)!;
        string folder = Path.Combine(root, "local-reports");
        string database = Path.Combine(root, "local-catalog.sqlite");
        string destination = Path.Combine(root, "copies");
        string programs = Path.Combine(root, "tools");
        const string taskName = "Local backup";
        const string incomplete = "Check the selected destination";
        const string plan = "Checked local inputs. Save a disabled manual task.";
        string staleToken = new('A', 64);
        string token = new('B', 64);
        TaskDefinition? reviewed = null;
        var statuses = new List<TemplateStatusRequest>();
        var previews = new List<TemplatePreviewRequest>();
        var applied = new List<TemplateApplyRequest>();
        var bindings = new List<bool>();
        int destinations = 0;
        Task<TemplatePreviewResult> Preview(TemplatePreviewRequest request)
        {
            // Bind the submitted choices using the same pure rules as the service. No files are probed.
            reviewed = TemplateRecipient.Bind(Inspect(request.Package).Trust(request.ExpectedPublisher), request.Bindings);
            previews.Add(request);
            return Task.FromResult(previews.Count switch
            {
                1 => new TemplatePreviewResult(incomplete, null),
                2 => new TemplatePreviewResult(plan, staleToken),
                _ => new TemplatePreviewResult(plan, token),
            });
        }
        Task<TaskSaveResult> Apply(TemplateApplyRequest request)
        {
            applied.Add(request);
            return Task.FromResult(new TaskSaveResult { Task = reviewed ?? throw new InvalidOperationException("No reviewed task.") });
        }
        var dialog = new TemplateRecipientDialog(monitor, () => true, () => Task.FromResult(true), Preview, Apply,
            () => Task.FromResult<string?>(path), Inspect,
            (_, directory, _) =>
            {
                bindings.Add(directory);
                return Task.FromResult<string?>(directory ? folder : database);
            },
            (_, _) =>
            {
                destinations++;
                return Task.FromResult<TaskDestination?>(new TaskDestination { Kind = DestinationKinds.Local, Path = destination });
            },
            status: request =>
            {
                statuses.Add(request);
                return Task.FromResult(new TemplateStatusResult("new"));
            });
        try
        {
            Open(dialog);
            // The chosen file may change on disk. Only the bytes already reviewed can go to the service.
            File.WriteAllBytes(path, ChangedSignature(package));
            Field(dialog, DesktopStrings.TemplateExpectedPublisher).Text = inspected.Publisher;
            Click(dialog, dialog.Next);
            bool empty = bindings.Count == 0 && destinations == 0 && statuses is [var status]
                && status.ConfigRevision == Revision && status.ExpectedPublisher == inspected.Publisher
                && status.Package.SequenceEqual(package);
            bool explicitPaths = true;
            bool choices = true;
            BindInputs();
            choices &= AcceptChecks();

            // Changing the account before the first check must prevent even a preview request.
            ChangeRevision(Revision + 1);
            Click(dialog, dialog.Next);
            if (!BindingsReset() || previews.Count != 0 || applied.Count != 0)
            {
                return false;
            }
            BindInputs();
            choices &= AcceptChecks();
            Click(dialog, dialog.Next);
            bool blocked = Field(dialog, DesktopStrings.TemplatePlan) is { ReadOnly: true, Text: incomplete }
                && !dialog.Next.IsVisible && applied.Count == 0;
            Click(dialog, dialog.Back);
            choices &= AcceptChecks();
            Click(dialog, dialog.Next);
            bool bound = previews.Count == 2 && previews.All(request => request.Change is null && request.Package.SequenceEqual(package)
                && request.ExpectedPublisher == inspected.Publisher && request.ConfigRevision == Revision + 1
                && request.Bindings is
                {
                    Name: taskName, Sources: [{ Slot: Files, Path: var local, CredentialId: null }],
                    Databases:
                    [
                        { Slot: Database, Server: { Engine: DbEngines.Sqlite, DatabasePath: var file } },
                        { Slot: ServerSlot, Server: { Engine: DbEngines.PostgreSql, CredentialId: var id, BinDir: var tools,
                            Host: "localhost", AllDatabases: false, Include: ["orders"] } },
                    ],
                    Destinations: [{ Kind: DestinationKinds.Local, Path: var copy }],
                    Schedule: { Type: ScheduleTypes.Manual, CatchUp: false }, QuiesceConfirmed: true, GlobalRolesConfirmed: true,
                } && local == folder && file == database && copy == destination && id == accountId && tools == programs);
            var confirm = Consent(DesktopStrings.TemplateApplyConsent);
            bool guarded = Field(dialog, DesktopStrings.TemplatePlan) is { ReadOnly: true, Text: plan }
                && !confirm.On && !dialog.Next.IsEnabled && !dialog.Next.IsDefault && applied.Count == 0;
            // The local configuration changes after the plan is shown. Never submit the stale ticket.
            ChangeRevision(Revision + 2);
            confirm.On = true;
            Click(dialog, dialog.Next);
            if (!BindingsReset() || applied.Count != 0 || previews.Count != 2 || dialog.SavedId is not null)
            {
                return false;
            }
            BindInputs();
            choices &= AcceptChecks();
            Click(dialog, dialog.Next);
            confirm = Consent(DesktopStrings.TemplateApplyConsent);
            guarded &= previews.Count == 3 && previews[^1].ConfigRevision == Revision + 2 && !confirm.On && !dialog.Next.IsEnabled;
            confirm.On = true;
            Click(dialog, dialog.Next);
            bool saved = applied is [var approval] && approval == new TemplateApplyRequest(token)
                && reviewed is { Enabled: false, Filters.Include: ["*.csv"] } && dialog.SavedId == reviewed.Id && !dialog.ChangedTask;
            Console.WriteLine($"Template bindings: blank={empty}, local paths={explicitPaths}, consents={choices}, incomplete={blocked}, bindings={bound}, revision={guarded}, saved={saved}.");
            return empty && explicitPaths && choices && blocked && bound && guarded && saved;

            bool BindingsReset() => Error(dialog, DesktopStrings.TemplateChanged)
                && dialog.Items.OfType<TextItem>().Any(item => item.Label == DesktopStrings.TemplateTaskName && item.IsVisible)
                && !dialog.Items.OfType<TextItem>().Any(item => item.Label == DesktopStrings.TemplatePlan);

            void BindInputs()
            {
                var source = Field(dialog, Files);
                var db = Field(dialog, DesktopStrings.DbFile);
                var fields = dialog.Items.OfType<RowItem>().Where(row => row.IsVisible).SelectMany(row => row.Items).ToList();
                var host = fields.OfType<TextItem>().Single(item => item.Label == Strings.DbHost.TrimEnd(':'));
                var account = fields.OfType<ChoiceItem>().Single(item => item.Label == Strings.ColumnAccount && item.IsVisible);
                var names = Field(dialog, Strings.PageDatabases);
                var name = Field(dialog, DesktopStrings.TemplateTaskName);
                var tools = Field(dialog, Strings.DbBinDir.TrimEnd(':'));
                int before = previews.Count;
                empty &= source.Text.Length == 0 && db.Text.Length == 0 && names.Text.Length == 0 && host.Text.Length == 0
                    && account.Selected == -1 && tools.Text.Length == 0 && name.Text == inspected.Definition.Title;
                Click(dialog, dialog.Next);
                empty &= source.HasError && db.HasError && account.HasError && previews.Count == before;
                name.Text = taskName;
                int picked = bindings.Count;
                source.Run();
                Program.Pump();
                db.Run();
                Program.Pump();
                explicitPaths &= bindings.Count == picked + 2 && bindings[^2] && !bindings[^1]
                    && source.Text == folder && db.Text == database;
                tools.Text = programs;
                host.Text = "localhost";
                names.Text = "orders";
                account.Selected = 0;
                Click(dialog, dialog.Next);
                var targets = dialog.Items.OfType<CardsItem>().Single();
                int added = destinations;
                empty &= targets.IsEmpty;
                dialog.Items.OfType<ButtonItem>().Single(item => item.Text == Strings.DestinationAddTitle).Press();
                Program.Pump();
                choices &= destinations == added + 1 && targets.Cards.Count == 1 && previews.Count == before && applied.Count == 0;
            }

            CheckItem Consent(string label) => dialog.Items.OfType<CheckItem>().Single(item => item.Title == label);
            bool AcceptChecks()
            {
                var check = Consent(DesktopStrings.TemplateCheckConsent);
                var pause = Consent(DesktopStrings.TemplatePauseConsent);
                var roles = Consent(DesktopStrings.TemplateRolesConsent);
                bool fresh = !check.On && !pause.On && !roles.On && !dialog.Next.IsEnabled;
                check.On = true;
                pause.On = true;
                fresh &= !dialog.Next.IsEnabled;
                roles.On = true;
                return fresh && dialog.Next.IsEnabled;
            }
        }
        finally
        {
            if (dialog.IsVisible)
            {
                dialog.Close();
            }
        }
    }

    private static void Open(TemplateRecipientDialog dialog)
    {
        dialog.Show();
        Program.Pump();
        Click(dialog, dialog.Next);
    }

    private static TextItem Field(TemplateRecipientDialog dialog, string label) =>
        dialog.Items.OfType<TextItem>().Single(item => item.IsVisible && item.Label == label);

    private static bool Error(TemplateRecipientDialog dialog, string message) =>
        dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Tone == Tone.Error && item.Text == message);

    private static void Click(TemplateRecipientDialog dialog, Button button)
    {
        if (!button.IsEnabled || !button.IsVisible)
        {
            throw new InvalidOperationException("The template recipient wizard cannot advance or return.");
        }
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var clock = Stopwatch.StartNew();
        do
        {
            Program.Pump();
            if (!dialog.Working)
            {
                return;
            }
            Thread.Sleep(20);
        }
        while (clock.Elapsed < TimeSpan.FromSeconds(30));
        throw new TimeoutException("The template recipient wizard is still busy.");
    }
}
