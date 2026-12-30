using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>
/// Pictures of the new window with the made-up tasks, in Russian, at twice the size (as on a 200 % screen), and checks
/// of what its menus and buttons do. The time and the light on the progress bar are fixed, so the pictures are the same
/// on every run.
/// </summary>
internal static class Program
{
    private const double Scale = 2;

    /// <summary><c>CustosDesktopShots [folder]</c>: the pictures and the checks with made-up tasks.
    /// <c>CustosDesktopShots --service [folder]</c>: the buttons against the CUSTOS service running on this computer.</summary>
    public static int Main(string[] args)
    {
        bool service = args.Length > 0 && args[0] == "--service";
        args = service ? args[1..] : args;
        string folder = Path.GetFullPath(args.Length > 0 ? args[0] : "shots");
        Directory.CreateDirectory(folder);

        var russian = CultureInfo.GetCultureInfo("ru-RU");
        CultureInfo.DefaultThreadCurrentCulture = russian;
        CultureInfo.DefaultThreadCurrentUICulture = russian;
        CultureInfo.CurrentCulture = russian;
        CultureInfo.CurrentUICulture = russian;
        ProgressLine.FixedPhase = 0.55;
        ProgressModel.FixedNow = DemoData.Now.AddMinutes(4).AddSeconds(31);
        DesktopClock.Fixed = DemoData.Now;
        // ui.json of a user of its own: the pictures neither read nor change the one of the computer they are made on.
        UiState.Folder = Path.Combine(Path.GetTempPath(), "custos-shots-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .With(new FontManagerOptions { DefaultFamilyName = Fonts.Roboto })
            .SetupWithoutStarting();

        if (service)
        {
            return ServiceCheck.Run(folder, Save);
        }

        Console.WriteLine($"Icons: {IconData.CheckAll()} parse.");
        void CaptureHelper(Window window, string name) => Save(window, Path.Combine(folder, name + ".png"));
        string? only = Environment.GetEnvironmentVariable("CUSTOS_SHOTS_ONLY");
        if (only == "export")
        {
            return PortableExportCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "template")
        {
            return TemplateAuthorCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "recipient")
        {
            return TemplateRecipientCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "recovery")
        {
            return RecoveryDialogCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "storage")
        {
            return StorageCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "workspace" && OperatingSystem.IsLinux())
        {
            return WorkspaceAccessCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "profile" && OperatingSystem.IsLinux())
        {
            return ProfileCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "preview")
        {
            return TaskPreviewCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "newtask")
        {
            return NewTaskWorks() ? 0 : 1;
        }

        if (only == "connection")
        {
            return ConnectionFormCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "application")
        {
            return ApplicationWizardCheck.Run(CaptureHelper) ? 0 : 1;
        }

        if (only == "restore")
        {
            WindowShot(folder, "22-vosstanovlenie-tyomnoe", "dark", vm => Restore(vm), height: 1000);
            return 0;
        }

        Shot(folder, "1-glavnoe-okno-svetloe", "light", "Photos", Tab.Log, card: true);
        Shot(folder, "2-glavnoe-okno-tyomnoe", "dark", "Desktop", Tab.Progress, card: true);
        Shot(folder, "3-istoriya-bez-kartochki-svetloe", "light", "Accounting", Tab.History, card: false, note: true);
        Shot(folder, "4-kartochka-zashchita-tyomnoe", "dark", "Documents", Tab.History, card: true);

        // The task editor, page by page.
        EditorShot(folder, "5-zadanie-osnovnoe-svetloe", "light", "Documents", Strings.PageBasic, height: 900);
        EditorShot(folder, "6-zadanie-naznacheniya-tyomnoe", "dark", "Documents", Strings.PageDestinations);
        EditorShot(folder, "7-zadanie-raspisanie-svetloe", "light", "Accounting", Strings.PageSchedule);
        EditorShot(folder, "8-zadanie-istochniki-tyomnoe", "dark", "Documents", Strings.PageSources, height: 900);
        EditorShot(folder, "9-zadanie-hranenie-svetloe", "light", "Accounting", Strings.PageRetention, height: 900);
        EditorShot(folder, "10-zadanie-sobytiya-tyomnoe", "dark", "Accounting", Strings.PageEvents);
        EditorShot(folder, "11-zadanie-szhatie-svetloe", "light", "Accounting", Strings.PageArchive);
        EditorShot(folder, "12-zadanie-raspisanie-ezhednevno-tyomnoe", "dark", "Documents", Strings.PageSchedule);

        // The size of the window of the classic editor: a page fits in it whole.
        EditorShot(folder, "26-zadanie-szhatie-846x654-svetloe", "light", "Accounting", Strings.PageArchive, height: 654, width: 846);

        // The windows of the editor pages.
        DialogShot(folder, "14-okno-istochnik-svetloe", "light", c => new SourceDialog(c, Task("Documents").Sources[1]));
        DialogShot(folder, "15-okno-naznachenie-sftp-tyomnoe", "dark", c => new DestinationDialog(c, Task("Documents").Destinations[2], isNew: false));
        DialogShot(folder, "16-okno-naznachenie-worm-svetloe", "light", c => new DestinationDialog(c, Task("Documents").Destinations[1], isNew: false));
        DialogShot(folder, "17-okno-sobytie-svetloe", "light", c => new EventDialog(Task("Accounting").Events.Post[1], isNew: false));
        DialogShot(folder, "18-okno-uchetnaya-zapis-tyomnoe", "dark", c => new CredentialDialog(c.Monitor, null, Custos.Core.Model.CredentialKinds.Windows));
        DialogShot(folder, "19-okno-baza-dannyh-svetloe", "light", c => DbServer(c));
        DialogShot(folder, "20-okno-linux-server-svetloe", "light", c => new RemoteSourceDialog(c, new Custos.Core.Model.TaskSource()), height: 1100);

        // The windows opened from the main window.
        WindowShot(folder, "21-okno-nastroek-svetloe", "light", vm => new SettingsDialog(vm.Monitor, vm.Ui), height: 1000);
        WindowShot(folder, "22-vosstanovlenie-tyomnoe", "dark", vm => Restore(vm), height: 1000);
        WindowShot(folder, "23-zhurnal-zapuska-svetloe", "light", vm => RunLog(vm));
        WindowShot(folder, "24-otschyot-vyklyucheniya-tyomnoe", "dark", vm => new PowerWindow(vm.Monitor, new Custos.Core.Ipc.PowerCountdown
        {
            Action = Custos.Core.Model.AfterActions.Shutdown,
            TaskName = "Documents",
            Deadline = DateTimeOffset.UtcNow.AddSeconds(42.5),
        }) { Done = true });
        string cobian = CobianListFile();
        WindowShot(folder, "25-import-cobian-svetloe", "light", vm => CobianImport(vm, cobian), height: 900);

        // Every colour scheme of the «Настройки» menu, light and dark.
        string colors = Path.Combine(folder, "colors");
        Directory.CreateDirectory(colors);
        foreach (string id in Palettes.Ids)
        {
            foreach (string theme in (string[])["light", "dark"])
            {
                Shot(colors, $"{id}-{theme}", theme, "Documents", Tab.Log, card: true, color: id);
                EditorShot(colors, $"{id}-{theme}-zadanie", theme, "Documents", Strings.PageDestinations, color: id);
            }
        }

        bool cobianWorks = CobianImportWorks(cobian);
        File.Delete(cobian);
        if (!MenuWorks() | !EditorWorks() | !NewTaskWorks() | !SelectionWorks() | !ToolbarWorks(folder)
            | !OfflineAppearanceWorks() | !UpdateChannelWorks() | !JournalTimestampsIncludeDate()
            | !MonitorIndicatorWorks() | !PathCheckCardWorks() | !TaskPreviewCheck.Run(CaptureHelper) | !IdleAfterActivity() | !ApplicationSelectionWorks(folder)
            | !BackupControlsWork() | !SchedulingWorks() | !ConnectionFormCheck.Run(CaptureHelper) | !cobianWorks)
        {
            return 1;
        }

        if (!PortableExportCheck.Run(CaptureHelper) || !TemplateAuthorCheck.Run(CaptureHelper)
            || !TemplateRecipientCheck.Run(CaptureHelper) || !RecoveryDialogCheck.Run(CaptureHelper)
            || !ApplicationWizardCheck.Run(CaptureHelper) || !StorageCheck.Run(CaptureHelper)
            || OperatingSystem.IsLinux() && (!WorkspaceAccessCheck.Run(CaptureHelper) || !ProfileCheck.Run(CaptureHelper)
                || !LinuxPickerPreservesPaths()))
        {
            return 1;
        }

        if (IconData.Missing.Count > 0)
        {
            Console.Error.WriteLine("Icons missing from IconData.g.cs (add them to tools/make-icons.py): " + string.Join(", ", IconData.Missing));
            return 1;
        }

        return 0;
    }

    private static bool JournalTimestampsIncludeDate()
    {
        var midnight = new DateTimeOffset(DateTime.Today);
        var before = midnight.AddSeconds(-1);
        var after = midnight.AddSeconds(1);
        var original = CultureInfo.CurrentCulture;
        try
        {
            foreach (string language in new[] { "ru-RU", "en-US" })
            {
                var culture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(language);
                var previous = MainViewModel.Row(new LogLine { Time = before });
                var current = MainViewModel.Row(new LogLine { Time = after });
                if (previous.Time != before.ToString("G", culture) || current.Time != after.ToString("G", culture))
                {
                    return false;
                }
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        Console.WriteLine("Journal rows retain their local dates across midnight in English and Russian.");
        return true;
    }

    private static bool IdleAfterActivity()
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        try
        {
            window.Show();
            vm.Start();
            var snapshot = DemoData.Snapshot();
            string id = snapshot.Current!.TaskId;
            vm.SelectedTask = vm.Tasks.Single(row => row.TaskId == id);
            vm.ShowCard = true;
            vm.IsProgressTab = true;
            Pump();
            bool running = vm.Progress is { Active: true, Live: true } && vm.Card is { ShowProgress: true, Live: true };

            vm.Snack("first");
            vm.Snack("second");
            bool replaced = vm.SnackVisible && vm.SnackText == "second";
            vm.DismissSnack();
            window.Hide();
            snapshot.Current = null;
            foreach (var task in snapshot.Tasks)
            {
                task.Enabled = false;
            }

            var state = snapshot.States.Single(item => item.TaskId == id);
            state.SourceVolume = new SourceVolumeInfo(null, Checking: true);
            snapshot.Version++;
            vm.Monitor.SimulateSnapshot(snapshot);
            bool measuring = vm.SelectedTask?.IsMeasuringVolume == true;
            state.SourceVolume = new SourceVolumeInfo(444416);
            snapshot.Version++;
            vm.Monitor.SimulateSnapshot(snapshot);
            window.Show();
            Pump();
            bool idle = !vm.SnackVisible && vm.Progress is { Active: false, Live: false } && vm.Card is { ShowProgress: false, Live: false }
                && vm.Tasks.All(row => !row.IsRunning && !row.IsMeasuringVolume);
            Console.WriteLine($"Hidden window: running={running}, notification replaced={replaced}, measuring={measuring}, idle on return={idle}.");
            return running && replaced && measuring && idle;
        }
        finally
        {
            Close(window);
        }
    }

    private static bool ApplicationSelectionWorks(string folder)
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        try
        {
            window.Show();
            vm.Start();
            var snapshot = DemoData.Snapshot();
            var task = snapshot.Tasks.First(t => t.Name == "Old archive");
            task.Name = "Nextcloud";
            task.Enabled = true;
            task.Sources.Clear();
            task.Destinations[0].Path = "/mnt/backup";
            task.Application = ApplicationPolicy.Reference("nextcloud", new string('A', 64), strict: false);
            snapshot.Version++;
            vm.Monitor.SimulateSnapshot(snapshot);
            Pump();
            var single = vm.Tasks.Single(t => t.TaskId == task.Id);
            var busy = vm.Tasks.Single(t => t.TaskId == snapshot.Current!.TaskId);
            vm.SelectedTask = single;
            vm.ShowCard = true;
            Pump();
            bool card = vm.Card is { } info
                && info.Rows.Any(row => row.Key == Strings.CardSources && row.Value == Strings.Format(DesktopStrings.ApplicationProfile, "nextcloud"))
                && info.Rows.Any(row => row.Value == DesktopStrings.ApplicationManual)
                && info.Rows.All(row => !row.Value.Contains(task.Application.PlanId, StringComparison.Ordinal));
            Save(window, Path.Combine(folder, "application-task.png"));

            // Only the protected row is idle, but the user's selection is still a batch.
            vm.Select([single, busy]);
            var actions = new MainActions(window, vm);
            bool skipped = actions.RunAsync().IsCompletedSuccessfully
                && vm.SnackText == Strings.Format(DesktopStrings.ApplicationSkipped, task.Name);
            vm.Select([single]);
            bool denied = actions.RunAsync().IsCompletedSuccessfully && vm.SnackText == DesktopStrings.ApplicationManual;
            Console.WriteLine($"Application tasks: profile card={card}, protected row skipped in mixed selection={skipped}, no admin={denied}.");
            return card && skipped && denied;
        }
        finally
        {
            Close(window);
        }
    }

    private static bool PathCheckCardWorks()
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        try
        {
            window.Show();
            vm.Start();
            var snapshot = DemoData.Snapshot();
            var task = snapshot.Tasks.First(t => t.Name == "Accounting");
            task.Archive.Format = ArchiveFormats.None;
            var state = snapshot.States.First(s => s.TaskId == task.Id);
            var check = new PathCheckInfo
            {
                CheckedAt = DemoData.Now, Issues = 2, Incomplete = true,
                Destinations = [new string('x', 8192), "multi\nline", "NAS A", "NAS B", "NAS C"],
                ReportPath = "path-check.txt",
            };
            state.SourceVolume = new SourceVolumeInfo(9000) { PathCheck = check };
            void Refresh()
            {
                snapshot.Version++;
                vm.Monitor.SimulateSnapshot(snapshot);
                Pump();
            }

            Refresh();
            vm.SelectedTask = vm.Tasks.First(t => t.TaskId == task.Id);
            vm.ShowCard = true;
            Pump();
            bool offersFix = vm.Card is { HasPathCheck: true, NeedsAttention: true, ShowPathSettings: true, ShowArchiveSettings: true, HasPathReport: true }
                && vm.Card.PathCheckDetails == string.Join(Environment.NewLine, DesktopStrings.PathCheckLimited, "NAS A", "NAS B");

            Click(window, DesktopStrings.PathCheckArchive);
            var editor = window.OwnedWindows.OfType<EditorWindow>().FirstOrDefault();
            bool archiveLink = editor?.Model.Page is ArchivePage && task.Archive.Format == ArchiveFormats.None;
            editor?.Close();
            Pump();

            task.Layout.ShortenIncompatiblePaths = true;
            Refresh();
            bool shortened = vm.Card is { HasPathCheck: false, NeedsAttention: false };
            check.UnresolvedIssues = 1;
            Refresh();
            bool rootConflict = vm.Card is { HasPathCheck: true, NeedsAttention: true, ShowPathSettings: false, ShowArchiveSettings: false }
                && vm.Card.PathCheckSummary == Strings.Format(DesktopStrings.PathCheckIssues, Describe.Number(1), Describe.Time(check.CheckedAt));

            task.Layout.ShortenIncompatiblePaths = false;
            task.Archive.Format = ArchiveFormats.Zip;
            check.Issues = check.UnresolvedIssues = 0;
            Refresh();
            bool archiveClean = vm.Card is { HasPathCheck: false, NeedsAttention: false };
            check.Issues = check.UnresolvedIssues = 1;
            Refresh();
            bool archiveName = vm.Card is { HasPathCheck: true, NeedsAttention: true, ShowArchiveSettings: false }
                && vm.Card.PathCheckHelp == DesktopStrings.PathCheckArchiveHelp;
            check.Issues = check.UnresolvedIssues = 0;
            check.CheckFailed = true;
            Refresh();
            bool scanFailure = vm.Card is { HasPathCheck: true, NeedsAttention: true };

            // An imported mirror may retain the optional flag; its paths must still match exactly.
            task.BackupType = BackupTypes.Mirror;
            task.Archive.Format = ArchiveFormats.None;
            task.Layout.ShortenIncompatiblePaths = true;
            check.CheckFailed = false;
            check.Issues = check.UnresolvedIssues = 1;
            Refresh();
            bool mirror = vm.Card is { HasPathCheck: true, NeedsAttention: true, ShowPathSettings: false, ShowArchiveSettings: false }
                && vm.Card.PathCheckHelp == DesktopStrings.PathCheckMirrorHelp;
            Console.WriteLine($"Path check: offers settings={offersFix}, archive link={archiveLink}, shortened={shortened}, unresolved={rootConflict}, archive clean={archiveClean}, archive conflict={archiveName}, scan failure={scanFailure}, mirror={mirror}.");
            return offersFix && archiveLink && shortened && rootConflict && archiveClean && archiveName && scanFailure && mirror;
        }
        finally
        {
            Close(window);
        }
    }

    private static bool MonitorIndicatorWorks()
    {
        var window = App.CreateMainWindow(demo: true);
        var model = window.ViewModel;
        var snapshot = DemoData.Snapshot();
        var indicator = window.FindControl<Ellipse>("ServerIndicator")!;
        window.Show();
        try
        {
            foreach (string theme in new[] { "light", "dark" })
            {
                model.SetDemoTheme(theme);
                foreach (var expected in new (string State, string Tone)[]
                {
                    (ServerLinkStates.Approved, "ok"),
                    (ServerLinkStates.Offline, "warn"),
                    (ServerLinkStates.Approved, "ok"),
                    (ServerLinkStates.Pending, ""),
                    (ServerLinkStates.Connecting, ""),
                    (ServerLinkStates.Disabled, "warn"),
                    (ServerLinkStates.Off, ""),
                })
                {
                    snapshot.Version++;
                    snapshot.Server = new ServerLinkInfo { State = expected.State, ServerHost = "monitor.example.org" };
                    model.Monitor.SimulateSnapshot(snapshot);
                    Pump();
                    if (indicator.IsVisible != (expected.Tone.Length > 0)
                        || indicator.Classes.Contains("ok") != (expected.Tone == "ok")
                        || indicator.Classes.Contains("warn") != (expected.Tone == "warn"))
                    {
                        Console.Error.WriteLine($"Monitor indicator: unexpected state for {expected.State} in {theme} mode.");
                        return false;
                    }
                }
            }

            Console.WriteLine("Monitor indicator follows connection changes in light and dark themes.");
            return true;
        }
        finally
        {
            window.Quitting = true;
            window.Close();
            model.Dispose();
        }
    }

    private static bool BackupControlsWork()
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        window.Show();
        vm.Start();
        var snapshot = DemoData.Snapshot();
        snapshot.Version += 10;
        snapshot.SevenZipPhysicalCores = 4;
        var state = snapshot.States.First(s => s.TaskId == snapshot.Tasks[0].Id);
        const long sourceVolume = 11L * 1024 * 1024 * 1024;
        state.SourceVolume = new SourceVolumeInfo(sourceVolume, Checking: true);
        vm.Monitor.SimulateSnapshot(snapshot);
        vm.SelectedTask = vm.Tasks.First(t => t.TaskId == state.TaskId);
        Pump();

        string estimate = Sizes.Format(sourceVolume);
        bool volume = vm.SelectedTask.VolumeText == estimate && vm.SelectedTask.IsMeasuringVolume
            && vm.Card?.Rows[1].Value == Strings.Format(DesktopStrings.CardSourceVolume,
                Strings.Format(DesktopStrings.SourceVolumeCheckingBytes, estimate));

        var task = new TaskDefinition { Name = "Archive check", BackupType = BackupTypes.Differential, Archive = new() { Format = ArchiveFormats.SevenZip } };
        var model = new EditorModel(vm.Monitor, task, isNew: false, demo: true);
        var archive = model.Pages.OfType<ArchivePage>().Single();
        var threads = archive.Items.OfType<ChoiceItem>().Single(field => field.Label == DesktopStrings.ArchiveThreads);
        var dictionary = archive.Items.OfType<ChoiceItem>().Single(field => field.Label == DesktopStrings.ArchiveDictionary);
        var memory = archive.Items.OfType<InfoItem>().Single(item => item.Help == DesktopStrings.ArchiveMemoryHelp);
        var schedule = model.Pages.OfType<SchedulePage>().Single().Items.OfType<InfoItem>().Single();
        string before = memory.Title;
        bool coreCount = threads.Options[0] == Strings.Format(DesktopStrings.ArchiveAutoCores, 4);
        threads.Selected = 1;
        dictionary.Selected = 1;
        bool memoryChanges = memory.Title != before && schedule.HasIcon && archive.SaveTo(task) is null
            && task.Archive.SevenZipThreads == 1 && task.Archive.SevenZipDictionaryBytes == 4 * 1024
            && task.BackupType == BackupTypes.Differential;

        var journal = window.FindControl<ListBox>("Journal")!;
        vm.IsLogTab = true;
        Pump();
        var logItems = journal.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(item => item.DataContext is LogRow && item.IsEffectivelyVisible).Take(3).ToArray();
        var points = logItems.Select(item => item.TranslatePoint(new Point(10, item.Bounds.Height / 2), window)!.Value).ToArray();
        ClickLogRow(points[0], MouseButton.Left, RawInputModifiers.None);
        ClickLogRow(points[2], MouseButton.Left, RawInputModifiers.Shift);
        ClickLogRow(points[1], MouseButton.Right, RawInputModifiers.None);
        Pump();
        bool rightClick = journal.SelectedItems?.Count == logItems.Length;
        journal.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.C, KeyModifiers = KeyModifiers.Control });
        Pump();
        var copied = window.Clipboard!.TryGetTextAsync();
        Pump();
        bool clipboard = copied.IsCompletedSuccessfully
            && copied.Result == string.Join(Environment.NewLine, logItems.Select(item => ((LogRow)item.DataContext!).CopyText()));

        Console.WriteLine($"Backup controls: volume={volume}, physical cores={coreCount}, memory changes={memoryChanges}, journal context={rightClick}, clipboard={clipboard}.");
        Close(window);
        return volume && coreCount && memoryChanges && rightClick && clipboard;

        void ClickLogRow(Point point, MouseButton button, RawInputModifiers modifiers)
        {
            window.MouseDown(point, button, modifiers);
            window.MouseUp(point, button, modifiers);
            Pump();
        }
    }

    private static bool SchedulingWorks()
    {
        using var monitor = new ServiceMonitor();
        var task = new TaskDefinition { Name = "From Monitor", Priority = -750 };
        task.Schedule = new ScheduleOptions { Type = ScheduleTypes.Interval, IntervalMinutes = 90, DaysOfWeek = [] };
        var model = new EditorModel(monitor, task, isNew: false, demo: true);
        var schedule = model.Pages.OfType<SchedulePage>().Single();
        var weekdays = schedule.Items.OfType<ChipsItem>().Single(item => item.Chips.Count == 7);
        bool unchanged = weekdays.IsVisible && weekdays.Chips.All(day => day.On)
            && schedule.SaveTo(task) is null && task.Schedule.DaysOfWeek.Count == 0
            && model.Pages.OfType<AdvancedPage>().Single().SaveTo(task) is null && task.Priority == -750;
        foreach (var day in weekdays.Chips)
        {
            day.On = false;
        }

        bool checkedDays = schedule.SaveTo(task) == Strings.ErrorNoWeekdays;
        weekdays.Chips[5].On = true;
        checkedDays &= schedule.SaveTo(task) is null && task.Schedule.DaysOfWeek.SequenceEqual([6]);
        Console.WriteLine($"Schedule: priority and empty filter preserved={unchanged}, interval weekdays={checkedDays}.");
        return unchanged && checkedDays && RetentionCheck.Run(monitor) && SourceFiltersCheck.Run(monitor);
    }

    private static bool UpdateChannelWorks()
    {
        using var model = new MainViewModel(new ServiceMonitor(), demo: true);
        var state = new AgentSnapshot { Version = 1 };
        state.ProgramUpdate = new ProgramUpdateInfo
        {
            Available = true, Latest = "1.2.3", Channel = Core.Updates.ProgramReleases.PreviewChannel, Prerelease = true,
        };
        model.Monitor.SimulateSnapshot(state);
        var settings = new SettingsDialog(model.Monitor, model.Ui);
        var choice = settings.Items.OfType<ChoiceItem>().Single(item => item.Label == DesktopStrings.LinuxUpdateChannel);
        bool preview = choice.IsVisible && choice.Selected == 1 && model.UpdateVisible
            && model.UpdateText.Contains(DesktopStrings.LinuxUpdatePreview, StringComparison.Ordinal);
        model.Monitor.SimulateSnapshot(new AgentSnapshot { Version = 2, ProgramUpdate = new ProgramUpdateInfo { ManagedBySite = true } });
        bool managed = !choice.IsVisible && !choice.IsEnabled && !model.UpdateVisible;
        settings.Close();
        Console.WriteLine($"Update channel: Preview labelled={preview}, Monitor-managed={managed}.");
        return preview && managed;
    }

    private static bool OfflineAppearanceWorks()
    {
        var original = UiState.Load();
        var window = App.CreateMainWindow(demo: false);
        window.Show();
        try
        {
            var model = window.ViewModel;
            var dialog = new SettingsDialog(model.Monitor, model.Ui);
            var closed = dialog.ShowAsync(window, model.Monitor);
            Pump();
            var language = dialog.Items.OfType<ChoiceItem>().Single(item => item.Label == DesktopStrings.InterfaceLanguage);
            language.Selected = 1;
            dialog.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            if (!closed.IsCompletedSuccessfully || !closed.Result || !dialog.LanguageChanged || UiState.Load().InterfaceLanguage != "en")
            {
                return false;
            }

            bool closedOld = false;
            window.Closed += (_, _) => closedOld = true;
            InterfaceLanguage.Apply(model.Ui.InterfaceLanguage);
            model.RefreshLanguage();
            var replacement = new MainWindow(model);
            replacement.Show();
            window.CloseForLanguageChange();
            Pump();
            var button = replacement.FindControl<ToolButton>("SettingsButton")!;
            bool restored = button.Label == "Settings" && model.CanOpenSettings && closedOld;
            replacement.Quitting = true;
            replacement.Close();
            Console.WriteLine($"Language: saves while offline and reopens the window in English with the same session: {restored}.");
            return restored;
        }
        finally
        {
            if (window.IsVisible)
            {
                window.Quitting = true;
                window.Close();
            }

            window.ViewModel.Dispose();
            original.Save();
            InterfaceLanguage.Apply(original.InterfaceLanguage);
        }
    }

    private enum Tab
    {
        Log,
        History,
        Progress,
    }

    private static void Shot(string folder, string name, string theme, string task, Tab tab, bool card, bool note = false, string color = Palettes.Default)
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        vm.SetDemoTheme(theme);
        vm.ColorChoice = color;
        window.Show();
        vm.Start();
        Pump();

        vm.SelectedTask = vm.Tasks.First(t => t.Name == task);
        vm.IsLogTab = tab == Tab.Log;
        vm.IsHistoryTab = tab == Tab.History;
        vm.IsProgressTab = tab == Tab.Progress;
        vm.ShowCard = card;
        if (note)
        {
            vm.Snack(Strings.ToolAdminsOnly);
        }

        Pump();

        string path = Path.Combine(folder, name + ".png");
        Save(window, path);
        Console.WriteLine(path);
        Close(window);
    }

    private static void EditorShot(string folder, string name, string theme, string task, string page, double height = 0, string color = Palettes.Default, double width = 0)
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        vm.SetDemoTheme(theme);
        vm.ColorChoice = color;
        window.Show();
        vm.Start();
        Pump();
        vm.SelectedTask = vm.Tasks.First(t => t.Name == task);
        var model = new EditorModel(vm.Monitor, vm.SelectedDefinition!, isNew: false, demo: true);
        model.Open(page);
        var editor = new EditorWindow(model);
        if (height > 0)
        {
            editor.Height = height;
        }

        if (width > 0)
        {
            editor.MinWidth = Math.Min(editor.MinWidth, width);
            editor.Width = width;
        }

        editor.Show(window);
        Pump();

        string path = Path.Combine(folder, name + ".png");
        Save(editor, path);
        Console.WriteLine(path);
        editor.Close();
        Close(window);
    }

    /// <summary>A task of the made-up ones, as the window shows it.</summary>
    private static Custos.Core.Model.TaskDefinition Task(string name) => DemoData.Snapshot().Tasks.First(t => t.Name == name);

    /// <summary>A database server as found by «Проверить подключение».</summary>
    private static DbServerDialog DbServer(EditorContext context)
    {
        var dialog = new DbServerDialog(context, new Custos.Core.Model.TaskDatabaseServer
        {
            Engine = Custos.Core.Model.DbEngines.MariaDb,
            BinDir = @"C:\Program Files\MariaDB 11.4\bin",
            Host = "127.0.0.1",
        }, isNew: true);
        dialog.ShowTest(new Custos.Core.Ipc.DbTestResult
        {
            Ok = true,
            Version = "11.4.5-MariaDB",
            Databases = ["crm", "shop", "wiki"],
            DataDir = @"C:\Program Files\MariaDB 11.4\data",
        });
        return dialog;
    }

    /// <summary>A window opened from the main window with the made-up tasks.</summary>
    private static void WindowShot(string folder, string name, string theme, Func<MainViewModel, Window> make, double height = 0)
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        vm.SetDemoTheme(theme);
        window.Show();
        vm.Start();
        Pump();
        vm.SelectedTask = vm.Tasks.First(t => t.Name == "Documents");
        Pump();
        var dialog = make(vm);
        if (height > 0)
        {
            dialog.SizeToContent = SizeToContent.Manual;
            dialog.Height = height;
        }

        dialog.Show(window);
        Pump();
        string path = Path.Combine(folder, name + ".png");
        Save(dialog, path);
        Console.WriteLine(path);
        if (dialog is RestoreDialog restore)
        {
            CheckRestoreStop(restore);
            CheckRestoreTarget(restore);
            CheckIncompleteRestore(restore);
        }

        dialog.Close();
        Close(window);
    }

    private static void CheckRestoreTarget(RestoreDialog dialog)
    {
        var local = new RestoreSetInfo { Location = "local", Header = new() { SetName = "Local" } };
        dialog.ShowSets(new()
        {
            Sets =
            [
                local,
                new() { Location = "ssh", Header = new() { SetName = "SSH", SourceKind = SourceKinds.Ssh } },
                new() { Location = "snapshot", Header = new() { SetName = "Snapshot", Remote = new() { SnapshotMount = "/srv" } } },
            ],
        });
        var original = dialog.Items.OfType<RadioItem>().Single(item => item.Title == Strings.RestoreToOriginal);
        var folder = dialog.Items.OfType<RadioItem>().Single(item => item.Title == Strings.RestoreToFolder);
        var target = (TextItem)dialog.Items[dialog.Items.IndexOf(folder) + 1];
        var start = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault);
        bool RemoteNote() => dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Text == Strings.RestoreRemoteNote);
        foreach (var item in dialog.SetItems.Skip(1))
        {
            dialog.SetItems[0].On = true;
            original.On = true;
            if (!original.IsEnabled || !original.On || target.IsEnabled || RemoteNote())
            {
                throw new InvalidOperationException("The local set must allow restore to the original places.");
            }

            item.On = true;
            if (original.IsEnabled || original.On || !folder.On || !target.IsEnabled || !RemoteNote())
            {
                throw new InvalidOperationException("SSH and snapshot sets must require a separate folder.");
            }
        }

        target.Text = "relative";
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        if (target.Error != Strings.RestoreChooseTarget || dialog.OwnedWindows.Count != 0)
        {
            throw new InvalidOperationException("A relative target cannot reach restore confirmation.");
        }

        dialog.SetItems[0].On = true;
        original.On = true;
        local.Header.Remote = new() { SnapshotMethod = "lvm" };
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        if (original.IsEnabled || !folder.On || dialog.OwnedWindows.Count != 0)
        {
            throw new InvalidOperationException("Restore must recheck the selected set at start.");
        }

        dialog.Items.OfType<TextItem>().Single(item => item.Secret).Text = "changed";
        if (dialog.SetItems.Count != 0 || start.IsEnabled || RemoteNote())
        {
            throw new InvalidOperationException("Changing the password must invalidate restore selection.");
        }
    }

    private static void CheckIncompleteRestore(RestoreDialog dialog)
    {
        dialog.ShowSets(new()
        {
            Sets =
            [
                new() { Location = "partial", Header = new() { SetName = "Partial", Databases = [new() { Name = "shop", Ok = false }] } },
                new() { Location = "older", Header = new() { SetName = "Older" } },
            ],
        });
        dialog.Items.OfType<RadioItem>().Single(item => item.Title == Strings.RestoreToOriginal).On = true;
        Pump();
        if (!dialog.SetItems[0].Title.StartsWith(Core.Messages.RestoreSetIncompleteLabel, StringComparison.Ordinal)
            || dialog.SetItems[1].Title.Contains(Core.Messages.RestoreSetIncompleteLabel, StringComparison.Ordinal)
            || dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Text == Strings.RestoreDumpsNote))
        {
            throw new InvalidOperationException("Only the incomplete set should be marked. A failed dump without a file cannot be offered.");
        }

        var start = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault);
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        var question = dialog.OwnedWindows.Single();
        var cancel = question.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault);
        if (!Equals(cancel.Content, Strings.ButtonCancel)
            || !question.GetVisualDescendants().OfType<TextBlock>().Any(label =>
                label.Text?.Contains(Core.Messages.RestoreSetIncomplete, StringComparison.Ordinal) == true
                && label.Text.Contains("Partial", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Restoring a known incomplete set must warn and default to cancelling.");
        }

        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        if (dialog.OwnedWindows.Count != 0 || !start.IsEnabled || dialog.StopRequest is not null)
        {
            throw new InvalidOperationException("Cancelling recovery must leave the original choice editable.");
        }

        dialog.SetItems[1].On = true;
        dialog.ShowStatusAsync(new() { Result = new() { Status = RunStatuses.Success, FilesSkipped = 2 } }).GetAwaiter().GetResult();
        string counts = Strings.Format(Strings.RestoreResultText, Words.Status(RunStatuses.Success), "0", "2", "0");
        if (!dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && !item.IsError && !item.IsCaution
            && item.Text.Contains(counts, StringComparison.Ordinal)
            && item.Text.Contains(Core.Messages.RestoreSkippedCheck, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("A successful restore that skipped every file must show the counts and the check for existing files.");
        }

        dialog.ShowStatusAsync(new() { Result = new() { Status = RunStatuses.Warning, SourceIncomplete = true, FilesRestored = 1, Warnings = 1 } }).GetAwaiter().GetResult();
        if (!dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.IsCaution
            && item.Text.Contains(Core.Messages.RestoreSetIncomplete, StringComparison.Ordinal)
            && !item.Text.Contains(Core.Messages.RestoreSkippedCheck, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The final warning must come from the restored set, even after a selection change.");
        }
    }

    private static void CheckRestoreStop(RestoreDialog dialog)
    {
        var stop = dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, Strings.ToolStop));
        Check(new() { Running = true }, null);
        Check(new() { Running = true, JobId = "active" }, "active");
        Check(new() { Running = true, JobId = "other" }, null);
        Check(new() { Running = true, JobId = "later" }, "later");
        Check(new() { JobId = "later" }, null);

        void Check(RestoreStatusResult status, string? id)
        {
            dialog.ShowStatusAsync(status).GetAwaiter().GetResult();
            Pump();
            if (dialog.StopRequest?.JobId != id || stop.IsEffectivelyVisible != (id is not null))
            {
                throw new InvalidOperationException("The Stop button must target only the visible running restore.");
            }
        }
    }

    /// <summary>«Восстановить» with three sets found in the folder of «Documents».</summary>
    private static RestoreDialog Restore(MainViewModel vm)
    {
        var dialog = new RestoreDialog(vm.Monitor, vm.SelectedTask?.TaskId);
        var result = new Custos.Core.Ipc.RestoreListResult();
        var when = DemoData.Now.AddHours(-2);
        foreach (var (type, files, bytes) in new[] { ("incremental", 214L, 48_300_000L), ("differential", 1_380L, 512_000_000L), ("full", 18_412L, 9_640_000_000L) })
        {
            result.Sets.Add(new Custos.Core.Ipc.RestoreSetInfo
            {
                Location = @"E:\Backup\Documents\" + when.ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture),
                Where = @"E:\Backup\Documents",
                Header = new Custos.Core.Backup.SetManifestHeader
                {
                    SetName = when.ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture),
                    TaskName = "Documents",
                    BackupType = type,
                    StartedAt = when,
                    SetFileCount = files,
                    SetBytes = bytes,
                },
            });
            when = when.AddDays(-1);
        }

        dialog.ShowSets(result);
        return dialog;
    }

    /// <summary>The log of the last run of «Desktop».</summary>
    private static RunLogWindow RunLog(MainViewModel vm)
    {
        string id = vm.Tasks.First(t => t.Name == "Desktop").TaskId;
        var run = DemoData.Snapshot().States.First(s => s.TaskId == id).LastRun!;
        var log = new RunLogWindow(null, run);
        var lines = DemoData.Log().Where(l => l.TaskId == id).ToList();
        log.ShowResult(new Custos.Core.Ipc.RunLogResult
        {
            Found = true,
            Path = @"C:\ProgramData\Custos\logs\runs\2026-11\" + run.RunId + ".log",
            Lines = lines,
            Total = lines.Count,
            Matched = lines.Count,
            RetentionDays = 365,
        });
        return log;
    }

    /// <summary>A Cobian Backup 11 list with two tasks, one of them run as an account of the network.</summary>
    private static string CobianListFile()
    {
        static string Bits(double value) => Convert.ToString(BitConverter.DoubleToInt64Bits(value), 2).PadLeft(64, '0');
        string evening = Bits(45292 + (21.5 / 24));
        string path = Path.Combine(Path.GetTempPath(), "custos-shots-" + Guid.NewGuid().ToString("N") + ".lst");
        File.WriteAllText(path, $$"""
            {11//
            Name=Documents
            Id={00000000-1111-2222-3333-444444444444}
            Enabled=true
            Include subdirectories=true
            Create separated backups=true
            Use VSC=true
            Backup type=1
            Destination="1,\\server\backup\docs"
            Destination="1,\serverackup\docs"
            Schedule type=1
            Date/Time={{evening}}
            Full copies=4
            Impersonate=true
            Run as User name=backup-user
            Run as Domain=EXAMPLE
            //11}
            {11//
            Name=Photos
            Enabled=false
            Backup type=2
            Source=1,D:\Photos
            Destination=1,F:\Copies
            Schedule type=2
            Day of the week=1,5
            Date/Time={{evening}}
            //11}
            """, System.Text.Encoding.UTF8);
        return path;
    }

    private static CobianImportDialog CobianImport(MainViewModel vm, string list)
    {
        var dialog = new CobianImportDialog(vm.Monitor);
        dialog.ReadFile(list);
        return dialog;
    }

    /// <summary>
    /// The Cobian import lists both tasks ticked and asks for the password of the account once; without the task
    /// that uses the account it is not asked for.
    /// </summary>
    private static bool CobianImportWorks(string list)
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        window.Show();
        vm.Start();
        Pump();
        var dialog = CobianImport(vm, list);
        dialog.Show(window);
        Pump();
        var problems = new List<string>();
        if (dialog.TaskItems.Count != 2 || dialog.TaskItems.Any(t => !t.On))
        {
            problems.Add($"{dialog.TaskItems.Count} tasks read, not 2 ticked");
        }

        if (dialog.AccountCount != 1)
        {
            problems.Add($"{dialog.AccountCount} accounts asked for, not 1");
        }

        string remark = CobianImportDialog.Remark(new Custos.Core.Cobian.ImportWarning(Custos.Core.Cobian.ImportWarningCodes.RunAsAccount, @"EXAMPLE\backup-user"));
        if (dialog.TaskItems.Count > 0 && dialog.TaskItems[0].Description?.Contains(remark, StringComparison.Ordinal) != true)
        {
            problems.Add("the remark of the account is not under the task: " + dialog.TaskItems[0].Description);
        }

        if (dialog.TaskItems.Count > 0)
        {
            dialog.TaskItems[0].On = false;
            Pump();
            if (dialog.AccountCount != 0)
            {
                problems.Add("the account is still asked for without its task");
            }

            dialog.TaskItems[0].On = true;
            Pump();
            if (dialog.AccountCount != 1)
            {
                problems.Add("the account is not asked for again");
            }
        }

        dialog.Close();
        Close(window);
        Console.WriteLine(problems.Count == 0 ? "Cobian import: OK" : "Cobian import: " + string.Join("; ", problems));
        return problems.Count == 0;
    }

    /// <summary>A window of the editor over the editor of «Documents».</summary>
    private static void DialogShot(string folder, string name, string theme, Func<EditorContext, FormDialog> make, double height = 0)
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        vm.SetDemoTheme(theme);
        window.Show();
        vm.Start();
        Pump();
        vm.SelectedTask = vm.Tasks.First(t => t.Name == "Documents");
        var model = new EditorModel(vm.Monitor, vm.SelectedDefinition!, isNew: false, demo: true);
        var editor = new EditorWindow(model);
        editor.Show(window);
        Pump();
        var dialog = make(model.Context);
        if (height > 0)
        {
            dialog.SizeToContent = SizeToContent.Manual;
            dialog.Height = height;
        }

        dialog.Show(editor);
        Pump();
        string path = Path.Combine(folder, name + ".png");
        Save(dialog, path);
        Console.WriteLine(path);
        dialog.Close();
        editor.Close();
        Close(window);
    }

    /// <summary>
    /// «Изменить» opens the editor with the 9 pages; «Добавить назначение» opens its window; an empty name keeps the
    /// editor open with the reason under the page; «Сохранить» with a new name closes it and the task list shows the
    /// new name (made-up tasks: the window keeps the change itself).
    /// </summary>
    private static bool EditorWorks()
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        window.Show();
        vm.Start();
        Pump();
        vm.SelectedTask = vm.Tasks.First(t => t.Name == "Documents");
        Pump();
        var edit = window.GetVisualDescendants().OfType<ToolButton>().First(b => b.IconKind == "edit");
        edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        if (window.OwnedWindows.OfType<EditorWindow>().FirstOrDefault() is not { } editor)
        {
            Console.WriteLine("Editor: «Изменить» did not open it.");
            Close(window);
            return false;
        }

        bool rightTask = editor.Model.Title.Contains("Documents", StringComparison.Ordinal) && editor.Model.Pages.Count == 9;
        editor.Model.Open(Strings.PageDestinations);
        Pump();
        Click(editor, Strings.DestinationAddTitle);
        var opened = editor.OwnedWindows.OfType<DestinationDialog>().FirstOrDefault();
        bool dialog = opened is not null;
        opened?.Close();
        Pump();

        editor.Model.Open(Strings.PageBasic);
        Pump();
        var name = editor.GetVisualDescendants().OfType<TextBox>().First(t => t.Text == "Documents");
        name.Text = string.Empty;
        Click(editor, DesktopStrings.Save);
        bool refused = editor.IsVisible && editor.Model.HasProblem;
        name.Text = "Documents 2";
        Click(editor, DesktopStrings.Save);
        Pump();
        bool closed = !editor.IsVisible && window.OwnedWindows.Count == 0;
        bool renamed = vm.Tasks.Any(t => t.Name == "Documents 2");
        if (!OperatingSystem.IsWindows() && editor.Model.Problem?.Contains(@"\\nas", StringComparison.Ordinal) == true)
        {
            // The made-up tasks have Windows paths, which are not full paths elsewhere: the check stops at them.
            closed = renamed = true;
            editor.Close();
        }

        bool ok = rightTask && dialog && refused && closed && renamed;
        Console.WriteLine(ok ? "Editor: opens with the task and its 9 pages, opens the window of a destination, refuses an empty name, saves a new one."
            : $"Editor: task={rightTask}, destination window={dialog}, empty name refused={refused}, closed={closed}, renamed={renamed}, problem={editor.Model.Problem}.");
        Close(window);
        return ok;
    }

    /// <summary>
    /// A new task: a local folder as the source and a local folder as the destination, each added with «ОК» of its
    /// window, which closes it and puts the folder on the page.
    /// </summary>
    private static bool NewTaskWorks()
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        window.Show();
        vm.Start();
        Pump();
        var model = new EditorModel(vm.Monitor, EditorModel.NewTask(vm.Monitor.Snapshot), isNew: true, demo: true);
        var editor = new EditorWindow(model);
        editor.Show(window);
        Pump();
        string folder = Path.Combine(Path.GetTempPath(), "custos-shots-folder");
        Directory.CreateDirectory(folder);

        model.Open(Strings.PageSources);
        Pump();
        Click(editor, Strings.SourceAddTitle);
        bool source = AddWithOk<SourceDialog>(editor, folder, out string sourceNote);
        var folders = new[] { Path.Combine(folder, "2024"), Path.Combine(folder, "2025") };
        var files = new[] { Path.Combine(folder, "July; notes.txt"), Path.Combine(folder, "August.txt") };
        bool severalFolders = AddPickedSources(editor, Strings.SourceFolder, folders);
        bool severalFiles = AddPickedSources(editor, Strings.SourceFile, files);

        model.Open(Strings.PageDestinations);
        Pump();
        Click(editor, Strings.DestinationAddTitle);
        bool destination = AddWithOk<DestinationDialog>(editor, folder + "-copies", out string destinationNote);

        var shorten = model.Page.Items.OfType<SwitchItem>().Single(item => item.Title == DesktopStrings.ShortenPaths);
        bool optIn = shorten.IsVisible && !shorten.On;
        shorten.On = true;
        var task = model.Collect();
        bool full = task?.BackupType == BackupTypes.Full;
        bool complete = task is not null && task.Sources.Select(s => s.Path).SequenceEqual(new[] { folder }.Concat(folders).Concat(files))
            && task.Sources.Select(s => s.Id).Distinct().Count() == 5 && task.Sources[0].Recursive
            && task.Sources.Skip(1).Take(2).All(s => s.Kind == SourceKinds.Folder && !s.Recursive)
            && task.Sources.Skip(3).All(s => s.Kind == SourceKinds.File && s.Recursive);
        bool ok = source && severalFolders && severalFiles && destination && full && optIn && task!.Layout.ShortenIncompatiblePaths && complete;
        Console.WriteLine(ok ? "New task: single source, folder and file multi-selection, cancellation and individual source IDs checked."
            : $"New task: source={sourceNote}, multi-folder={severalFolders}, multi-file={severalFiles}, saved={complete}, destination={destinationNote}, full={full}.");
        editor.Close();
        Close(window);
        return ok;
    }

    private static bool AddPickedSources(EditorWindow editor, string kind, string[] paths)
    {
        Click(editor, Strings.SourceAddTitle);
        if (editor.OwnedWindows.OfType<SourceDialog>().FirstOrDefault() is not { } dialog)
        {
            return false;
        }

        dialog.Items.OfType<RowItem>().SelectMany(r => r.Items).OfType<RadioItem>().Single(r => r.Title == kind).On = true;
        dialog.Items.OfType<CheckItem>().Single().On = false;
        dialog.SetPickedPaths(paths);
        dialog.SetPickedPaths([]); // cancelling a second picker must keep the original selection
        Pump();
        var field = dialog.Items.OfType<TextItem>().Single();
        bool preview = field.Multiline && field.Text == string.Join(Environment.NewLine, paths);
        Click(dialog, Strings.ButtonOk);
        Pump();
        return preview && !dialog.IsVisible;
    }

    private static bool LinuxPickerPreservesPaths()
    {
        Custos.Core.CustosEdition.UseLinux();
        using var monitor = new ServiceMonitor();
        var owner = new Window();
        owner.Show();
        var dialog = new SourceDialog(new EditorContext(monitor), new TaskSource { Kind = SourceKinds.File }, allowMultiple: true);
        string[] paths = ["/srv/photos/two\nlines.txt", @"/srv/photos/literal\name with a trailing space "];
        var opened = dialog.ShowAsync(owner);
        dialog.SetPickedPaths(paths);
        Pump();
        Click(dialog, Strings.ButtonOk);
        Pump();
        bool ok = opened.IsCompletedSuccessfully && opened.Result && dialog.Sources.Select(source => source.Path).SequenceEqual(paths);
        foreach (var source in dialog.Sources)
        {
            var edit = new SourceDialog(new EditorContext(monitor), source);
            var edited = edit.ShowAsync(owner);
            Pump();
            Click(edit, Strings.ButtonOk);
            Pump();
            ok &= edited.IsCompletedSuccessfully && edited.Result && edit.Sources.Single().Path == source.Path;
        }
        Console.WriteLine($"Linux source picker preserves literal names: {ok}.");
        dialog.Close();
        owner.Close();
        return ok && RetentionCheck.Run(monitor) && SourceFiltersCheck.Run(monitor);
    }

    /// <summary>Types the path into the first field of the open window of <typeparamref name="T"/>, presses «ОК» and
    /// looks for the path on the page under it.</summary>
    private static bool AddWithOk<T>(EditorWindow editor, string path, out string note)
        where T : Window
    {
        if (editor.OwnedWindows.OfType<T>().FirstOrDefault() is not { } dialog)
        {
            note = "the window did not open";
            return false;
        }

        var field = dialog.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible && t.IsEnabled);
        field.Text = path;
        Pump();
        Click(dialog, Strings.ButtonOk);
        Pump();
        if (dialog.IsVisible)
        {
            string shown = string.Join(" | ", dialog.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Foreground is ISolidColorBrush { Color.R: > 150, Color.G: < 120 }).Select(t => t.Text));
            note = $"still open after «ОК» ({shown})";
            dialog.Close();
            Pump();
            return false;
        }

        bool listed = editor.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(path, StringComparison.Ordinal) == true);
        note = listed ? "ok" : "closed, but the folder is not on the page";
        return listed;
    }

    /// <summary>Presses the button with this text in a window.</summary>
    private static void Click(Window window, string text)
    {
        var button = window.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text));
        if (button.Command is { } command)
        {
            command.Execute(button.CommandParameter);
        }
        else
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        Pump();
    }

    /// <summary>A click on an item of the «Настройки» menu does what it says and closes the menu.</summary>
    private static bool MenuWorks()
    {
        var window = App.CreateMainWindow(demo: true);
        window.Show();
        window.ViewModel.Start();
        Pump();
        var settings = window.GetVisualDescendants().OfType<ToolButton>().First(b => b.IconKind == "settings");
        var flyout = (Flyout)settings.Flyout!;
        flyout.ShowAt(settings);
        Pump();
        var dark = window.FindControl<StackPanel>("ThemeMenu")!.Children.OfType<RadioButton>().ElementAt(2);
        dark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        bool ok = !flyout.IsOpen && window.ViewModel.ThemeNow == "dark" && window.ActualThemeVariant == ThemeVariant.Dark;
        Console.WriteLine(ok ? "Menu: the item works and the menu closes." : $"Menu: open={flyout.IsOpen}, theme={window.ViewModel.ThemeNow}, variant={window.ActualThemeVariant}.");

        // A colour of the menu puts its scheme in place at once.
        flyout.ShowAt(settings);
        Pump();
        var sepia = window.FindControl<StackPanel>("ColorMenu")!.Children.OfType<RadioButton>().ElementAt(Palettes.Ids.ToList().IndexOf("sepia"));
        sepia.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        var primary = window.FindResource(ThemeVariant.Dark, "Primary") as ISolidColorBrush;
        bool painted = !flyout.IsOpen && window.ViewModel.ColorChoice == "sepia" && primary?.Color == Palettes.Sample("sepia", dark: true).Primary;
        Console.WriteLine(painted ? "Menu: a colour puts its scheme in place." : $"Menu: colour={window.ViewModel.ColorChoice}, primary={primary?.Color}, open={flyout.IsOpen}.");
        ok &= painted;
        Close(window);
        return ok;
    }

    /// <summary>
    /// Several tasks selected with Ctrl: one task to edit is no longer there, the switch says «Включить» while one of
    /// them is off, and the selection stays when the list is sorted anew.
    /// </summary>
    private static bool SelectionWorks()
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        window.Show();
        vm.Start();
        Pump();
        var list = window.FindControl<ListBox>("TaskList")!;
        vm.SelectedTask = vm.Tasks.First(t => t.Name == "Accounting");
        Pump();
        bool one = vm.Selection.Count == 1 && list.SelectedItems?.Count == 1 && vm.CanEditOne && vm.ToggleText == Strings.ToolDisable;
        list.Selection.Select(vm.Tasks.IndexOf(vm.Tasks.First(t => t.Name == "Old archive")));
        Pump();
        bool two = vm.Selection.Count == 2 && !vm.CanEditOne && vm.CanToggle && vm.CanDelete && vm.ToggleText == Strings.ToolEnable;
        vm.SortBy(3);
        Pump();
        bool kept = vm.Selection.Count == 2 && list.SelectedItems?.Count == 2;
        // A click without Ctrl selects that task alone again.
        list.SelectedIndex = vm.Tasks.IndexOf(vm.Tasks.First(t => t.Name == "Accounting"));
        Pump();
        bool alone = vm.Selection.Count == 1 && list.SelectedItems?.Count == 1 && vm.SelectedTask?.Name == "Accounting" && vm.CanEditOne;
        // «Выделить всё» of the menu of a right click.
        var flyout = (Flyout)list.ContextFlyout!;
        flyout.ShowAt(list);
        Pump();
        var all = ((Panel)flyout.Content!).Children.OfType<Button>().First(b => b.Tag is "all");
        all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        bool menu = !flyout.IsOpen && vm.Selection.Count == vm.Tasks.Count && !vm.CanEditOne;
        bool ok = one && two && kept && alone && menu;
        Console.WriteLine(ok ? "Selection: several tasks with Ctrl, «Изменить» for one only, «Включить» while one is off, kept when sorted, a click selects one again, «Выделить всё» in the menu of a right click."
            : $"Selection: one={one}, two={two}, kept after sorting={kept}, one again after a click={alone}, select all in the menu={menu}.");
        Close(window);
        return ok;
    }

    /// <summary>Window actions remain reachable as its client area shrinks and grows again.</summary>
    private static bool ToolbarWorks(string folder)
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        vm.ColorChoice = Palettes.Default;
        window.Show();
        vm.Start();
        window.WindowState = WindowState.Normal;
        window.Width = 1180;
        Pump();
        var settings = window.FindControl<Button>("SettingsButton")!;
        bool Inside() => settings.TranslatePoint(new Point(settings.Bounds.Width, 0), window) is { } p && p.X <= window.Bounds.Width + 0.5;
        bool Shown(string name) => window.FindControl<Control>(name)!.IsVisible;
        bool Wide() => Shown("TestButton") && !Shown("CompactTestItem") && Shown("CloneButton") && Shown("RestoreButton") && !Shown("MoreButton") && Inside();
        bool full = Wide();
        window.Width = 900;
        Pump();
        bool narrow = !Shown("TestButton") && Shown("CompactTestItem") && !Shown("CloneButton") && !Shown("RestoreButton") && Shown("MoreButton") && Inside();
        Save(window, Path.Combine(folder, "13-uzkiy-ekran-svetloe.png"));
        window.Width = 420;
        Pump();
        bool compact = !Shown("StopButton") && Shown("CompactRunItems") && Shown("CompactTaskItems") && Inside();
        window.Width = 1180;
        Pump();
        bool restored = Wide();
        Close(window);
        Console.WriteLine($"Toolbar layouts: wide={full}, narrow={narrow}, compact={compact}, wide again={restored}.");
        return full && narrow && compact && restored;
    }

    /// <summary>The window closes for real (the program quits) and its connection goes with it.</summary>
    private static void Close(MainWindow window)
    {
        window.Quitting = true;
        window.Close();
        window.ViewModel.Dispose();
        Pump();
    }

    internal static void Pump()
    {
        for (int i = 0; i < 6; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static void Save(Window window, string path)
    {
        var size = new PixelSize((int)Math.Round(window.Bounds.Width * Scale), (int)Math.Round(window.Bounds.Height * Scale));
        using var bitmap = new RenderTargetBitmap(size, new Vector(96 * Scale, 96 * Scale));
        bitmap.Render(window);
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
    }
}
