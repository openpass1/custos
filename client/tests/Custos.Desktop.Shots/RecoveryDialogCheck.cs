using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>One service issues a real receipt for a trial or export. A second service has no tasks or accounts.
/// Only temporary receipt and instruction files are read or written. Service requests are simulated.</summary>
internal static class RecoveryDialogCheck
{
    private const string SetName = "2026-11-18_153112";
    private const string Job = "checked-restore";

    internal static bool Run(Action<Window, string> capture)
    {
        var folder = Directory.CreateTempSubdirectory("custos-recovery-");
        try
        {
            string source = folder.CreateSubdirectory("copies").FullName;
            string receipt = Path.Combine(folder.FullName, "trusted" + RecoveryFile.Extension);
            string instructions = Path.Combine(folder.FullName, "instructions.txt");
            string target = folder.CreateSubdirectory("restore").FullName;
            string other = folder.CreateSubdirectory("other").FullName;
            var destination = new TaskDestination { Kind = DestinationKinds.Local, Path = source };
            var task = new TaskDefinition { Name = "Orders", Destinations = [destination] };
            var header = new SetManifestHeader
            {
                SetName = SetName, TaskName = task.Name, TaskId = task.Id, RunId = TaskDefinition.NewId(),
                BackupType = BackupTypes.Full, StartedAt = DemoData.Now, Status = RunStatuses.Success, SetFileCount = 8,
                Databases = [new ManifestDatabase { Engine = DbEngines.PostgreSql, Name = "orders", Ok = true,
                    File = "db/postgresql/orders.sql", Bytes = 128, Sha256 = new string('a', 64) }],
            };
            var proof = new RecoveryReceipt(task.Id, header.RunId, destination.Id, SetName, ArchiveFormats.Zip,
                new string('b', 64), null);
            byte[] bytes = RecoveryFile.Write(new RecoveryBundle(1, [proof]));
            bool exported = Export(task, Set(destination.Id), receipt, bytes);
            if (!exported)
            {
                Console.WriteLine("Recovery: failed to export a receipt without replacing another file.");
                return false;
            }
            bool pending = PendingSelection(task);
            bool trial = Trial(Set(destination.Id), proof, target, other, capture);
            bool revoked = FromFolder(revoke: true);
            bool applied = FromFolder(revoke: false);
            Console.WriteLine($"Recovery dialog: export={exported}, trial={trial}, pending selection={pending}, clean install={applied}, revoked={revoked}.");
            return trial && pending && applied && revoked;

            RestoreSetInfo Set(string? id) => new()
            {
                Header = header, Location = Path.Combine(source, SetName + ".zip"), Where = source, DestinationId = id,
                Storage = ArchiveFormats.Zip, Bytes = 8192,
            };

            bool FromFolder(bool revoke)
            {
                using var monitor = new ServiceMonitor();
                monitor.SimulateSnapshot(new AgentSnapshot { Version = 1 });
                var set = Set(null);
                var previews = new List<RecoveryRequest>();
                var starts = new List<RecoveryRequest>();
                int confirmations = 0;
                bool access = true;
                bool unlocked = revoke;
                string open = receipt;
                string saveText = instructions;
                Action? onConfirm = null;
                string plan = string.Empty;
                bool invalidGuide = false;
                var actions = new RecoveryActions(() => access, () => Task.FromResult(unlocked),
                    _ => throw new InvalidOperationException("The new machine cannot issue a receipt."),
                    request =>
                    {
                        previews.Add(request);
                        plan = Guide(set, request);
                        return Task.FromResult(new RecoveryPreviewResult(invalidGuide ? plan + "\u202e" : plan));
                    },
                    request =>
                    {
                        starts.Add(request);
                        return Task.FromResult(new RestoreStartResult { JobId = Job, LogFile = "restore.log" });
                    },
                    (proofFile, save) => Task.FromResult<string?>((proofFile, save) switch
                    {
                        (true, false) => open,
                        (false, true) => saveText,
                        _ => null,
                    }),
                    _ =>
                    {
                        confirmations++;
                        onConfirm?.Invoke();
                        return Task.FromResult(true);
                    });
                var dialog = new RestoreDialog(monitor, null, actions);
                try
                {
                    dialog.Show();
                    Program.Pump();
                    RadioItem Option(string name) => dialog.Items.OfType<RadioItem>().Single(item => item.Title == name);
                    var from = Option(Strings.RestoreByFolder);
                    var original = Option(Strings.RestoreToOriginal);
                    var to = Option(Strings.RestoreToFolder);
                    var existing = dialog.Items.OfType<ChoiceItem>().Single(item => item.Label == Strings.RestoreExisting.TrimEnd(':', ' '));
                    bool blank = from.On && !Option(Strings.RestoreByTask).IsEnabled;
                    ((TextItem)dialog.Items[dialog.Items.IndexOf(from) + 1]).Text = source;
                    dialog.ShowSets(new RestoreListResult { Sets = [set] });
                    to.On = true;
                    dialog.RestoreTarget.Text = target;
                    blank &= !Available(dialog, DesktopStrings.RecoveryExport)
                        && Available(dialog, DesktopStrings.RecoveryOpen) && Available(dialog, DesktopStrings.RecoveryPreview);
                    bool instructionsOnly = true;
                    bool malformed = true;
                    if (!revoke)
                    {
                        Press(dialog, DesktopStrings.RecoveryPreview);
                        instructionsOnly = Error(dialog) && !Plan() && previews.Count == 0;
                        unlocked = true;
                        Press(dialog, DesktopStrings.RecoveryPreview);
                        instructionsOnly &= previews is [{ Receipt: null } request] && Matches(request, target)
                            && Plan() && Warning(Core.Messages.RecoveryGuideUnchecked) && starts.Count == 0;
                        Press(dialog, DesktopStrings.RecoverySave);
                        instructionsOnly &= File.ReadAllText(instructions) == plan;
                        previews.Clear();

                        open = Path.Combine(folder.FullName, "broken" + RecoveryFile.Extension);
                        File.WriteAllText(open, "{}");
                        Press(dialog, DesktopStrings.RecoveryOpen);
                        malformed = Error(dialog) && !dialog.Start.IsEnabled && !Plan() && previews.Count == 0 && starts.Count == 0;
                        File.WriteAllBytes(open, RecoveryFile.Write(new RecoveryBundle(1, [proof with { RunId = TaskDefinition.NewId() }])));
                        Press(dialog, DesktopStrings.RecoveryOpen);
                        malformed &= Error(dialog) && !Available(dialog, DesktopStrings.RecoveryPreview) && !dialog.Start.IsEnabled;
                        Press(dialog, DesktopStrings.RecoveryRemove);
                        open = receipt;
                    }

                    // A previous choice to write over original data must never reach checked recovery.
                    original.On = true;
                    existing.Selected = 1;
                    dialog.Items.OfType<TextItem>().Single(item => item.Label == Strings.RestoreDumpsFolder.TrimEnd(':', ' ')).Text = other;
                    Press(dialog, DesktopStrings.RecoveryOpen);
                    bool guarded = to.On && !original.IsEnabled && !existing.IsEnabled && existing.Selected == 0
                        && !dialog.Start.IsEnabled && !dialog.Start.IsDefault && previews.Count == 0 && starts.Count == 0;
                    dialog.RestoreTarget.Text = target;
                    if (!revoke)
                    {
                        var password = dialog.Items.OfType<TextItem>().Single(item => item.Secret);
                        password.Text = "changed";
                        password.Text = string.Empty;
                        guarded &= dialog.SetItems.Count == 0;
                        dialog.ShowSets(new RestoreListResult { Sets = [set] });
                        guarded &= !Available(dialog, DesktopStrings.RecoveryPreview) && !dialog.Start.IsEnabled
                            && Available(dialog, DesktopStrings.RecoveryRemove);
                        Press(dialog, DesktopStrings.RecoveryOpen);

                        // A guide with a hidden change of text direction must not be approved.
                        invalidGuide = true;
                        Press(dialog, DesktopStrings.RecoveryPreview);
                        guarded &= previews.Count == 1 && Error(dialog) && !Plan() && !dialog.Start.IsEnabled;
                        previews.Clear();
                        invalidGuide = false;
                    }
                    Press(dialog, DesktopStrings.RecoveryPreview);
                    guarded &= previews is [var first] && Checked(first, target) && Plan()
                        && Warning(DesktopStrings.RecoveryLimits) && !Consent().On && !dialog.Start.IsEnabled && starts.Count == 0;
                    if (!revoke)
                    {
                        Capture(dialog, capture);
                        saveText = Path.Combine(target, "guide.txt");
                        Press(dialog, DesktopStrings.RecoverySave);
                        guarded &= Error(dialog) && !File.Exists(saveText) && Plan();
                        // Target changes inside the confirmation window invalidate the reviewed plan.
                        Consent().On = true;
                        onConfirm = () => dialog.RestoreTarget.Text = other;
                        Start(dialog);
                        guarded &= confirmations == 1 && starts.Count == 0 && !Plan() && !dialog.Start.IsEnabled;
                        onConfirm = null;
                        Press(dialog, DesktopStrings.RecoveryPreview);
                        guarded &= previews.Count == 2 && Checked(previews[^1], other) && !Consent().On && !dialog.Start.IsEnabled;
                        File.WriteAllText(receipt, "{}"); // Start must send the bytes already reviewed.
                    }
                    else
                    {
                        onConfirm = () =>
                        {
                            access = false;
                            dialog.RevokeAccess();
                        };
                    }
                    Consent().On = true;
                    Start(dialog);
                    bool accepted = revoke
                        ? confirmations == 1 && starts.Count == 0 && dialog.StopRequest is null && Error(dialog)
                            && !Plan() && !dialog.Start.IsVisible
                        : confirmations == 2 && starts is [var started] && Checked(started, other) && dialog.StopRequest?.JobId == Job;
                    Console.WriteLine($"Recovery requests: blank={blank}, instructions={instructionsOnly}, invalid={malformed}, guarded={guarded}, final={accepted}.");
                    return blank && instructionsOnly && malformed && guarded && accepted;
                }
                finally
                {
                    if (dialog.IsVisible)
                    {
                        dialog.Close();
                    }
                }

                bool Plan() => dialog.Items.OfType<TextItem>().Any(item => item.IsVisible && item.ReadOnly
                    && item.Label == DesktopStrings.RecoveryPlan && item.Text == plan
                    && item.Text.Contains("orders.sql", StringComparison.Ordinal));
                bool Warning(string message) => dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Text == message);
                CheckItem Consent() => dialog.Items.OfType<CheckItem>().Single(item => item.IsVisible && item.Title == DesktopStrings.RecoveryConsent);
                bool Checked(RecoveryRequest request, string path) => request.Receipt?.SequenceEqual(bytes) == true && Matches(request, path);
                bool Matches(RecoveryRequest request, string path) => request.Restore is
                {
                    TaskId: null, Folder: var media, Destination: null, DestinationId: null, CredentialId: null, Password: null,
                    SetRunId: var run, Location: var archive, Where: var where, ExpectedIncomplete: false, ManifestSha256: null,
                    Existing: RestoreExisting.Skip, TargetFolder: var output, DumpsFolder: null,
                } && media == source && run == header.RunId && archive == set.Location && where == set.Where && output == path;
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static void Capture(RestoreDialog dialog, Action<Window, string> capture, string name = "recovery-receipt")
    {
        // Include all controls, including the warning and the separate confirmation below the guide.
        var pane = dialog.GetVisualDescendants().OfType<ScrollViewer>().Single(view => view.Content is FormView);
        if (pane.Extent.Height > pane.Viewport.Height + 1)
        {
            double height = dialog.Bounds.Height + Math.Ceiling(pane.Extent.Height - pane.Viewport.Height);
            dialog.SizeToContent = SizeToContent.Manual;
            dialog.MaxHeight = height;
            dialog.Height = height;
            Program.Pump();
        }
        capture(dialog, name);
    }

    private static string Guide(RestoreSetInfo set, RecoveryRequest request)
    {
        var stored = new StoredSet(set.Location, set.Header) { Storage = SetStorage.Archive, Format = set.Storage };
        string target = request.Restore.TargetFolder ?? throw new InvalidOperationException("Expected a separate target.");
        var dump = new RecoveryDump(DbEngines.PostgreSql, "orders", "db/postgresql/orders.sql",
            Path.Combine(target, "db", "postgresql", "orders.sql"), Skipped: false);
        return RecoveryGuide.Build(new RecoveryPlan(set.Header, [stored], target, null, request.Restore.Existing,
            request.Receipt is not null, 8, 0, 0, false,
            [new RecoveryExample(SetName, "orders/invoice.pdf", Path.Combine(target, "orders", "invoice.pdf"), false)],
            [dump], []));
    }

    private static bool Export(TaskDefinition task, RestoreSetInfo set, string path, byte[] bytes)
    {
        using var monitor = new ServiceMonitor();
        monitor.SimulateSnapshot(new AgentSnapshot { Version = 1, Tasks = [task] });
        string selected = Path.Combine(Path.GetDirectoryName(path)!, "occupied" + RecoveryFile.Extension);
        var requests = new List<RecoveryExportRequest>();
        var actions = new RecoveryActions(() => true, () => Task.FromResult(true),
            request =>
            {
                requests.Add(request);
                return Task.FromResult(new RecoveryExportResult(bytes));
            },
            _ => throw new InvalidOperationException("Unexpected preview."),
            _ => throw new InvalidOperationException("Unexpected start."),
            (receipt, save) => Task.FromResult<string?>(receipt && save ? selected : null), _ => Task.FromResult(true));
        var dialog = new RestoreDialog(monitor, task.Id, actions);
        try
        {
            dialog.Show();
            dialog.ShowSets(new RestoreListResult { Sets = [set] });
            Program.Pump();
            File.WriteAllText(selected, "keep");
            Press(dialog, DesktopStrings.RecoveryExport);
            bool refused = Error(dialog) && File.ReadAllText(selected) == "keep";
            selected = path;
            Press(dialog, DesktopStrings.RecoveryExport);
            var expected = new RecoveryExportRequest(task.Id, set.Header.RunId, set.DestinationId!);
            return refused && requests.Count > 0 && requests.All(request => request == expected)
                && File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bytes);
        }
        finally
        {
            dialog.Close();
        }
    }

    private static bool PendingSelection(TaskDefinition saved)
    {
        using var vm = new MainViewModel(new ServiceMonitor(), demo: true);
        var previous = new TaskDefinition { Name = "A previous task" };
        vm.Monitor.SimulateSnapshot(new AgentSnapshot { Version = 1, Tasks = [previous] });
        vm.SelectWhenShown(saved.Id);
        bool pending = vm.SelectedTask?.TaskId == previous.Id && vm.RestoreTaskId == saved.Id;
        var missing = new RestoreDialog(vm.Monitor, vm.RestoreTaskId);
        try
        {
            missing.Show();
            Program.Pump();
            pending &= missing.Items.OfType<RadioItem>().Single(item => item.Title == Strings.RestoreByFolder).On
                && missing.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Text == DesktopStrings.RestoreTaskUnavailable);
        }
        finally
        {
            missing.Close();
        }
        vm.Monitor.SimulateSnapshot(new AgentSnapshot { Version = 2, Tasks = [previous, saved] });
        var ready = new RestoreDialog(vm.Monitor, vm.RestoreTaskId);
        try
        {
            ready.Show();
            Program.Pump();
            pending &= vm.SelectedTask?.TaskId == saved.Id && vm.RestoreTaskId == saved.Id
                && ready.Items.OfType<RadioItem>().Single(item => item.Title == Strings.RestoreByTask).On
                && ready.Items.OfType<ChoiceItem>().Any(item => item.Options.Count == 2 && item.Selected == 1
                    && item.Options[1] == saved.Name);
        }
        finally
        {
            ready.Close();
        }
        var delayed = new TaskDefinition { Name = "Another task" };
        vm.SelectWhenShown(delayed.Id);
        vm.Select([vm.Tasks.Single(row => row.TaskId == previous.Id)]);
        vm.Monitor.SimulateSnapshot(new AgentSnapshot { Version = 3, Tasks = [previous, saved, delayed] });
        return pending && vm.RestoreTaskId == previous.Id && vm.SelectedTask?.TaskId == previous.Id;
    }

    private static bool Trial(RestoreSetInfo selected, RecoveryReceipt proof, string target, string other, Action<Window, string> capture)
    {
        var first = new TaskDestination { Kind = DestinationKinds.Local, Path = other };
        var second = new TaskDestination { Id = proof.DestinationId, Kind = DestinationKinds.Local, Path = selected.Where };
        var task = new TaskDefinition { Id = proof.TaskId, Name = selected.Header.TaskName, Destinations = [first, second] };
        var newer = new RestoreSetInfo
        {
            Where = other, DestinationId = first.Id, Location = Path.Combine(other, "2026-11-19_153112.zip"), Storage = ArchiveFormats.Zip,
            Header = new()
            {
                SetName = "2026-11-19_153112", TaskName = task.Name, TaskId = task.Id, RunId = TaskDefinition.NewId(),
                BackupType = BackupTypes.Full, StartedAt = selected.Header.StartedAt.AddDays(1), Status = RunStatuses.Success,
            },
        };
        using var monitor = new ServiceMonitor();
        monitor.SimulateSnapshot(new AgentSnapshot { Version = 1, Tasks = [task] });
        var exports = new List<RecoveryExportRequest>();
        var previews = new List<RecoveryRequest>();
        var sibling = new RestoreSetInfo
        {
            Header = selected.Header, Where = other, DestinationId = first.Id, Storage = selected.Storage,
            Location = Path.Combine(other, Path.GetFileName(selected.Location)),
        };
        var questions = new List<string>();
        byte[]? receipt = null;
        string guide = string.Empty;
        var starts = new List<RecoveryRequest>();
        int picks = 0, confirmations = 0;
        Action? onConfirm = null;
        var actions = new RecoveryActions(() => true, () => Task.FromResult(true),
            request =>
            {
                exports.Add(request);
                return Task.FromResult(new RecoveryExportResult(receipt ?? throw new ServiceUnavailableException(Core.Messages.RecoveryUnverified)));
            },
            request =>
            {
                previews.Add(request);
                guide = Guide(selected, request);
                return Task.FromResult(new RecoveryPreviewResult(guide));
            },
            request => { starts.Add(request); return Task.FromResult(new RestoreStartResult { JobId = Job, LogFile = "restore.log" }); },
            (_, _) => { picks++; return Task.FromResult<string?>(null); },
            question => { questions.Add(question); confirmations++; onConfirm?.Invoke(); return Task.FromResult(true); });
        var dialog = new RestoreDialog(monitor, task.Id, actions);
        try
        {
            dialog.Show();
            dialog.ShowSets(new RestoreListResult { Sets = [newer, selected, sibling] });
            Program.Pump();
            dialog.SetItems[1].On = true;
            string selectedId = "ID " + second.Id[^8..];
            string siblingId = "ID " + first.Id[^8..];
            bool distinct = dialog.SetItems[1].Title.Contains(selected.Where, StringComparison.Ordinal)
                && dialog.SetItems[1].Title.Contains(selectedId, StringComparison.Ordinal)
                && dialog.SetItems[2].Title.Contains(other, StringComparison.Ordinal)
                && dialog.SetItems[2].Title.Contains(siblingId, StringComparison.Ordinal);
            var original = dialog.Items.OfType<RadioItem>().Single(item => item.Title == Strings.RestoreToOriginal);
            var to = dialog.Items.OfType<RadioItem>().Single(item => item.Title == Strings.RestoreToFolder);
            var existing = dialog.Items.OfType<ChoiceItem>().Single(item => item.Label == Strings.RestoreExisting.TrimEnd(':', ' '));
            original.On = true;
            existing.Selected = 1;
            dialog.RestoreTarget.Text = other;
            bool Blocked() => !dialog.Start.IsDefault && !dialog.Start.IsEnabled && !Available(dialog, DesktopStrings.RecoveryPreview)
                && to.On && !original.IsEnabled && !existing.IsEnabled && existing.Selected == 0;

            // Neither a missing receipt nor one for the same run on another destination may arm ordinary restore.
            Press(dialog, DesktopStrings.RecoveryTrial);
            bool refused = Error(dialog) && Blocked() && dialog.RestoreTarget.Value.Length == 0;
            dialog.RestoreTarget.Text = target;
            refused &= Blocked();
            receipt = RecoveryFile.Write(new RecoveryBundle(1, [proof with { DestinationId = first.Id }]));
            Press(dialog, DesktopStrings.RecoveryTrial);
            refused &= Error(dialog) && Blocked();
            dialog.RestoreTarget.Text = target;
            refused &= Blocked();

            receipt = RecoveryFile.Write(new RecoveryBundle(1, [proof]));
            Press(dialog, DesktopStrings.RecoveryTrial);
            var expected = new RecoveryExportRequest(task.Id, proof.RunId, second.Id);
            bool guarded = exports.Count == 3 && exports.All(request => request == expected) && !Error(dialog) && Blocked()
                && dialog.RestoreTarget.IsEnabled && dialog.RestoreTarget.Value.Length == 0 && previews.Count == 0;
            dialog.RestoreTarget.Text = target;
            Press(dialog, DesktopStrings.RecoveryPreview);
            var consent = dialog.Items.OfType<CheckItem>().Single(item => item.IsVisible && item.Title == DesktopStrings.RecoveryTrialConsent);
            bool reviewed = previews is [var plan] && plan.Receipt?.SequenceEqual(receipt) == true
                && plan.Restore is { Existing: RestoreExisting.Skip, Folder: null, Destination: null, DumpsFolder: null, ExpectedIncomplete: false }
                && plan.Restore.TaskId == task.Id && plan.Restore.SetRunId == proof.RunId && plan.Restore.DestinationId == second.Id
                && plan.Restore.Location == selected.Location && plan.Restore.Where == selected.Where && plan.Restore.TargetFolder == target
                && dialog.Items.OfType<TextItem>().Any(item => item.IsVisible && item.Label == DesktopStrings.RecoveryPlan && item.Text == guide)
                && !consent.On && !dialog.Start.IsEnabled && confirmations == 0 && starts.Count == 0;

            Capture(dialog, capture, "recovery-trial");

            // The confirmation belongs to just the reviewed date.
            consent.On = true;
            onConfirm = () => dialog.SetItems[0].On = true;
            Start(dialog);
            bool changed = confirmations == 1 && starts.Count == 0 && !consent.On && !consent.IsVisible && Blocked()
                && dialog.StopRequest is null && picks == 0;

            // A fresh review of the requested date must start exactly that operation once.
            onConfirm = null;
            dialog.SetItems[1].On = true;
            Press(dialog, DesktopStrings.RecoveryTrial);
            dialog.RestoreTarget.Text = target;
            Press(dialog, DesktopStrings.RecoveryPreview);
            bool fresh = !consent.On && !dialog.Start.IsEnabled;
            consent.On = true;
            Start(dialog);
            bool started = fresh && confirmations == 2 && picks == 0 && exports.Count == 4 && exports[^1] == expected
                && previews.Count == 2 && starts is [var accepted] && ReferenceEquals(previews[^1], accepted)
                && accepted.Receipt?.SequenceEqual(receipt) == true && dialog.StopRequest?.JobId == Job && !dialog.Start.IsEnabled;
            distinct &= questions.Count == 2 && questions.All(q => q.Contains(selected.Where, StringComparison.Ordinal)
                && q.Contains(selectedId, StringComparison.Ordinal) && !q.Contains(other, StringComparison.Ordinal));
            Console.WriteLine($"Trial restore: sources={distinct}, rejected={refused}, guarded={guarded}, reviewed={reviewed}, date changed={changed}, started={started}.");
            return distinct && refused && guarded && reviewed && changed && started;
        }
        finally
        {
            dialog.Close();
        }
    }

    private static bool Error(RestoreDialog dialog) =>
        dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Tone == Tone.Error && item.Text.Length != 0);

    private static bool Available(RestoreDialog dialog, string label) =>
        dialog.Items.OfType<ButtonItem>().Any(item => item.IsVisible && item.IsEnabled && item.Text == label);

    private static void Press(RestoreDialog dialog, string label)
    {
        var button = dialog.Items.OfType<ButtonItem>().Single(item => item.IsVisible && item.IsEnabled && item.Text == label);
        button.Press();
        Wait(() => button.IsBusy);
    }

    private static void Start(RestoreDialog dialog)
    {
        if (!dialog.Start.IsEnabled)
        {
            throw new InvalidOperationException("The confirmed recovery plan cannot be started.");
        }
        dialog.Start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Wait(() => dialog.Working);
    }

    private static void Wait(Func<bool> busy)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            Program.Pump();
            if (!busy())
            {
                return;
            }
            Thread.Sleep(20);
        }
        while (clock.Elapsed < TimeSpan.FromSeconds(30));
        throw new TimeoutException("Recovery action did not finish.");
    }
}
