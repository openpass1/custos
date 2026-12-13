using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Tests;

/// <summary>Exercise policy using different contents at the live and frozen paths, without native snapshots.</summary>
public sealed class SnapshotCoverageTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly MemoryFileStateStore _store = new();
    private readonly TestLog _log = new();
    private readonly TaskDefinition _task;

    public SnapshotCoverageTests()
    {
        _temp.WriteFile("source/a.txt", "live", Start.UtcDateTime);
        _temp.WriteFile("frozen/a.txt", "snapshot", Start.UtcDateTime);
        _task = new TaskDefinition
        {
            Name = "Docs",
            BackupType = BackupTypes.Incremental,
            Sources = [new TaskSource { Path = _temp.Combine("source") }],
            Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = _temp.Combine("copies") }],
            Vss = new VssOptions { Enabled = true, OnFailure = VssFailureActions.Abort },
            Copy = new CopyOptions { ReadRetries = 0 },
        };
    }

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Abort_rejects_both_nested_live_fallback_and_an_unmapped_source_before_scanning(bool nested)
    {
        var set = new Snapshots(_temp);
        if (nested)
        {
            set.Notes = ["Btrfs: /data/mail"];
        }
        else
        {
            AddUnmappedSource();
        }

        var result = Run(set);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.True(result.VssFailed);
        Assert.Contains(nested ? "/data/mail" : _temp.Combine("other"), result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, result.SourceFiles);
        Assert.True(set.Disposed);
        Assert.Null(_store.GetBackupState(_task.Id).FullRunId);
        Assert.Empty(Directory.GetDirectories(_temp.Combine("copies")));
    }

    [Fact]
    public void Continue_keeps_covered_data_frozen_and_reports_the_live_source()
    {
        AddUnmappedSource();
        _task.Vss.OnFailure = VssFailureActions.Continue;
        var set = new Snapshots(_temp);

        var result = Run(set);

        Assert.Equal(RunStatuses.Warning, result.Status);
        Assert.True(result.VssFailed);
        Assert.True(set.Disposed);
        Assert.Contains(_log.Lines, l => l.Level == RunLogLevel.Warning && l.Message.Contains(_temp.Combine("other"), StringComparison.Ordinal));
        string copy = _temp.Combine("copies", result.SetName!);
        Assert.Equal("snapshot", File.ReadAllText(Path.Combine(copy, "source", "a.txt")));
        Assert.Equal("unmounted", File.ReadAllText(Path.Combine(copy, "other", "b.txt")));
    }

    [Theory]
    [InlineData(VssFailureActions.Abort, RunStatuses.Error)]
    [InlineData(VssFailureActions.Continue, RunStatuses.Warning)]
    public void A_provider_returning_no_snapshot_cannot_report_success(string action, string expected)
    {
        _task.Vss.OnFailure = action;
        var result = Run(NoSnapshots.Instance);

        Assert.Equal(expected, result.Status);
        Assert.True(result.VssFailed);
        if (action == VssFailureActions.Continue)
        {
            Assert.Equal("live", File.ReadAllText(_temp.Combine("copies", result.SetName!, "source", "a.txt")));
        }
    }

    [Theory]
    [InlineData(VssFailureActions.Abort)]
    [InlineData(VssFailureActions.Continue)]
    public void An_invalidated_snapshot_cannot_be_kept_even_if_initial_live_fallback_was_allowed(string action)
    {
        _task.Vss.OnFailure = action;
        var set = new Snapshots(_temp) { Failure = "lost snapshot" };
        var result = Run(set);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.True(result.VssFailed);
        Assert.Equal("lost snapshot", result.ErrorMessage);
        Assert.True(set.Disposed);
        Assert.Null(_store.GetBackupState(_task.Id).FullRunId);
        Assert.Empty(Directory.GetDirectories(_temp.Combine("copies")));
    }

    [Fact]
    public void Even_an_unchanged_incremental_must_verify_its_snapshot()
    {
        var first = Run(new Snapshots(_temp));
        Assert.Equal(RunStatuses.Success, first.Status);

        var result = Run(new Snapshots(_temp) { Failure = "lost snapshot" }, 1);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal("lost snapshot", result.ErrorMessage);
        Assert.True(result.VssFailed);
        Assert.False(result.NothingToDo);
        Assert.Equal(first.SetName, _store.GetBackupState(_task.Id).FullSetName);
        Assert.Single(Directory.GetDirectories(_temp.Combine("copies")));
    }

    private void AddUnmappedSource()
    {
        _temp.WriteFile("other/b.txt", "unmounted", Start.UtcDateTime);
        _task.Sources.Add(new TaskSource { Path = _temp.Combine("other") });
    }

    private BackupResult Run(ISnapshotSet set, int day = 0)
    {
        var engine = new BackupEngine(new Platform(set), _store, _log);
        using var gate = new PauseGate();
        return engine.Run(new BackupRequest
        {
            Task = _task,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual,
            StartedAt = Start.AddDays(day),
            TimeZone = TimeZoneInfo.Utc,
        }, gate, TestContext.Current.CancellationToken);
    }

    private sealed class Platform(ISnapshotSet set) : LocalBackupPlatform
    {
        public override ISnapshotSet CreateSnapshots(IReadOnlyCollection<string> localPaths) => set;
    }

    private sealed class Snapshots(TempFolder temp) : ISnapshotSet
    {
        public bool Disposed { get; private set; }

        public IReadOnlyList<string> Notes { get; set; } = [];

        public string? Failure { get; init; }

        public string Map(string path) => path == temp.Combine("source") ? temp.Combine("frozen") : path;

        public string? Verify() => Failure;

        public void Dispose() => Disposed = true;
    }
}
