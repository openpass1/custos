using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Gui;

namespace Custos.Mac.Gui;

/// <summary>
/// «Восстановить» (section 7): the backups of a task or of a folder, one date of them back into the original places
/// or into another folder. The service restores; the window only follows, and may be closed meanwhile.
/// </summary>
internal sealed class RestoreWindow : Window
{
    private readonly ServiceMonitor _monitor;
    private readonly RadioButton _byTask;
    private readonly RadioButton _byFolder;
    private readonly ComboBox _task;
    private readonly TextBox _folder = Ui.TextBox(null, "/Volumes/BACKUP/CUSTOS", multiline: true);
    private readonly TextBox _password = Ui.TextBox();
    private readonly ListBox _sets = Ui.List(200);
    private readonly TextBlock _found = Ui.Note(string.Empty);
    private readonly RadioButton _toOriginal;
    private readonly RadioButton _toFolder;
    private readonly TextBlock _remoteNote = Ui.Note(Strings.RestoreRemoteNote);
    private readonly TextBox _target = Ui.TextBox(null, "/Users/Shared/Restored", multiline: true);
    private readonly TextBlock _targetError = Ui.Error();
    private readonly ComboBox _existing;
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressLine _bar = new() { Height = 8, IsVisible = false };
    private readonly Button _start;
    private readonly Button _stop;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _sourceVersion;
    private bool _polling;
    private bool _starting;
    private string? _stopping;

    // An unbound restore.stop could cancel a different job if the service has moved on.
    internal RestoreStopRequest? StopRequest { get; private set; }

    public RestoreWindow(ServiceMonitor monitor, string? taskId)
    {
        _monitor = monitor;
        Title = Strings.RestoreTitle;
        Width = 820;
        Height = 760;
        MinWidth = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ScreenFit.Keep(this);
        var tasks = monitor.Snapshot?.Tasks ?? [];
        _byTask = Ui.Radio("from", Strings.RestoreByTask, true);
        _byFolder = Ui.Radio("from", Strings.RestoreByFolder, false);
        _task = Ui.Choice(tasks.Select(t => (t.Id, t.Name)), taskId ?? tasks.FirstOrDefault()?.Id, 420);
        _password.PasswordChar = '•';
        _toOriginal = Ui.Radio("to", Strings.RestoreToOriginal, false);
        _toFolder = Ui.Radio("to", Strings.RestoreToFolder, true);
        _existing = Ui.Choice([(nameof(RestoreExisting.Skip), Strings.RestoreExistingSkip), (nameof(RestoreExisting.Overwrite), Strings.RestoreExistingOverwrite),
            (nameof(RestoreExisting.OverwriteOlder), Strings.RestoreExistingOlder)], nameof(RestoreExisting.Skip), 320);
        var browseFolder = Ui.Text(Strings.ButtonBrowse, () => { });
        browseFolder.OnClick(async () => _folder.Text = await PickAsync() ?? _folder.Text);
        var browseTarget = Ui.Text(Strings.ButtonBrowse, () => { });
        browseTarget.OnClick(async () => _target.Text = await PickAsync() ?? _target.Text);
        var search = Ui.Tonal("search", Strings.RestoreSearch, () => { });
        search.OnClick(() => SearchAsync(search), ex => _found.Text = ex.Message);
        _start = Ui.Filled(Strings.RestoreStart, () => { });
        _start.OnClick(StartAsync, ex => _state.Text = ex.Message);
        _start.IsEnabled = false;
        _stop = Ui.Text(Strings.ToolStop, () => { });
        _stop.OnClick(StopAsync, ex => _state.Text = ex.Message);
        _stop.IsVisible = false;
        // Avalonia can pass null when recycling a row after the list is cleared.
        _sets.ItemTemplate = new FuncDataTemplate<RestoreSetInfo>((set, _) => set is null ? null : new TextBlock { Text = Describe(set) });
        _sets.SelectionChanged += (_, _) => UpdateSelection();
        _byTask.IsCheckedChanged += (_, _) => ClearSets();
        _task.SelectionChanged += (_, _) => ClearSets();
        _folder.TextChanging += (_, _) => ClearSets();
        _password.TextChanging += (_, _) => ClearSets();
        _folder.Width = _target.Width = 420;
        var targetRow = Ui.Horizontal(_target, browseTarget);
        _target.TextChanging += (_, _) => Ui.Show(_targetError, null);
        _toFolder.IsCheckedChanged += (_, _) =>
        {
            targetRow.IsEnabled = _toFolder.IsChecked == true;
            Ui.Show(_targetError, null);
        };
        UpdateSelection();

        var body = Ui.Page(
            Ui.Title(Strings.RestoreTitle),
            _byTask,
            _task,
            _byFolder,
            Ui.Horizontal(_folder, browseFolder),
            Ui.Row(Strings.RestorePassword, _password, Strings.RestorePasswordNote, 170),
            Ui.Horizontal(search),
            _found,
            _sets,
            Ui.Heading(Strings.RestoreWhereTo),
            _toOriginal,
            _toFolder,
            targetRow,
            _targetError,
            _remoteNote,
            Ui.Row(Strings.RestoreExisting, _existing, labelWidth: 220),
            _bar,
            _state);

        // As the dialogs: the form on the light surface, a divider, the buttons at the bottom right.
        Classes.Add("surface");
        var buttons = Ui.Horizontal(Ui.Text(Strings.ButtonClose, Close), _stop, _start);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(20, 8, 16, 10);
        var dock = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(buttons);
        dock.Children.Add(new Border { Classes = { "divider" }, Height = 1, Margin = new Thickness(0), [DockPanel.DockProperty] = Dock.Bottom });
        dock.Children.Add(body);
        Content = dock;
        _poll.Tick += (_, _) => Safe.Run(PollAsync);
        Closed += (_, _) => { _poll.Stop(); StopRequest = null; };
        Opened += (_, _) => Safe.Run(PollAsync);
    }

    private async Task<string?> PickAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Strings.RestoreChooseFolder });
        return (folders.Count > 0 ? folders[0].TryGetLocalPath() : null);
    }

    private static string ReadFolder(TextBox box)
    {
        string path = box.Text ?? string.Empty;
        return Path.IsPathFullyQualified(path) ? path : path.Trim();
    }

    private T Source<T>(T request)
        where T : RestoreSource
    {
        if (_byTask.IsChecked == true)
        {
            request.TaskId = Ui.Read(_task);
        }
        else
        {
            request.Folder = ReadFolder(_folder);
        }

        request.Password = string.IsNullOrEmpty(_password.Text) ? null : _password.Text;
        return request;
    }

    private async Task SearchAsync(Button search)
    {
        search.IsEnabled = false;
        ClearSets();
        int version = _sourceVersion;
        _found.Text = Strings.RestoreSearching;
        try
        {
            var result = await _monitor.RequestAsync(PipeProtocol.Methods.RestoreList, Source(new RestoreListRequest()),
                IpcJsonContext.Default.RestoreListRequest, IpcJsonContext.Default.RestoreListResult, TimeSpan.FromMinutes(5));
            // A slow search must not repopulate the list for a different source or password.
            if (version == _sourceVersion)
            {
                ShowSets(result);
            }
        }
        finally
        {
            search.IsEnabled = true;
        }
    }

    private void ClearSets()
    {
        _sourceVersion++;
        _sets.SelectedIndex = -1;
        _sets.ItemsSource = null;
        _found.Text = string.Empty;
        UpdateSelection();
    }

    internal void ShowSets(RestoreListResult result)
    {
        _sets.SelectedIndex = -1;
        _sets.ItemsSource = result.Sets;
        string text = result.Sets.Count == 0 ? Strings.RestoreNothingFound : Strings.Format(Strings.RestoreFound, result.Sets.Count);
        _found.Text = result.Problems.Count == 0 ? text : text + "\n" + string.Join("\n", result.Problems);
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        bool remote = _sets.SelectedItem is RestoreSetInfo set && RestoreEngine.IsRemote(set.Header);
        if (remote)
        {
            _toFolder.IsChecked = true;
        }

        _toOriginal.IsEnabled = !remote;
        _remoteNote.IsVisible = remote;
        Ui.Show(_targetError, null);
        UpdateStart();
    }

    private static string Describe(RestoreSetInfo set)
    {
        string storage = set.Storage == "folder" ? string.Empty
            : set.Parts > 1 ? Strings.Format(Strings.RestoreArchiveVolumes, set.Storage == ArchiveFormats.Zip ? "ZIP" : "7z", set.Parts)
            : Strings.Format(Strings.RestoreArchive, set.Storage == ArchiveFormats.Zip ? "ZIP" : "7z");
        return $"{Mac.Gui.Describe.Time(set.Header.StartedAt)} · {Words.BackupType(set.Header.BackupType)} · {set.Header.TaskName}{storage} — {set.Where}";
    }

    private async Task StartAsync()
    {
        if (!_start.IsEnabled || _sets.SelectedItem is not RestoreSetInfo set)
        {
            return;
        }

        string? target = _toFolder.IsChecked == true ? ReadFolder(_target) : null;
        if (target is null && RestoreEngine.IsRemote(set.Header))
        {
            UpdateSelection();
            Ui.Show(_targetError, Core.Messages.RestoreRemoteNeedsFolder);
            return;
        }

        if (target is not null && (!Path.IsPathFullyQualified(target) || target.Contains('\0', StringComparison.Ordinal)))
        {
            Ui.Show(_targetError, Strings.RestoreChooseTarget);
            return;
        }

        var existing = Enum.Parse<RestoreExisting>(Ui.Read(_existing));
        string question = target is null
            ? Strings.Format(existing == RestoreExisting.Skip ? Strings.RestoreConfirmOriginal : Strings.RestoreConfirmOriginalOverwrite, set.Header.SetName)
            : Strings.Format(Strings.RestoreConfirmFolder, set.Header.SetName, target);
        if (!await Dialogs.Ask(this, question, Strings.RestoreStart) || _sets.SelectedItem != set || !_start.IsEnabled)
        {
            return;
        }

        var request = Source(new RestoreStartRequest
        {
            Location = set.Location, Where = set.Where, SetRunId = set.Header.RunId, DestinationId = set.DestinationId,
            TargetFolder = target, Existing = existing,
        });
        _starting = true;
        UpdateStart();
        _state.Text = Strings.RestoreStarting;
        try
        {
            var started = await _monitor.RequestAsync(PipeProtocol.Methods.RestoreStart, request, IpcJsonContext.Default.RestoreStartRequest,
                IpcJsonContext.Default.RestoreStartResult, TimeSpan.FromMinutes(2));
            if (IsVisible)
            {
                ShowStatus(new RestoreStatusResult { Running = true, JobId = started.JobId, SetName = set.Header.SetName });
            }
        }
        finally
        {
            _starting = false;
            UpdateStart();
        }
    }

    private void UpdateStart() => _start.IsEnabled = !_starting && !_polling && !_poll.IsEnabled && _sets.SelectedItem is RestoreSetInfo;

    private async Task StopAsync()
    {
        if (StopRequest is not { JobId: { Length: > 0 } id } request || _stopping is not null)
        {
            return;
        }

        _stopping = id;
        _stop.IsEnabled = false;
        _state.Text = Strings.ResultStopping;
        bool accepted = false;
        try
        {
            var result = await _monitor.RequestAsync(PipeProtocol.Methods.RestoreStop, request,
                IpcJsonContext.Default.RestoreStopRequest, IpcJsonContext.Default.OkResult);
            accepted = result.Ok;
            if (!accepted && StopRequest?.JobId == id)
            {
                _state.Text = result.Message;
            }
        }
        finally
        {
            if (!accepted && _stopping == id)
            {
                _stopping = null;
                _stop.IsEnabled = true;
            }
        }
    }

    private async Task PollAsync()
    {
        if (_polling || _starting)
        {
            return;
        }
        _polling = true;
        UpdateStart();
        try
        {
            var status = await _monitor.RequestAsync(PipeProtocol.Methods.RestoreStatus, EmptyRequest.Instance, IpcJsonContext.Default.EmptyRequest,
                IpcJsonContext.Default.RestoreStatusResult);
            if (IsVisible)
            {
                ShowStatus(status);
            }
        }
        finally
        {
            _polling = false;
            UpdateStart();
        }
    }

    internal void ShowStatus(RestoreStatusResult status)
    {
        bool replaced = StopRequest is { } previous && previous.JobId != status.JobId;
        if (status.Running && !replaced)
        {
            StopRequest = string.IsNullOrEmpty(status.JobId) ? null : new RestoreStopRequest { JobId = status.JobId };
            _stop.IsVisible = StopRequest is not null;
            _stop.IsEnabled = _stopping is null;
            _poll.Start();
            UpdateStart();
            _bar.IsVisible = true;
            _bar.Value = status.Progress?.Percent ?? 0;
            _bar.Live = true;
            _state.Text = _stopping is not null ? Strings.ResultStopping : status.Progress is { } progress
                ? Strings.Format(Strings.RestoreProgressText, status.SetName, Mac.Gui.Describe.Number(progress.FilesDone),
                    Mac.Gui.Describe.Number(progress.FilesTotal), Sizes.Format(progress.BytesDone)) + "\n" + Strings.RestoreGoesOn
                : Strings.RestoreStarting;
            return;
        }

        _poll.Stop();
        _stopping = null;
        StopRequest = null;
        _stop.IsVisible = false;
        _bar.Live = false;
        UpdateStart();
        if (replaced)
        {
            _bar.IsVisible = false;
            _state.Text = Core.Messages.RestoreNotRunning;
        }
        else if (status.Result is { } result)
        {
            _bar.Value = 100;
            _state.Text = Strings.Format(Strings.RestoreResultText, Words.Status(result.Status), result.FilesRestored, result.FilesSkipped, result.FilesFailed)
                + (result.ErrorMessage is { } error ? "\n" + error : string.Empty)
                + (status.LogFile is { } log ? "\n" + Strings.Format(Strings.RestoreLogFile, log) : string.Empty);
        }
    }
}
