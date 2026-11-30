using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;

namespace Custos.Gui;

/// <summary>
/// The list of tasks (docs/client-ui.md, 2.2): one row per task with a state icon and its columns, with or without
/// the card; when they do not fit, the list scrolls sideways. Sorted by a click on a column header. Several tasks
/// can be selected (Ctrl or Shift with a click, Ctrl+A) for the group actions; the card shows the focused one.
/// </summary>
internal sealed class TaskListView : ListView
{
    private static readonly TaskColumn[] AllColumns =
        [TaskColumn.Name, TaskColumn.SourceVolume, TaskColumn.Type, TaskColumn.Schedule, TaskColumn.LastRun, TaskColumn.Result, TaskColumn.NextRun];
    private const int SourceVolumeColumn = 1;
    private const string Spinner = "◐◓◑◒";

    private readonly TaskColumn[] _columns = AllColumns;
    private readonly System.Windows.Forms.Timer _volumeSpinner = new() { Interval = 175 };
    private int _spinnerFrame;
    private TaskColumn _sortColumn = TaskColumn.Name;
    private bool _sortAscending = true;
    private List<Row> _rows = [];
    private string? _selectedId;
    private HashSet<string> _selectedIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _updating;
    private bool _checkQueued;

    public TaskListView()
    {
        View = View.Details;
        FullRowSelect = true;
        MultiSelect = true;
        HideSelection = false;
        ShowItemToolTips = true;
        DoubleBuffered = true;
        _volumeSpinner.Tick += (_, _) => AdvanceVolumeSpinner();
        ColumnClick += OnColumnClick;
        SelectedIndexChanged += (_, _) => QueueSelectionCheck();
    }

    /// <summary>Raised once when another task gets selected (or none), or when the set of selected tasks changes.</summary>
    public event EventHandler? SelectedTaskChanged;

    public enum TaskColumn
    {
        Name,
        SourceVolume,
        Type,
        Schedule,
        LastRun,
        Result,
        NextRun,
    }

    /// <summary>The task of the card: the focused one of the selected tasks, or the first of them.</summary>
    public string? SelectedTaskId => _selectedId;

    /// <summary>All selected tasks, in the order of the list.</summary>
    public IReadOnlyList<string> SelectedTaskIds =>
        [.. Items.Cast<ListViewItem>().Where(i => _selectedIds.Contains((string)i.Tag!)).Select(i => (string)i.Tag!)];

    /// <summary>Selects every task (Ctrl+A).</summary>
    public void SelectAllTasks()
    {
        BeginUpdate();
        try
        {
            foreach (ListViewItem item in Items)
            {
                item.Selected = true;
            }
        }
        finally
        {
            EndUpdate();
        }

        QueueSelectionCheck();
    }

    /// <summary>Creates the columns.</summary>
    /// <param name="widths">Column widths at 100 % scale by column name; missing ones get defaults.</param>
    public void SetColumns(IReadOnlyDictionary<string, int> widths)
    {
        BeginUpdate();
        try
        {
            Items.Clear();
            Columns.Clear();
            foreach (var column in _columns)
            {
                int width = widths.TryGetValue(column.ToString(), out int saved) && saved > 10 ? saved : DefaultWidth(column);
                Columns.Add(new ColumnHeader { Text = Title(column), Width = LogicalToDeviceUnits(width), Tag = column });
            }

            Fill();
        }
        finally
        {
            EndUpdate();
        }
    }

    /// <summary>Column widths at 100 % scale, for ui.json.</summary>
    public Dictionary<string, int> GetColumnWidths()
    {
        var result = new Dictionary<string, int>();
        foreach (ColumnHeader header in Columns)
        {
            result[header.Tag!.ToString()!] = (int)Math.Round(header.Width * 96.0 / DeviceDpi);
        }

        return result;
    }

    /// <summary>Shows the tasks of a snapshot; keeps the selection and the scroll position where it can.</summary>
    public void ShowTasks(AgentSnapshot? snapshot)
    {
        _rows = snapshot is null ? [] : [.. snapshot.Tasks.Select(t => MakeRow(t, snapshot))];
        _volumeSpinner.Enabled = _rows.Any(r => r.Volume?.Checking == true);
        SortRows();
        bool sameOrder = Items.Count == _rows.Count
            && _rows.Select(r => r.TaskId).SequenceEqual(Items.Cast<ListViewItem>().Select(i => (string)i.Tag!));
        if (sameOrder)
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                Update(Items[i], _rows[i]);
            }

            return;
        }

        BeginUpdate();
        try
        {
            Fill();
        }
        finally
        {
            EndUpdate();
        }
    }

    /// <summary>Updates the "Running 47 %" of the task in progress between snapshots.</summary>
    public void ShowRunning(string taskId, string text)
    {
        int column = Array.IndexOf(_columns, TaskColumn.Result);
        if (column < 0)
        {
            return;
        }

        foreach (ListViewItem item in Items)
        {
            if (string.Equals((string)item.Tag!, taskId, StringComparison.OrdinalIgnoreCase)
                && item.ImageKey == nameof(StateIcon.Running) && item.SubItems[column].Text != text)
            {
                item.SubItems[column].Text = text;
            }
        }
    }

    /// <summary>Selects this task alone.</summary>
    public void SelectTask(string taskId)
    {
        foreach (ListViewItem item in Items)
        {
            if (!string.Equals((string)item.Tag!, taskId, StringComparison.OrdinalIgnoreCase))
            {
                item.Selected = false;
            }
        }

        foreach (ListViewItem item in Items)
        {
            if (string.Equals((string)item.Tag!, taskId, StringComparison.OrdinalIgnoreCase))
            {
                item.Selected = true;
                item.Focused = true;
                item.EnsureVisible();
                return;
            }
        }
    }

    private void Fill()
    {
        _updating = true;
        try
        {
            Items.Clear();
            foreach (var row in _rows)
            {
                var item = new ListViewItem { Tag = row.TaskId };
                for (int i = 1; i < _columns.Length; i++)
                {
                    item.SubItems.Add(string.Empty);
                }

                Update(item, row);
                Items.Add(item);
                if (_selectedIds.Contains(row.TaskId))
                {
                    item.Selected = true;
                }

                if (string.Equals(row.TaskId, _selectedId, StringComparison.OrdinalIgnoreCase))
                {
                    item.Focused = true;
                }
            }
        }
        finally
        {
            _updating = false;
        }

        CheckSelection();
    }

    private void Update(ListViewItem item, Row row)
    {
        for (int i = 0; i < _columns.Length; i++)
        {
            string text = _columns[i] == TaskColumn.SourceVolume ? VolumeCellText(row) : row.Text(_columns[i]);
            if (item.SubItems[i].Text != text)
            {
                item.SubItems[i].Text = text;
            }
        }

        item.ToolTipText = row.HasSources ? TaskStates.SourceVolumeHint(row.Volume) : string.Empty;

        string icon = row.Icon.ToString();
        if (item.ImageKey != icon)
        {
            item.ImageKey = icon;
        }
    }

    private string VolumeCellText(Row row)
    {
        string text = TaskStates.SourceVolumeText(row.Volume);
        return row.Volume?.Checking == true ? $"{Spinner[_spinnerFrame]} {text}" : text;
    }

    private void AdvanceVolumeSpinner()
    {
        _spinnerFrame = (_spinnerFrame + 1) % Spinner.Length;
        if (!Visible || Columns.Count <= SourceVolumeColumn)
        {
            return;
        }

        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].Volume?.Checking == true)
            {
                Items[i].SubItems[SourceVolumeColumn].Text = VolumeCellText(_rows[i]);
            }
        }
    }

    /// <summary>
    /// A click on another row raises two events: the old row loses the selection, then the new one gets it. The check
    /// runs once after both, so the card does not flash "select a task" in between.
    /// </summary>
    private void QueueSelectionCheck()
    {
        if (!IsHandleCreated)
        {
            CheckSelection();
            return;
        }

        if (!_checkQueued)
        {
            _checkQueued = true;
            BeginInvoke(() =>
            {
                _checkQueued = false;
                CheckSelection();
            });
        }
    }

    private void CheckSelection()
    {
        if (_updating)
        {
            return;
        }

        var ids = new HashSet<string>(SelectedItems.Cast<ListViewItem>().Select(i => (string)i.Tag!), StringComparer.OrdinalIgnoreCase);
        string? id = FocusedItem is { Selected: true } focused ? (string)focused.Tag!
            : SelectedItems.Count > 0 ? (string)SelectedItems[0].Tag!
            : null;
        if (!string.Equals(id, _selectedId, StringComparison.OrdinalIgnoreCase) || !ids.SetEquals(_selectedIds))
        {
            _selectedId = id;
            _selectedIds = ids;
            SelectedTaskChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // A list view selects all with Ctrl+A only when told to.
        if (e.KeyCode == Keys.A && e.Modifiers == Keys.Control)
        {
            SelectAllTasks();
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _volumeSpinner.Dispose();
        }

        base.Dispose(disposing);
    }

    private void OnColumnClick(object? sender, ColumnClickEventArgs e)
    {
        var column = _columns[e.Column];
        _sortAscending = column != _sortColumn || !_sortAscending;
        _sortColumn = column;
        SortRows();
        BeginUpdate();
        try
        {
            Fill();
        }
        finally
        {
            EndUpdate();
        }
    }

    private void SortRows()
    {
        // Names are sorted the way people read them, so by the rules of the user's language.
        var names = StringComparer.CurrentCultureIgnoreCase;
        Comparison<Row> compare = _sortColumn switch
        {
            TaskColumn.SourceVolume => (a, b) => Nullable.Compare(a.Volume?.Bytes, b.Volume?.Bytes),
            TaskColumn.LastRun => (a, b) => Nullable.Compare(a.LastRun, b.LastRun),
            TaskColumn.NextRun => (a, b) => CompareNullsLast(a.NextRun, b.NextRun),
            TaskColumn.Result => (a, b) => a.Icon.CompareTo(b.Icon) is var c && c != 0 ? c : names.Compare(a.Result, b.Result),
            _ => (a, b) => names.Compare(a.Text(_sortColumn), b.Text(_sortColumn)),
        };
        _rows.Sort((a, b) =>
        {
            int result = compare(a, b);
            if (result == 0)
            {
                result = names.Compare(a.Name, b.Name);
            }

            return _sortAscending ? result : -result;
        });
    }

    private static int CompareNullsLast(DateTimeOffset? a, DateTimeOffset? b) => (a, b) switch
    {
        (null, null) => 0,
        (null, _) => 1,
        (_, null) => -1,
        _ => a.Value.CompareTo(b.Value),
    };

    private static Row MakeRow(TaskDefinition task, AgentSnapshot snapshot)
    {
        var state = snapshot.States.FirstOrDefault(s => string.Equals(s.TaskId, task.Id, StringComparison.OrdinalIgnoreCase));
        var current = snapshot.Current is { } run && string.Equals(run.TaskId, task.Id, StringComparison.OrdinalIgnoreCase) ? run : null;
        var last = state?.LastRun;
        StateIcon icon;
        string result;
        if (current is not null)
        {
            icon = StateIcon.Running;
            result = TaskStates.RunningText(current);
        }
        else if (state?.Queued == true)
        {
            icon = StateIcon.Queued;
            result = Strings.ResultQueued;
        }
        else if (!task.Enabled)
        {
            icon = StateIcon.Disabled;
            result = Strings.ResultDisabled;
        }
        else
        {
            icon = TaskStates.Icon(last?.Status);
            result = last is null ? Strings.ResultNeverRun : Words.Status(last.Status);
        }

        return new Row(
            task.Id,
            task.Name,
            Words.BackupType(task.BackupType),
            TaskDescriber.ScheduleWithCatchUp(task.Schedule),
            last?.StartedAt,
            result,
            state?.NextRun,
            icon,
            task.Sources.Count > 0,
            state?.SourceVolume);
    }

    private static string Title(TaskColumn column) => column switch
    {
        TaskColumn.Name => Strings.ColumnTask,
        TaskColumn.SourceVolume => Strings.ColumnSourceVolume,
        TaskColumn.Type => Strings.ColumnType,
        TaskColumn.Schedule => Strings.ColumnSchedule,
        TaskColumn.LastRun => Strings.ColumnLastRun,
        TaskColumn.Result => Strings.ColumnResult,
        _ => Strings.ColumnNextRun,
    };

    private static int DefaultWidth(TaskColumn column) => column switch
    {
        TaskColumn.Name => 210,
        TaskColumn.SourceVolume => 116,
        TaskColumn.Type => 110,
        TaskColumn.Schedule => 220,
        TaskColumn.LastRun => 120,
        TaskColumn.Result => 150,
        _ => 120,
    };

    private sealed record Row(
        string TaskId,
        string Name,
        string Type,
        string Schedule,
        DateTimeOffset? LastRun,
        string Result,
        DateTimeOffset? NextRun,
        StateIcon Icon,
        bool HasSources,
        SourceVolumeInfo? Volume)
    {
        public string Text(TaskColumn column) => column switch
        {
            TaskColumn.Name => Name,
            TaskColumn.Type => Type,
            TaskColumn.Schedule => Schedule,
            TaskColumn.LastRun => Ui.Time(LastRun),
            TaskColumn.Result => Result,
            _ => Ui.Time(NextRun),
        };
    }
}

/// <summary>How the states of tasks and runs are shown.</summary>
internal static class TaskStates
{
    public static string SourceVolumeText(SourceVolumeInfo? volume) =>
        volume?.Bytes is { } bytes
            ? (volume.Checking ? string.Empty : "≈ ") + Sizes.Format(bytes)
            : "—";

    public static string SourceVolumeHint(SourceVolumeInfo? volume) => volume switch
    {
        { Checking: true } => Strings.SourceVolumeChecking,
        { Queued: true } => Strings.SourceVolumeQueued,
        { Bytes: not null } => Strings.SourceVolumeHelp,
        _ => Strings.SourceVolumeUnavailable,
    };

    public static StateIcon Icon(string? status) => status switch
    {
        RunStatuses.Success => StateIcon.Success,
        RunStatuses.Warning or RunStatuses.Aborted => StateIcon.Warning,
        RunStatuses.Error => StateIcon.Error,
        null => StateIcon.None,
        _ => StateIcon.Error,
    };

    /// <summary>"Running 47 %", "Paused 47 %", "Stopping…".</summary>
    public static string RunningText(CurrentRun run) => RunningText(run.Stopping, run.Paused, run.Progress?.Percent ?? 0);

    public static string RunningText(bool stopping, bool paused, double percent) => stopping
        ? Strings.ResultStopping
        : Strings.Format(paused ? Strings.ResultPaused : Strings.ResultRunning, (int)Math.Floor(percent));
}
