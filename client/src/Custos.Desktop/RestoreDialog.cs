using Avalonia.Threading;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>
/// Restore to a date (section 6.11): find the sets of a task (or in any folder, for example a backup disk on a new
/// computer, or on a server or a cloud drive given like a destination), pick a date, pick where to, restore. The
/// service does the work, so the window may be closed meanwhile (RestoreForm of Custos.exe).
/// </summary>
internal sealed partial class RestoreDialog : FormDialog
{
    private static readonly TimeSpan ListTimeout = TimeSpan.FromMinutes(10);

    private readonly ServiceMonitor _monitor;
    private readonly RadioGroup _from = new();
    private readonly RadioItem _byTask;
    private readonly ChoiceItem _task;
    private readonly RadioItem _byFolder;
    private readonly TextItem _folder;
    private readonly ChoiceItem _account;
    private readonly RadioItem _byStore;
    private readonly InfoItem _store = new("cloud", Strings.RestoreStoreNone) { Indent = 30 };
    private readonly ButtonItem _chooseStore;
    private readonly TextItem _password = new(L(Strings.RestorePassword), width: 360) { Secret = true };
    private readonly ButtonItem _search;
    private readonly NoteItem _found = new(string.Empty) { IsVisible = false };
    private readonly List<RadioItem> _setItems = [];
    private readonly HeadingItem _whereHeading = new(Strings.RestoreWhereTo);
    private readonly RadioGroup _to = new();
    private readonly RadioItem _toOriginal;
    private readonly RadioItem _toFolder;
    private readonly TextItem _target;
    private readonly ChoiceItem _existing = new(L(Strings.RestoreExisting),
        [Strings.RestoreExistingSkip, Strings.RestoreExistingOverwrite, Strings.RestoreExistingOlder], 0, 420);

    private readonly TextItem _dumps;
    private readonly NoteItem _dumpsNote = new(Strings.RestoreDumpsNote) { IsVisible = false };
    private readonly ProgressItem _progress = new() { IsVisible = false };
    private readonly NoteItem _goesOn = new(Strings.RestoreGoesOn) { IsVisible = false };
    private readonly NoteItem _result = new(string.Empty) { IsVisible = false };
    private readonly Avalonia.Controls.Button _stop;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly List<string?> _accountIds = [null];
    private List<TaskDefinition> _tasks = [];
    private TaskDestination? _storeDestination;
    private string? _jobId;
    private bool _running;
    private bool _searching;
    private bool _polling;

    public RestoreDialog(ServiceMonitor monitor, string? taskId, RecoveryActions? recovery = null)
        : base(Strings.RestoreTitle, 860, sizable: true)
    {
        _monitor = monitor;
        _recovery = recovery;
        _byTask = new RadioItem(_from, Strings.RestoreByTask, on: true);
        _task = new ChoiceItem(null, [], 0, 420) { Indent = 30 };
        _byFolder = new RadioItem(_from, Strings.RestoreByFolder);
        _folder = new TextItem(null) { Indent = 30, ActionIcon = "folder_open", ActionTip = Strings.ButtonBrowse, Action = () => BrowseAsync(_folder!) };
        _account = new ChoiceItem(L(Strings.RestoreAccount), [], 0, 420) { Indent = 30 };
        _byStore = new RadioItem(_from, Strings.RestoreByStore);
        _chooseStore = new ButtonItem("cloud", Strings.RestoreChooseStore, ChooseStoreAsync, ButtonLook.Outlined) { Indent = 30, Failed = ex => ShowError(ex.Message) };
        _search = new ButtonItem("search", Strings.RestoreSearch, SearchAsync) { Failed = ex => _found.Show(ex.Message, Tone.Error) };
        _toOriginal = new RadioItem(_to, Strings.RestoreToOriginal, on: !CustosEdition.IsLinux);
        _toFolder = new RadioItem(_to, Strings.RestoreToFolder, on: CustosEdition.IsLinux);
        _target = new TextItem(null) { Indent = 30, ActionIcon = "folder_open", ActionTip = Strings.ButtonBrowse, Action = () => BrowseAsync(_target!) };
        _dumps = new TextItem(L(Strings.RestoreDumpsFolder)) { ActionIcon = "folder_open", ActionTip = Strings.ButtonBrowse, Action = () => BrowseAsync(_dumps!) };

        Items.Add(_byTask);
        Items.Add(_task);
        Items.Add(_byFolder);
        Items.Add(_folder);
        Items.Add(_account);
        Items.Add(_byStore);
        Items.Add(_store);
        Items.Add(_chooseStore);
        Items.Add(_password);
        Items.Add(new NoteItem(Strings.RestorePasswordNote));
        Items.Add(_search);
        Items.Add(_found);
        _trial = new ButtonItem("settings_backup_restore", DesktopStrings.RecoveryTrial, TrialAsync, ButtonLook.Outlined);
        _export = RecoveryButton("save", DesktopStrings.RecoveryExport, ExportReceiptAsync);
        _open = RecoveryButton("file_open", DesktopStrings.RecoveryOpen, OpenReceiptAsync);
        _remove = ButtonItem.Of(null, DesktopStrings.RecoveryRemove, RemoveReceipt, ButtonLook.Text);
        if (recovery is not null)
        {
            Items.Add(_trial);
            Items.Add(_receiptHelp);
            Items.Add(_export);
            Items.Add(_open);
            Items.Add(_receiptInfo);
            Items.Add(_remove);
        }
        Items.Add(_whereHeading);
        Items.Add(_toOriginal);
        Items.Add(_toFolder);
        Items.Add(_target);
        Items.Add(_existing);
        Items.Add(_dumps);
        Items.Add(_dumpsNote);
        _preview = RecoveryButton("description", DesktopStrings.RecoveryPreview, PreviewAsync);
        _save = RecoveryButton("save", DesktopStrings.RecoverySave, SavePlanAsync);
        _consent.OnChange = UpdateControls;
        if (recovery is not null)
        {
            Items.Add(_preview);
            Items.Add(_planWarning);
            Items.Add(_plan);
            Items.Add(_save);
            Items.Add(_consent);
            Items.Add(_recoveryIssue);
        }
        Items.Add(_progress);
        Items.Add(_goesOn);
        Items.Add(_result);

        OkButton.Content = Strings.RestoreStart;
        CancelButton.Content = Strings.ButtonClose;
        _stop = AddButton(Strings.ToolStop, StopAsync);
        FillChoices(taskId);

        foreach (var item in _from.Items)
        {
            item.OnChange = () =>
            {
                ClearSets();
                UpdateControls();
            };
        }

        foreach (var item in _to.Items)
        {
            item.OnChange = OptionsChanged;
        }
        _target.OnChange = _existing.OnChange = _dumps.OnChange = OptionsChanged;
        _task.OnChange = ClearSets;
        _folder.OnChange = ClearSets;
        _account.OnChange = ClearSets;
        _password.OnChange = ClearSets;
        _poll.Tick += (_, _) => Poll();
        Opened += (_, _) =>
        {
            if (!_monitor.IsConnected)
            {
                return;
            }

            Poll();
            if (_byTask.On && _tasks.Count > 0)
            {
                _search.Press();
            }
        };
        Closed += (_, _) =>
        {
            _poll.Stop();
            _closed = true;
            _password.Load(null);
            ClearReceipt();
        };
        UpdateControls();
    }

    /// <summary>The sets found, newest first.</summary>
    internal IReadOnlyList<RadioItem> SetItems => _setItems;

    internal RestoreStopRequest? StopRequest => _running && _jobId is { Length: > 0 } job
        ? new RestoreStopRequest { JobId = job } : null;

    /// <summary>Starts the restore of the chosen set; the window stays open and shows how it goes.</summary>
    protected override async Task<bool> OkAsync()
    {
        if (_running || _searching || _workingRecovery || !HasAccess() || Chosen() is not { } set)
        {
            return false;
        }

        if (_checked)
        {
            await RunRecoveryAsync(CheckedStartAsync, starting: true);
            return false;
        }

        var request = PrepareRestore(set);
        if (request is null)
        {
            return false;
        }
        int revision = _revision;
        string question = Strings.RestoreQuestion(set, request.TargetFolder, request.DumpsFolder, request.Existing);
        if (!await Dialogs.Ask(this, question, Strings.RestoreStart, defaultNo: set.IsIncomplete)
            || !Current(revision, set) || set.IsIncomplete != request.ExpectedIncomplete || _checked)
        {
            return false;
        }

        var started = await _monitor.RequestAsync(PipeProtocol.Methods.RestoreStart, request,
            IpcJsonContext.Default.RestoreStartRequest, IpcJsonContext.Default.RestoreStartResult, ListTimeout);
        if (HasAccess())
        {
            Track(started);
        }
        return false;
    }

    private RestoreStartRequest? PrepareRestore(RestoreSetInfo set)
    {
        if (!_toFolder.On && RestoreEngine.IsRemote(set.Header))
        {
            UpdateControls();
            ShowError(Messages.RestoreRemoteNeedsFolder);
            return null;
        }

        string? target = null;
        if (_toFolder.On)
        {
            target = _target.Value;
            if (!ValidFolder(target))
            {
                _target.Error = Strings.RestoreChooseTarget;
                return null;
            }
        }

        string? dumps = null;
        if (target is null && set.HasDumpFiles && _dumps.Value.Length > 0)
        {
            dumps = _dumps.Value;
            if (!ValidFolder(dumps))
            {
                _dumps.Error = Strings.RestoreChooseTarget;
                return null;
            }
        }

        var existing = _existing.Selected switch
        {
            1 => RestoreExisting.Overwrite,
            2 => RestoreExisting.OverwriteOlder,
            _ => RestoreExisting.Skip,
        };
        var source = Source();
        return new RestoreStartRequest
        {
            TaskId = source.TaskId,
            Folder = source.Folder,
            Destination = source.Destination,
            CredentialId = source.CredentialId,
            Password = source.Password,
            Location = set.Location,
            SetRunId = set.Header.RunId,
            ExpectedIncomplete = set.IsIncomplete,
            Where = set.Where,
            DestinationId = set.DestinationId,
            TargetFolder = target,
            DumpsFolder = dumps,
            Existing = existing,
        };
    }

    private void Track(RestoreStartResult started)
    {
        _jobId = started.JobId;
        _running = true;
        _result.Show(null);
        _progress.Percent = 0;
        _progress.Text = Strings.RestoreStarting;
        if (_monitor.IsConnected)
        {
            _poll.Start();
        }
        UpdateControls();
    }

    /// <summary>Shows the sets the service found (also used by the pictures).</summary>
    internal void ShowSets(RestoreListResult result)
    {
        if (!HasAccess())
        {
            return;
        }
        ClearSets();
        int at = Items.IndexOf(_found) + 1;
        var choices = new RadioGroup();
        bool multipleDestinations = result.Sets.Select(s => s.DestinationId).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
        foreach (var set in result.Sets)
        {
            var header = set.Header;
            string size = set.Storage == "folder" ? Sizes.Format(header.SetBytes) : Sizes.Format(set.Bytes);
            string title = Describe.Time(header.StartedAt) + " · " + Words.BackupType(header.BackupType) + " · " + header.SetName + StorageSuffix(set);
            if (multipleDestinations)
            {
                // Two destinations can hold copies of the same run with identical names and dates.
                title += Environment.NewLine + CopyLocation(set);
            }
            var item = new RadioItem(choices, Strings.RestoreChoice(set, title),
                Strings.Format(DesktopStrings.RestoreSetHint, Describe.Number(header.SetFileCount), size, set.Where),
                on: _setItems.Count == 0)
            {
                Tag = set,
                OnChange = SetChanged,
            };
            _setItems.Add(item);
            Items.Insert(at++, item);
        }

        string found = result.Sets.Count == 0 ? Strings.RestoreNothingFound : Strings.Format(Strings.RestoreFound, result.Sets.Count);
        _found.Show(result.Problems.Count == 0 ? found : found + Environment.NewLine + string.Join(Environment.NewLine, result.Problems.Take(5)),
            result.Problems.Count == 0 ? Tone.Plain : Tone.Error);
        UpdateControls();
    }

    private static string CopyLocation(RestoreSetInfo set)
    {
        string label = TransferReview.Literal(set.Where);
        return Guid.TryParse(set.DestinationId, out var id) ? "ID " + id.ToString("N")[^8..] + " · " + label : label;
    }

    private static string L(string label) => label.TrimEnd(':', ' ');

    private static bool ValidFolder(string path, bool allowShare = false)
    {
        if (CustosEdition.IsLinux && BackupEngine.IsNetworkPath(path))
        {
            return allowShare && LinuxEditorPaths.IsShare(path);
        }

        return Path.IsPathFullyQualified(path) && !path.Contains('\0', StringComparison.Ordinal);
    }

    private static string StorageSuffix(RestoreSetInfo set) => set.Storage switch
    {
        "folder" => string.Empty,
        _ when set.Parts > 1 => Strings.Format(Strings.RestoreArchiveVolumes, set.Storage == ArchiveFormats.Zip ? "ZIP" : "7z", set.Parts),
        _ => Strings.Format(Strings.RestoreArchive, set.Storage == ArchiveFormats.Zip ? "ZIP" : "7z"),
    };

    private RestoreSetInfo? Chosen() => _setItems.FirstOrDefault(i => i.On)?.Tag as RestoreSetInfo;

    private void FillChoices(string? taskId)
    {
        var snapshot = _monitor.Snapshot;
        _tasks = snapshot is null ? [] : [.. snapshot.Tasks.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)];
        _task.Options = [.. _tasks.Select(t => t.Name)];
        int index = _tasks.FindIndex(t => Describe.SameId(t.Id, taskId));
        _task.Load(index >= 0 ? index : 0);
        if (taskId is not null && index < 0)
        {
            // The requested task may not have reached this snapshot yet. Do not automatically
            // search the first available task just because it sorts to the top of the list.
            _byFolder.Load();
            _found.Show(DesktopStrings.RestoreTaskUnavailable, Tone.Caution);
        }
        else if (_tasks.Count == 0)
        {
            _byFolder.Load();
        }

        var names = new List<string> { CustosEdition.IsLinux ? Strings.AccountNone : Strings.RestoreServiceAccount };
        foreach (var credential in snapshot?.Credentials.Where(c => c.Kind == CredentialKinds.Windows) ?? [])
        {
            names.Add(credential.DisplayName);
            _accountIds.Add(credential.Id);
        }

        _account.Options = names;
        _account.Load(0);
    }

    private void UpdateControls()
    {
        bool idle = !_running && !_searching && !_workingRecovery && !_revoked;
        _byTask.IsEnabled = idle && _tasks.Count > 0;
        _task.IsEnabled = idle && _byTask.On;
        _byFolder.IsEnabled = idle;
        _folder.IsEnabled = idle && _byFolder.On;
        _account.IsEnabled = _folder.IsEnabled && UsesFolderAccount;
        _byStore.IsEnabled = idle;
        _chooseStore.IsEnabled = idle && _byStore.On;
        _password.IsEnabled = idle;
        _search.IsEnabled = idle;
        foreach (var item in _setItems)
        {
            item.IsEnabled = idle;
        }

        // A copy of a Linux server goes into a folder only, as tars and dumps (CUSTOS-remote-pull.md 4.5).
        var set = Chosen();
        bool remote = set is not null && RestoreEngine.IsRemote(set.Header);
        if ((remote || _checked) && !_toFolder.On)
        {
            _toFolder.Load();
        }

        bool any = _setItems.Count > 0;
        _whereHeading.IsVisible = _toOriginal.IsVisible = _toFolder.IsVisible = _target.IsVisible = _existing.IsVisible = any;
        _toOriginal.IsEnabled = idle && !remote && !_checked;
        _toFolder.IsEnabled = idle;
        _target.IsEnabled = idle && _toFolder.On;
        _existing.IsEnabled = idle && !_checked;

        // Dumps go into «db» of the other folder; to the original places they need a folder of their own.
        bool dumps = set is { HasDumpFiles: true };
        _dumpsNote.Text = remote ? Strings.RestoreRemoteNote : Strings.RestoreDumpsNote;
        _dumpsNote.IsVisible = !_checked && (dumps || remote);
        _dumps.IsVisible = dumps && _toOriginal.On && !_checked;
        _dumps.IsEnabled = idle && !_checked;
        UpdateRecovery(set, idle);
        AllowOk = idle && set is not null && (!_checked || CanStartChecked(set));
        _stop.IsVisible = !_revoked && StopRequest is not null;
        _progress.IsVisible = _goesOn.IsVisible = _running;
    }

    /// <summary>
    /// «Указать…»: a server or a cloud drive, entered like a destination of a task (on another computer: the same
    /// account and the folder of the sets). A folder of this computer or of the network goes to «Копии в папке».
    /// </summary>
    private async Task ChooseStoreAsync()
    {
        if (Busy || !HasAccess())
        {
            return;
        }
        var start = _storeDestination ?? new TaskDestination { Kind = CustosEdition.IsLegacy ? DestinationKinds.Sftp : DestinationKinds.GDrive };
        var dialog = new DestinationDialog(new EditorContext(_monitor) { Owner = this }, start, isNew: _storeDestination is null, Strings.RestoreStoreTitle);
        if (!await dialog.ShowAsync(this, _monitor) || !HasAccess())
        {
            return;
        }

        var chosen = dialog.Destination;
        if (DestinationKinds.IsFileSystem(chosen.Kind))
        {
            if (chosen.Kind == DestinationKinds.Usb || !ValidFolder(chosen.Path, allowShare: true))
            {
                ShowError(Strings.RestoreChooseFolder);
                return;
            }

            _folder.Text = chosen.Path;
            _account.Load(Math.Max(0, _accountIds.FindIndex(id => Describe.SameId(id, chosen.CredentialId))));
            _byFolder.On = true;
            return;
        }

        _storeDestination = chosen;
        _store.Title = TaskDescriber.Destination(chosen);
        _byStore.On = true;
        ClearSets();
    }

    private void ClearSets()
    {
        ClearReceipt();
        foreach (var item in _setItems)
        {
            Items.Remove(item);
        }

        _setItems.Clear();
        _found.Show(null);
        UpdateControls();
    }

    private bool UsesFolderAccount => !CustosEdition.IsLinux || BackupEngine.IsNetworkPath(_folder.Value);

    private RestoreListRequest Source() => new()
    {
        TaskId = _byTask.On && _task.Selected >= 0 && _task.Selected < _tasks.Count ? _tasks[_task.Selected].Id : null,
        Folder = _byFolder.On
            ? CustosEdition.IsLinux && UsesFolderAccount ? LinuxEditorPaths.NormalizeShare(_folder.Value) : _folder.Value
            : null,
        Destination = _byStore.On ? _storeDestination : null,
        CredentialId = _byFolder.On && UsesFolderAccount ? _accountIds[Math.Max(0, _account.Selected)] : null,
        Password = _password.Text.Length > 0 ? _password.Text : null,
    };

    private async Task SearchAsync()
    {
        if (Busy || !HasAccess())
        {
            return;
        }
        if (_byFolder.On && !ValidFolder(_folder.Value, allowShare: true))
        {
            _folder.Error = Strings.RestoreChooseFolder;
            return;
        }

        if (_byStore.On && _storeDestination is null)
        {
            ShowError(Strings.RestoreStoreRequired);
            return;
        }

        ClearSets();
        _found.Show(Strings.RestoreSearching, Tone.Plain);
        _searching = true;
        UpdateControls();
        try
        {
            var result = await _monitor.RequestAsync(PipeProtocol.Methods.RestoreList, Source(),
                IpcJsonContext.Default.RestoreListRequest, IpcJsonContext.Default.RestoreListResult, ListTimeout);
            ShowSets(result);
        }
        finally
        {
            _searching = false;
            UpdateControls();
        }
    }

    private async Task StopAsync()
    {
        if (HasAccess() && StopRequest is { } request)
        {
            var result = await _monitor.RequestAsync(PipeProtocol.Methods.RestoreStop, request,
                IpcJsonContext.Default.RestoreStopRequest, IpcJsonContext.Default.OkResult);
            if (HasAccess() && !result.Ok && StopRequest?.JobId == request.JobId)
            {
                ShowError(result.Message);
            }
        }
    }

    private async void Poll()
    {
        if (_polling || !HasAccess())
        {
            return;
        }

        _polling = true;
        string? job = _jobId;
        try
        {
            var status = await _monitor.RequestAsync(PipeProtocol.Methods.RestoreStatus, EmptyRequest.Instance,
                IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.RestoreStatusResult);
            if (HasAccess() && IsVisible && (job == _jobId || status.JobId == _jobId))
            {
                await ShowStatusAsync(status);
            }
        }
        catch (ServiceUnavailableException ex)
        {
            // Asked a few times a second: no message, just the reason under the bar.
            _progress.Text = ex.Message;
        }
        finally
        {
            _polling = false;
        }
    }

    internal async Task ShowStatusAsync(RestoreStatusResult status)
    {
        // The observed restore ended between polls. Never retarget Stop to the next job.
        if (StopRequest is { } previous && previous.JobId != status.JobId)
        {
            _poll.Stop();
            _jobId = null;
            _running = false;
            _result.Show(Messages.RestoreNotRunning, Tone.Error);
            UpdateControls();
            return;
        }

        bool wasRunning = _running;
        _running = status.Running;
        _jobId = status.JobId;
        if (status.Running)
        {
            _result.Show(null);
            _poll.Start();
            var progress = status.Progress;
            _progress.Percent = progress is null ? 0 : Math.Clamp(progress.Percent, 0, 100);
            _progress.Text = progress is null
                ? Strings.RestoreStarting
                : Strings.Format(Strings.RestoreProgressText, status.SetName, Describe.Number(progress.FilesDone), Describe.Number(progress.FilesTotal),
                    Sizes.Format(progress.BytesDone));
            UpdateControls();
            return;
        }

        _poll.Stop();
        UpdateControls();
        if (status.Result is { } result)
        {
            string text = Strings.RestoreSummary(result) + (result.ErrorMessage is { } error ? Environment.NewLine + Environment.NewLine + error : string.Empty)
                + (status.LogFile is { } log ? Environment.NewLine + Environment.NewLine + Strings.Format(Strings.RestoreLogFile, log) : string.Empty);
            _result.Show(text, result.Status switch
            {
                RunStatuses.Success => Tone.Plain,
                RunStatuses.Warning => Tone.Caution,
                _ => Tone.Error,
            });
            if (wasRunning)
            {
                await Dialogs.Show(this, text);
            }
        }
    }

    private async Task BrowseAsync(TextItem box)
    {
        if (!Busy && HasAccess() && await PickFolderAsync(this, Strings.RestoreChooseFolder, box.Value) is { } folder && HasAccess())
        {
            box.Text = folder;
        }
    }
}
