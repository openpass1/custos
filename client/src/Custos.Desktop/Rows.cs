using Avalonia.Controls;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Text;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>A label of a state: icon name and the class that colours it (ok, warn, bad, run).</summary>
internal abstract class StateItem : Observable
{
    private RowState _state;

    public RowState State
    {
        get => _state;
        set
        {
            if (Set(ref _state, value))
            {
                Changed(nameof(StateIcon));
                Changed(nameof(ResultIcon));
                Changed(nameof(IsOk));
                Changed(nameof(IsWarn));
                Changed(nameof(IsBad));
                Changed(nameof(IsRun));
                Changed(nameof(IsNone));
                Changed(nameof(IsRunning));
                Changed(nameof(HasResultIcon));
            }
        }
    }

    /// <summary>The icon at the start of a row: never ran = an empty ring, off = a grey circle with a line.</summary>
    public string StateIcon => State switch
    {
        RowState.Ok => "check_circle",
        RowState.Warn => "warning",
        RowState.Bad => "cancel",
        RowState.Running => "sync",
        RowState.Queued => "schedule",
        RowState.Off => "do_not_disturb_on",
        _ => "radio_button_unchecked",
    };

    /// <summary>The icon inside the result label (none for «never ran» and «running», which has the ring).</summary>
    public string ResultIcon => State switch
    {
        RowState.Queued => "hourglass_top",
        _ => StateIcon,
    };

    public bool HasResultIcon => State is not (RowState.None or RowState.Running);

    public bool IsOk => State == RowState.Ok;

    public bool IsWarn => State == RowState.Warn;

    public bool IsBad => State == RowState.Bad;

    public bool IsRun => State is RowState.Running or RowState.Queued;

    public bool IsRunning => State == RowState.Running;

    public bool IsNone => State == RowState.None;
}

/// <summary>A row of the task list.</summary>
internal sealed class TaskRow : StateItem
{
    private string _name = string.Empty;
    private string _type = string.Empty;
    private string _schedule = string.Empty;
    private string _lastRun = string.Empty;
    private string _result = string.Empty;
    private string _nextRun = string.Empty;
    private SourceVolumeInfo? _sourceVolume;
    private double _percent;

    public required string TaskId { get; init; }

    public string Name { get => _name; set => Set(ref _name, value); }

    public string Type { get => _type; set => Set(ref _type, value); }

    public string Schedule { get => _schedule; set => Set(ref _schedule, value); }

    public string LastRun { get => _lastRun; set => Set(ref _lastRun, value); }

    public string Result { get => _result; set => Set(ref _result, value); }

    public string NextRun { get => _nextRun; set => Set(ref _nextRun, value); }

    public static bool ShowsSourceVolume => DesktopPlatform.Current.SupportsBackupControls;

    public static double TableMinWidth => ShowsSourceVolume ? 1046 : 930;

    public static ColumnDefinitions TableColumns =>
        new(ShowsSourceVolume ? "160,116,130,170,150,200,*" : "160,0,130,170,150,200,*");

    public SourceVolumeInfo? SourceVolume
    {
        get => _sourceVolume;
        set
        {
            if (Set(ref _sourceVolume, value))
            {
                Changed(nameof(VolumeText));
                Changed(nameof(VolumeHelp));
                Changed(nameof(IsMeasuringVolume));
            }
        }
    }

    public bool IsMeasuringVolume => SourceVolume?.Checking == true;

    public string VolumeText => SourceVolume?.Bytes is { } bytes
        ? (IsMeasuringVolume ? string.Empty : "≈ ") + Sizes.Format(bytes)
        : "—";

    public string VolumeHelp => SourceVolume switch
    {
        { Checking: true } => DesktopStrings.SourceVolumeChecking,
        { Queued: true } => DesktopStrings.SourceVolumeQueued,
        { Bytes: not null } => DesktopStrings.SourceVolumeHelp,
        _ => DesktopStrings.SourceVolumeUnavailable,
    };

    public string VolumeCardText => SourceVolume switch
    {
        { Bytes: not null, Checking: true } => Strings.Format(DesktopStrings.SourceVolumeCheckingBytes, VolumeText),
        { Bytes: not null } => VolumeText,
        _ => VolumeHelp,
    };

    public double Percent { get => _percent; set => Set(ref _percent, value); }

    public DateTimeOffset? LastRunTime { get; set; }

    public DateTimeOffset? NextRunTime { get; set; }

    public void CopyFrom(TaskRow other)
    {
        Name = other.Name;
        Type = other.Type;
        Schedule = other.Schedule;
        LastRun = other.LastRun;
        Result = other.Result;
        NextRun = other.NextRun;
        SourceVolume = other.SourceVolume;
        Percent = other.Percent;
        State = other.State;
        LastRunTime = other.LastRunTime;
        NextRunTime = other.NextRunTime;
    }
}

/// <summary>A line of the card: «Источники — D:\Photos».</summary>
internal sealed record CardRow(string? Key, string Value, bool Accent = false)
{
    public bool HasKey => Key is not null;
}

/// <summary>The card of the selected task.</summary>
internal sealed class CardModel : StateItem
{
    private string _progressLine = string.Empty;
    private double _percent;
    private bool _live;
    private bool _showProgress;

    public required string TaskId { get; init; }

    public required string Name { get; init; }

    public required string Subtitle { get; init; }

    public string? Error { get; init; }

    public bool HasError => Error is not null;

    public PathCheckInfo? PathCheck { get; init; }

    public bool ShortensPaths { get; init; }

    public bool CanConfigurePaths { get; init; }

    public bool IsMirror { get; init; }

    public bool UsesArchive { get; init; }

    private bool HandlesSourcePaths => ShortensPaths || UsesArchive;

    private long PathIssues => (HandlesSourcePaths ? PathCheck?.UnresolvedIssues : PathCheck?.Issues) ?? 0;

    private bool CheckIncomplete => PathCheck is { } check && (check.CheckFailed || (!HandlesSourcePaths && check.Incomplete));

    public bool HasPathCheck => PathCheck is not null && (!HandlesSourcePaths || NeedsAttention);

    public bool NeedsAttention => PathIssues > 0 || CheckIncomplete;

    public bool ShowPathSettings => CanConfigurePaths && PathCheck is { } check && check.Issues > check.UnresolvedIssues;

    public bool ShowArchiveSettings => CanConfigurePaths && PathIssues > 0;

    public bool HasPathReport => !string.IsNullOrEmpty(PathCheck?.ReportPath);

    public string PathCheckSummary => PathCheck is not { } check ? string.Empty
        : PathIssues > 0 ? Strings.Format(DesktopStrings.PathCheckIssues, Describe.Number(PathIssues), Describe.Time(check.CheckedAt))
        : Strings.Format(CheckIncomplete ? DesktopStrings.PathCheckIncomplete : DesktopStrings.PathCheckClean, Describe.Time(check.CheckedAt));

    public string? PathCheckHelp => PathIssues == 0 ? null
        : IsMirror ? DesktopStrings.PathCheckMirrorHelp
        : UsesArchive ? DesktopStrings.PathCheckArchiveHelp
        : ShortensPaths ? DesktopStrings.PathCheckShorteningHelp
        : DesktopStrings.PathCheckHelp;

    public bool HasPathCheckHelp => PathCheckHelp is not null;

    public string PathCheckDetails
    {
        get
        {
            if (PathCheck is not { } check)
            {
                return string.Empty;
            }

            // A destination can return a full diagnostic, including the path used by a probe.
            // Keep the card readable. The task journal and report hold the complete results.
            var lines = check.Destinations.Where(line => line.Length is > 0 and <= 96 && !line.Any(char.IsControl)).Take(2);
            if (CheckIncomplete && PathIssues > 0)
            {
                lines = lines.Prepend(DesktopStrings.PathCheckLimited);
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    public bool HasPathCheckDetails => PathCheckDetails.Length > 0;

    public required IReadOnlyList<CardRow> Rows { get; init; }

    public bool ShowProgress { get => _showProgress; set => Set(ref _showProgress, value); }

    public double Percent { get => _percent; set => Set(ref _percent, value); }

    public bool Live { get => _live; set => Set(ref _live, value); }

    public string ProgressLine { get => _progressLine; set => Set(ref _progressLine, value); }
}

/// <summary>A line of the journal.</summary>
internal sealed class LogRow(LogLine line)
{
    public long Seq => line.Seq;

    public string Time { get; } = line.Time == DateTimeOffset.MinValue ? string.Empty : Describe.LogTime(line.Time);

    public string Level => line.Level;

    public string? TaskId => line.TaskId;

    /// <summary>"Photos: " before the text, or empty for the lines of the service itself.</summary>
    public string Task => string.IsNullOrEmpty(line.TaskName) ? string.Empty : line.TaskName + ": ";

    public string Text => line.Text;

    public string CopyText() => line.Time == DateTimeOffset.MinValue ? line.Text : LogText.Format(line.Time, Level, line.TaskName, Text);

    public string Icon => Level switch
    {
        Core.Ipc.LogLineLevels.Error => "error",
        Core.Ipc.LogLineLevels.Warning => "warning",
        Core.Ipc.LogLineLevels.Detail or Core.Ipc.LogLineLevels.Debug => "radio_button_unchecked",
        _ => "info",
    };

    public bool IsInfo => Level == Core.Ipc.LogLineLevels.Info;

    public bool IsWarn => Level == Core.Ipc.LogLineLevels.Warning;

    public bool IsBad => Level == Core.Ipc.LogLineLevels.Error;
}

/// <summary>A run in the history of the selected task.</summary>
internal sealed class HistoryRow : StateItem
{
    /// <summary>The run itself: a double click opens its log.</summary>
    public required Core.Model.RunRecord Run { get; init; }

    public required string Started { get; init; }

    public required string Duration { get; init; }

    public required string Type { get; init; }

    public required string Trigger { get; init; }

    public required string Files { get; init; }

    public required string Size { get; init; }

    public required string Result { get; init; }

    public required string Details { get; init; }
}

/// <summary>A destination of the run in progress.</summary>
internal sealed record DestinationRow(string Label, string State, string Error, bool Failed);
