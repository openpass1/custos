using System.Security.Cryptography;
using Avalonia.Controls;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop.Shots;

internal static partial class TemplateRecipientCheck
{
    private enum ChangeCase { Repeat, Legacy, Incompatible, Local, Incoming, Rollback, Stale, WrongTask, WrongRevision }

    private static bool CheckChanges(string folder, ECDsa signer, Action<Window, string> capture)
    {
        const string photos = "photos";
        const string plan = "Checked the existing local inputs. Save the disabled task.";
        string token = new('C', 64);
        string path = Path.Combine(folder, "revision" + TemplateFiles.PackageExtension);
        string root = Path.Combine(Path.GetPathRoot(folder)!, "demo");
        string reportsPath = Path.Combine(root, "local-reports");
        string photosPath = Path.Combine(root, "local-photos");
        var original = TemplateAuthor.Create("Reports",
            [new TemplateSource(Files, SourceKinds.Folder, true), new TemplateSource(photos, SourceKinds.Folder, false)],
            [new TemplateDatabase(ServerSlot, DbEngines.PostgreSql)], new TemplateFilters(["*.pdf"], [], []));
        byte[] first = Sign(original);
        var updated = TemplateAuthor.Revise(Inspect(first), "Reports v2", original.Sources, original.Databases,
            new TemplateFilters(["*.txt"], [], []));
        byte[] second = Sign(updated);
        bool passed = true;
        foreach (var scenario in Enum.GetValues<ChangeCase>())
        {
            bool result = RunCase(scenario);
            Console.WriteLine($"Template change {scenario}: {result}.");
            passed &= result;
        }
        return passed;

        byte[] Sign(TemplateDefinition definition) => TemplatePackage.Sign(TemplateDocument.WriteForReview(definition), signer);

        bool RunCase(ChangeCase scenario)
        {
            bool rollback = scenario == ChangeCase.Rollback;
            string state = scenario switch
            {
                ChangeCase.Repeat or ChangeCase.Rollback => "installed",
                ChangeCase.Legacy => "legacy",
                ChangeCase.Incompatible => "incompatible",
                _ => "update",
            };
            byte[] current = rollback ? second : first;
            byte[] opened = scenario == ChangeCase.Repeat ? Sign(original) : second;
            File.WriteAllBytes(path, opened);
            var installed = Inspect(current);
            var account = new Credential { Kind = CredentialKinds.Db, User = "local-user", HasSecret = true };
            var task = TemplateRecipient.Bind(installed.Trust(installed.Publisher), new TemplateBindings
            {
                Name = "Local task", Sources = [new(Files, reportsPath), new(photos, photosPath)],
                Databases = [new(ServerSlot, new TaskDatabaseServer
                {
                    Engine = DbEngines.PostgreSql, Host = "localhost", BinDir = Path.Combine(root, "tools"),
                    CredentialId = account.Id, AllDatabases = false, Include = ["orders"],
                })],
                Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = Path.Combine(root, "copies") }],
                QuiesceConfirmed = true, GlobalRolesConfirmed = true,
            });
            task.Revision = 6;
            task.Enabled = true;
            if (state == "update")
            {
                task.Filters.Include = ["*.jpg"];
            }
            // The same GUIDs may have been normalized to different casing when editing the task.
            var slots = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Files] = task.Sources[0].Id.ToUpperInvariant(), [photos] = task.Sources[1].Id,
                [ServerSlot] = task.DbServers[0].Id.ToUpperInvariant(),
            };
            task.Sources.Reverse(); // The local editor can reorder rows after installation.
            var snapshot = Snapshot();
            snapshot.Tasks.Add(task);
            snapshot.Credentials.Add(account);
            using var monitor = new ServiceMonitor();
            monitor.SimulateSnapshot(snapshot);

            // Rollback restores the actual pre-update mask, including its local edit.
            var diff = rollback ? new TemplateRuleDiff("include", ["*.txt"], ["*.txt"], ["*.jpg"])
                : new TemplateRuleDiff("include", ["*.pdf"], ["*.jpg"], ["*.txt"]);
            int revision = installed.Definition.Revision;
            var status = new TemplateStatusResult(state, task.Id, task.Name, task.Revision, revision, revision);
            if (state is "update" or "installed")
            {
                status = status with
                {
                    LocalChanges = state == "update", CurrentPackage = current, SlotIds = slots,
                    PreviousPackage = rollback ? first : null, Conflicts = state == "update" ? ["include"] : [],
                    Changes = scenario == ChangeCase.Repeat ? [] : ["include"], Rules = scenario == ChangeCase.Repeat ? [] : [diff],
                };
            }
            var queries = new List<TemplateStatusRequest>();
            var previews = new List<TemplatePreviewRequest>();
            var saves = new List<TemplateApplyRequest>();
            string resolution = rollback ? "" : scenario == ChangeCase.Local ? "local" : "incoming";
            string mask = resolution == "incoming" ? "*.txt" : "*.jpg";
            bool unlocked = scenario != ChangeCase.Repeat;
            var dialog = new TemplateRecipientDialog(monitor, () => true, () => Task.FromResult(unlocked),
                request =>
                {
                    previews.Add(request);
                    return Task.FromResult(new TemplatePreviewResult(plan, token));
                },
                request =>
                {
                    saves.Add(request);
                    var saved = task.Clone();
                    saved.Enabled = false;
                    saved.Filters.Include = [mask];
                    saved.Revision += scenario == ChangeCase.WrongRevision ? 2 : 1;
                    if (scenario == ChangeCase.WrongTask)
                    {
                        saved.Id = TaskDefinition.NewId();
                    }
                    return Task.FromResult(new TaskSaveResult { Task = saved });
                },
                () => Task.FromResult<string?>(path), Inspect, status: request =>
                {
                    queries.Add(request);
                    return Task.FromResult(status);
                });
            try
            {
                Open(dialog);
                bool guarded = queries.Count == 0;
                Field(dialog, DesktopStrings.TemplateExpectedPublisher).Text = installed.Publisher;
                if (!unlocked)
                {
                    Click(dialog, dialog.Next);
                    guarded &= Error(dialog, Strings.PasswordNotTyped) && queries.Count == 0;
                    unlocked = true;
                }
                Click(dialog, dialog.Next);
                guarded &= queries is [var query] && query.ConfigRevision == Revision && query.Package.SequenceEqual(opened)
                    && query.ExpectedPublisher == installed.Publisher && previews.Count == 0 && saves.Count == 0;
                if (state != "update" && !rollback)
                {
                    string heading = state switch
                    {
                        "legacy" => DesktopStrings.TemplateLegacy,
                        "incompatible" => DesktopStrings.TemplateIncompatible,
                        _ => DesktopStrings.TemplateInstalled,
                    };
                    return guarded && Page(heading) && !dialog.Next.IsVisible && dialog.SavedId is null;
                }

                if (scenario == ChangeCase.Local)
                {
                    capture(dialog, "template-conflict");
                }
                var scope = Consent(DesktopStrings.TemplateChangeConsent);
                var check = Consent(DesktopStrings.TemplateCheckConsent);
                var pause = Consent(DesktopStrings.TemplatePauseConsent);
                var roles = Consent(DesktopStrings.TemplateRolesConsent);
                var conflict = dialog.Items.OfType<ChoiceItem>().SingleOrDefault(item => item.Label == DesktopStrings.TemplateConflict);
                guarded &= Page(rollback ? DesktopStrings.TemplateRollback : DesktopStrings.TemplateUpdate)
                    && LocalSummary() && !scope.On && !check.On && !pause.On && !roles.On && !dialog.Next.IsEnabled
                    && dialog.Items.OfType<InfoItem>().Any(item => item.Title == Strings.FilterInclude
                        && item.Detail?.Contains("*.jpg", StringComparison.Ordinal) == true
                        && item.Detail.Contains("*.txt", StringComparison.Ordinal));
                pause.On = roles.On = true;
                if (!rollback)
                {
                    scope.On = check.On = true;
                    guarded &= !dialog.Next.IsEnabled && conflict is { Selected: 0 };
                    conflict!.Selected = resolution == "local" ? 1 : 2;
                    guarded &= !scope.On && !check.On && !dialog.Next.IsEnabled;
                }
                else
                {
                    guarded &= conflict is null;
                }
                scope.On = true;
                guarded &= !dialog.Next.IsEnabled;
                check.On = true;
                guarded &= dialog.Next.IsEnabled && previews.Count == 0 && saves.Count == 0;
                Click(dialog, dialog.Next);
                var expected = new TemplateChangeChoice(task.Id, task.Revision, rollback, true, resolution, true, true);
                bool checkedPlan = previews is [var request] && request.Change == expected && request.Package.SequenceEqual(opened)
                    && request.ConfigRevision == Revision && request.ExpectedPublisher == installed.Publisher
                    && request.Bindings is { Name: "", Sources: [], Databases: [], Destinations: [] }
                    && Page(rollback ? DesktopStrings.TemplateRollbackPlan : DesktopStrings.TemplateUpdatePlan)
                    && Field(dialog, DesktopStrings.TemplatePlan) is { ReadOnly: true, Text: plan } && LocalSummary()
                    && dialog.Items.OfType<InfoItem>().Any(item => item.Title == Strings.FilterInclude && item.Detail == $"[\"{mask}\"]");
                var consent = Consent(rollback ? Strings.Format(DesktopStrings.TemplateRollbackConsent, original.Revision)
                    : DesktopStrings.TemplateSaveChangeConsent);
                guarded &= !consent.On && !dialog.Next.IsEnabled && !dialog.Next.IsDefault && saves.Count == 0
                    && dialog.Next.Content as string == (rollback ? DesktopStrings.TemplateRollbackApply : DesktopStrings.TemplateApply);
                consent.On = true;
                if (scenario == ChangeCase.Stale)
                {
                    monitor.SimulateSnapshot(Snapshot(Revision + 1));
                }
                Click(dialog, dialog.Next);
                if (scenario == ChangeCase.Stale)
                {
                    return guarded && checkedPlan && saves.Count == 0 && dialog.SavedId is null
                        && Error(dialog, DesktopStrings.TemplateChanged) && Page(DesktopStrings.TemplateReviewReceived);
                }
                bool applied = saves is [var approval] && approval == new TemplateApplyRequest(token)
                    && task is { Enabled: true, Revision: 6 } && task.Sources[0].Path == photosPath;
                bool valid = scenario is ChangeCase.WrongTask or ChangeCase.WrongRevision
                    ? Error(dialog, DesktopStrings.TemplateUnknownSave) && dialog.SavedId is null && !dialog.Next.IsVisible && !dialog.ChangedTask
                    : dialog.SavedId == task.Id && dialog.ChangedTask;
                return guarded && checkedPlan && applied && valid;
            }
            finally
            {
                if (dialog.IsVisible)
                {
                    dialog.Close();
                }
            }

            CheckItem Consent(string label) => dialog.Items.OfType<CheckItem>().Single(item => item.Title == label);
            bool Page(string heading) => dialog.Items.OfType<HeadingItem>().Any(item => item.IsVisible && item.Text == heading);
            bool LocalSummary() => dialog.Items.OfType<InfoItem>().Any(item => item.Title == Files && item.Detail == reportsPath)
                && dialog.Items.OfType<InfoItem>().Any(item => item.Title == photos && item.Detail == photosPath)
                && dialog.Items.OfType<InfoItem>().Any(item => item.Title == ServerSlot
                    && item.Detail?.Contains("orders", StringComparison.Ordinal) == true)
                && dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Text == DesktopStrings.TemplateChangeDisables);
        }
    }
}
