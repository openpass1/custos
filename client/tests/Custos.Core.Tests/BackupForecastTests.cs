using System.Globalization;
using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Tests;

[Collection(nameof(MessagesCultureTests))]
public sealed class BackupForecastTests : IDisposable
{
    private static readonly DateTimeOffset Sunday = new(2026, 11, 1, 23, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo East = TimeZoneInfo.CreateCustomTimeZone("UTC+2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");
    private static readonly TaskBackupState History = new("full", "PRIVATE", Sunday.AddHours(-2), 2, LastRunId: "last");
    private readonly CultureInfo? _previous = Messages.Culture;

    public void Dispose() => Messages.Culture = _previous;

    [Fact]
    public void An_extreme_verification_interval_cannot_overflow_during_a_run() =>
        Assert.Equal(TimeSpan.MaxValue, BackupEngine.StoredCheckInterval(int.MaxValue));

    [Theory]
    [InlineData("ru-RU", "приостановите запись")]
    [InlineData("en-US", "Pause application writes")]
    public void The_mixed_capture_warning_is_localized_and_leaves_managed_plans_to_their_own_review(string language, string action)
    {
        Messages.Culture = CultureInfo.GetCultureInfo(language);
        var task = new TaskDefinition
        {
            Sources = [new TaskSource { Path = "PRIVATE" }],
            DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = "PRIVATE" }],
        };
        var warning = BackupForecast.MixedCaptureWarning(task);
        Assert.Contains(action, warning, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", warning, StringComparison.Ordinal);
        task.Application = new ApplicationReference("wordpress", "plan");
        Assert.Null(BackupForecast.MixedCaptureWarning(task));
        task.Application = null;
        task.DbServers[0].WorkspaceInstanceId = "instance";
        Assert.Null(BackupForecast.MixedCaptureWarning(task));
        task.DbServers[0].WorkspaceInstanceId = null;
        task.Sources[0].Kind = SourceKinds.Ssh;
        Assert.Null(BackupForecast.MixedCaptureWarning(task));
    }

    [Theory]
    [InlineData("ru-RU", "инкрементальная", "полная")]
    [InlineData("en-US", "incremental", "full")]
    public void Forecast_uses_commit_counters_and_keeps_paths_and_credentials_private(string language, string incremental, string full)
    {
        Messages.Culture = CultureInfo.GetCultureInfo(language);
        var task = new TaskDefinition
        {
            ForceFull = new ForceFullOptions { EveryRuns = 4 },
            Sources = [new TaskSource { Path = "PRIVATE", CredentialId = "PRIVATE" }],
            Destinations = [new TaskDestination { Path = "PRIVATE" }],
        };
        var first = BackupForecast.Describe(task, TaskBackupState.Empty, Sunday, East).ToArray();
        Assert.Contains(full, first[0], StringComparison.Ordinal);
        Assert.Contains(Messages.FullBecauseFirst, first);
        var later = BackupForecast.Describe(task, History, Sunday, East).ToArray();
        Assert.Contains(incremental, later[0], StringComparison.Ordinal);
        Assert.Contains(Messages.Format(Messages.ForecastHistory, "2026-11-01 23:00:00 +02:00", 2), later);
        Assert.Contains(Messages.ForecastIncremental, later);
        Assert.Contains(Messages.ForecastCheckChain, later);
        Assert.DoesNotContain("PRIVATE", string.Join(" ", later), StringComparison.Ordinal);
        var due = BackupForecast.Describe(task, History with { RunsSinceFull = 3 }, Sunday, East).ToArray();
        Assert.Contains(full, due[0], StringComparison.Ordinal);
        Assert.Contains(Messages.Format(Messages.FullBecauseEveryRuns, 4), due);
        Assert.Equal(BackupTypes.Incremental, task.BackupType);
    }

    [Fact]
    public void Calendar_rules_use_the_agent_day_and_do_not_repeat_a_full_on_that_day()
    {
        var task = new TaskDefinition { BackupType = BackupTypes.Differential, ForceFull = new ForceFullOptions { Weekday = 1 } };
        Assert.Contains(Messages.ForecastDifferential, BackupForecast.Describe(task, History, Sunday, TimeZoneInfo.Utc));
        Assert.Contains(Messages.FullBecauseWeekday, BackupForecast.Describe(task, History, Sunday, East));
        var today = History with { FullAt = Sunday.AddMinutes(-20) };
        Assert.Contains(Messages.ForecastDifferential, BackupForecast.Describe(task, today, Sunday, East));

        task.ForceFull = new ForceFullOptions { MonthDay = 30 };
        var february = new DateTimeOffset(2027, 2, 28, 12, 0, 0, TimeSpan.Zero);
        Assert.Contains(Messages.FullBecauseMonthDay, BackupForecast.Describe(task, History, february, East));
        Assert.Contains(Messages.ForecastDifferential, BackupForecast.Describe(task, History with { FullAt = february }, february, East));
    }

    [Fact]
    public void A_new_iso_week_requires_a_full_backup_only_for_separate_gfs_sets()
    {
        var task = new TaskDefinition { Retention = new RetentionOptions { Mode = RetentionModes.Gfs } };
        Assert.Contains(Messages.FullBecauseGfsWeek, BackupForecast.Describe(task, History, Sunday, East));
        Assert.Contains(Messages.ForecastIncremental, BackupForecast.Describe(task, History, Sunday, TimeZoneInfo.Utc));
        task.Layout.SeparateFolders = false;
        Assert.Contains(Messages.DescOneFolder, BackupForecast.Describe(task, History, Sunday, East));
        Assert.Contains(Messages.ForecastNoPredecessor, BackupForecast.Describe(task, History with { SharedWritePending = true }, Sunday, East));
        task.Archive.Format = ArchiveFormats.Zip;
        Assert.Contains(Messages.FullBecauseGfsWeek, BackupForecast.Describe(task, History, Sunday, East));
    }

    [Fact]
    public void New_copy_verification_counts_only_committed_copies_and_respects_required_checks()
    {
        var task = new TaskDefinition();
        Assert.Contains(Messages.ForecastVerifyOff, BackupForecast.Describe(task, History, Sunday, East));
        task.Verify.EveryRuns = 5;
        Assert.Contains(Messages.Format(Messages.ForecastVerifyNumber, 3),
            BackupForecast.Describe(task, History with { RunsSinceVerify = 2 }, Sunday, East));
        Assert.Contains(Messages.ForecastVerifyNext, BackupForecast.Describe(task, History with { RunsSinceVerify = 4 }, Sunday, East));
        task.Verify.EveryRuns = 0;
        task.Application = new ApplicationReference("wordpress", "PRIVATE");
        Assert.Contains(Messages.ForecastVerifyNext, BackupForecast.Describe(task, History, Sunday, East));
    }

    [Fact]
    public void Stored_check_becomes_due_exactly_one_hour_before_the_interval_ends()
    {
        var task = new TaskDefinition();
        Assert.Contains(Messages.ForecastStoredOff, BackupForecast.Describe(task, History, Sunday, East));
        task.Verify.StoredEveryDays = 1;
        Assert.Contains(Messages.ForecastStoredNext, BackupForecast.Describe(task, History, Sunday, East));
        var checkedState = History with { StoredCheckedAt = Sunday };
        var due = Sunday.AddHours(23);
        Assert.Contains(Messages.Format(Messages.ForecastStoredFrom, "2026-11-03 00:00:00 +02:00"),
            BackupForecast.Describe(task, checkedState, due.AddTicks(-1), East));
        Assert.Contains(Messages.ForecastStoredNext, BackupForecast.Describe(task, checkedState, due, East));
        task.Verify.StoredEveryDays = int.MaxValue;
        Assert.Contains(Messages.ForecastStoredOutOfRange, BackupForecast.Describe(task, checkedState, Sunday, East));
    }

    [Fact]
    public void Full_and_mirror_ignore_chain_rules_and_a_snapshot_history_cannot_be_reused()
    {
        var task = new TaskDefinition { BackupType = BackupTypes.Full, ForceFull = new ForceFullOptions { EveryRuns = 1 } };
        Assert.Contains(Messages.ForecastAlwaysFull, BackupForecast.Describe(task, TaskBackupState.Empty, Sunday, East));
        task.BackupType = BackupTypes.Mirror;
        var mirror = BackupForecast.Describe(task, History, Sunday, East).ToArray();
        Assert.Contains(Messages.ForecastMirror, mirror);
        Assert.DoesNotContain(Messages.ForecastCheckChain, mirror);
        Assert.Equal(Messages.SnapshotRequired,
            Assert.Single(BackupForecast.Describe(task, History with { HasSnapshotHistory = true }, Sunday, East)));
    }
}
