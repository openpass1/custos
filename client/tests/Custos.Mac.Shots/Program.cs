using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Gui;
using Custos.Mac.Gui;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace Custos.Mac.Shots;

/// <summary>
/// Pictures of every window of CUSTOS for macOS with the made-up tasks, in Russian, at twice the size (as on a Retina
/// screen). The time and the light on the progress bar are fixed, so the pictures are the same on every run. Any
/// exception while a window opens fails the run: that is the test of the windows on a machine without a screen.
/// </summary>
internal static partial class Program
{
    private const double Scale = 2;
    private static readonly List<string> Failures = [];
    private static string _folder = string.Empty;

    public static int Main(string[] args)
    {
        _folder = Path.GetFullPath(args.Length > 0 ? args[0] : "shots");
        Directory.CreateDirectory(_folder);
        var ui = Directory.CreateTempSubdirectory("custos-mac-shots-");
        UiState.Folder = ui.FullName;

        var russian = CultureInfo.GetCultureInfo("ru-RU");
        CultureInfo.DefaultThreadCurrentCulture = russian;
        CultureInfo.DefaultThreadCurrentUICulture = russian;
        CultureInfo.CurrentCulture = russian;
        CultureInfo.CurrentUICulture = russian;
        ProgressLine.FixedPhase = 0.55;
        ProgressModel.FixedNow = DemoData.Now.AddMinutes(4).AddSeconds(31);

        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .With(new FontManagerOptions { DefaultFamilyName = Fonts.Roboto })
            .SetupWithoutStarting();

        Console.WriteLine($"Icons: {IconData.CheckAll()} parse.");

        if (Environment.GetEnvironmentVariable("CUSTOS_SHOTS_ONLY") == "restore")
        {
            Step("restore", Restore);
            return Finish(ui);
        }

        Step("Helper 2.0", () =>
        {
            using var monitor = new ServiceMonitor();
            if (!SnapshotFormCheck.Run(monitor, Save))
            {
                throw new InvalidOperationException("Helper 2.0 form check failed");
            }
        });
        Step("main window, light", () => MainShot("01-glavnoe-okno-svetloe", "light", "Photos", Tab.Log, card: true));
        Step("main window, dark", () => MainShot("02-glavnoe-okno-tyomnoe", "dark", "Desktop", Tab.Progress, card: true));
        Step("menu bar and idle timers", IdleAfterActivity);
        Step("history without the card", () => MainShot("03-istoriya-bez-kartochki", "light", "Accounting", Tab.History, card: false));
        Step("colour schemes", Colors);
        Step("task editor", Editor);
        Step("database sources and accounts", Databases);
        Step("interval weekdays and queue priority", Scheduling);
        Step("mirror and retention limits", Retention);
        Step("path check, settings and live history", PathCheckAndHistory);
        Step("multiple file and folder sources", MultipleSources);
        Step("destinations", Destinations);
        Step("settings", Settings);
        Step("restore", Restore);
        Step("run log", RunLog);
        Step("menu bar", MenuBar);
        Step("buttons", Buttons);
        Step("settings menu", SettingsMenu);
        Step("compact toolbar and empty selection", CompactToolbar);
        Step("interface language", InterfaceLanguage);
        return Finish(ui);
    }

    private static int Finish(DirectoryInfo ui)
    {
        if (IconData.Missing.Count > 0)
        {
            Failures.Add("icons missing from IconData.g.cs (add them to tools/make-symbols.py): " + string.Join(", ", IconData.Missing));
        }

        foreach (string failure in Failures)
        {
            Console.Error.WriteLine("FAILED: " + failure);
        }

        Console.WriteLine(Failures.Count == 0 ? "All windows opened." : $"{Failures.Count} failed.");
        ui.Delete(recursive: true);
        return Failures.Count == 0 ? 0 : 1;
    }

    private enum Tab
    {
        Log,
        History,
        Progress,
    }

    private static void Step(string name, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Failures.Add($"{name}: {ex}");
        }
    }

    private static MainWindow Open(string theme = "light")
    {
        var window = App.CreateMainWindow(demo: true);
        window.ViewModel.ThemeChoice = theme;
        window.Show();
        window.ViewModel.Start();
        Pump();
        return window;
    }

    private static void Close(MainWindow window)
    {
        window.Quitting = true;
        window.Close();
        Pump();
    }

    private static void MainShot(string name, string theme, string task, Tab tab, bool card)
    {
        var window = Open(theme);
        var vm = window.ViewModel;
        vm.SelectedTask = vm.Tasks.First(t => t.Name == task);
        vm.IsLogTab = tab == Tab.Log;
        vm.IsHistoryTab = tab == Tab.History;
        vm.IsProgressTab = tab == Tab.Progress;
        vm.ShowCard = card;
        Pump();
        Save(window, name);
        Close(window);
    }

    private static void IdleAfterActivity()
    {
        var window = App.CreateMainWindow(demo: true);
        var vm = window.ViewModel;
        try
        {
            vm.Start();
            var snapshot = vm.Monitor.Snapshot!;
            var current = snapshot.Current!;
            var state = snapshot.States.Single(s => s.TaskId == current.TaskId);
            vm.SelectedTask = vm.Tasks.Single(row => row.TaskId == current.TaskId);
            vm.IsLogTab = false;
            vm.IsProgressTab = true;
            Check("started in the menu bar", visible: false, active: true);
            window.Show();
            Check("shown", visible: true, active: true);

            vm.Snack("first");
            vm.Snack("replacement");
            Pump();
            if (!vm.SnackVisible || vm.SnackText != "replacement")
            {
                throw new InvalidOperationException("Replacing a notification lost the new message.");
            }
            var dismiss = window.GetVisualDescendants().OfType<Button>().Single(button =>
                button.IsEffectivelyVisible && button.Content as string == Strings.ButtonOk);
            dismiss.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check("dismissed", visible: true, active: true);

            // Run the real six-second timer. Stop waiting on the UI notification, with a bound for regressions.
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                vm.Snack("expires");
                vm.PropertyChanged += OnDismissed;
                try
                {
                    Dispatcher.UIThread.MainLoop(timeout.Token);
                }
                finally
                {
                    vm.PropertyChanged -= OnDismissed;
                }
                Check("expired", visible: true, active: true);

                void OnDismissed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
                {
                    if (e.PropertyName == nameof(vm.SnackVisible) && !vm.SnackVisible)
                    {
                        timeout.Cancel();
                    }
                }
            }

            vm.Snack("closing");
            window.Close(); // The close button hides the window but keeps the service monitor.
            vm.Snack("late response");
            vm.Monitor.SimulateProgress(new RunProgressEvent
            {
                RunId = current.RunId, TaskId = current.TaskId, Progress = new BackupProgress { BytesDone = 3, BytesTotal = 4 },
            });
            Check("hidden during a run", visible: false, active: true);
            if (vm.Progress.Percent != 75 || vm.Card?.Percent != 75)
            {
                throw new InvalidOperationException("The hidden window lost a progress update.");
            }
            window.Show();
            Check("reopened during a run", visible: true, active: true);
            SetRunning(false);
            Check("completed", visible: true, active: false);
            SetRunning(true);
            Check("next run", visible: true, active: true);
            window.Hide();
            SetRunning(false);
            window.Show();
            Check("completed in the menu bar", visible: true, active: false);
            Console.WriteLine("Checked notification expiry, dismissal and progress while hidden and after reopening.");

            void SetRunning(bool running)
            {
                state.Running = running;
                snapshot.Current = running ? current : null;
                snapshot.Version++;
                vm.Monitor.SimulateSnapshot(snapshot);
            }

            void Check(string phase, bool visible, bool active)
            {
                Pump();
                bool live = visible && active;
                if (window.IsVisible != visible || vm.SnackVisible || vm.Progress.Active != active || vm.Progress.Live != live
                    || vm.Card is not { } card || card.ShowProgress != active || card.Live != live)
                {
                    throw new InvalidOperationException($"Unexpected progress or notification state when {phase}.");
                }
                var bars = window.GetVisualDescendants().OfType<ProgressLine>().Where(bar => bar.IsEffectivelyVisible);
                if (bars.Count(bar => bar.Live) != (live ? 2 : 0))
                {
                    throw new InvalidOperationException($"Incorrect animation state of the card or progress tab when {phase}.");
                }
            }
        }
        finally
        {
            Close(window);
            vm.Dispose();
        }
    }

    /// <summary>The main window in every colour scheme of the settings, light and dark (04-cvet-…).</summary>
    private static void Colors()
    {
        try
        {
            foreach (string id in Palettes.Ids)
            {
                Palettes.Apply(Application.Current!, id);
                MainShot($"04-cvet-{id}-svetlyj", "light", "Photos", Tab.Log, card: true);
                MainShot($"04-cvet-{id}-tyomnyj", "dark", "Photos", Tab.Log, card: true);
            }
        }
        finally
        {
            Palettes.Apply(Application.Current!, Palettes.Default);
        }
    }

    /// <summary>Every page of the editor of a task with three destinations.</summary>
    private static void Editor()
    {
        var main = Open();
        var task = main.ViewModel.Monitor.Snapshot!.Tasks.First(t => t.Name == "Documents").Clone();
        task.DbServers.Add(new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = "/Users/Shared/office.sqlite" });
        var editor = new TaskEditorWindow(main.ViewModel.Monitor, task, isNew: false);
        editor.Show(main);
        Pump();
        var nav = Nav(editor);
        int count = nav.ItemCount;
        if (count != 9)
        {
            Failures.Add($"task editor: {count} pages instead of 9");
        }

        for (int i = 0; i < count; i++)
        {
            nav.SelectedIndex = i;
            Pump();
            Save(editor, $"10-redaktor-{i + 1}");
        }

        editor.Close();
        Close(main);
    }

    private static void Scheduling()
    {
        var main = Open();
        try
        {
            var task = new TaskDefinition { Name = "From Monitor", Priority = 750 };
            task.Schedule = new ScheduleOptions { Type = ScheduleTypes.Interval, IntervalMinutes = 90, DaysOfWeek = [] };
            var context = new EditorContext(main, main.ViewModel.Monitor, task);
            var page = new SchedulePage(context);
            var weekdays = page.View.GetLogicalDescendants().OfType<WrapPanel>().Single();
            var days = weekdays.Children.OfType<CheckBox>().ToList();
            page.Save(task);
            if (weekdays.Parent is not Grid { IsVisible: true } || days.Count != 7 || !days.All(Ui.Read)
                || page.Check() is not null || task.Schedule.DaysOfWeek.Count != 0)
            {
                Failures.Add("interval: an empty stored filter must show all seven days and survive an unchanged save");
            }

            foreach (var day in days)
            {
                day.IsChecked = false;
            }

            if (page.Check() != Strings.ErrorNoWeekdays)
            {
                Failures.Add("interval: explicitly clearing all days must not schedule runs every day");
            }

            days[5].IsChecked = true;
            page.Save(task);
            var advanced = new AdvancedPage(context);
            var priority = advanced.View.GetLogicalDescendants().OfType<NumericUpDown>().Single(box => box.Minimum < 0);
            if (page.Check() is not null || !task.Schedule.DaysOfWeek.SequenceEqual([6]) || priority.Value != 750)
            {
                Failures.Add("interval: Saturday selection or queue priority from Monitor was lost");
            }

            priority.Value = -750;
            advanced.Save(task);
            if (task.Priority != -750)
            {
                Failures.Add("queue priority did not change");
            }
        }
        finally
        {
            Close(main);
        }
    }

    private static void Retention()
    {
        var main = Open();
        try
        {
            foreach (int safeDays in new[] { 0, 100_000, 110_000 })
            {
                int count = safeDays > 100_000 ? 11_000 : 10_000;
                string mode = safeDays == 0 ? RetentionModes.Gfs : RetentionModes.Age;
                int age = safeDays == 0 ? 0 : count * 10;
                var task = new TaskDefinition
                {
                    Name = "From Monitor",
                    BackupType = BackupTypes.Mirror,
                    MirrorMode = MirrorModes.Safe,
                    Retention = new RetentionOptions
                    {
                        SafeMirrorDays = safeDays,
                        Mode = mode,
                        KeepFull = count,
                        MaxAgeDays = age,
                        Gfs = new GfsOptions { Daily = count, Weekly = count - 1, Monthly = count - 2 },
                    },
                };
                var context = new EditorContext(main, main.ViewModel.Monitor, task);
                new BasicPage(context).Save(task);
                new RetentionPage(context).Save(task);
                var saved = task.Retention;
                if (saved.SafeMirrorDays != safeDays || saved.KeepFull != count || saved.MaxAgeDays != age
                    || saved.Mode != mode || saved.Gfs.Daily != count || saved.Gfs.Weekly != count - 1 || saved.Gfs.Monthly != count - 2)
                {
                    Failures.Add($"retention: changed on save with safe mirror days = {safeDays}");
                }
            }
        }
        finally
        {
            Close(main);
        }
    }

    private static void PathCheckAndHistory()
    {
        var main = Open();
        try
        {
            var vm = main.ViewModel;
            var snapshot = vm.Monitor.Snapshot!;
            var task = snapshot.Tasks.First(t => t.Name == "Accounting");
            task.Archive.Format = ArchiveFormats.None;
            var state = snapshot.States.First(s => s.TaskId == task.Id);
            var check = new PathCheckInfo { CheckedAt = DemoData.Now, Issues = 2, Incomplete = true, Destinations = [new string('x', 8192), "NAS"] };
            state.SourceVolume = new SourceVolumeInfo(9000) { PathCheck = check };
            void Refresh()
            {
                snapshot.Version++;
                vm.Monitor.SimulateSnapshot(snapshot);
                Pump();
            }

            vm.SelectedTask = vm.Tasks.First(t => t.TaskId == task.Id);
            Refresh();
            if (vm.Card is not { HasPathCheck: true, ShowPathSettings: true, ShowArchiveSettings: true }
                || vm.Card.PathCheckDetails != MacStrings.PathCheckLimited + Environment.NewLine + "NAS")
            {
                Failures.Add("path check: incompatible names should offer both fixes and keep long diagnostics in the journal");
            }

            Click(main, MacStrings.PathCheckArchive);
            var editor = main.OwnedWindows.OfType<TaskEditorWindow>().Single();
            if (!editor.GetVisualDescendants().OfType<RadioButton>().Any(r => r.IsEffectivelyVisible && r.IsChecked == true)
                || task.Archive.Format != ArchiveFormats.None)
            {
                Failures.Add("path check: archive link did not open compression without applying changes");
            }

            editor.Close();
            Pump();

            Click(main, MacStrings.PathCheckFix);
            editor = main.OwnedWindows.OfType<TaskEditorWindow>().Single();
            var toggle = editor.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content is TextBlock { Text: var label } && label == MacStrings.ShortenPaths);
            if (!toggle.IsEffectivelyVisible || toggle.IsChecked == true)
            {
                Failures.Add("path check: shortening should be offered unchecked for direct folder copies");
            }

            var nav = Nav(editor);
            nav.SelectedIndex = 5;
            Pump();
            editor.GetVisualDescendants().OfType<RadioButton>().Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == Strings.ArchiveZip)).IsChecked = true;
            nav.SelectedIndex = 3;
            Pump();
            if (toggle.IsEffectivelyVisible)
            {
                Failures.Add("path check: shortening was offered after selecting archive compression");
            }

            editor.Close();
            Pump();
            task.Layout.ShortenIncompatiblePaths = true;
            Refresh();
            if (vm.Card is not { HasPathCheck: false })
            {
                Failures.Add("path check: resolved shortening still displays a warning");
            }

            check.UnresolvedIssues = 1;
            Refresh();
            if (vm.Card is not { HasPathCheck: true, NeedsAttention: true, ShowArchiveSettings: false })
            {
                Failures.Add("path check: remaining unshortenable name missing");
            }

            task.Archive.Format = ArchiveFormats.Zip;
            check.Issues = check.UnresolvedIssues = 0;
            Refresh();
            if (vm.Card is not { HasPathCheck: false })
            {
                Failures.Add("path check: archive handling source names should dismiss the warning");
            }

            check.CheckFailed = true;
            Refresh();
            if (vm.Card is not { HasPathCheck: true, NeedsAttention: true })
            {
                Failures.Add("path check: a failed archive destination probe disappeared");
            }

            vm.IsHistoryTab = true;
            Pump();
            var initial = vm.History[0];
            Refresh();
            if (!ReferenceEquals(initial, vm.History[0]))
            {
                Failures.Add("history: an unchanged run triggered a reload");
            }

            state.LastRun!.Status = RunStatuses.Warning;
            Refresh();
            if (ReferenceEquals(initial, vm.History[0]))
            {
                Failures.Add("history: changed result for the same run ID did not refresh the visible tab");
            }

            vm.ShowSelectedJournal();
            if (!vm.IsLogTab || vm.IsHistoryTab || !vm.LogSelectedOnly)
            {
                Failures.Add("path check: selected task's journal was not shown");
            }
        }
        finally
        {
            Close(main);
        }
    }

    private static void MultipleSources()
    {
        var main = Open();
        try
        {
            var task = new TaskDefinition();
            task.Filters.Include = ["sales;final*.csv", "a,b*.txt"];
            task.Filters.Exclude = ["*.bak,copy"];
            task.Filters.ExcludeDirs = ["/Users/Shared/private;archive", "temp,old"];
            var page = new SourcesPage(new EditorContext(main, main.ViewModel.Monitor, task));
            page.AddSources(["/Users/test/Documents/", "/"], SourceKinds.Folder);
            const string special = "/Users/test/line\nbreak ";
            page.AddSources(["/Users/test/one", special], SourceKinds.File);
            page.AddSources([], SourceKinds.File);
            page.Save(task);
            if (task.Filters.Include is not ["sales;final*.csv", "a,b*.txt"] || task.Filters.Exclude is not ["*.bak,copy"]
                || task.Filters.ExcludeDirs is not ["/Users/Shared/private;archive", "temp,old"])
            {
                Failures.Add("editing sources split an imported filename or folder mask");
            }
            var boxes = page.View.GetLogicalDescendants().OfType<TextBox>().ToList();
            boxes.Single(box => !box.AcceptsReturn && box.Text == "*.bak,copy").Text = "report,old*.csv; *.tmp";
            boxes.Single(box => box.AcceptsReturn && box.Text == "sales;final*.csv\na,b*.txt").Text += "\n*.txt";
            boxes.Single(box => box.AcceptsReturn && box.Text == "/Users/Shared/private;archive\ntemp,old").Text += "\nMore";
            page.Save(task);
            if (task.Filters.Exclude is not ["report,old*.csv", "*.tmp"] || task.Filters.Include is not ["sales;final*.csv", "a,b*.txt", "*.txt"]
                || task.Filters.ExcludeDirs is not ["/Users/Shared/private;archive", "temp,old", "More"])
            {
                Failures.Add("editing file filters should use the advertised semicolon and preserve commas");
            }
            if (!task.Sources.Select(s => s.Path).SequenceEqual(["/Users/test/Documents", "/", "/Users/test/one", special])
                || task.Sources.Select(s => s.Id).Distinct().Count() != 4
                || task.Sources.Any(s => s.Recursive != (s.Kind == SourceKinds.Folder)))
            {
                Failures.Add("source pickers: multiple paths, unique IDs, root, recursion or cancellation");
            }

            var editor = new TaskEditorWindow(main.ViewModel.Monitor, task, isNew: false, Strings.PageSources);
            editor.Show(main);
            Pump();
            editor.GetVisualDescendants().OfType<ListBox>().Single(l => l.ItemCount == 4).SelectedIndex = 3;
            Click(editor, Strings.ButtonEdit);
            var prompt = editor.OwnedWindows.Single();
            var box = prompt.GetVisualDescendants().OfType<TextBox>().Single();
            if (!box.AcceptsReturn || box.Text != special)
            {
                Failures.Add("source editor: original path with a newline and trailing space was changed on open");
            }

            Click(prompt, Strings.ButtonOk);
            if (task.Sources[3].Path != special)
            {
                Failures.Add("source editor: accepting an unchanged path altered the filename");
            }

            editor.Close();
        }
        finally
        {
            Close(main);
        }
    }

    /// <summary>The destination dialog for a network folder, an SFTP server and S3.</summary>
    private static void Destinations()
    {
        var main = Open();
        var task = main.ViewModel.Monitor.Snapshot!.Tasks.First(t => t.Name == "Documents").Clone();
        var context = new EditorContext(main, main.ViewModel.Monitor, task);
        var cases = new (string Name, TaskDestination Destination)[]
        {
            ("20-naznachenie-smb", task.Destinations.First(d => d.Kind == DestinationKinds.Unc)),
            ("21-naznachenie-sftp", task.Destinations.First(d => d.Kind == DestinationKinds.Sftp)),
            ("22-naznachenie-disk", task.Destinations.First(d => d.Kind == DestinationKinds.Usb)),
            ("23-naznachenie-s3", new TaskDestination { Kind = DestinationKinds.S3, Endpoint = "https://s3.example.org", Bucket = "office-backup", Region = "eu-central-1", ObjectLockDays = 30 }),
            ("24-naznachenie-webdav", new TaskDestination { Kind = DestinationKinds.WebDav, Host = "https://cloud.example.org/remote.php/dav/files/backup", Path = "office" }),
        };
        foreach (var (name, destination) in cases)
        {
            var shown = DestinationDialog.Show(context, destination);
            Pump();
            if (shown.IsFaulted)
            {
                throw shown.Exception!;
            }

            var dialog = main.OwnedWindows[^1];
            Save(dialog, name);
            dialog.Close();
            Pump();
        }

        Close(main);
    }

    private static void Settings()
    {
        var main = Open();
        var settings = new SettingsWindow(main.ViewModel.Monitor);
        settings.Show(main);
        Pump();
        var nav = Nav(settings);
        for (int i = 0; i < nav.ItemCount; i++)
        {
            nav.SelectedIndex = i;
            Pump();
            Save(settings, $"30-nastrojki-{i + 1}");
        }

        settings.Close();
        Close(main);
    }

    private static void Restore()
    {
        var main = Open();
        var restore = new RestoreWindow(main.ViewModel.Monitor, main.ViewModel.Monitor.Snapshot!.Tasks[0].Id);
        restore.Show(main);
        Pump();
        Save(restore, "40-vosstanovlenie");
        foreach (var radio in restore.GetVisualDescendants().OfType<RadioButton>().Where(b => b.IsChecked == true))
        {
            var ring = radio.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "ring");
            var dot = radio.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "dot");
            if (!dot.IsVisible || ring.Bounds.Center != dot.Bounds.Center)
            {
                Failures.Add("restore: selected radio indicator is off-centre");
            }
        }

        var stop = restore.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Strings.ToolStop));
        var start = restore.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Strings.RestoreStart));
        CheckRestoreDumps(restore, start);
        CheckStop(null);
        restore.ShowStatus(new RestoreStatusResult { Running = true });
        CheckStop(null);
        restore.ShowStatus(new RestoreStatusResult { Running = true, JobId = "active" });
        CheckStop("active");
        restore.ShowStatus(new RestoreStatusResult
        {
            Running = true, JobId = "active", SetName = "Документы",
            Progress = new RestoreProgress { FilesDone = 2, FilesTotal = 5, BytesDone = 8192 },
        });
        CheckStop("active");
        Save(restore, "40-vosstanovlenie-stop");
        restore.ShowStatus(new RestoreStatusResult { Running = true, JobId = "next" });
        CheckStop(null);
        restore.ShowStatus(new RestoreStatusResult { Running = true, JobId = "next" });
        CheckStop("next");
        restore.ShowStatus(new RestoreStatusResult { JobId = "next", Result = new RestoreResult { Status = RunStatuses.Aborted } });
        CheckStop(null);
        CheckRestoreTarget(restore, start);
        restore.Close();
        Close(main);

        void CheckStop(string? id)
        {
            Pump();
            if (restore.StopRequest?.JobId != id || stop.IsEffectivelyVisible != (id is not null)
                || (id is not null && (!stop.IsEnabled || start.IsEnabled)))
            {
                Failures.Add("restore: the Stop button must target only the visible running job");
            }
        }
    }

    private static void CheckRestoreTarget(RestoreWindow restore, Button start)
    {
        var local = new RestoreSetInfo { Location = "local", Header = new() { TaskName = "Local" } };
        restore.ShowSets(new()
        {
            Sets =
            [
                local,
                new() { Location = "ssh", Header = new() { TaskName = "SSH", SourceKind = SourceKinds.Ssh } },
                new() { Location = "snapshot", Header = new() { TaskName = "Snapshot", SetName = "VPS", Remote = new() { SnapshotMount = "/srv" } } },
            ],
        });
        Pump();
        RadioButton Radio(string title) => restore.GetVisualDescendants().OfType<RadioButton>()
            .Single(button => button.Content is TextBlock label && label.Text == title);
        var original = Radio(Strings.RestoreToOriginal);
        var folder = Radio(Strings.RestoreToFolder);
        var target = restore.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "/Users/Shared/Restored");
        var sets = restore.GetVisualDescendants().OfType<ListBox>().Single();
        var note = restore.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == Strings.RestoreRemoteNote);
        for (int i = 1; i < 3; i++)
        {
            sets.SelectedIndex = 0;
            original.IsChecked = true;
            Pump();
            if (!original.IsEnabled || original.IsChecked != true || target.IsEffectivelyEnabled || note.IsVisible)
            {
                Failures.Add("restore: the local set should allow restore to the original places");
            }

            sets.SelectedIndex = i;
            Pump();
            if (original.IsEnabled || original.IsChecked == true || folder.IsChecked != true || !target.IsEffectivelyEnabled
                || !note.IsEffectivelyVisible || !start.IsEnabled)
            {
                Failures.Add("restore: SSH and snapshot sets must require a separate folder");
            }
        }

        target.Text = "relative";
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        if (restore.OwnedWindows.Count != 0 || !restore.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == Strings.RestoreChooseTarget))
        {
            Failures.Add("restore: a relative target cannot reach confirmation");
        }

        const string destination = "/Users/Shared/VPS";
        target.Text = destination;
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        var question = restore.OwnedWindows.Single();
        if (!question.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == Strings.Format(Strings.RestoreConfirmFolder, "VPS", destination)))
        {
            Failures.Add("restore: confirmation must identify the snapshot and destination folder");
        }
        question.Close(false);
        Pump();

        sets.SelectedIndex = 0;
        original.IsChecked = true;
        local.Header.Remote = new() { SnapshotMethod = "lvm" };
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        if (original.IsEnabled || folder.IsChecked != true || restore.OwnedWindows.Count != 0)
        {
            Failures.Add("restore: the selected set must be checked again at start");
        }

        restore.GetVisualDescendants().OfType<TextBox>().Single(box => box.PasswordChar != '\0').Text = "changed";
        Pump();
        if (sets.ItemCount != 0 || start.IsEnabled || note.IsVisible || !original.IsEnabled)
        {
            Failures.Add("restore: changing the password must invalidate restore selection");
        }
    }

    /// <summary>The run log window: without a service it says so in its note instead of failing.</summary>
    private static void RunLog()
    {
        var main = Open();
        var shown = RunLogWindow.ShowAsync(main, main.ViewModel.Monitor, "run-1", "Documents", DemoData.Now);
        Pump();
        if (shown.IsFaulted)
        {
            throw shown.Exception!;
        }

        var log = main.OwnedWindows[^1];
        Save(log, "41-zhurnal-zapuska");
        log.Close();
        Close(main);
    }

    /// <summary>The state of the icon in the menu bar for the made-up tasks: a run is in progress.</summary>
    private static void MenuBar()
    {
        var main = Open();
        var (state, text) = App.Describe(main.ViewModel.Monitor);
        Console.WriteLine($"Menu bar: {state}, «{text}».");
        if (state != App.MenuBarState.Down)
        {
            // The demo has no service connection: the icon must say so, as the tray of Windows does.
            Failures.Add($"menu bar: {state} without a service connection");
        }

        Close(main);
    }

    /// <summary>
    /// The buttons made in code handle their click in their own first handler; the async work added after it with
    /// OnClick must still run. Then the real case: a new local folder typed into the destination dialog, «ОК» closes
    /// it and gives the destination back.
    /// </summary>
    private static void Buttons()
    {
        bool ran = false;
        var probe = Ui.Filled("probe", () => { });
        probe.OnClick(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        probe.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!ran)
        {
            Failures.Add("buttons: the work added with OnClick did not run");
        }

        var main = Open();
        var task = main.ViewModel.Monitor.Snapshot!.Tasks.First(t => t.Name == "Documents").Clone();
        var context = new EditorContext(main, main.ViewModel.Monitor, task);
        string folder = Path.Combine(Path.GetTempPath(), "custos-shots-copies\nwith a quote\" ");
        var shown = DestinationDialog.Show(context, new TaskDestination { Kind = DestinationKinds.Local });
        Pump();
        var dialog = main.OwnedWindows[^1];
        var field = dialog.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible && t.IsEnabled);
        field.Text = folder;
        Pump();
        Click(dialog, Strings.ButtonOk);
        if (!shown.IsCompleted)
        {
            Failures.Add("buttons: «ОК» of the destination dialog did nothing");
            dialog.Close();
            Pump();
        }
        else if (shown.Result?.Path != folder)
        {
            Failures.Add($"buttons: the destination dialog gave back «{shown.Result?.Path}» instead of «{folder}»");
        }
        else
        {
            Console.WriteLine("Buttons: «ОК» of the destination dialog adds a local folder.");
        }

        Close(main);
    }

    /// <summary>
    /// The «Настройки» menu of the toolbar, as in the new window of Windows: three themes and the five colours with a
    /// check on the one in use; a colour picked there is the colour of the window and is remembered.
    /// </summary>
    private static void SettingsMenu()
    {
        var main = Open();
        var button = main.GetVisualDescendants().OfType<ToolButton>().First(b => b.Name == "SettingsButton");
        button.Flyout!.ShowAt(button);
        Pump();
        var themes = main.FindControl<StackPanel>("ThemeMenu")!.Children.OfType<RadioButton>().ToList();
        var colors = main.FindControl<StackPanel>("ColorMenu")!.Children.OfType<RadioButton>().ToList();
        if (themes.Count != 3 || colors.Count != 5 || themes.Count(t => t.IsChecked == true) != 1 || colors.Count(c => c.IsChecked == true) != 1)
        {
            Failures.Add($"settings menu: {themes.Count} themes, {colors.Count} colours, checks wrong");
        }

        string before = Palettes.Current;
        try
        {
            var blue = colors.First(c => c.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == Palettes.Title("blue")));
            blue.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            Pump();
            if (Palettes.Current != "blue")
            {
                Failures.Add($"settings menu: «{Palettes.Title("blue")}» was clicked, the colour is {Palettes.Current}");
            }
            else
            {
                Console.WriteLine("Settings menu: three themes, five colours, a colour picked there is used.");
            }
        }
        finally
        {
            Palettes.Choose(before);
            button.Flyout.Hide();
            Close(main);
        }
    }

    private static void CompactToolbar()
    {
        var main = Open();
        main.Width = 640;
        main.ViewModel.SelectedTask = null;
        Pump();
        var settings = main.FindControl<ToolButton>("SettingsButton")!;
        var toolbar = main.FindControl<StackPanel>("ToolbarStart")!;
        var left = settings.TranslatePoint(default, main) ?? throw new InvalidOperationException("Settings is outside the window.");
        if (left.X + settings.Bounds.Width > main.ClientSize.Width || !settings.IsEffectivelyVisible)
        {
            Failures.Add("compact toolbar: Settings is clipped");
        }

        var edit = toolbar.Children.OfType<ToolButton>().Single(b => b.Label == Strings.ToolEdit);
        if (edit.IsEnabled || main.ViewModel.CanRun || main.ViewModel.CanStop || main.ViewModel.CanPause)
        {
            Failures.Add("empty selection: task actions are enabled");
        }

        Close(main);
    }

    private static void InterfaceLanguage()
    {
        var main = Open();
        var vm = main.ViewModel;
        var settings = new SettingsWindow(vm.Monitor);
        settings.Width = 680;
        settings.Show(main);
        Pump();
        var choice = settings.GetVisualDescendants().OfType<ComboBox>().Single(c =>
            c.Tag is List<string> keys && keys.SequenceEqual(["auto", "en", "ru"]));
        var left = choice.TranslatePoint(default, settings) ?? throw new InvalidOperationException("Language choice is outside the window.");
        if (left.X + choice.Bounds.Width > settings.ClientSize.Width - 16)
        {
            Failures.Add("compact settings: the interface language choice is clipped");
        }

        Ui.Select(choice, "en");
        Click(settings, MacStrings.Save);
        if (!settings.InterfaceLanguageChanged || UiState.Load().InterfaceLanguage != "en")
        {
            Failures.Add("interface language: preference was not saved");
        }

        App.ApplyLanguage(UiState.Load().InterfaceLanguage);
        vm.RefreshLanguage();
        var translated = new MainWindow(vm);
        translated.Show();
        Pump();
        if (translated.FindControl<ToolButton>("SettingsButton")!.Label != "Settings" || vm.Log.Count == 0)
        {
            Failures.Add("interface language: text or existing journal missing after refresh");
        }

        translated.Quitting = true;
        translated.Close();
        Close(main);
        var state = UiState.Load();
        state.InterfaceLanguage = null;
        state.Save();
        App.ApplyLanguage(null);
    }

    /// <summary>Presses the button with this text in a window.</summary>
    private static void Click(Window window, string text)
    {
        var button = window.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static ListBox Nav(Window window) =>
        window.GetVisualDescendants().OfType<ListBox>().First(l => l.Theme == Ui.Theme("NavList"));

    internal static void Pump()
    {
        for (int i = 0; i < 6; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static void Save(Window window, string name)
    {
        string path = Path.Combine(_folder, name + ".png");
        var size = new PixelSize((int)Math.Round(window.Bounds.Width * Scale), (int)Math.Round(window.Bounds.Height * Scale));
        using var bitmap = new RenderTargetBitmap(size, new Vector(96 * Scale, 96 * Scale));
        bitmap.Render(window);
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
        Console.WriteLine(path);
    }
}
