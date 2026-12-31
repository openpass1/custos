using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Custos.Core.Archives.SevenZip;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Desktop;
using Custos.Gui;
using Custos.Service.Platform;

namespace Custos.Mac.Gui;

/// <summary>
/// The task editor of macOS: the pages of the editor of Windows (docs/client-ui.md, 3) in a list on the left. What a
/// page does not show (a Linux server, cloud drives set up elsewhere) is kept as it was.
/// </summary>
internal sealed class TaskEditorWindow : Window
{
    private readonly ServiceMonitor _monitor;
    private readonly TaskDefinition _task;
    private readonly int? _baseRevision;
    private readonly List<EditorPage> _pages;
    private readonly ContentControl _view = new();
    private readonly TextBlock _error = Ui.Error();
    private readonly Button _save;
    private readonly EditorContext _context;
    private readonly bool _snapshotTask;
    private bool _saving;

    /// <param name="task">A copy to edit; a new task when <paramref name="isNew"/>.</param>
    public TaskEditorWindow(ServiceMonitor monitor, TaskDefinition task, bool isNew, string? page = null)
    {
        _monitor = monitor;
        _task = task;
        _baseRevision = isNew ? null : task.Revision;
        Title = isNew ? Strings.EditorTitleNew : Strings.Format(Strings.EditorTitle, task.Name);
        Width = 960;
        Height = 720;
        MinWidth = 820;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ScreenFit.Keep(this);

        _snapshotTask = !isNew && task.Sources.Any(s => s.SnapshotGrantId is not null);
        var context = _context = new EditorContext(this, monitor, task) { IsNew = isNew };
        Closing += (_, args) => args.Cancel = _saving;
        Closed += (_, _) => context.DatabaseAccounts.Clear();
        _pages =
        [
            new BasicPage(context),
            new SourcesPage(context),
            new DatabasesPage(context),
            new DestinationsPage(context),
            new SchedulePage(context),
            new ArchivePage(context),
            new RetentionPage(context),
            new EventsPage(context),
            new AdvancedPage(context),
        ];

        var nav = new ListBox
        {
            Theme = Ui.Theme("NavList"),
            ItemsSource = _pages.Select(p => new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Margin = new Thickness(12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Icon { Kind = p.Icon, Size = 20, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = p.Title, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center },
                },
            }).ToList(),
        };
        nav.SelectionChanged += (_, _) =>
        {
            if (nav.SelectedIndex >= 0)
            {
                var selected = _pages[nav.SelectedIndex];
                if (selected is DestinationsPage destinations)
                {
                    destinations.UpdateShortening();
                }

                _view.Content = selected.View;
            }
        };

        // As in the window of Windows: the task's name above the pages, its revision under them, «Отмена» and
        // «Сохранить» under the open page.
        var heading = new TextBlock { Classes = { "title" }, Text = Title, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 2, 12, 8) };
        var revision = new TextBlock
        {
            Classes = { "small", "var" },
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16, 8, 16, 4),
            Text = isNew ? Strings.EditorNewTask
                : Strings.Format(Strings.EditorRevision, task.Revision, Describe.Time(task.UpdatedAt), task.UpdatedBy ?? "—"),
        };
        var pages = new DockPanel { Margin = new Thickness(8, 10, 8, 8) };
        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(revision, Dock.Bottom);
        pages.Children.Add(heading);
        pages.Children.Add(revision);
        pages.Children.Add(nav);

        _save = Ui.Save();
        _save.OnClick(SaveAsync, ex => Ui.Show(_error, ex.Message));
        _save.IsEnabled = monitor.CanEdit;
        _error.VerticalAlignment = VerticalAlignment.Center;
        _error.Margin = new Thickness(8, 0, 16, 0);
        var buttons = Ui.Horizontal(Ui.Outlined(Strings.ButtonCancel, Close), _save);
        Grid.SetColumn(buttons, 1);
        var bottom = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 8, 0, 8),
            Children = { _error, buttons },
        };

        var pane = new Border { Classes = { "pane" }, Margin = new Thickness(0, 8, 0, 0), Child = _view };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("210,*"),
            RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 8, 0),
            Children = { pages, pane, bottom },
        };
        Grid.SetRowSpan(pages, 2);
        Grid.SetColumn(pane, 1);
        Grid.SetColumn(bottom, 1);
        Grid.SetRow(bottom, 1);
        Content = grid;
        nav.SelectedIndex = Math.Max(0, _pages.FindIndex(p => p.Title == page));
    }

    /// <summary>The saved task, after OK; null when the window was closed without saving.</summary>
    public TaskDefinition? Saved { get; private set; }

    private async Task SaveAsync()
    {
        if (_saving)
        {
            return;
        }
        Ui.Show(_error, null);
        foreach (var page in _pages)
        {
            if (page.Check() is { } problem)
            {
                Ui.Show(_error, $"{page.Title}: {problem}");
                return;
            }
        }

        foreach (var page in _pages)
        {
            page.Save(_task);
        }

        if (_task.Enabled && _task.Sources.Count == 0 && _task.DbServers.Count == 0)
        {
            Ui.Show(_error, Strings.ErrorNoSources);
            return;
        }

        if ((_task.Enabled || _context.HasSnapshotSource) && _task.Destinations.Count == 0)
        {
            Ui.Show(_error, Strings.ErrorNoDestinations);
            return;
        }

        _saving = true;
        _save.IsEnabled = _view.IsEnabled = false;
        var previousPrompt = _monitor.AskPassword;
        _monitor.AskPassword = () => Dialogs.ProgramPassword(this, _monitor);
        try
        {
            if (_snapshotTask || _task.Sources.Any(s => s.SnapshotGrantId is not null))
            {
                Saved = await SnapshotWorkspace.SaveAsync(_context, _task, _baseRevision);
            }
            else
            {
                await _context.DatabaseAccounts.SaveAsync(_task.DbServers, input => _monitor.RequestAsync(
                    PipeProtocol.Methods.CredentialSave, input, IpcJsonContext.Default.CredentialInput, IpcJsonContext.Default.CredentialSaveResult));
                var result = await _monitor.RequestAsync(PipeProtocol.Methods.TaskSave, new TaskSaveRequest { Task = _task, BaseRevision = _baseRevision },
                    IpcJsonContext.Default.TaskSaveRequest, IpcJsonContext.Default.TaskSaveResult);
                Saved = result.Task;
            }
        }
        catch (ServiceUnavailableException ex)
        {
            Ui.Show(_error, ex.Message);
        }
        finally
        {
            _monitor.AskPassword = previousPrompt;
            _saving = false;
            _view.IsEnabled = true;
            _save.IsEnabled = _monitor.CanEdit;
        }
        if (Saved is not null)
        {
            Close();
        }
    }
}

/// <summary>What the pages share: the window (for dialogs), the service and the task as it was opened.</summary>
internal sealed class EditorContext(Window window, ServiceMonitor monitor, TaskDefinition task)
{
    public Window Window { get; } = window;

    public Window Owner => Window;

    public bool IsNew { get; init; }

    public ServiceMonitor Monitor { get; } = monitor;

    public TaskDefinition Task { get; } = task;

    public string TaskName { get; set; } = task.Name;

    public string? ProfileSid => Task.ProfileSid;

    public DatabaseAccounts DatabaseAccounts { get; } = new();

    public bool CanManageDatabaseAccounts { get; init; } = monitor.Status.Hello?.IsAdmin == true;

    /// <summary>The backup type chosen on the first page right now (other pages show what fits it).</summary>
    public string BackupType { get; set; } = task.BackupType;

    public event EventHandler? TypeChanged;

    public bool HasRemoteSource { get; private set; } = task.Sources.Any(s => s.Kind == SourceKinds.Ssh);

    public bool HasDatabases { get; private set; } = task.DbServers.Count > 0;

    public event EventHandler? SourcesChanged;

    public void SetDatabases(bool value)
    {
        if (HasDatabases != value)
        {
            HasDatabases = value;
            SourcesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool HasSnapshotSource { get; private set; } = task.Sources.Any(s => s.SnapshotGrantId is not null);

    public event EventHandler? SnapshotChanged;

    public void SetSources(List<TaskSource> sources)
    {
        HasRemoteSource = sources.Any(s => s.Kind == SourceKinds.Ssh);
        bool snapshot = sources.Any(s => s.SnapshotGrantId is not null);
        if (snapshot != HasSnapshotSource)
        {
            HasSnapshotSource = snapshot;
            SnapshotChanged?.Invoke(this, EventArgs.Empty);
        }
        SourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    public Credential? FindCredential(string? id) => id is null ? null :
        DatabaseAccounts.Find(id)?.Credential ?? Credentials.FirstOrDefault(c => Describe.SameId(c.Id, id));

    public string ArchiveFormat { get; set; } = task.Archive.Format;

    public void ChangeType(string type)
    {
        BackupType = type;
        TypeChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<Credential> Credentials => Monitor.Snapshot?.Credentials ?? [];

    public async Task<string?> PickFolderAsync(string title)
    {
        var folders = await Window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return (folders.Count > 0 ? folders[0].TryGetLocalPath() : null);
    }

    public async Task<string?> PickFileAsync(string title)
    {
        var files = await Window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
        return (files.Count > 0 ? files[0].TryGetLocalPath() : null);
    }
}

/// <summary>One page of the editor.</summary>
internal abstract class EditorPage(EditorContext context)
{
    protected EditorContext Context { get; } = context;

    public abstract string Title { get; }

    public abstract string Icon { get; }

    public abstract Control View { get; }

    /// <summary>What is wrong on the page, or null.</summary>
    public virtual string? Check() => null;

    /// <summary>Writes the fields into the task.</summary>
    public abstract void Save(TaskDefinition task);
}

internal sealed class BasicPage : EditorPage
{
    private static readonly string[] Types = [BackupTypes.Full, BackupTypes.Incremental, BackupTypes.Differential, BackupTypes.Mirror];
    private readonly TextBox _name;
    private readonly CheckBox _enabled;
    private readonly List<RadioButton> _types = [];
    private readonly CheckBox _forceEveryOn;
    private readonly NumericUpDown _forceEvery;
    private readonly CheckBox _forceWeekdayOn;
    private readonly ComboBox _forceWeekday;
    private readonly CheckBox _forceMonthDayOn;
    private readonly ComboBox _forceMonthDay;
    private readonly ComboBox _mirrorMode;
    private readonly NumericUpDown _safeDays;
    private readonly TextBox _comment;
    private readonly Control _forceSection;
    private readonly Control _forceRows;
    private readonly Control _mirrorRow;

    public BasicPage(EditorContext context)
        : base(context)
    {
        var task = context.Task;
        _name = Ui.TextBox(task.Name);
        _name.TextChanged += (_, _) => context.TaskName = _name.Text?.Trim() ?? string.Empty;
        _enabled = Ui.Check(Strings.EditorEnabled, task.Enabled);
        var typeHints = new Dictionary<string, (string Title, string Hint)>
        {
            [BackupTypes.Full] = (Strings.TypeFullTitle, Strings.TypeFullHint),
            [BackupTypes.Incremental] = (Strings.TypeIncrementalTitle, Strings.TypeIncrementalHint),
            [BackupTypes.Differential] = (Strings.TypeDifferentialTitle, Strings.TypeDifferentialHint),
            [BackupTypes.Mirror] = (Strings.TypeMirrorTitle, Strings.TypeMirrorHint),
        };
        var typePanel = new StackPanel { Spacing = 2 };
        foreach (string type in Types)
        {
            var radio = Ui.Radio("type", typeHints[type].Title, task.BackupType == type, typeHints[type].Hint);
            radio.IsCheckedChanged += (_, _) =>
            {
                if (radio.IsChecked == true)
                {
                    context.ChangeType(type);
                    ShowRows();
                }
            };
            _types.Add(radio);
            typePanel.Children.Add(radio);
        }

        // A forced full backup: every N-th run, on a weekday and/or on a day of the month (1–30 or the last day; a 31
        // means the last day too), as in the window of Windows.
        var force = task.ForceFull;
        _forceEveryOn = Ui.Check(Strings.ForceEvery, force.EveryRuns > 0);
        _forceEvery = Ui.Number(force.EveryRuns > 0 ? force.EveryRuns : 7, 2, 1000, 100);
        var dayNames = CultureInfo.CurrentCulture.DateTimeFormat.DayNames;
        _forceWeekdayOn = Ui.Check(Strings.ForceWeekday, force.Weekday is >= 1 and <= 7);
        _forceWeekday = Ui.Choice(Enumerable.Range(1, 7).Select(d => (d.ToString(CultureInfo.InvariantCulture), dayNames[d % 7])),
            (force.Weekday is >= 1 and <= 7 ? force.Weekday.Value : 7).ToString(CultureInfo.InvariantCulture), 200);
        _forceMonthDayOn = Ui.Check(Strings.ForceMonthDay, force.MonthDay is (>= 1 and <= 31) or (-1));
        _forceMonthDay = Ui.Choice(
            [.. Enumerable.Range(1, 30).Select(d => (d.ToString(CultureInfo.InvariantCulture), d.ToString(CultureInfo.CurrentCulture))), ("-1", Strings.LastDayOfMonth)],
            force.MonthDay switch
            {
                -1 or 31 => "-1",
                >= 1 and <= 30 => force.MonthDay.Value.ToString(CultureInfo.InvariantCulture),
                _ => "1",
            },
            200);
        _forceRows = Ui.Stack(
            Ui.Horizontal(_forceEveryOn, _forceEvery, new TextBlock { Text = Strings.ForceEveryRunsSuffix }),
            Ui.Horizontal(_forceWeekdayOn, _forceWeekday),
            Ui.Horizontal(_forceMonthDayOn, _forceMonthDay));
        _forceSection = Ui.Stack(Ui.Heading(Strings.EditorForceFull), _forceRows, Ui.Note(Strings.ForceFullNote));
        foreach (var check in (CheckBox[])[_forceEveryOn, _forceWeekdayOn, _forceMonthDayOn])
        {
            check.IsCheckedChanged += (_, _) => ShowRows();
        }

        _mirrorMode = Ui.Choice([(MirrorModes.Safe, Strings.MirrorSafe), (MirrorModes.Exact, Strings.MirrorExact)], task.MirrorMode ?? MirrorModes.Safe, 560);
        _safeDays = Ui.Number(task.Retention.SafeMirrorDays, 0, Math.Max(RetentionOptions.DaysLimit, task.Retention.SafeMirrorDays));
        _mirrorRow = Ui.Stack(_mirrorMode, Ui.Horizontal(_safeDays, new TextBlock { Text = Strings.MirrorSafeDays }), Ui.Note(Strings.MirrorNote));
        _comment = Ui.Lines([task.Comment], 70);
        _comment.TextWrapping = TextWrapping.Wrap;

        View = Ui.Page(
            Ui.Title(Strings.PageBasic),
            Ui.Row(Strings.EditorName, _name),
            Ui.Row(string.Empty, _enabled),
            Ui.Heading(Strings.EditorBackupType),
            typePanel,
            _mirrorRow,
            _forceSection,
            Ui.Heading(Strings.EditorComment),
            _comment);
        context.SnapshotChanged += (_, _) => UpdateSnapshot();
        UpdateSnapshot();
        ShowRows();
    }

    public override string Title => Strings.PageBasic;

    public override string Icon => "edit";

    public override Control View { get; }

    public override string? Check() => string.IsNullOrWhiteSpace(_name.Text) ? Strings.ErrorNameRequired : null;

    private void UpdateSnapshot()
    {
        foreach (var type in _types.Skip(1))
        {
            type.IsEnabled = !Context.HasSnapshotSource;
        }
        if (Context.HasSnapshotSource)
        {
            _types[0].IsChecked = true;
        }
    }

    public override void Save(TaskDefinition task)
    {
        task.Name = (_name.Text ?? string.Empty).Trim();
        task.Enabled = Ui.Read(_enabled);
        task.BackupType = Context.BackupType;
        task.MirrorMode = task.BackupType == BackupTypes.Mirror ? Ui.Read(_mirrorMode) : task.MirrorMode;
        if (task.BackupType == BackupTypes.Mirror && task.MirrorMode == MirrorModes.Safe)
        {
            task.Retention.SafeMirrorDays = Ui.Read(_safeDays);
        }
        task.ForceFull.EveryRuns = Ui.Read(_forceEveryOn) ? Ui.Read(_forceEvery) : 0;
        task.ForceFull.Weekday = Ui.Read(_forceWeekdayOn) ? int.Parse(Ui.Read(_forceWeekday), CultureInfo.InvariantCulture) : null;
        task.ForceFull.MonthDay = Ui.Read(_forceMonthDayOn) ? int.Parse(Ui.Read(_forceMonthDay), CultureInfo.InvariantCulture) : null;
        task.Comment = (_comment.Text ?? string.Empty).Trim();
    }

    private void ShowRows()
    {
        // Hidden for a mirror; shown but greyed for a full task, which is full every time anyway.
        _forceSection.IsVisible = Context.BackupType != BackupTypes.Mirror;
        _forceRows.IsEnabled = Context.BackupType is BackupTypes.Incremental or BackupTypes.Differential;
        _forceEvery.IsEnabled = Ui.Read(_forceEveryOn);
        _forceWeekday.IsEnabled = Ui.Read(_forceWeekdayOn);
        _forceMonthDay.IsEnabled = Ui.Read(_forceMonthDayOn);
        _mirrorRow.IsVisible = Context.BackupType == BackupTypes.Mirror;
    }
}

internal sealed class SourcesPage : EditorPage
{
    private readonly List<TaskSource> _sources;
    private readonly ListBox _list = Ui.List(200);
    private readonly CheckBox _recursive = Ui.Check(Strings.SourceRecursive, true);
    private readonly TextBox _include;
    private readonly TextBox _exclude;
    private readonly TextBox _excludeDirs;
    private readonly CheckBox _skipHidden;
    private readonly Button _addSnapshot;
    private readonly Button _remove;
    private readonly StackPanel _local;
    private readonly StackPanel _filters;
    private readonly TextBlock _snapshotNote = Ui.Note(DesktopStrings.SnapshotRules);
    private bool _filling;

    public SourcesPage(EditorContext context)
        : base(context)
    {
        var task = context.Task;
        _sources = task.Sources.Select(s => s).ToList();
        _include = Masks(task.Filters.Include, "*.docx; *.xlsx");
        _exclude = Masks(task.Filters.Exclude);
        _excludeDirs = Ui.Lines(task.Filters.ExcludeDirs, 80);
        _skipHidden = Ui.Check(MacStrings.FilterSkipHidden, task.Filters.SkipHidden);
        _list.SelectionChanged += (_, _) => ShowSelected();
        _recursive.IsCheckedChanged += (_, _) =>
        {
            if (!_filling && Selected is { Kind: SourceKinds.Folder or SourceKinds.Unc } source)
            {
                source.Recursive = Ui.Read(_recursive);
                Fill();
            }
        };

        var add = Ui.Tonal("create_new_folder", MacStrings.SourceAddFolder, () => { });
        ToolTip.SetTip(add, MacStrings.SourceMultiSelectHint);
        add.OnClick(AddFolderAsync);
        var addFile = Ui.Tonal("note_add", MacStrings.SourceAddFile, () => { });
        ToolTip.SetTip(addFile, MacStrings.SourceMultiSelectHint);
        addFile.OnClick(AddFileAsync);
        var addNetwork = Ui.Tonal("lan", MacStrings.SourceAddNetwork, () => { });
        addNetwork.OnClick(AddNetworkAsync);
        var edit = Ui.Text(Strings.ButtonEdit, () => { });
        edit.OnClick(EditAsync, ex => Safe.Run(() => Dialogs.Show(Context.Window, ex.Message)));
        _remove = Ui.Text(Strings.ButtonRemove, Remove);
        _local = Ui.Horizontal(add, addFile, addNetwork);
        _addSnapshot = Ui.Tonal("lan", DesktopStrings.SnapshotAdd, () => { });
        _addSnapshot.OnClick(SnapshotAsync, ex => Safe.Run(() => Dialogs.Show(Context.Window, ex.Message)));

        var notes = new StackPanel();
        if (_sources.Any(s => s.Kind == SourceKinds.Ssh && s.SnapshotGrantId is null))
        {
            notes.Children.Add(Ui.Note(DesktopStrings.SnapshotLive + Environment.NewLine + MacStrings.SourceRemoteKept));
        }

        context.SourcesChanged += (_, _) => _addSnapshot.IsEnabled =
            _sources.Count == 0 && !context.HasDatabases && context.Monitor.Status.Hello?.IsAdmin == true;

        _filters = Ui.Stack(
            Ui.Heading(MacStrings.FiltersHeading),
            Ui.Row(MacStrings.FilterInclude, _include, _include.AcceptsReturn ? Strings.FiltersNote : MacStrings.FilterIncludeNote),
            Ui.Row(MacStrings.FilterExclude, _exclude, _exclude.AcceptsReturn ? Strings.FiltersNote : MacStrings.FilterExcludeNote),
            Ui.Row(MacStrings.FilterExcludeDirs, _excludeDirs, MacStrings.FilterExcludeDirsNote),
            Ui.Row(string.Empty, _skipHidden));
        View = Ui.Page(
            Ui.Title(Strings.PageSources),
            Ui.Note(MacStrings.SourcesNote),
            _list,
            Ui.Actions(_local, edit, _remove),
            _addSnapshot,
            _snapshotNote,
            _recursive,
            notes,
            _filters);
        Fill();
    }

    public override string Title => Strings.PageSources;

    public override string Icon => "folder";

    public override Control View { get; }

    private TaskSource? Selected => _list.SelectedIndex >= 0 && _list.SelectedIndex < _sources.Count ? _sources[_list.SelectedIndex] : null;

    public override void Save(TaskDefinition task)
    {
        task.Sources = _sources;
        if (Context.HasSnapshotSource)
        {
            task.Filters = new TaskFilters { Exclude = [], SkipSystem = false, SkipTemp = false };
            task.ForceFull = new ForceFullOptions();
            return;
        }
        task.Filters.Include = FilterText.Read(_include.Text ?? string.Empty, _include.AcceptsReturn, task.Filters.Include);
        task.Filters.Exclude = FilterText.Read(_exclude.Text ?? string.Empty, _exclude.AcceptsReturn, task.Filters.Exclude);
        task.Filters.ExcludeDirs = FilterText.Read(_excludeDirs.Text ?? string.Empty, true, task.Filters.ExcludeDirs);
        task.Filters.SkipHidden = Ui.Read(_skipHidden);
    }

    /// <summary>A path a source or destination can have on macOS: from the root, or //server/share.</summary>
    internal static string? PathProblem(string path, bool network)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Strings.ErrorPathRequired;
        }

        bool isNetwork = path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal);
        return network && !isNetwork ? Strings.Format(MacStrings.ErrorNotNetwork, path)
            : !network && isNetwork ? Strings.Format(Strings.ErrorUncNeedsNetwork, path)
            : !network && !Core.Backup.PathVariables.LooksAbsolute(path) ? Strings.Format(MacStrings.ErrorPathNotAbsolute, path)
            : null;
    }

    private static TextBox Masks(List<string> masks, string? hint = null) =>
        FilterText.NeedsLines(masks) ? Ui.Lines(masks, 80) : Ui.TextBox(FilterText.Display(masks, multiline: false), hint);

    private void Fill()
    {
        int index = _list.SelectedIndex;
        Context.SetSources(_sources);
        _local.IsEnabled = !Context.HasRemoteSource;
        _addSnapshot.IsVisible = Context.IsNew;
        _snapshotNote.IsVisible = Context.HasSnapshotSource;
        _remove.IsEnabled = !Context.HasSnapshotSource || Context.IsNew;
        _filters.IsVisible = _recursive.IsVisible = !Context.HasSnapshotSource;
        _list.ItemsSource = _sources.Select(DescribeSource).ToList();
        _list.SelectedIndex = Context.HasSnapshotSource ? 0 : Math.Min(index, _sources.Count - 1);
        ShowSelected();
    }

    private static string DescribeSource(TaskSource source) => source.Kind switch
    {
        SourceKinds.Ssh when source.SnapshotGrantId is not null => Describe.SnapshotSource(source) + " · " + source.User,
        SourceKinds.Ssh => $"{Strings.Format(MacStrings.SourceLinux, source.Host)}",
        SourceKinds.File => source.Path,
        _ => source.Recursive ? source.Path : Strings.Format(Strings.CardNotRecursive, source.Path),
    };

    private void ShowSelected()
    {
        _filling = true;
        var source = Selected;
        _recursive.IsEnabled = source is { Kind: SourceKinds.Folder or SourceKinds.Unc };
        _recursive.IsChecked = source?.Recursive ?? true;
        _filling = false;
    }

    private async Task AddFolderAsync()
    {
        var folders = await Context.Window.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = MacStrings.SourceAddFolder, AllowMultiple = true });
        AddSources(folders.Select(item => item.TryGetLocalPath()).OfType<string>(), SourceKinds.Folder);
    }

    private async Task AddFileAsync()
    {
        var files = await Context.Window.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions { Title = MacStrings.SourceAddFile, AllowMultiple = true });
        AddSources(files.Select(item => item.TryGetLocalPath()).OfType<string>(), SourceKinds.File);
    }

    internal void AddSources(IEnumerable<string> paths, string kind)
    {
        int initialCount = _sources.Count;
        bool folder = kind == SourceKinds.Folder;
        foreach (string path in paths)
        {
            _sources.Add(new TaskSource { Kind = kind, Path = folder ? Path.TrimEndingDirectorySeparator(path) : path, Recursive = folder });
        }

        if (_sources.Count > initialCount)
        {
            Fill();
            _list.SelectedIndex = _sources.Count - 1;
        }
    }

    private async Task AddNetworkAsync()
    {
        if (await NetworkDialog.Show(Context, MacStrings.SourceNetworkTitle, null, null) is { } chosen)
        {
            _sources.Add(new TaskSource { Kind = SourceKinds.Unc, Path = chosen.Path, CredentialId = chosen.CredentialId });
            Fill();
            _list.SelectedIndex = _sources.Count - 1;
        }
    }

    private async Task EditAsync()
    {
        if (Selected?.SnapshotGrantId is not null)
        {
            await SnapshotAsync();
            return;
        }
        if (Selected is not { } source || source.Kind == SourceKinds.Ssh)
        {
            return;
        }

        if (source.Kind == SourceKinds.Unc)
        {
            if (await NetworkDialog.Show(Context, MacStrings.SourceNetworkTitle, source.Path, source.CredentialId) is { } chosen)
            {
                source.Path = chosen.Path;
                source.CredentialId = chosen.CredentialId;
                Fill();
            }

            return;
        }

        string? path = await Dialogs.AskText(Context.Window, Strings.SourceEditTitle, Strings.SourcePath, source.Path, multiline: true);
        if (path is null)
        {
            return;
        }

        if (PathProblem(path, network: false) is { } problem)
        {
            await Dialogs.Show(Context.Window, problem);
            return;
        }

        source.Path = path;
        Fill();
    }

    private async Task SnapshotAsync()
    {
        if (Context.HasDatabases || (_sources.Count == 0 ? !Context.IsNew : _sources is not [{ SnapshotGrantId: not null }]))
        {
            return;
        }
        if (await SnapshotSourceDialog.OpenAsync(Context.Window, Context.Monitor, _sources.FirstOrDefault()) is { Source: { } source })
        {
            _sources.Clear();
            _sources.Add(source);
            Fill();
        }
    }

    private void Remove()
    {
        if (Selected is { } source && (Context.IsNew || source.SnapshotGrantId is null))
        {
            _sources.Remove(source);
            Fill();
        }
    }
}

/// <summary>A network folder (SMB) and the account to open it with.</summary>
internal static class NetworkDialog
{
    public static async Task<(string Path, string? CredentialId)?> Show(EditorContext context, string title, string? path, string? credentialId)
    {
        var dialog = new DialogWindow(title, 600);
        var box = Ui.TextBox(path, "//nas/backup/office");
        var account = new AccountPicker(context, CredentialKinds.Windows, credentialId, allowNone: true);
        var error = Ui.Error();
        dialog.Body.Children.Add(Ui.Row(Strings.SourcePath, box, MacStrings.NetworkPathNote, 150));
        dialog.Body.Children.Add(Ui.Row(Strings.DestinationAccount, account.View, MacStrings.NetworkAccountNote, 150));
        dialog.Body.Children.Add(error);
        dialog.AddButton(Strings.ButtonCancel, () => dialog.Close(null));
        dialog.AddButton(Strings.ButtonOk, () =>
        {
            string text = (box.Text ?? string.Empty).Trim().Replace('\\', '/');
            if (SourcesPage.PathProblem(text, network: true) is { } problem)
            {
                Ui.Show(error, problem);
                return;
            }

            dialog.Close(new NetworkChoice(text, account.SelectedId));
        }, main: true);
        return await dialog.ShowDialog<NetworkChoice?>(context.Window) is { } choice ? (choice.Path, choice.CredentialId) : null;
    }

    private sealed record NetworkChoice(string Path, string? CredentialId);
}

/// <summary>A drop-down of the stored accounts of one kind, with «Add…».</summary>
internal sealed class AccountPicker
{
    private readonly EditorContext _context;
    private readonly string _kind;
    private readonly bool _allowNone;
    private readonly Window _owner;
    private readonly ComboBox _box = new() { Width = 300 };
    private List<Credential> _accounts = [];

    public AccountPicker(EditorContext context, string kind, string? selected, bool allowNone, Window? owner = null)
    {
        _context = context;
        _kind = kind;
        _allowNone = allowNone;
        _owner = owner ?? context.Window;
        string action = CredentialKinds.IsCloud(kind) ? Strings.CloudConnectButton : Strings.ButtonAddAccount;
        var add = Ui.Tonal("person_add", action, () => { });
        add.IsEnabled = context.Monitor.Status.Hello?.IsAdmin == true;
        add.OnClick(AddAsync);
        View = Ui.Horizontal(_box, add);
        Fill(selected);
    }

    public Control View { get; }

    public string? SelectedId
    {
        get
        {
            int index = _box.SelectedIndex - (_allowNone ? 1 : 0);
            return index >= 0 && index < _accounts.Count ? _accounts[index].Id : null;
        }
    }

    private void Fill(string? selected)
    {
        _accounts = _context.Credentials.Where(c => c.Kind == _kind).OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (selected is not null && _accounts.All(c => !string.Equals(c.Id, selected, StringComparison.OrdinalIgnoreCase)))
        {
            _accounts.Add(new Credential { Id = selected, Kind = _kind, User = Strings.AccountUnknown });
        }

        var items = new List<string>();
        if (_allowNone)
        {
            items.Add(Strings.AccountNone);
        }

        items.AddRange(_accounts.Select(c => c.DisplayName));
        _box.ItemsSource = items;
        int index = _accounts.FindIndex(c => string.Equals(c.Id, selected, StringComparison.OrdinalIgnoreCase));
        _box.SelectedIndex = index >= 0 ? index + (_allowNone ? 1 : 0) : 0;
    }

    private async Task AddAsync()
    {
        if (await Dialogs.EditAccount(_owner, _context.Monitor, _kind, null) is { } saved)
        {
            // The snapshot with the new account comes a moment later; show it at once.
            _accounts.Add(saved);
            var items = (List<string>)_box.ItemsSource!;
            items.Add(saved.DisplayName);
            _box.ItemsSource = null;
            _box.ItemsSource = items;
            _box.SelectedIndex = items.Count - 1;
        }
    }
}

internal sealed class DestinationsPage : EditorPage
{
    internal static string KindText(string kind) => DestinationDialog.KindTitle(kind);

    private readonly List<TaskDestination> _destinations;
    private readonly ListBox _list = Ui.List(240);
    private readonly CheckBox _shorten;
    private readonly StackPanel _shortenRow;

    public DestinationsPage(EditorContext context)
        : base(context)
    {
        _destinations = context.Task.Destinations.ToList();
        _shorten = Ui.Check(MacStrings.ShortenPaths, context.Task.Layout.ShortenIncompatiblePaths);
        _shortenRow = Ui.Stack(_shorten, Ui.Note(MacStrings.ShortenPathsHelp));
        var add = Ui.Tonal("add", Strings.ButtonAdd, () => { });
        add.OnClick(AddAsync);
        var edit = Ui.Text(Strings.ButtonEdit, () => { });
        edit.OnClick(EditAsync);
        var remove = Ui.Text(Strings.ButtonRemove, Remove);
        _list.DoubleTapped += (_, _) => Safe.Run(EditAsync);
        View = Ui.Page(
            Ui.Title(Strings.PageDestinations),
            Ui.Note(Strings.DestinationsNote),
            _list,
            Ui.Horizontal(add, edit, remove),
            _shortenRow);
        Fill();
    }

    public override string Title => Strings.PageDestinations;

    public override string Icon => "save";

    public override Control View { get; }

    internal void UpdateShortening() => _shortenRow.IsVisible = CanShorten;

    public override string? Check() =>
        Context.HasSnapshotSource && _destinations.Any(d => Core.Backup.PathVariables.HasVariables(d.Path))
            ? DesktopStrings.SnapshotDestinationPath : null;

    private bool CanShorten => Context.BackupType != BackupTypes.Mirror && !Context.HasRemoteSource
        && Context.ArchiveFormat == ArchiveFormats.None && _destinations.Any(d => DestinationKinds.IsFileSystem(d.Kind));

    public override void Save(TaskDefinition task)
    {
        task.Destinations = _destinations;
        task.Layout.ShortenIncompatiblePaths = CanShorten && Ui.Read(_shorten);
    }

    private void Fill()
    {
        int index = _list.SelectedIndex;
        UpdateShortening();
        _list.ItemsSource = _destinations.Select(d => DestinationDialog.KindTitle(d.Kind) + " — " + Describe.Destination(d)).ToList();
        _list.SelectedIndex = Math.Min(index, _destinations.Count - 1);
    }

    private async Task AddAsync()
    {
        if (await DestinationDialog.Show(Context, new TaskDestination()) is { } destination)
        {
            _destinations.Add(destination);
            Fill();
        }
    }

    private async Task EditAsync()
    {
        int index = _list.SelectedIndex;
        if (index < 0 || index >= _destinations.Count)
        {
            return;
        }

        if (await DestinationDialog.Show(Context, _destinations[index]) is { } destination)
        {
            _destinations[index] = destination;
            Fill();
        }
    }

    private void Remove()
    {
        int index = _list.SelectedIndex;
        if (index >= 0 && index < _destinations.Count)
        {
            _destinations.RemoveAt(index);
            Fill();
        }
    }
}

internal sealed class SchedulePage : EditorPage
{
    private static readonly string[] Types = [ScheduleTypes.Daily, ScheduleTypes.Weekly, ScheduleTypes.Monthly, ScheduleTypes.Interval, ScheduleTypes.Manual];
    private readonly ComboBox _type;
    private readonly TextBox _times;
    private readonly List<CheckBox> _weekdays = [];
    private readonly TextBox _monthDays;
    private readonly NumericUpDown _interval;
    private readonly CheckBox _catchUp;
    private readonly Control _timesRow;
    private readonly Control _weekdaysRow;
    private readonly Control _monthRow;
    private readonly Control _intervalRow;

    public SchedulePage(EditorContext context)
        : base(context)
    {
        var schedule = context.Task.Schedule;
        _type = Ui.Choice(
        [
            (ScheduleTypes.Daily, Strings.ScheduleDaily), (ScheduleTypes.Weekly, Strings.ScheduleWeekly), (ScheduleTypes.Monthly, Strings.ScheduleMonthly),
            (ScheduleTypes.Interval, Strings.ScheduleByInterval), (ScheduleTypes.Manual, Strings.ScheduleManual),
        ], schedule.Type);
        _times = Ui.TextBox(string.Join(", ", schedule.Times), "21:30", 220);
        var days = new WrapPanel();
        var culture = CultureInfo.CurrentCulture;
        for (int day = 1; day <= 7; day++)
        {
            var name = culture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)(day % 7));
            var box = Ui.Check(name, (schedule.DaysOfWeek.Count == 0 && schedule.Type != ScheduleTypes.Weekly) || schedule.DaysOfWeek.Contains(day));
            box.Margin = new Thickness(0, 0, 12, 0);
            _weekdays.Add(box);
            days.Children.Add(box);
        }

        _monthDays = Ui.TextBox(string.Join(", ", schedule.DaysOfMonth.Select(d => d == -1 ? MacStrings.ScheduleLastDay : d.ToString(CultureInfo.InvariantCulture))), "1, 15", 220);
        _interval = Ui.Number(schedule.IntervalMinutes > 0 ? schedule.IntervalMinutes : 60, 1, 1440);
        _catchUp = Ui.Check(Strings.ScheduleCatchUp, schedule.CatchUp);
        _timesRow = Ui.Row(Strings.ScheduleTimes, _times, Strings.ScheduleTimesHelp);
        _weekdaysRow = Ui.Row(Strings.ScheduleWeekdays, days);
        _monthRow = Ui.Row(Strings.ScheduleMonthDays, _monthDays, MacStrings.ScheduleMonthDaysNote);
        _intervalRow = Ui.Row(Strings.ScheduleInterval, Ui.Horizontal(_interval, new TextBlock { Text = MacStrings.Minutes }));
        _type.SelectionChanged += (_, _) => ShowRows();
        View = Ui.Page(
            Ui.Title(Strings.PageSchedule),
            Ui.Row(Strings.ScheduleType, _type),
            _timesRow,
            _weekdaysRow,
            _monthRow,
            _intervalRow,
            Ui.Row(string.Empty, _catchUp, Strings.ScheduleCatchUpHelp),
            Ui.Note(Strings.ScheduleTimeZoneNote));
        ShowRows();
    }

    public override string Title => Strings.PageSchedule;

    public override string Icon => "schedule";

    public override Control View { get; }

    private string Type => Ui.Read(_type);

    public override string? Check()
    {
        if (Type is ScheduleTypes.Daily or ScheduleTypes.Weekly or ScheduleTypes.Monthly)
        {
            var times = Times();
            if (times.Count == 0)
            {
                return Strings.ErrorNoTimes;
            }

            if (times.FirstOrDefault(t => Core.Scheduling.ScheduleCalculator.ParseTime(t) is null) is { } bad)
            {
                return Strings.Format(Strings.ErrorBadTime, bad);
            }
        }

        if (Type is ScheduleTypes.Daily or ScheduleTypes.Weekly or ScheduleTypes.Interval && !_weekdays.Any(Ui.Read))
        {
            return Strings.ErrorNoWeekdays;
        }

        return Type == ScheduleTypes.Monthly && MonthDays() is not { Count: > 0 } ? Strings.ErrorNoMonthDays : null;
    }

    public override void Save(TaskDefinition task)
    {
        var schedule = task.Schedule;
        schedule.Type = Type;
        if (Type is ScheduleTypes.Daily or ScheduleTypes.Weekly or ScheduleTypes.Monthly)
        {
            schedule.Times = Times();
        }

        if (Type is ScheduleTypes.Daily or ScheduleTypes.Weekly or ScheduleTypes.Interval)
        {
            // An empty filter in an older daily or interval schedule means all days.
            // Preserve it when nothing changed so a save does not reset the last run slot.
            var days = Enumerable.Range(1, 7).Where(d => Ui.Read(_weekdays[d - 1])).ToList();
            if (Type == ScheduleTypes.Weekly || schedule.DaysOfWeek.Count != 0 || days.Count != 7)
            {
                schedule.DaysOfWeek = days;
            }
        }

        if (Type == ScheduleTypes.Monthly)
        {
            schedule.DaysOfMonth = MonthDays() ?? [];
        }

        if (Type == ScheduleTypes.Interval)
        {
            schedule.IntervalMinutes = Ui.Read(_interval);
        }

        schedule.CatchUp = Ui.Read(_catchUp);
    }

    private List<string> Times() =>
        (_times.Text ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>1–31 and -1 (the last day); null when something is not a day.</summary>
    private List<int>? MonthDays()
    {
        var days = new List<int>();
        foreach (string part in (_monthDays.Text ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Equals(MacStrings.ScheduleLastDay, StringComparison.OrdinalIgnoreCase) || part == "-1")
            {
                days.Add(-1);
            }
            else if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int day) && day is >= 1 and <= 31)
            {
                days.Add(day);
            }
            else
            {
                return null;
            }
        }

        return days.Distinct().ToList();
    }

    private void ShowRows()
    {
        string type = Type;
        _timesRow.IsVisible = type is ScheduleTypes.Daily or ScheduleTypes.Weekly or ScheduleTypes.Monthly;
        _weekdaysRow.IsVisible = type is ScheduleTypes.Daily or ScheduleTypes.Weekly or ScheduleTypes.Interval;
        _monthRow.IsVisible = type == ScheduleTypes.Monthly;
        _intervalRow.IsVisible = type == ScheduleTypes.Interval;
        _catchUp.IsEnabled = type != ScheduleTypes.Manual;
    }
}

internal sealed class ArchivePage : EditorPage
{
    private readonly RadioButton _none;
    private readonly RadioButton _zip;
    private readonly RadioButton _sevenZip;
    private readonly ComboBox _level;
    private readonly ComboBox _dictionary;
    private readonly ComboBox _threads;
    private readonly int? _physicalCores;
    private readonly StackPanel _compression;
    private readonly TextBlock _estimate = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly NumericUpDown _split;
    private readonly CheckBox _encrypt;
    private readonly CheckBox _encryptNames;
    private readonly TextBlock _passwordState = new() { Classes = { "small", "var" }, VerticalAlignment = VerticalAlignment.Center };
    private readonly NumericUpDown _verifyRuns;
    private readonly NumericUpDown _verifyDays;
    private readonly TextBlock _mirrorNote = Ui.Note(Strings.ArchiveMirrorNote);
    private readonly StackPanel _options;
    private string? _passwordId;

    public ArchivePage(EditorContext context)
        : base(context)
    {
        var archive = context.Task.Archive;
        _passwordId = archive.PasswordCredentialId;
        _none = Ui.Radio("format", Strings.ArchiveNone, archive.Format == ArchiveFormats.None);
        _zip = Ui.Radio("format", Strings.ArchiveZip, archive.Format == ArchiveFormats.Zip, MacStrings.ArchiveZipHelp);
        _sevenZip = Ui.Radio("format", Strings.ArchiveSevenZip, archive.Format == ArchiveFormats.SevenZip, Strings.ArchiveSevenZipHelp);
        _level = Ui.Choice(Enumerable.Range(0, 10).Select(level => (Value(level), level switch
        {
            0 => Strings.ArchiveLevel0,
            1 => Strings.ArchiveLevel1,
            5 => Strings.ArchiveLevel5,
            9 => Strings.ArchiveLevel9,
            _ => level.ToString(CultureInfo.CurrentCulture),
        })), Value(Math.Clamp(archive.Level, 0, 9)));
        _physicalCores = context.Monitor.Snapshot?.SevenZipPhysicalCores ?? MacCompressionResources.PhysicalCores;
        int manualThreads = Math.Clamp(archive.SevenZipThreads.GetValueOrDefault(), 0, SevenZipCompression.MaxThreads);
        int maxThreads = Math.Min(SevenZipCompression.MaxThreads, Math.Max(Environment.ProcessorCount, manualThreads));
        string autoThreads = _physicalCores is { } cores ? Strings.Format(MacStrings.ArchiveAutoCores, cores) : MacStrings.ArchiveAuto;
        _threads = Ui.Choice([(Value(0), autoThreads), .. Enumerable.Range(1, maxThreads)
            .Select(threads => (Value(threads), threads.ToString(CultureInfo.CurrentCulture)))], Value(manualThreads));
        _dictionary = Ui.Choice([(Value(0), MacStrings.ArchiveAuto), .. DictionaryChoices()], Value(archive.SevenZipDictionaryBytes.GetValueOrDefault()));
        var help = Ui.Help(MacStrings.ArchiveMemoryHelp);
        help.VerticalAlignment = VerticalAlignment.Center;
        help.Margin = new Thickness(0);
        var estimate = new Border
        {
            Classes = { "archive-estimate" },
            Child = Ui.Horizontal(_estimate, help),
        };
        _compression = Ui.Stack(Ui.Row(MacStrings.ArchiveDictionary, _dictionary), Ui.Row(MacStrings.ArchiveThreads, _threads), estimate);
        _level.SelectionChanged += (_, _) => UpdateCompression();
        _dictionary.SelectionChanged += (_, _) => UpdateCompression();
        _threads.SelectionChanged += (_, _) => UpdateCompression();
        _split = Ui.Number(archive.SplitMb, 0, 1_000_000);
        _encrypt = Ui.Check(Strings.ArchiveEncrypt, archive.Encrypt);
        _encryptNames = Ui.Check(Strings.ArchiveEncryptNames, archive.EncryptNames);
        var setPassword = Ui.Text(Strings.ArchiveSetPassword, () => { });
        setPassword.IsEnabled = context.Monitor.Status.Hello?.IsAdmin == true;
        setPassword.OnClick(SetPasswordAsync);
        _verifyRuns = Ui.Number(context.Task.Verify.EveryRuns, 0, 1000);
        _verifyDays = Ui.Number(context.Task.Verify.StoredEveryDays, 0, 3650);
        foreach (var radio in new[] { _none, _zip, _sevenZip })
        {
            radio.IsCheckedChanged += (_, _) => ShowRows();
        }

        _encrypt.IsCheckedChanged += (_, _) => ShowRows();
        context.TypeChanged += (_, _) => ShowRows();
        context.SnapshotChanged += (_, _) => ShowRows();
        _options = Ui.Stack(
            Ui.Row(Strings.ArchiveLevel, _level, Strings.ArchiveLevelHelp),
            _compression,
            Ui.Row(Strings.ArchiveSplit, Ui.Horizontal(_split, new TextBlock { Text = Strings.ArchiveMb }), Strings.ArchiveSplitHelp),
            Ui.Heading(Strings.ArchiveEncryption),
            _encrypt,
            Ui.Horizontal(setPassword, _passwordState),
            _encryptNames,
            Ui.Note(Strings.ArchivePasswordWarning));
        View = Ui.Page(
            Ui.Title(Strings.PageArchive),
            _mirrorNote,
            Ui.Heading(Strings.ArchiveFormat),
            _none,
            _zip,
            _sevenZip,
            _options,
            Ui.Heading(Strings.ArchiveVerify),
            Ui.Row(Strings.VerifyEveryRuns, _verifyRuns, Strings.VerifyEveryRunsHelp, 300),
            Ui.Row(Strings.VerifyStoredDays, _verifyDays, Strings.VerifyStoredDaysHelp, 300));
        ShowRows();
    }

    public override string Title => Strings.PageArchive;

    public override string Icon => "folder_zip";

    public override Control View { get; }

    private string Format => _zip.IsChecked == true ? ArchiveFormats.Zip : _sevenZip.IsChecked == true ? ArchiveFormats.SevenZip : ArchiveFormats.None;

    public override string? Check() =>
        Format != ArchiveFormats.None && Context.BackupType != BackupTypes.Mirror && Ui.Read(_encrypt) && _passwordId is null
            ? Strings.ArchivePasswordRequired : null;

    public override void Save(TaskDefinition task)
    {
        var archive = task.Archive;
        archive.Format = Context.BackupType == BackupTypes.Mirror ? ArchiveFormats.None : Format;
        archive.Level = ReadNumber(_level);
        if (archive.Format == ArchiveFormats.SevenZip)
        {
            archive.SevenZipDictionaryBytes = ReadOptional(_dictionary);
            archive.SevenZipThreads = ReadOptional(_threads);
        }

        archive.SplitMb = Format == ArchiveFormats.SevenZip ? Ui.Read(_split) : 0;
        archive.Encrypt = archive.Format != ArchiveFormats.None && Ui.Read(_encrypt);
        archive.EncryptNames = archive.Format == ArchiveFormats.SevenZip && archive.Encrypt && Ui.Read(_encryptNames);
        archive.PasswordCredentialId = archive.Encrypt ? _passwordId : archive.PasswordCredentialId;
        task.Verify.EveryRuns = Ui.Read(_verifyRuns);
        task.Verify.StoredEveryDays = Ui.Read(_verifyDays);
    }

    private void ShowRows()
    {
        bool mirror = Context.BackupType == BackupTypes.Mirror;
        Context.ArchiveFormat = mirror ? ArchiveFormats.None : Format;
        _mirrorNote.IsVisible = mirror;
        _none.IsEnabled = _zip.IsEnabled = _sevenZip.IsEnabled = !mirror;
        _verifyRuns.IsEnabled = !Context.HasSnapshotSource;
        if (Context.HasSnapshotSource)
        {
            _verifyRuns.Value = 1;
            _sevenZip.IsEnabled = false;
            if (Format == ArchiveFormats.SevenZip)
            {
                _zip.IsChecked = true;
            }
        }
        _options.IsVisible = !mirror && Format != ArchiveFormats.None;
        _split.IsEnabled = Format == ArchiveFormats.SevenZip;
        _encryptNames.IsEnabled = Format == ArchiveFormats.SevenZip && Ui.Read(_encrypt);
        UpdateCompression();
        _passwordState.Text = _passwordId is null ? Strings.ArchivePasswordNotSet : Strings.ArchivePasswordSet;
    }

    private void UpdateCompression()
    {
        int level = ReadNumber(_level);
        _compression.IsVisible = Format == ArchiveFormats.SevenZip && Context.BackupType != BackupTypes.Mirror && level > 0;
        if (_compression.IsVisible)
        {
            long bytes = SevenZipCompression.Estimate(level, ReadOptional(_dictionary), ReadOptional(_threads), _physicalCores ?? 1);
            _estimate.Text = Strings.Format(MacStrings.ArchiveMemoryEstimate, Sizes.Format(bytes));
        }
    }

    private static IEnumerable<(string Value, string Text)> DictionaryChoices()
    {
        for (long bytes = SevenZipCompression.MinDictionaryBytes; bytes <= SevenZipCompression.MaxDictionaryBytes; bytes *= 2)
        {
            yield return (Value((int)bytes), Sizes.Format(bytes));
        }
    }

    private static string Value(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static int ReadNumber(ComboBox box) =>
        int.TryParse(Ui.Read(box), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0;

    private static int? ReadOptional(ComboBox box) => ReadNumber(box) is var value && value > 0 ? value : null;

    private async Task SetPasswordAsync()
    {
        if (Context.Monitor.Status.Hello?.IsAdmin != true
            || await Dialogs.NewPassword(Context.Window, Strings.ArchivePasswordTitle, Strings.ArchivePasswordChangeNote) is not { } password)
        {
            return;
        }

        var credential = new Credential
        {
            Id = Context.HasSnapshotSource ? TaskDefinition.NewId() : _passwordId ?? TaskDefinition.NewId(),
            Kind = CredentialKinds.ArchivePassword,
            User = Strings.Format(Strings.ArchivePasswordName, string.IsNullOrWhiteSpace(Context.Task.Name) ? Strings.ArchivePasswordNewTask : Context.Task.Name),
        };
        try
        {
            var saved = await Context.Monitor.RequestAsync(PipeProtocol.Methods.CredentialSave, new CredentialInput { Credential = credential, Password = password },
                IpcJsonContext.Default.CredentialInput, IpcJsonContext.Default.CredentialSaveResult);
            _passwordId = saved.Credential.Id;
            ShowRows();
        }
        catch (ServiceUnavailableException ex)
        {
            await Dialogs.Show(Context.Window, ex.Message);
        }
    }
}

internal sealed class RetentionPage : EditorPage
{
    private readonly RadioButton _none;
    private readonly RadioButton _count;
    private readonly RadioButton _age;
    private readonly RadioButton _gfs;
    private readonly NumericUpDown _keepFull;
    private readonly NumericUpDown _maxAge;
    private readonly NumericUpDown _daily;
    private readonly NumericUpDown _weekly;
    private readonly NumericUpDown _monthly;
    private readonly CheckBox _separate;
    private readonly TextBox _template;
    private readonly CheckBox _keepTop;
    private readonly TextBlock _mirrorNote = Ui.Note(Strings.RetentionMirrorNote);
    private readonly StackPanel _rules;

    public RetentionPage(EditorContext context)
        : base(context)
    {
        var retention = context.Task.Retention;
        var layout = context.Task.Layout;
        _none = Ui.Radio("keep", Strings.RetentionNone, retention.Mode == RetentionModes.None);
        _count = Ui.Radio("keep", Strings.RetentionCount, retention.Mode == RetentionModes.Count);
        _age = Ui.Radio("keep", Strings.RetentionAge, retention.Mode == RetentionModes.Age);
        _gfs = Ui.Radio("keep", Strings.RetentionGfs, retention.Mode == RetentionModes.Gfs);
        // Opening an older task must never shorten its retention, even when it exceeds today's limits.
        _keepFull = Ui.Number(retention.KeepFull, 1, Math.Max(RetentionOptions.CountLimit, retention.KeepFull));
        _maxAge = Ui.Number(retention.MaxAgeDays > 0 ? retention.MaxAgeDays : 90, 1, Math.Max(RetentionOptions.DaysLimit, retention.MaxAgeDays));
        _daily = Ui.Number(retention.Gfs.Daily, 0, Math.Max(RetentionOptions.CountLimit, retention.Gfs.Daily));
        _weekly = Ui.Number(retention.Gfs.Weekly, 0, Math.Max(RetentionOptions.CountLimit, retention.Gfs.Weekly));
        _monthly = Ui.Number(retention.Gfs.Monthly, 0, Math.Max(RetentionOptions.CountLimit, retention.Gfs.Monthly));
        _separate = Ui.Check(Strings.SeparateFolders, layout.SeparateFolders);
        _template = Ui.TextBox(layout.NameTemplate);
        _keepTop = Ui.Check(Strings.KeepTopDir, layout.KeepTopDir);
        context.TypeChanged += (_, _) => ShowRows();
        context.SnapshotChanged += (_, _) => ShowRows();
        _rules = Ui.Stack(
            _none,
            Ui.Horizontal(_count, _keepFull, new TextBlock { Text = Strings.RetentionCountSuffix }),
            Ui.Note(Strings.RetentionCountHint),
            Ui.Horizontal(_age, _maxAge, new TextBlock { Text = Strings.RetentionAgeSuffix }),
            Ui.Note(Strings.RetentionAgeHint),
            _gfs,
            Ui.Horizontal(new TextBlock { Text = Strings.GfsDaily }, _daily, new TextBlock { Text = Strings.GfsWeekly }, _weekly,
                new TextBlock { Text = Strings.GfsMonthly }, _monthly),
            Ui.Note(Strings.RetentionGfsHint),
            Ui.Heading(Strings.RetentionRules),
            Ui.Note(Strings.RetentionRulesText),
            Ui.Heading(Strings.EditorLayout),
            _separate,
            Ui.Row(Strings.NameTemplate, _template, Strings.NameTemplateHelp, 150),
            _keepTop);
        View = Ui.Page(Ui.Title(Strings.PageRetention), _mirrorNote, _rules);
        ShowRows();
    }

    public override string Title => Strings.PageRetention;

    public override string Icon => "history";

    public override Control View { get; }

    public override string? Check() =>
        _gfs.IsChecked == true && Ui.Read(_daily) + Ui.Read(_weekly) + Ui.Read(_monthly) == 0 ? Strings.RetentionGfsEmpty
        : Ui.Read(_separate) && string.IsNullOrWhiteSpace(_template.Text) ? Strings.ErrorTemplateRequired
        : null;

    public override void Save(TaskDefinition task)
    {
        var retention = task.Retention;
        retention.Mode = _none.IsChecked == true ? RetentionModes.None : _age.IsChecked == true ? RetentionModes.Age
            : _gfs.IsChecked == true ? RetentionModes.Gfs : RetentionModes.Count;
        retention.KeepFull = Ui.Read(_keepFull);
        if (_age.IsChecked == true)
        {
            // The suggested age is not a setting until the user chooses the age rule.
            retention.MaxAgeDays = Ui.Read(_maxAge);
        }
        retention.Gfs.Daily = Ui.Read(_daily);
        retention.Gfs.Weekly = Ui.Read(_weekly);
        retention.Gfs.Monthly = Ui.Read(_monthly);
        task.Layout.SeparateFolders = Ui.Read(_separate);
        task.Layout.NameTemplate = (_template.Text ?? string.Empty).Trim();
        task.Layout.KeepTopDir = Ui.Read(_keepTop);
    }

    private void ShowRows()
    {
        bool mirror = Context.BackupType == BackupTypes.Mirror;
        _mirrorNote.IsVisible = mirror || Context.HasSnapshotSource;
        _mirrorNote.Text = Context.HasSnapshotSource
            ? Strings.Format(DesktopStrings.SnapshotRetentionLocation, DesktopStrings.SnapshotRetention)
            : Strings.RetentionMirrorNote;
        _rules.IsVisible = !mirror;
        _rules.IsEnabled = !Context.HasSnapshotSource;
        if (Context.HasSnapshotSource)
        {
            _none.IsChecked = true;
            _separate.IsChecked = true;
        }
    }
}

internal sealed class EventsPage : EditorPage
{
    private readonly List<TaskEvent> _pre;
    private readonly List<TaskEvent> _post;
    private readonly ListBox _preList = Ui.List(120);
    private readonly ListBox _postList = Ui.List(120);
    private readonly CheckBox _abortOnPre;
    private readonly ComboBox _after;

    public EventsPage(EditorContext context)
        : base(context)
    {
        var events = context.Task.Events;
        _pre = events.Pre.ToList();
        _post = events.Post.ToList();
        _abortOnPre = Ui.Check(Strings.EventsAbortOnPre, events.AbortOnPreFailure);
        _after = Ui.Choice(
        [
            (AfterActions.None, Strings.AfterNone), (AfterActions.Shutdown, Strings.AfterShutdown), (AfterActions.Restart, Strings.AfterRestart),
            (AfterActions.Sleep, Strings.AfterSleep),
        ], events.After == AfterActions.Hibernate ? AfterActions.Sleep : events.After);
        var snapshotNote = Ui.Note(DesktopStrings.SnapshotNoEvents);
        void UpdateSnapshot()
        {
            snapshotNote.IsVisible = context.HasSnapshotSource;
            _after.IsEnabled = !context.HasSnapshotSource || Ui.Read(_after) != AfterActions.None;
        }
        context.SnapshotChanged += (_, _) => UpdateSnapshot();
        UpdateSnapshot();
        View = Ui.Page(
            Ui.Title(Strings.PageEvents),
            snapshotNote,
            Ui.Note(MacStrings.EventsNote),
            Ui.Heading(Strings.EventsPreHeading),
            _preList,
            Buttons(_pre, _preList),
            _abortOnPre,
            Ui.Heading(Strings.EventsPostHeading),
            _postList,
            Buttons(_post, _postList),
            Ui.Note(Strings.EventsPostNote),
            Ui.Heading(Strings.AfterHeading),
            _after,
            Ui.Note(MacStrings.AfterNote));
        Fill(_pre, _preList);
        Fill(_post, _postList);
    }

    public override string Title => Strings.PageEvents;

    public override string Icon => "bolt";

    public override Control View { get; }

    public override string? Check() => Context.HasSnapshotSource && (_pre.Count > 0 || _post.Count > 0 || Ui.Read(_after) != AfterActions.None)
        ? DesktopStrings.SnapshotNoEvents : null;

    public override void Save(TaskDefinition task)
    {
        task.Events.Pre = _pre;
        task.Events.Post = _post;
        task.Events.AbortOnPreFailure = Ui.Read(_abortOnPre);
        task.Events.After = Ui.Read(_after);
    }

    private static string Describe(TaskEvent e) => e.Kind switch
    {
        TaskEventKinds.ServiceStop => Strings.Format(Strings.EventShowStop, e.Service),
        TaskEventKinds.ServiceStart => Strings.Format(Strings.EventShowStart, e.Service),
        _ => $"{e.Command} {e.Args}".Trim() + " · " + Strings.Format(Strings.EventTimeoutShown, Math.Max(1, e.TimeoutS / 60)),
    };

    private static void Fill(List<TaskEvent> events, ListBox list) => list.ItemsSource = events.Select(Describe).ToList();

    private StackPanel Buttons(List<TaskEvent> events, ListBox list)
    {
        var add = Ui.Tonal("add", Strings.ButtonAdd, () => { });
        add.IsEnabled = !Context.HasSnapshotSource;
        Context.SnapshotChanged += (_, _) => add.IsEnabled = !Context.HasSnapshotSource;
        add.OnClick(async () =>
        {
            if (await EditAsync(new TaskEvent(), Strings.EventAddTitle) is { } added)
            {
                events.Add(added);
                Fill(events, list);
            }
        });
        var edit = Ui.Text(Strings.ButtonEdit, () => { });
        edit.OnClick(async () =>
        {
            int index = list.SelectedIndex;
            if (index >= 0 && index < events.Count && await EditAsync(events[index], Strings.EventEditTitle) is { } changed)
            {
                events[index] = changed;
                Fill(events, list);
            }
        });
        var remove = Ui.Text(Strings.ButtonRemove, () =>
        {
            int index = list.SelectedIndex;
            if (index >= 0 && index < events.Count)
            {
                events.RemoveAt(index);
                Fill(events, list);
            }
        });
        var up = Ui.Text(Strings.ButtonUp, () =>
        {
            int index = list.SelectedIndex;
            if (index > 0 && index < events.Count)
            {
                (events[index - 1], events[index]) = (events[index], events[index - 1]);
                Fill(events, list);
                list.SelectedIndex = index - 1;
            }
        });
        return Ui.Horizontal(add, edit, remove, up);
    }

    private async Task<TaskEvent?> EditAsync(TaskEvent original, string title)
    {
        var dialog = new DialogWindow(title, 620);
        var kind = Ui.Choice([(TaskEventKinds.Run, Strings.EventKindRun), (TaskEventKinds.ServiceStop, MacStrings.EventKindStop),
            (TaskEventKinds.ServiceStart, MacStrings.EventKindStart)], original.Kind, 360);
        var command = Ui.TextBox(original.Command, "/Users/Shared/scripts/before.sh");
        var browse = Ui.Text(Strings.ButtonBrowse, () => { });
        browse.OnClick(async () =>
        {
            if (await Context.PickFileAsync(Strings.EventProgram) is { } path)
            {
                command.Text = path;
            }
        });
        var args = Ui.TextBox(original.Args);
        var timeout = Ui.Number(Math.Max(1, original.TimeoutS / 60), 1, 1440);
        var service = Ui.TextBox(original.Service, "com.example.database");
        var error = Ui.Error();
        var runRows = Ui.Stack(
            Ui.Row(Strings.EventProgram, Ui.Horizontal(command, browse), MacStrings.EventProgramHelp, 170),
            Ui.Row(Strings.EventArguments, args, labelWidth: 170),
            Ui.Row(Strings.EventTimeout, timeout, Strings.EventTimeoutHelp, 170));
        var serviceRow = Ui.Row(Strings.EventService, service, MacStrings.EventServiceHelp, 170);
        void Show()
        {
            bool run = Ui.Read(kind) == TaskEventKinds.Run;
            runRows.IsVisible = run;
            serviceRow.IsVisible = !run;
        }

        kind.SelectionChanged += (_, _) => Show();
        dialog.Body.Children.Add(kind);
        dialog.Body.Children.Add(runRows);
        dialog.Body.Children.Add(serviceRow);
        dialog.Body.Children.Add(error);
        Show();
        dialog.AddButton(Strings.ButtonCancel, () => dialog.Close(null));
        dialog.AddButton(Strings.ButtonOk, () =>
        {
            string chosen = Ui.Read(kind);
            if (chosen == TaskEventKinds.Run && string.IsNullOrWhiteSpace(command.Text))
            {
                Ui.Show(error, Strings.ErrorEventProgramRequired);
                return;
            }

            if (chosen != TaskEventKinds.Run && string.IsNullOrWhiteSpace(service.Text))
            {
                Ui.Show(error, Strings.ErrorEventServiceRequired);
                return;
            }

            dialog.Close(new TaskEvent
            {
                Kind = chosen,
                Command = chosen == TaskEventKinds.Run ? command.Text!.Trim() : null,
                Args = chosen == TaskEventKinds.Run ? (args.Text ?? string.Empty).Trim() : string.Empty,
                TimeoutS = Ui.Read(timeout) * 60,
                Service = chosen == TaskEventKinds.Run ? null : service.Text!.Trim(),
                ExtensionData = original.ExtensionData,
            });
        }, main: true);
        return await dialog.ShowDialog<TaskEvent?>(Context.Window);
    }
}

internal sealed class AdvancedPage : EditorPage
{
    private readonly CheckBox _snapshot;
    private readonly ComboBox _onFailure;
    private readonly NumericUpDown _retries;
    private readonly CheckBox _permissions;
    private readonly ComboBox _logLevel;
    private readonly NumericUpDown _priority;

    public AdvancedPage(EditorContext context)
        : base(context)
    {
        var task = context.Task;
        _snapshot = Ui.Check(MacStrings.SnapshotEnabled, task.Vss.Enabled);
        _onFailure = Ui.Choice([(VssFailureActions.Abort, Strings.VssAbort), (VssFailureActions.Continue, Strings.VssContinue)], task.Vss.OnFailure, 360);
        _retries = Ui.Number(task.Copy.ReadRetries, 0, 5);
        _permissions = Ui.Check(MacStrings.KeepPermissions, task.Copy.PreserveAcl);
        _logLevel = Ui.Choice([(LogLevels.Inherit, Strings.LogLevelInherit), (LogLevels.Summary, Strings.LogLevelSummary), (LogLevels.Files, Strings.LogLevelFiles)],
            task.LogLevel, 320);
        _priority = Ui.Number(task.Priority, -TaskDefinition.PriorityLimit, TaskDefinition.PriorityLimit);
        var local = Ui.Stack(
            _snapshot,
            Ui.Note(MacStrings.SnapshotHelp),
            Ui.Row(MacStrings.SnapshotOnFailure, _onFailure),
            Ui.Heading(Strings.EditorReading),
            Ui.Row(Strings.ReadRetries, _retries, Strings.ReadRetriesHelp, 260),
            _permissions,
            Ui.Note(MacStrings.KeepPermissionsHelp));
        var remote = Ui.Note(DesktopStrings.SnapshotRequired);
        void UpdateSnapshot()
        {
            local.IsVisible = !context.HasSnapshotSource;
            remote.IsVisible = context.HasSnapshotSource;
        }
        context.SnapshotChanged += (_, _) => UpdateSnapshot();
        UpdateSnapshot();
        View = Ui.Page(
            Ui.Title(Strings.PageAdvanced),
            Ui.Heading(Strings.EditorVss),
            local,
            remote,
            Ui.Heading(Strings.EditorLogAndQueue),
            Ui.Row(Strings.LogLevel, _logLevel),
            Ui.Row(Strings.Priority, _priority, Strings.PriorityHelp));
    }

    public override string Title => Strings.PageAdvanced;

    public override string Icon => "tune";

    public override Control View { get; }

    public override void Save(TaskDefinition task)
    {
        task.Vss.Enabled = Ui.Read(_snapshot);
        task.Vss.OnFailure = Ui.Read(_onFailure);
        task.Copy.ReadRetries = Ui.Read(_retries);
        task.Copy.PreserveAcl = Ui.Read(_permissions);
        task.LogLevel = Ui.Read(_logLevel);
        task.Priority = Ui.Read(_priority);
    }
}
