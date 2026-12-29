using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>
/// The buttons of the main window against the real CUSTOS service (the Windows job of .github/workflows/desktop.yml
/// starts CustosService.exe first): a task is cloned, switched on and off alone and together with another, run,
/// paused, resumed and stopped, then both are deleted through the question; the theme of the menu is saved in the
/// settings of the service. Each step presses the button itself, so the bindings that enable it are checked as well.
/// </summary>
internal static class ServiceCheck
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    public static int Run(string folder, Action<Window, string> save)
    {
        string work = Path.Combine(Path.GetTempPath(), "custos-desktop-check");
        string source = Path.Combine(work, "source");
        string destination = Path.Combine(work, "destination");
        if (Directory.Exists(work))
        {
            Directory.Delete(work, recursive: true);
        }

        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(source, "note.txt"), "CUSTOS");

        var window = App.CreateMainWindow(demo: false);
        var vm = window.ViewModel;
        window.Show();
        vm.Start();
        var failures = new List<string>();

        void Step(string name, bool ok)
        {
            Console.WriteLine((ok ? "OK    " : "FAILED ") + name);
            if (!ok)
            {
                failures.Add(name);
            }
        }

        try
        {
            if (!WaitFor(() => vm.IsConnected, TimeSpan.FromSeconds(90)))
            {
                Console.WriteLine($"No connection to the service: {vm.Monitor.Status.State} {vm.Monitor.Status.Problem}");
                return 1;
            }

            Step("connected as an administrator", vm.CanEdit && vm.CanRestore);

            foreach (string channel in new[] { Core.Updates.ProgramReleases.PreviewChannel, Core.Updates.ProgramReleases.StableChannel })
            {
                var settings = new SettingsDialog(vm.Monitor, vm.Ui);
                var closed = settings.ShowAsync(window, vm.Monitor);
                var choice = settings.Items.OfType<ChoiceItem>().Single(item => item.Label == DesktopStrings.LinuxUpdateChannel);
                Step($"standalone service offers {channel}", choice.IsVisible && choice.IsEnabled);
                choice.Selected = channel == Core.Updates.ProgramReleases.PreviewChannel ? 1 : 0;
                settings.GetLogicalDescendants().OfType<Button>().Single(button => button.IsDefault)
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Step($"saving {channel} changes the service channel", Await(closed)
                    && WaitFor(() => vm.Monitor.Snapshot?.ProgramUpdate.Channel == channel));
            }

            // Seed the task through the pipe before exercising the window and editor.
            // A copy to a local folder takes no time and has no speed limit, so the run is made long by the commands
            // before it: 15 pings of two seconds each, about half a minute, long enough to pause and stop it. The
            // service waits between them while paused and ends the one running when stopped.
            string ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
            var task = new TaskDefinition
            {
                Name = "Desktop check",
                BackupType = BackupTypes.Full,
                Schedule = new ScheduleOptions { Type = ScheduleTypes.Manual },
                Vss = new VssOptions { Enabled = false },
                Sources = [new TaskSource { Kind = SourceKinds.Folder, Path = source }],
                Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = destination }],
                Events = new TaskEvents
                {
                    Pre = [.. Enumerable.Range(0, 15).Select(_ => new TaskEvent { Kind = TaskEventKinds.Run, Command = ping, Args = "-n 3 127.0.0.1", TimeoutS = 60 })],
                },
            };
            var saved = Await(vm.Monitor.RequestAsync(PipeProtocol.Methods.TaskSave, new TaskSaveRequest { Task = task },
                IpcJsonContext.Default.TaskSaveRequest, IpcJsonContext.Default.TaskSaveResult)).Task;
            Step("the task is in the list", WaitFor(() => Row(vm, saved.Id) is not null));
            long firstSize = new FileInfo(Path.Combine(source, "note.txt")).Length;
            Step("the service measures a new task before its first backup", WaitFor(() => Row(vm, saved.Id)?.SourceVolume is
                { Checking: false, Bytes: var size } && size == firstSize));
            var list = window.FindControl<ListBox>("TaskList")!;
            Click(list, vm, saved.Id);

            Step("the saved task has a path check in its card", WaitFor(() => vm.Card?.PathCheck?.CheckedAt is not null));
            var previousCheck = vm.Card?.PathCheck?.CheckedAt;
            Press(window, "TestButton");
            Step("«Тест» refreshes the report without running a backup", WaitFor(() => vm.Card?.PathCheck is { Issues: 0, Incomplete: false } check
                && check.CheckedAt > previousCheck && vm.Monitor.Snapshot?.Current is null
                && vm.Monitor.Snapshot?.States.First(s => s.TaskId == saved.Id).LastRun is null));

            vm.ShowCard = true;
            Step("the saved test offers the selected file on the administrator's card", WaitFor(() =>
                vm.Card is { HasPreview: true, PathCheck.Preview.SelectedFiles: 1 }
                && window.FindControl<Button>("TaskPreviewButton")!.IsEffectivelyVisible));
            Press(window, "TaskPreviewButton");
            Step("the local preview displays the service's sample file", WaitFor(() =>
                window.OwnedWindows.OfType<TaskPreviewDialog>().Any(dialog => dialog.GetLogicalDescendants().OfType<SelectableTextBlock>()
                    .Any(text => text.Text?.Contains("note.txt", StringComparison.Ordinal) == true))));
            window.OwnedWindows.OfType<TaskPreviewDialog>().FirstOrDefault()?.Close();
            Pump();

            // «Клонировать»: a copy, switched off, selected.
            Press(window, "CloneButton");
            string cloneName = Strings.Format(Strings.CloneName, saved.Name);
            Step("«Клонировать» makes a copy that is off and selected", WaitFor(() =>
                vm.Tasks.Count == 2 && vm.SelectedTask?.Name == cloneName && vm.SelectedDefinition is { Enabled: false }));
            string cloneId = vm.SelectedTask!.TaskId;

            // «Включить» for the copy alone.
            Step("the switch says «Включить» for a task that is off", vm.ToggleText == Strings.ToolEnable);
            Press(window, "ToggleButton");
            Step("«Включить» switches the copy on", WaitFor(() => Definition(vm, cloneId)?.Enabled == true));

            // Both selected with Ctrl: «Отключить» switches both off with one request.
            list.Selection.Select(vm.Tasks.IndexOf(Row(vm, saved.Id)!));
            Pump();
            Step("two tasks selected, «Изменить» is off", vm.Selection.Count == 2 && !window.FindControl<Button>("EditButton")!.IsEnabled);
            Step("the switch says «Отключить» when all selected are on", vm.ToggleText == Strings.ToolDisable);
            Press(window, "ToggleButton");
            Step("«Отключить» switches both off", WaitFor(() => Definition(vm, saved.Id)?.Enabled == false && Definition(vm, cloneId)?.Enabled == false));

            // The task alone again (a click without Ctrl), on, and run: only it, the copy stays as it is.
            Click(list, vm, saved.Id);
            Step("a click selects the task alone", vm.Selection.Count == 1 && vm.SelectedTask?.TaskId == saved.Id);
            Press(window, "ToggleButton");
            Step("the task is on again", WaitFor(() => Definition(vm, saved.Id)?.Enabled == true));
            Press(window, "RunButton");
            Step("«Запустить» starts the run of the task alone", WaitFor(() => vm.Monitor.Snapshot?.Current?.TaskId == saved.Id && vm.CanPause)
                && vm.Monitor.Snapshot?.Queue.Count is null or 0);

            Press(window, "PauseButton");
            Step("«Пауза» pauses it and the button says «Продолжить»", WaitFor(() => vm.IsPaused && vm.PauseText == DesktopStrings.Resume));
            vm.IsProgressTab = true;
            Pump();
            save(window, Path.Combine(folder, "12-sluzhba-pauza-svetloe.png"));
            Press(window, "PauseButton");
            Step("«Продолжить» goes on", WaitFor(() => vm.Monitor.Snapshot?.Current is { } run && !vm.IsPaused));

            vm.IsHistoryTab = true;
            string? runningId = vm.Monitor.Snapshot?.Current?.RunId;
            Step("the open history shows the unfinished run", WaitFor(() =>
                vm.History.FirstOrDefault()?.Run is { Status: null, FinishedAt: null } active && active.RunId == runningId));
            Press(window, "StopButton");
            Step("«Остановить» stops it", WaitFor(() => vm.Monitor.Snapshot?.Current is null
                && vm.Monitor.Snapshot?.States.FirstOrDefault(s => s.TaskId == saved.Id)?.LastRun?.Status == RunStatuses.Aborted));
            Step("the same history row now shows the cancelled run without reopening the tab", WaitFor(() =>
                vm.History.FirstOrDefault() is { Run.Status: RunStatuses.Aborted, Run.FinishedAt: not null } row
                && row.Run.RunId == runningId && row.Result == Words.Status(RunStatuses.Aborted) && row.Duration != "—"));

            var quick = Definition(vm, saved.Id)!.Clone();
            quick.Events.Pre.Clear();
            bool requireVss = OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CUSTOS_REQUIRE_VSS") == "1";
            quick.Vss = new VssOptions { Enabled = requireVss, OnFailure = VssFailureActions.Abort };
            File.AppendAllText(Path.Combine(source, "note.txt"), " test");
            Await(vm.Monitor.RequestAsync(PipeProtocol.Methods.TaskSave, new TaskSaveRequest { Task = quick, BaseRevision = quick.Revision },
                IpcJsonContext.Default.TaskSaveRequest, IpcJsonContext.Default.TaskSaveResult));
            long sourceBytes = new FileInfo(Path.Combine(source, "note.txt")).Length;
            Step("saving again refreshes the source size", WaitFor(() => Row(vm, saved.Id)?.SourceVolume is
                { Checking: false, Bytes: var size } && size == sourceBytes));
            File.AppendAllText(Path.Combine(source, "note.txt"), " again");
            sourceBytes = new FileInfo(Path.Combine(source, "note.txt")).Length;
            string cache = Directory.CreateDirectory(Path.Combine(source, "Cache")).FullName;
            File.WriteAllText(Path.Combine(source, "secret.txt"), "exclude by name");
            File.WriteAllText(Path.Combine(source, "other.csv"), "outside the include list");
            File.WriteAllText(Path.Combine(cache, "copy.txt"), "inside an excluded folder");
            long unfilteredBytes = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);
            // The live file cannot be read while this handle is open. The shadow must supply its contents.
            using (var locked = requireVss ? File.Open(Path.Combine(source, "note.txt"), FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                Press(window, "RunButton");
                Step("the completed backup refreshes the full source size", WaitFor(() => Row(vm, saved.Id)?.SourceVolume is
                    { Checking: false, Queued: false, Bytes: var size } && size == unfilteredBytes));
                Step("the open history receives the successful run and its file count", WaitFor(() =>
                    vm.History.FirstOrDefault()?.Run is { Status: RunStatuses.Success, FinishedAt: not null, FilesProcessed: > 0 } completed
                    && completed.RunId != runningId));
                if (requireVss)
                {
                    var copies = Directory.GetFiles(destination, "note.txt", SearchOption.AllDirectories);
                    Step("VSS supplied the locked file", copies.Length == 1 && File.ReadAllText(copies[0]) == "CUSTOS test again");
                }
            }
            Step("«Копировать всё» reads the entire run log with a view filter active", CopiesFilteredRunLog(window, vm.Monitor, saved));

            Await(vm.Monitor.RequestAsync(PipeProtocol.Methods.TasksEnable, new TasksEnableRequest { TaskIds = [cloneId], Enabled = true },
                IpcJsonContext.Default.TasksEnableRequest, IpcJsonContext.Default.TasksEnableResult));
            Await(vm.Monitor.RequestAsync(PipeProtocol.Methods.TaskRun, new TaskRequest { TaskId = cloneId },
                IpcJsonContext.Default.TaskRequest, IpcJsonContext.Default.OkResult));
            Step("the copy holds the source measurement queue during editing", WaitFor(() => vm.Monitor.Snapshot?.Current?.TaskId == cloneId));

            var editor = new EditorModel(vm.Monitor, Definition(vm, saved.Id)!, isNew: false);
            var filterFields = editor.Pages.OfType<SourcesPage>().Single().Items.OfType<TextItem>().ToList();
            filterFields.Single(field => field.Label == Strings.FilterInclude.TrimEnd(':', ' ')).Text = "*.txt";
            filterFields.Single(field => field.Label == Strings.FilterExclude.TrimEnd(':', ' ')).Text = "secret.txt";
            filterFields.Single(field => field.Label == Strings.FilterExcludeDirs.TrimEnd(':', ' ')).Text = "Cache";
            Step("the previous size is cleared while the new filters wait to be measured", Await(editor.SaveAsync())
                && WaitFor(() => Row(vm, saved.Id)?.SourceVolume is { Queued: true, Bytes: null }));

            Await(vm.Monitor.RequestAsync(PipeProtocol.Methods.RunStop, new RunControlRequest { TaskId = cloneId },
                IpcJsonContext.Default.RunControlRequest, IpcJsonContext.Default.OkResult));
            Step("source size shows the filtered total without another backup", WaitFor(() => Row(vm, saved.Id)?.SourceVolume is
                { Checking: false, Queued: false, Bytes: var size } && size == sourceBytes));

            if (OperatingSystem.IsWindows())
            {
                // A failed destination probe must leave the count from the same filtered source walk intact.
                string unusable = Path.Combine(folder, "not-a-backup-directory.txt");
                File.WriteAllText(unusable, "original");
                var twoTargets = Definition(vm, saved.Id)!.Clone();
                twoTargets.Destinations.Add(new TaskDestination { Kind = DestinationKinds.Local, Path = unusable });
                Await(vm.Monitor.RequestAsync(PipeProtocol.Methods.TaskSave,
                    new TaskSaveRequest { Task = twoTargets, BaseRevision = twoTargets.Revision },
                    IpcJsonContext.Default.TaskSaveRequest, IpcJsonContext.Default.TaskSaveResult));
                Step("a failed destination still gives the filtered source size and a report that identifies the destination", WaitFor(() =>
                    Row(vm, saved.Id)?.SourceVolume is { Checking: false, Queued: false, Bytes: var measured,
                        PathCheck: { Incomplete: true, CheckFailed: true, ReportPath: { } report } } && measured == sourceBytes && File.Exists(report) &&
                    File.ReadAllText(report).Contains(unusable, StringComparison.Ordinal) && File.ReadAllText(unusable) == "original"));
            }

            // «Удалить» for both, through the question.
            list.Selection.Select(vm.Tasks.IndexOf(Row(vm, cloneId)!));
            Pump();
            Press(window, "DeleteButton");
            Step("«Удалить» asks first", WaitFor(() => window.OwnedWindows.OfType<DialogWindow>().Any()));
            if (window.OwnedWindows.OfType<DialogWindow>().FirstOrDefault() is { } question)
            {
                var yes = question.GetLogicalDescendants().OfType<Button>().First(b => b.IsDefault);
                yes.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            Step("both tasks are deleted", WaitFor(() => Row(vm, saved.Id) is null && Row(vm, cloneId) is null));

            // The theme of the menu goes into the settings of the service, for all users.
            string before = vm.Monitor.Snapshot!.Settings.Theme;
            Theme(window, 2);
            Step("the dark theme is saved in the service", WaitFor(() => vm.Monitor.Snapshot?.Settings.Theme == Themes.Dark && window.ActualThemeVariant == ThemeVariant.Dark));
            Theme(window, before == Themes.Light ? 1 : before == Themes.Dark ? 2 : 0);
            Step("and back", WaitFor(() => vm.Monitor.Snapshot?.Settings.Theme == before));
        }
        finally
        {
            window.Quitting = true;
            window.Close();
            vm.Dispose();
            Pump();
        }

        Console.WriteLine(failures.Count == 0 ? "Service: every button did its work." : $"Service: {failures.Count} steps failed.");
        return failures.Count == 0 ? 0 : 1;
    }

    private static TaskRow? Row(MainViewModel vm, string id) => vm.Tasks.FirstOrDefault(r => r.TaskId == id);

    private static bool CopiesFilteredRunLog(Window owner, ServiceMonitor monitor, TaskDefinition task)
    {
        var run = new RunRecord
        {
            RunId = Guid.NewGuid().ToString(), TaskId = task.Id, TaskName = task.Name, BackupType = BackupTypes.Full,
            Trigger = RunTriggers.Manual, StartedAt = DateTimeOffset.Now,
        };
        string path;
        using (var file = RunLogFile.Create(Path.Combine(CustosInfo.LogsDirectory, "runs"), run.TaskName, run.RunId, run.StartedAt))
        {
            file.Write(RunLogLevel.Info, "Первая запись");
            for (int i = 0; i < RunLogResult.MaxLines; i++)
            {
                file.Write(RunLogLevel.Detail, "Путь к файлу для проверки журнала");
            }

            file.Write(RunLogLevel.Error, "Последняя запись");
            path = file.Path;
        }

        var dialog = new RunLogWindow(monitor, run);
        try
        {
            dialog.Show(owner);
            dialog.FindControl<ComboBox>("Level")!.SelectedIndex = 2;
            var lines = dialog.FindControl<ListBox>("Lines")!;
            var copy = dialog.FindControl<Button>("CopyAll")!;
            if (!WaitFor(() => copy.IsEnabled && lines.Items.Count == 1))
            {
                return false;
            }

            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return WaitFor(() => dialog.FindControl<TextBlock>("Status")!.Text == DesktopStrings.RunLogCopied)
                && Await(dialog.Clipboard!.TryGetTextAsync()) == File.ReadAllText(path);
        }
        finally
        {
            dialog.Close();
            File.Delete(path);
        }
    }

    /// <summary>A click on a row of the list without Ctrl: that task alone is selected.</summary>
    private static void Click(ListBox list, MainViewModel vm, string id)
    {
        list.SelectedIndex = vm.Tasks.IndexOf(Row(vm, id)!);
        Pump();
    }

    private static TaskDefinition? Definition(MainViewModel vm, string id) => vm.Monitor.Snapshot?.Tasks.FirstOrDefault(t => t.Id == id);

    /// <summary>A click on a button of the toolbar, which must be enabled: the binding that enables it is part of the check.</summary>
    private static void Press(Window window, string name)
    {
        var button = window.FindControl<Button>(name)!;
        WaitFor(() => button.IsEffectivelyEnabled, TimeSpan.FromSeconds(10));
        if (!button.IsEffectivelyEnabled)
        {
            Console.WriteLine($"       {name} is not enabled");
            return;
        }

        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    /// <summary>The n-th theme of the «Настройки» menu: auto, light, dark.</summary>
    private static void Theme(MainWindow window, int index)
    {
        var settings = window.FindControl<Button>("SettingsButton")!;
        var flyout = (Flyout)settings.Flyout!;
        flyout.ShowAt(settings);
        Pump();
        var item = window.FindControl<StackPanel>("ThemeMenu")!.Children.OfType<RadioButton>().ElementAt(index);
        item.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static T Await<T>(Task<T> task)
    {
        WaitFor(() => task.IsCompleted, Patience);
        return task.GetAwaiter().GetResult();
    }

    /// <summary>Lets the window and the connection work until the condition holds or the time is up.</summary>
    private static bool WaitFor(Func<bool> condition, TimeSpan? limit = null)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < (limit ?? Patience))
        {
            Pump();
            if (condition())
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return condition();
    }

    private static void Pump()
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }
}
