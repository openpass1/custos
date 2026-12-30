using System.Globalization;
using Custos.Core.Agent;
using Custos.Core.Model;
using Custos.Core.Text;

namespace Custos.Core.Backup;

/// <summary>Local report for a run starting now. Uses only the supplied configuration and committed history.</summary>
public static class BackupForecast
{
    // Use the configured sources even if a failed inventory found no databases or files.
    // Application plans and managed snapshots describe their own capture method.
    public static string? MixedCaptureWarning(TaskDefinition task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Application is null && task.Sources.Count != 0 && task.DbServers.Count != 0
            && !BackupEngine.IsRemote(task) && !ConfigStore.IsSnapshotTask(task) && !ConfigStore.IsWorkspaceDatabaseTask(task)
            ? Messages.MixedCaptureScope : null;
    }

    public static IEnumerable<string> Describe(TaskDefinition task, TaskBackupState state, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(zone);

        bool snapshot = ConfigStore.IsSnapshotTask(task);
        if (state.HasSnapshotHistory && !snapshot)
        {
            return [Messages.SnapshotRequired];
        }

        var lines = new List<string>();
        switch (task.BackupType)
        {
            case BackupTypes.Mirror:
                lines.Add(Messages.ForecastMirror);
                break;
            case BackupTypes.Full:
                lines.Add(Messages.ForecastAlwaysFull);
                break;
            case BackupTypes.Differential:
            case BackupTypes.Incremental:
                DescribeChain(lines, task, state, now, zone);
                break;
            default:
                return [Messages.ForecastUnsupported];
        }

        if (snapshot || ConfigStore.IsWorkspaceDatabaseTask(task) || task.Application is not null || BackupEngine.VerifyDue(task, state))
        {
            lines.Add(Messages.ForecastVerifyNext);
        }
        else
        {
            lines.Add(task.Verify.EveryRuns > 0
                ? Messages.Format(Messages.ForecastVerifyNumber, task.Verify.EveryRuns - state.RunsSinceVerify)
                : Messages.ForecastVerifyOff);
        }
        lines.Add(StoredCheck(task.Verify.StoredEveryDays, state.StoredCheckedAt, now, zone));
        return lines;
    }

    private static void DescribeChain(List<string> lines, TaskDefinition task, TaskBackupState state, DateTimeOffset now, TimeZoneInfo zone)
    {
        bool separate = BackupEngine.KeepsSeparateSets(task);
        string? reason = BackupEngine.FullReasonFromHistory(task, state, now, zone);
        bool needsPrevious = !separate || task.BackupType == BackupTypes.Incremental;
        if (reason is null && ((!separate && state.SharedWritePending) || (needsPrevious && state.LastRunId is null)))
        {
            reason = Messages.ForecastNoPredecessor;
        }
        lines.Add(Messages.Format(Messages.ForecastType, Words.BackupType(reason is null ? task.BackupType : BackupTypes.Full)));
        if (state.FullRunId is not null)
        {
            lines.Add(Messages.Format(Messages.ForecastHistory, state.FullAt is { } full ? Local(full, zone) : "—", state.RunsSinceFull));
        }
        if (reason is not null)
        {
            lines.Add(reason);
        }
        else
        {
            lines.Add(!separate ? Messages.DescOneFolder : task.BackupType == BackupTypes.Incremental
                ? Messages.ForecastIncremental : Messages.ForecastDifferential);
            lines.Add(Messages.ForecastCheckChain);
        }
        if (reason is null && (task.ForceFull.EveryRuns > 0 || task.ForceFull.Weekday is not null || task.ForceFull.MonthDay is not null
            || (separate && task.Retention.Mode == RetentionModes.Gfs)))
        {
            lines.Add(Messages.Format(Messages.ForecastFullRules, TaskDescriber.FullBackups(task)));
        }
    }

    private static string StoredCheck(int days, DateTimeOffset? checkedAt, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (days <= 0)
        {
            return Messages.ForecastStoredOff;
        }
        if (checkedAt is not { } last)
        {
            return Messages.ForecastStoredNext;
        }

        // An imported interval can be too large to represent as a calendar date.
        if (BackupEngine.StoredCheckInterval(days) > DateTimeOffset.MaxValue - last)
        {
            return Messages.ForecastStoredOutOfRange;
        }
        var earliest = last.ToUniversalTime() + BackupEngine.StoredCheckInterval(days);
        return earliest <= now ? Messages.ForecastStoredNext : Messages.Format(Messages.ForecastStoredFrom, Local(earliest, zone));
    }

    private static string Local(DateTimeOffset value, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(value, zone).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
}
