using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Custos.Core.Agent;
using Custos.Core.Archives;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Text;

namespace Custos.Core.Backup;

/// <summary>
/// Performs one run of a task: full, incremental or differential copy or a mirror into one or more destinations (a
/// folder, a share, a USB disk, an FTP, SFTP or WebDAV server, an S3 bucket), as plain files or as a 7z or ZIP archive, with change tracking, set manifests, verification and
/// retention (sections 6.1–6.8 and 7 of the client spec).
/// </summary>
/// <remarks>
/// Each copy streams to all destinations at the same time. Detecting changes in apparently unchanged files
/// and checking staged mixed backups can require extra source reads. A destination that fails is dropped,
/// the others go on. A copy is never left looking finished when it is not: files are written under a temporary name
/// and renamed when complete, a set folder or archive carries ".partial" until it is complete (in S3, where nothing
/// can be renamed, a set is complete when its manifest, written last, is there). The database and the destinations
/// are only cleaned up after a successful run. The destinations are reached only through
/// <see cref="DestinationStore"/>, so all of this is the same for every kind of them.
/// </remarks>
public sealed partial class BackupEngine
{
    public const string TempSuffix = ".custos-partial";

    /// <summary>A sibling name of the same length as the staging file used by the standard Windows client.</summary>
    public const string TemporaryNameExample = "c-000000000000" + TempSuffix;

    private const int BufferSize = 1024 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly IBackupPlatform _platform;
    private readonly IFileStateStore _store;
    private readonly IRunLog _log;
    private readonly Action<BackupProgress>? _onProgress;
    private readonly BackupProgress _progress = new();
    private readonly Stopwatch _progressClock = Stopwatch.StartNew();
    private readonly SpeedMeter _speed = new();
    private readonly Dictionary<string, INetworkSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    // The archive writers read the sources and write the destinations on their own threads: progress, counters and
    // the failure of a destination are changed under this lock.
    private readonly Lock _sync = new();
    private TimeSpan _lastProgress = TimeSpan.MinValue;
    private bool _lowIo;
    private BackupDiagnostics? _diagnostics;

    public BackupEngine(IBackupPlatform platform, IFileStateStore store, IRunLog log, Action<BackupProgress>? onProgress = null)
    {
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _onProgress = onProgress;
    }

    /// <summary>Runs the task to the end. Never throws for problems of the backup itself: they end up in the result.</summary>
    public BackupResult Run(BackupRequest request, PauseGate pause, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(pause);
        var run = new RunContext(request, pause, cancellationToken);
        _lowIo = request.LowPriority;
        _diagnostics = request.DebugLogging ? new BackupDiagnostics(_log) : null;
        _diagnostics?.Write($"Run: client={CustosInfo.Version}, os={RuntimeInformation.OSDescription}, process={RuntimeInformation.ProcessArchitecture}, logical_processors={Environment.ProcessorCount}, type={request.Task.BackupType}, trigger={request.Trigger}, sources={request.Task.Sources.Count}, destinations={request.Task.Destinations.Count}, database_servers={request.Task.DbServers.Count}, low_io_priority={request.LowPriority}");
        _diagnostics?.Memory("start");
        using (_platform.KeepAwake(Messages.Format(Messages.KeepAwakeReason, request.Task.Name)))
        {
            try
            {
                Execute(run);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                run.Result.Status = RunStatuses.Aborted;
                _log.Write(RunLogLevel.Warning, Messages.RunAborted);
            }
            catch (BackupException ex)
            {
                _diagnostics?.Error("backup", ex);
                Fail(run, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _diagnostics?.Error("backup", ex);
                Fail(run, ex.Message);
            }
            finally
            {
                _diagnostics?.Stage("cleanup");
                Cleanup(run);
            }

            // After the shadow copies and network logons are released: a service stopped before starts again now.
            if (!ConfigStore.IsWorkspaceDatabaseTask(request.Task))
            {
                RunPostEvents(run);
            }
        }

        FinishResult(run);
        // Keep the scope of the published set in the log tail, even after a long per-file log.
        // File counts include database exports, so use the same source selection as the manifest.
        if (run.Task.Application is null && run.Remote is null && run.Result.Databases.Any(db => db.Ok)
            && run.Sources.Any(s => s.Scan is { Found: true })
            && run.Targets.Any(t => t.Completed))
        {
            _log.Write(RunLogLevel.Info, Messages.MixedCaptureResult);
        }
        _diagnostics?.Stage("finished");
        _diagnostics?.Write($"Result: status={run.Result.Status}, files_processed={run.Result.FilesProcessed}, input_bytes_stored={run.StoredBytes}, output_bytes_finalized={run.Result.BytesWritten}, warnings={run.Result.Warnings}, errors={run.Result.Errors}");
        return run.Result;
    }

    private void Execute(RunContext run)
    {
        if (ConfigStore.IsWorkspaceDatabaseTask(run.Task))
        {
            if (!WorkspaceDatabasePolicy.IsTask(run.Task) || run.Request.WorkspaceDatabaseGuard is null
                || run.Request.Snapshot is not null || run.Request.ApprovedTargets is not null)
            {
                throw new BackupException(Messages.WorkspaceDbPermission);
            }
            run.Request.WorkspaceDatabaseGuard(run.Task, run.Cancellation);
        }
        else if (run.Request.WorkspaceDatabaseGuard is not null)
        {
            throw new BackupException(Messages.WorkspaceDbPermission);
        }
        if (run.Request.Snapshot is { } grant)
        {
            run.Task = grant.Verify(run.Task);
            run.Request.SnapshotGuard?.Invoke();
        }
        else if (run.Task.Sources.Any(s => s.SnapshotGrantId is not null))
        {
            // A serialized reference cannot authorize a pull, or fall back to the Bash protocol.
            throw new BackupException(Messages.SnapshotRequired);
        }

        if (run.Task.Application is not null)
        {
            CheckApplicationInputs(run);
            CheckApplicationLinks(run);
        }

        run.Variables = PathVariables.For(_platform, run.Task, TimeZoneInfo.ConvertTime(run.Request.StartedAt, run.Request.TimeZone).DateTime);
        run.Task = run.Variables.ExpandPaths(run.Task);
        var task = run.Task;
        Phase(BackupPhases.Scan);
        CheckSupported(task);
        RunPreEvents(run);
        Phase(BackupPhases.Scan);
        if (IsArchive(task))
        {
            PrepareArchive(run);
        }

        _diagnostics?.Stage("prepare_destinations");
        PrepareTargets(run);
        if (run.ActiveTargets.Count == 0)
        {
            throw new BackupException(run.Result.ErrorMessage ?? Messages.NoDestinationAvailable);
        }

        _diagnostics?.Stage("plan");
        DecideBackupType(run);
        _progress.BackupType = run.BackupType;
        run.Result.BackupType = run.BackupType;
        _log.Write(RunLogLevel.Info, Messages.Format(Messages.RunStarted, task.Name, Words.BackupType(run.BackupType), Words.Trigger(run.Request.Trigger, run.Request.ScheduledFor, null)));

        if (IsRemote(task))
        {
            PrepareRemote(run);
        }
        else
        {
            if (HasDatabases(task))
            {
                if (task.Sources.Count != 0)
                {
                    _log.Write(RunLogLevel.Info, Messages.MixedCaptureScope);
                }
                PlanDatabases(run);
                CheckWorkspaceDumps(run, planning: true);
            }

            CheckSourceMounts(run);
            CreateSnapshots(run);
            run.Pause.WaitWhilePaused(run.Cancellation);
            ScanSources(run);
            CheckSourceMounts(run);
            if (task.Sources.Count > 0 && run.SourceErrors == 0 && run.UnreadableFolders == 0)
            {
                run.Result.SourceVolumeBytes = run.Result.SourceBytes;
            }

            SelectUnixPathFormat(run);
            ValidateStoredPaths(run);
            SelectFiles(run);
            CheckMirrorPaths(run);
            if (task.Application is not null)
            {
                CheckApplicationCoverage(run, copied: false);
            }
        }

        _diagnostics?.Write($"Plan: selected_type={run.BackupType}, source_files={run.Result.SourceFiles}, source_bytes={run.Result.SourceBytes}, planned_bytes={run.BytesToCopy}, active_destinations={run.ActiveTargets.Count}, source_errors={run.SourceErrors}");
        if (run.ToCopy.Count == 0 && run.BackupType is not (BackupTypes.Full or BackupTypes.Mirror) && !DumpsToTake(run).Any()
            && run.Remote is not { HasChanges: true } && !SourceTreeChanged(run) && !MappedTreeChanged(run))
        {
            CheckSnapshots(run);
            run.Result.NothingToDo = true;
            _log.Write(RunLogLevel.Info, Messages.NothingChanged);
            // A quiet source must not postpone checks of older backups indefinitely.
            if (run.SourceErrors == 0 && run.UnreadableFolders == 0 && run.DbErrors == 0)
            {
                foreach (var target in run.ActiveTargets)
                {
                    target.Kept = target.SharedManifest is { } shared ? [new StoredSet(target.Root, shared)] : target.Sets;
                }
                VerifyStored(run);
            }
            return;
        }

        _diagnostics?.Stage("check_space");
        CheckFreeSpace(run);
        if (run.ActiveTargets.Count == 0 || StopIncompleteFirstSnapshot(run))
        {
            return;
        }

        PrepareMixedSources(run);
        Phase(BackupPhases.Copy);
        run.VerifyNew = run.Request.Snapshot is not null || run.Request.WorkspaceDatabaseGuard is not null
            || task.Application is not null || VerifyDue(task, run.State);
        _diagnostics?.Write($"Copy: format={task.Archive.Format}, verify_new={run.VerifyNew}, snapshot_requested={task.Vss.Enabled}");
        if (IsArchive(task))
        {
            WriteArchive(run);
        }
        else
        {
            if (!SeparateSets(task) && run.ToCopy.Count > 0 && run.State.LastRunId is not null)
            {
                // A crash between an in-place replacement and the manifest would leave a plausible but stale hash.
                _store.MarkSharedWrite(task.Id);
            }
            OpenSets(run);
            WriteDumps(run);
            CheckWorkspaceDumps(run);
            CopyFiles(run);
            if (run.Remote is not null)
            {
                WriteRemoteTar(run);
            }

            CopyFolderSecurity(run);
            CheckSnapshots(run);
            if (run.BackupType == BackupTypes.Mirror)
            {
                DeleteFromMirror(run);
            }

            if (task.Application is not null)
            {
                CheckApplicationCoverage(run, copied: true);
            }
            FinishSets(run);
        }

        if (!run.SetsFinished)
        {
            return;
        }

        if (run.DbErrors > 0)
        {
            // The set stays, marked as an error; the next run takes the changes again and nothing is deleted.
            _log.Write(RunLogLevel.Warning, Messages.DbSetKeptNotCommitted);
            return;
        }

        foreach (var target in run.Targets.Where(t => t.Completed && t.NewSet is not null))
        {
            target.Kept = SeparateSets(run.Task) || IsArchive(run.Task) ? [.. target.Sets, target.NewSet!] : [target.NewSet!];
        }

        // Check before expiring anything. A failed check must not remove the last usable copy.
        VerifyStored(run);
        if (run.Result.Verify.Checks.Any(check => !check.Ok && check.RunId == run.Request.RunId))
        {
            return;
        }

        CheckSourceMounts(run);
        // An incomplete separate set cannot be the base of another run. In a shared folder the
        // per-file stamps still let the next run retry just the files which could not be replaced.
        bool incomplete = run.UnreadableFolders > 0 || run.FailedFiles > 0 || run.Refused.Count > 0;
        if (incomplete && (SeparateSets(task) || IsArchive(task)))
        {
            return;
        }
        _diagnostics?.Stage("commit");
        Commit(run);
        if (incomplete || run.Result.Errors > 0)
        {
            return;
        }

        // The pilot accepts only new dated sets. Success reported by a remote peer must
        // never cause an earlier, known-good backup to be expired.
        if (run.Request.Snapshot is null && run.Request.WorkspaceDatabaseGuard is null)
        {
            ApplyRetention(run);
            RemoveLeftovers(run);
        }
        CheckProtection(run);
        CleanMirrorBins(run);
    }

    // ---- Preparation -------------------------------------------------------------------------------------------

    // A selected database must never silently disappear from an approved export.
    private static void CheckWorkspaceDumps(RunContext run, bool planning = false)
    {
        if (run.Request.Snapshot is { } grant
            && (run.DbErrors != 0 || !run.Dumps.Select(d => d.Database).SequenceEqual(grant.Scope?.Databases ?? [], StringComparer.Ordinal)
                || run.Dumps.Any(d => !d.InSet || d.Ok != true || d.Bytes <= 0 || d.Sha256?.Length != 64)
                || grant.DatabaseIds.Length > 0 && run.Remote?.Exports?.Window is null))
        {
            throw new BackupException(SnapshotDumpError(run));
        }
        if (run.Request.WorkspaceDatabaseGuard is not null
            && (run.DbErrors != 0 || !run.Dumps.Select(d => d.Database).SequenceEqual(run.Task.DbServers[0].Include, StringComparer.Ordinal)
                || !planning && run.Dumps.Any(d => !d.InSet || d.Ok != true)))
        {
            throw new BackupException(Messages.WorkspaceDbFailed);
        }
    }

    /// <summary>Checks run configuration without creating a copy or accessing its destinations.</summary>
    public static void CheckSupported(TaskDefinition task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.BackupType == BackupTypes.Mirror && IsArchive(task))
        {
            throw new BackupException(Messages.MirrorNeedsPlainFiles);
        }

        if (task.BackupType is not (BackupTypes.Full or BackupTypes.Incremental or BackupTypes.Differential or BackupTypes.Mirror))
        {
            throw new BackupException(Messages.Format(Messages.BackupTypeNotSupported, task.BackupType));
        }

        if (task.Archive.Format is not (ArchiveFormats.None or ArchiveFormats.Zip or ArchiveFormats.SevenZip))
        {
            throw new BackupException(Messages.Format(Messages.ArchiveFormatUnknown, task.Archive.Format));
        }

        if (task.Sources.Count == 0 && !HasDatabases(task))
        {
            throw new BackupException(Messages.NoSources);
        }

        if (IsRemote(task))
        {
            CheckRemoteSupported(task);
        }

        if (task.Destinations.Count == 0)
        {
            throw new BackupException(Messages.NoDestinations);
        }

        foreach (var destination in task.Destinations)
        {
            if (task.Archive.Format == ArchiveFormats.SevenZip && DestinationKinds.IsSupported(destination.Kind) && !DestinationKinds.CanSeek(destination.Kind))
            {
                // 7z goes back to the start of the archive when it is complete (section 6.5).
                throw new BackupException(Messages.Format(Messages.SevenZipNeedsSeek, DestinationStores.Label(destination)));
            }

            if (DestinationKinds.IsCloudDrive(destination.Kind) && task.BackupType == BackupTypes.Mirror)
            {
                // A mirror compares and replaces file by file: too many requests for a cloud drive (section 6.3).
                throw new BackupException(Messages.Format(Messages.CloudNoMirror, DestinationStores.Label(destination)));
            }

            if (destination.ProtectsFiles && (task.BackupType == BackupTypes.Mirror || !(SeparateSets(task) || IsArchive(task))))
            {
                // A locked file cannot be replaced, and these two ways of copying replace files (section 6.3).
                throw new BackupException(ProtectionNeedsSets(destination, DestinationStores.Label(destination)));
            }
        }
    }

    /// <summary>Why a destination that protects its files takes only archives and separate set folders.</summary>
    public static string ProtectionNeedsSets(TaskDestination destination, string label)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return WormSettings.Of(destination) is { } worm
            ? Messages.Format(Messages.WormNeedsSets, label, worm.Days)
            : Messages.Format(Messages.ObjectLockNeedsSets, label);
    }

    private void PrepareTargets(RunContext run)
    {
        var destinations = run.Task.Destinations;
        if (run.Task.Application is not null)
        {
            if (run.Request.ApprovedTargets is not { } allowed || !allowed.Matches(destinations))
            {
                throw new BackupException(Messages.CopyIncomplete);
            }
            // Never open a store with a mutable destination supplied by discovery or variable expansion.
            destinations = allowed.Copy();
        }
        foreach (var destination in destinations)
        {
            var target = new Target(destination, DestinationStores.Label(destination));
            run.Targets.Add(target);
            _progress.Destinations.Add(target.Progress);
            try
            {
                if (!DestinationKinds.IsSupported(destination.Kind))
                {
                    throw new BackupException(CustosEdition.DestinationNotSupported(destination.Kind));
                }

                if (run.Task.Application is not null)
                {
                    SetManifest.CheckLocalPath("/", destination.Path);
                    RequireApplicationMounts(run, destination.Path, ReadMounts(destination.Path));
                }
                var store = _platform.OpenStore(destination, destination.Kind == DestinationKinds.Unc ? Session(destination.CredentialId) : null);
                store.Cancellation = run.Cancellation;
                store.LowPriority = _lowIo;
                target.Store = store;
                target.Root = store.Root;
                if (run.Task.Application is not null)
                {
                    if (target.Root != destination.Path || store.Kind != DestinationKinds.Local)
                    {
                        throw new BackupException(Messages.CopyIncomplete);
                    }
                    SetManifest.CheckLocalPath("/", target.Root);
                }
                target.SecurityFailed = !store.KeepsSecurity;
                CheckDestinationRoot(_platform, run.Task, destination, store);

                if (FilePathMap.IsUnix && store is LocalStore)
                {
                    store.CheckReady(); // A disconnected mount may leave an ordinary directory on the system disk.
                    store.CreateFolder(target.Root);
                }
                else
                {
                    store.CreateFolder(target.Root);
                    store.CheckReady();
                }
                if (store is LocalStore local && !IsArchive(run.Task) && !IsRemote(run.Task) && run.Task.BackupType != BackupTypes.Mirror)
                {
                    target.PathLimits = LimitsForBackup(run, target, local);
                }

                if (run.Access is { } access)
                {
                    // Archives always carry their date: every run is a set of its own.
                    target.Sets = SetCatalog.Scan(store, target.Root, run.Task.Id, access.WithStore(store), (path, reason) =>
                        _log.Write(RunLogLevel.Detail, Messages.Format(Messages.ArchiveSkipped, path, reason)));
                }
                else if (run.Task.BackupType == BackupTypes.Mirror)
                {
                    ReadMirror(run, target);
                }
                else if (SeparateSets(run.Task))
                {
                    target.Sets = SetCatalog.Scan(store, target.Root, run.Task.Id);
                }
                else
                {
                    target.SharedManifest = SetCatalog.TryReadHeader(store, store.Combine(target.Root, SetManifest.FileName));
                    ReadMappedSharedState(run, target);
                }

                string where = string.Equals(target.Label, target.Root, StringComparison.OrdinalIgnoreCase) || !DestinationKinds.IsFileSystem(destination.Kind)
                    ? target.Label
                    : $"{target.Label} ({target.Root})";
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.DestinationReady, where, AccountText(store.Account)));
            }
            catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                FailTarget(run, target, Messages.Format(Messages.DestinationUnavailable, target.Label, ex.Message));
            }
        }
    }

    /// <summary>The folder of a local destination: its path, or for a USB disk the folder on the disk with that label.</summary>
    /// <exception cref="BackupException">The disk is not connected or the path is not absolute.</exception>
    public static string ResolveRoot(IBackupPlatform platform, TaskDestination destination) => DestinationStores.ResolveRoot(platform, destination);

    private void DecideBackupType(RunContext run)
    {
        var task = run.Task;
        run.BackupType = task.BackupType;
        run.State = _store.GetBackupState(task.Id);
        // Even after changing every source and destination, a local or Bash task must not
        // take over a snapshot task's history or submit its sets to standard retention.
        if (run.Request.Snapshot is null && (run.State.HasSnapshotHistory ||
            run.ActiveTargets.SelectMany(t => t.Sets).Any(s => s.Header.Remote?.SnapshotMount is not null)))
        {
            throw new BackupException(Messages.SnapshotRequired);
        }
        if (run.BackupType is BackupTypes.Full or BackupTypes.Mirror)
        {
            return;
        }

        string? reason = FullReasonFromHistory(task, run.State, run.Request.StartedAt, run.Request.TimeZone);
        if (reason is null)
        {
            foreach (var target in run.ActiveTargets)
            {
                bool hasParent = SeparateSets(task) || IsArchive(task)
                    ? target.Sets.Any(s => string.Equals(s.Header.RunId, run.State.FullRunId, StringComparison.OrdinalIgnoreCase))
                    : target.SharedManifest is not null;
                var parent = SeparateSets(task)
                    ? target.Sets.Find(s => string.Equals(s.Header.RunId, run.State.FullRunId, StringComparison.OrdinalIgnoreCase))?.Header
                    : target.SharedManifest;
                if (parent is not null && target.PathLimits is not null &&
                    (!FilePathMap.IsUnix && (parent.FormatVersion == SetManifestHeader.MappedPathsVersion) != task.Layout.ShortenIncompatiblePaths || target.SharedNeedsFull))
                {
                    reason = Messages.FullBecausePathFormat;
                    break;
                }
                if (!hasParent)
                {
                    reason = Messages.Format(Messages.FullBecauseParentMissing, run.State.FullSetName ?? run.State.FullRunId, target.Label);
                    break;
                }
                if (!SeparateSets(task) && !IsArchive(task) && parent is not null
                    && (run.State.SharedWritePending || parent.TaskId != task.Id || parent.RunId != run.State.LastRunId))
                {
                    reason = Messages.Format(Messages.FullBecauseChain, target.Label);
                    break;
                }
                if ((SeparateSets(task) || IsArchive(task)) && !SetCatalog.CanExtend(target.Sets, run.State, run.BackupType))
                {
                    // This includes a missed run, an unproven predecessor or a known incomplete base.
                    reason = Messages.Format(Messages.FullBecauseChain, target.Label);
                    break;
                }
            }

            if (reason is null && IsRemote(task))
            {
                reason = RemoteBaseMissing(run);
            }
        }

        if (reason is not null)
        {
            run.BackupType = BackupTypes.Full;
            _log.Write(RunLogLevel.Info, reason);
        }
    }

    internal static bool KeepsSeparateSets(TaskDefinition task) => SeparateSets(task) || IsArchive(task);

    /// <summary>Rules for incremental and differential tasks that can be evaluated before opening any destination.</summary>
    internal static string? FullReasonFromHistory(TaskDefinition task, TaskBackupState state, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (state.FullRunId is null)
        {
            return Messages.FullBecauseFirst;
        }
        if (task.ForceFull.EveryRuns > 0 && state.RunsSinceFull + 1 >= task.ForceFull.EveryRuns)
        {
            return Messages.Format(Messages.FullBecauseEveryRuns, task.ForceFull.EveryRuns);
        }

        var local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        DateTime? full = state.FullAt is { } fullAt ? TimeZoneInfo.ConvertTime(fullAt, zone).DateTime : null;
        if (full?.Date != local.Date)
        {
            if (task.ForceFull.Weekday is { } weekday && Scheduling.ScheduleCalculator.IsoWeekday(local) == weekday)
            {
                return Messages.FullBecauseWeekday;
            }
            if (task.ForceFull.MonthDay is { } monthDay && Scheduling.ScheduleCalculator.IsMonthDay(monthDay, local))
            {
                return Messages.FullBecauseMonthDay;
            }
        }
        // GFS keeps full sets for weeks and months, so the first backup of each local ISO week is full.
        return task.Retention.Mode == RetentionModes.Gfs && KeepsSeparateSets(task)
            && full is { } previous && SetCatalog.IsoWeek(previous) != SetCatalog.IsoWeek(local)
            ? Messages.FullBecauseGfsWeek : null;
    }

    private void CreateSnapshots(RunContext run)
    {
        if (!run.Task.Vss.Enabled)
        {
            return;
        }

        var local = run.Task.Sources.Select(s => s.Path).Where(p => !IsNetworkPath(p) && Path.IsPathFullyQualified(p)).ToList();
        if (local.Count == 0)
        {
            return;
        }

        Phase(BackupPhases.Vss);
        try
        {
            run.Snapshots = _platform.CreateSnapshots(local);
            if (run.Snapshots is NoSnapshots)
            {
                throw new BackupException(Messages.SnapshotUnavailable);
            }
        }
        catch (BackupException ex)
        {
            run.Result.VssFailed = true;
            if (run.Task.Vss.OnFailure == VssFailureActions.Continue)
            {
                run.Result.Warnings++;
                _log.Write(RunLogLevel.Warning, Messages.Format(
                    CustosEdition.IsLinux ? Messages.LinuxSnapshotFailedContinue : OperatingSystem.IsMacOS() ? Messages.MacSnapshotFailedContinue : Messages.VssFailedContinue,
                    ex.Message));
            }
            else
            {
                throw new BackupException(Messages.Format(
                    CustosEdition.IsLinux ? Messages.LinuxSnapshotFailedAbort : OperatingSystem.IsMacOS() ? Messages.MacSnapshotFailedAbort : Messages.VssFailedAbort,
                    ex.Message), ex);
            }

            return;
        }

        // A provider can cover the parent but not a nested volume. Also check each requested path:
        // a native path returned unchanged is a live read, even if the provider forgot to report it.
        var notes = new List<string>(run.Snapshots.Notes);
        foreach (string path in local.Distinct(PathNames.Comparer))
        {
            string mapped = run.Snapshots.Map(path);
            if (PathNames.Comparer.Equals(Path.GetFullPath(mapped), Path.GetFullPath(path)))
            {
                notes.Add(Messages.Format(Messages.SnapshotPathUncovered, path));
            }
        }

        _diagnostics?.Write($"Snapshots: local_sources={local.Count}, coverage_warnings={notes.Count}, on_failure={run.Task.Vss.OnFailure}");
        if (notes.Count > 0)
        {
            run.Result.VssFailed = true;
            if (run.Task.Vss.OnFailure != VssFailureActions.Continue)
            {
                throw new BackupException(Messages.Format(Messages.LinuxSnapshotPartialAbort, string.Join(" ", notes)));
            }

            foreach (string note in notes)
            {
                run.Result.Warnings++;
                _log.Write(RunLogLevel.Warning, note);
            }
        }

        if (run.Snapshots.Description is { } made)
        {
            _log.Write(RunLogLevel.Info, Messages.Format(Messages.LinuxSnapshotCreated, made));
        }
        else if (!CustosEdition.IsLinux)
        {
            _log.Write(RunLogLevel.Info, OperatingSystem.IsMacOS() ? Messages.MacSnapshotCreated : Messages.VssCreated);
        }
    }

    /// <summary>A snapshot that cannot be trusted any more (it ran out of room while the files were read) fails the run
    /// before anything is kept: the next run reads the files again.</summary>
    private void CheckSnapshots(RunContext run)
    {
        if (run.MixedSourceHashes is not null)
        {
            // A re-scan can take as long as a copy. Do not start it on a replacement volume
            // and keep the last mount and snapshot checks after all source reads.
            CheckSourceMounts(run);
            CheckMixedSources(run);
        }
        CheckSourceMounts(run);
        if (run.Snapshots.Verify() is { } broken)
        {
            run.Result.VssFailed = true;
            throw new BackupException(broken);
        }
    }

    private HashSet<string> ExcludedDestinations(RunContext run) =>
        CustosEdition.IsLinux ? run.Targets.Where(target => target.Root.Length != 0 && target.Store is LocalStore)
            .SelectMany(target => new[] { NormalizeLocalPath(target.Root), CanonicalLocalPath(target.Root) }).ToHashSet(PathNames.Comparer) : [];

    private SourceScan ScanSource(RunContext run, SourceContext context, int i, FileFilter filter, HashSet<string> excluded, bool checking)
    {
        var source = context.Source;
        string readRoot = context.ReadRoot;
        string? liveRoot = excluded.Count != 0 ? CanonicalLocalPath(context.Session.LocalPath(source.Path)) : null;
        bool application = run.Task.Application is not null;
        if (application)
        {
            SetManifest.CheckLocalPath("/", readRoot);
        }
        return context.Session.Run(() => SourceScanner.Scan(source, i, readRoot, filter,
            (path, reason) =>
            {
                if (checking)
                {
                    throw new BackupException(Messages.MixedSourceChanged);
                }
                run.Result.Warnings++;
                run.UnreadableFolders++;
                _log.Write(RunLogLevel.Warning, Messages.Format(Messages.SourceEntryUnreadable, path, reason));
            },
            run.Cancellation,
            _platform.SkipFolder,
            (path, reason) =>
            {
                string message = Messages.Format(Messages.FolderSkippedMount, path, reason);
                if (application)
                {
                    throw new BackupException(message);
                }
                if (!checking)
                {
                    _log.Write(RunLogLevel.Info, message);
                }
            },
            _platform.IsRegularSourceFile,
            (path, original) =>
            {
                if (liveRoot is null || !excluded.Contains(Path.Combine(liveRoot, Path.GetRelativePath(readRoot, path))))
                {
                    return false;
                }

                if (!checking)
                {
                    run.Result.Warnings++;
                    _log.Write(RunLogLevel.Warning, Messages.Format(Messages.NestedDestinationSkipped, original));
                }
                return true;
            },
            application ? (path, link) => CheckOmittedEntry(run, path, link) : null));
    }

    private void ScanSources(RunContext run)
    {
        Phase(BackupPhases.Scan);
        var filter = new FileFilter(run.Task.Filters);
        var excluded = ExcludedDestinations(run);
        var usedTargets = new HashSet<string>(!IsArchive(run.Task) && FilePathMap.IsUnix ? PathNames.Comparer : StringComparer.OrdinalIgnoreCase);
        if (HasDatabases(run.Task))
        {
            // The dumps have this folder of the set; a source folder of that name becomes «db (2)».
            usedTargets.Add(Databases.DbTools.SetFolder);
        }

        for (int i = 0; i < run.Task.Sources.Count; i++)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            var source = run.Task.Sources[i];
            var context = new SourceContext(source);
            run.Sources.Add(context);
            try
            {
                context.Session = Session(IsNetworkPath(source.Path) ? source.CredentialId : null);
                string readRoot = context.Session.LocalPath(run.Snapshots.Map(source.Path));
                context.ReadRoot = readRoot;
                context.Scan = ScanSource(run, context, i, filter, excluded, checking: false);
            }
            catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                RecordError(run, Messages.Format(Messages.SourceUnavailable, source.Path, ex.Message));
                continue;
            }

            if (!context.Scan.Found)
            {
                RecordError(run, Messages.Format(Messages.SourceNotFound, source.Path));
                continue;
            }

            context.Target = context.Scan.IsFile
                ? SourceScanner.UniqueTargetName(usedTargets, context.Scan.Files[0].RelativePath)
                : run.Task.Layout.KeepTopDir ? SourceScanner.UniqueTargetName(usedTargets, SourceScanner.TopFolderName(source.Path)) : string.Empty;
            if (context.Target.Length == 0 && HasDatabases(run.Task)
                && context.Scan.Folders.Concat(context.Scan.Files.Select(f => f.RelativePath)).Any(p => IsInDbFolder(p)))
            {
                RecordError(run, Messages.Format(Messages.DbFolderTaken, source.Path));
                continue;
            }

            long bytes = context.Scan.Files.Sum(f => f.Size);
            run.Result.SourceFiles += context.Scan.Files.Count;
            run.Result.SourceBytes += bytes;
            _log.Write(RunLogLevel.Info, Messages.Format(Messages.SourceScanned, source.Path, context.Scan.Files.Count, Sizes.Format(bytes)));
        }
    }

    /// <summary>Validate the resolved root before creating a folder or running any write probe.</summary>
    public static void CheckDestinationRoot(IBackupPlatform platform, TaskDefinition task, TaskDestination destination,
        DestinationStore store, bool preview = false)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(store);
        string root = store.Root;
        if (store is LocalStore && !IsNetworkPath(root))
        {
            CheckLocalDatabasePaths(platform, task, root, preview);
        }
        if (task.BackupType == BackupTypes.Mirror && DestinationKinds.IsFileSystem(destination.Kind))
        {
            CheckMirrorRoot(platform, task, root);
        }
        else if (CustosEdition.IsLinux && store is LocalStore && !IsRemote(task))
        {
            string folder = CanonicalLocalPath(platform, root);
            foreach (var source in task.Sources.Where(source => !IsNetworkPath(source.Path) && Path.IsPathFullyQualified(source.Path)))
            {
                if (IsSameOrBelow(CanonicalLocalPath(platform, source.Path), folder))
                {
                    throw new BackupException(Messages.Format(Messages.DestinationContainsSource, root, source.Path));
                }
            }
        }
    }

    private static string NormalizeLocalPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private string CanonicalLocalPath(string path) => CanonicalLocalPath(_platform, path);

    private static string CanonicalLocalPath(IBackupPlatform platform, string path) =>
        NormalizeLocalPath(platform.CanonicalLocalPath(NormalizeLocalPath(path)));

    private void SelectFiles(RunContext run)
    {
        var refresh = InputsToRefresh(run, out bool overlap);
        Dictionary<string, bool>? choices = overlap ? new(PathNames.Comparer) : null;
        run.LastState = _store.LoadFileState(run.Task.Id, baseFull: false);
        var reference = run.BackupType switch
        {
            BackupTypes.Incremental => run.LastState,
            // In-place copies have no separate full set to inherit a reverted file from.
            BackupTypes.Differential when !SeparateSets(run.Task) && !IsArchive(run.Task) => run.LastState,
            BackupTypes.Differential => _store.LoadFileState(run.Task.Id, baseFull: true),
            _ => null,
        };

        var targets = run.ActiveTargets;
        byte[]? buffer = null;
        foreach (var context in run.Sources.Where(s => s.Scan is { Found: true }))
        {
            foreach (var file in context.Scan!.Files)
            {
                run.Cancellation.ThrowIfCancellationRequested();
                bool copy;
                if (run.BackupType == BackupTypes.Mirror)
                {
                    // Hash the source at most once for all candidate destinations.
                    copy = false;
                    string stored = StoredPath(context, file);
                    bool compared = false;
                    foreach (var target in targets)
                    {
                        if (target.Existing.TryGetValue(stored, out var held) && SameFile(held, file.Size, file.LastWriteUtc))
                        {
                            buffer ??= new byte[BufferSize];
                            if (!compared)
                            {
                                file.ComparedSha256 = SourceDigest(run, context, file, buffer);
                                compared = true;
                            }
                            if (file.ComparedSha256 is { } sha && MatchesHeld(run, target, stored, file, sha, buffer))
                            {
                                continue;
                            }
                        }
                        target.Needed.Add(stored);
                        copy = true;
                    }
                }
                else
                {
                    // A preserved timestamp is common after a sync, an extract or a bulk import. Never inherit
                    // bytes on metadata alone. A pre-v12 entry is copied until the reference has a digest.
                    copy = true;
                    if (reference is not null && refresh?.Contains(file.OriginalPath) != true
                        && reference.TryGetValue(file.OriginalPath, out var known)
                        && known.Size == file.Size && known.ModifiedTicks == file.LastWriteUtc.Ticks && known.Sha256 is not null
                        && SourceDigest(run, context, file, buffer ??= new byte[BufferSize]) == known.Sha256)
                    {
                        // Keep just one hash string per unchanged file between selection and commit.
                        file.ComparedSha256 = known.Sha256;
                        copy = false;
                    }
                }

                // The manifest and the change index share one decision per original path.
                // A replacement between comparisons must not turn an inherited name into
                // a claim to have written two copies when only one was actually selected.
                if (choices is not null && !choices.TryAdd(file.OriginalPath, copy) && choices[file.OriginalPath] != copy)
                {
                    throw new BackupException(HasDatabases(run.Task) ? Messages.MixedSourceChanged : Messages.CopyIncomplete);
                }
                if (copy)
                {
                    run.ToCopy.Add((context, file));
                    run.BytesToCopy += file.Size;
                }
            }
        }

        if (overlap && FilteredNamesChanged(run))
        {
            run.StoredNamesChanged = true;
        }
        _progress.CurrentFile = null;
        _progress.FilesTotal = run.ToCopy.Count + DumpsToTake(run).Count();
        _progress.BytesTotal = run.BytesToCopy + (DumpsToTake(run).Any() ? Math.Max(0, run.Request.DumpBytesHint) : 0);
        _log.Write(RunLogLevel.Info, Messages.Format(Messages.CopyPlanned, run.ToCopy.Count, Sizes.Format(run.BytesToCopy)));
        Report(force: true);
    }

    // If the comparison cannot read the file, select it. The normal copy path handles read retries, warnings,
    // vanishing files and retaining the last successful stamp, just as for files that changed size.
    private string? SourceDigest(RunContext run, SourceContext context, ScannedFile file, byte[] buffer)
    {
        _progress.CurrentFile = file.OriginalPath;
        run.Pause.WaitWhilePaused(run.Cancellation);
        run.Cancellation.ThrowIfCancellationRequested();
        try
        {
            using var input = OpenSourceFile(context, file, 1);
            return CompareDigest(run, input, buffer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write(RunLogLevel.Detail, Messages.Format(Messages.FileRetry, file.OriginalPath, ex.Message));
            return null;
        }
    }

    private string CompareDigest(RunContext run, Stream input, byte[] buffer)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (true)
        {
            Report(force: false);
            run.Pause.WaitWhilePaused(run.Cancellation);
            run.Cancellation.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                return SetManifest.ToHex(hash.GetHashAndReset());
            }
            hash.AppendData(buffer, 0, read);
        }
    }

    // A deletion or a return to the exact full version changes the recovery point even if no bytes need copying.
    private static bool SourceTreeChanged(RunContext run) =>
        run.Remote is null && run.SourceErrors == 0 && run.UnreadableFolders == 0 &&
        (run.StoredNamesChanged || run.LastState.Count > run.Result.SourceFiles || run.BackupType == BackupTypes.Differential &&
            run.Sources.Any(s => s.Scan is { Found: true } scan && scan.Files.Any(file =>
                !run.LastState.TryGetValue(file.OriginalPath, out var previous) || previous != file.Stamp)));

    private void CheckFreeSpace(RunContext run)
    {
        // An archive needs about as much as the last one did per source byte (section 6.3).
        double ratio = IsArchive(run.Task) ? Math.Clamp(run.State.CompressionRatio ?? 1.0, 0.05, 1.1) : 1.0;
        long needed = (long)(run.BytesToCopy * ratio) + DestinationReserve;
        foreach (var target in run.ActiveTargets)
        {
            // A server that does not tell how much room it has is not checked (section 6.3).
            long? free = FreeSpace(target);
            _diagnostics?.Write($"Destination {run.Targets.IndexOf(target) + 1}: kind={target.Destination.Kind}, seekable={target.Store.CanSeek}, worm={target.Store.Worm is not null}, free_bytes={free?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, estimated_bytes={needed}");
            if (free is { } available && available < needed)
            {
                FailTarget(run, target, Messages.Format(Messages.NotEnoughSpace, target.Label, Sizes.Format(needed), Sizes.Format(available)), outOfSpace: true);
            }
            else if (run.Request.Snapshot is not null && DestinationKinds.IsFileSystem(target.Destination.Kind))
            {
                target.SnapshotSpace = new SnapshotSpace(target, free);
            }
        }
    }

    // ---- Writing -----------------------------------------------------------------------------------------------

    private void OpenSets(RunContext run)
    {
        var task = run.Task;
        var startedLocal = TimeZoneInfo.ConvertTime(run.Request.StartedAt, run.Request.TimeZone).DateTime;
        run.SetName = SetNaming.Expand(task.Layout.NameTemplate, task.Name, startedLocal, _platform.ComputerName, run.BackupType);
        foreach (var target in run.ActiveTargets)
        {
            var store = target.Store;
            try
            {
                if (SeparateSets(task))
                {
                    var taken = SetNaming.TakenNames(store, target.Root);
                    target.SetName = UniqueSetName(run, target, taken);
                    target.SetFolder = store.Combine(target.Root, target.SetName);

                    // Where a folder cannot be renamed (S3, a NAS with WORM), the set is written in place: it counts
                    // when its manifest, written last, is there.
                    bool renames = store.CanRenameFolders(target.Root);
                    if (store.RenamesFolders && !renames)
                    {
                        _log.Write(RunLogLevel.Info, Messages.Format(Messages.FolderRenameRefused, target.Label));
                    }

                    if (task.Application is not null)
                    {
                        // Only publish a verified set by rename. PlanOutputPaths checks the longer staged tree too.
                        if (!renames || store is not LocalStore
                            || target.PathLimits?.Problem(target.Root, target.SetName + SetCatalog.PartialSuffix) is not null)
                        {
                            throw new IOException(Messages.CopyIncomplete);
                        }
                        // Preserve empty directories as explicit, verifiable components using the existing Unix format.
                        target.MappedFormat = true;
                    }
                    else if (renames && target.PathLimits is { } limits && !FilePathMap.StageUnderPartialName(limits, target.Root, target.SetName))
                    {
                        // This storage accepts the final name only. The unfinished marker already supports in-place sets.
                        renames = false;
                    }
                    target.WriteFolder = renames ? target.SetFolder + SetCatalog.PartialSuffix : target.SetFolder;
                    PlanOutputPaths(run, target);
                    target.OwnsWriteFolder = true;
                    store.CreateFolder(target.WriteFolder);

                    // If this run never finishes the set (the computer is switched off), a later run finds it by this.
                    UnfinishedMarker.Write(store, target.WriteFolder,
                        new UnfinishedMarker.Info(task.Id, run.Request.RunId, target.MappedFormat ? UnfinishedMarker.MappedWriting : UnfinishedMarker.Writing, run.Request.StartedAt));
                }
                else
                {
                    target.SetName = run.SetName;
                    target.SetFolder = target.Root;
                    target.WriteFolder = target.Root;
                    PlanOutputPaths(run, target);
                    if (run.BackupType != BackupTypes.Mirror && (target.MappedFormat || target.SharedManifest?.InPlace == true))
                    {
                        UnfinishedMarker.Write(store, target.Root, new UnfinishedMarker.Info(task.Id, run.Request.RunId,
                            UnfinishedMarker.MappedInPlaceWriting, run.Request.StartedAt));
                    }
                    if (run.BackupType == BackupTypes.Full && store.KeepsTimes)
                    {
                        ReadHeldFiles(run, target);
                    }
                }

                if ((run.BackupType is BackupTypes.Full or BackupTypes.Mirror || target.MappedFormat) && !task.Layout.DeleteEmptyDirs && store.HasFolders)
                {
                    // A full copy and a mirror reproduce the folder tree, empty folders included.
                    foreach (var context in run.Sources.Where(s => s.Scan is { Found: true, IsFile: false }))
                    {
                        foreach (string folder in LogicalFolders(context))
                        {
                            try
                            {
                                CreateFolder(target, target.CombinePhysical(target.WriteFolder, folder));
                            }
                            catch (IOException ex) when (CanRetryLength(target, ex))
                            {
                                CreateFolder(target, OverflowPath(target, folder, isDirectory: true));
                            }
                        }
                    }
                }

                target.Progress.State = DestinationStates.Writing;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                FailWriteTarget(run, target, ex);
            }
        }
    }

    /// <summary>
    /// What a shared folder holds before a full copy into it, for example the files Cobian left there (section 6.4):
    /// a file with the size, time and SHA-256 of its source is not written again. Replacing a file takes more
    /// rights than adding one, and some storage does not allow it at all.
    /// </summary>
    /// <remarks>Only the folders the sources go to are read, not the whole destination, which may hold much else.
    /// If they cannot be read, every file is simply written.</remarks>
    private void ReadHeldFiles(RunContext run, Target target)
    {
        var store = target.Store;
        var sources = run.Sources.Where(s => s.Scan is { Found: true }).ToList();
        var places = sources.Any(s => !s.Scan!.IsFile && s.Target.Length == 0)
            ? [(Folder: target.Root, Below: true)]
            : sources.Select(s => s.Scan!.IsFile ? (Folder: target.Root, Below: false) : (Folder: target.CombinePhysical(target.Root, s.Target), Below: true)).Distinct().ToList();
        try
        {
            foreach (var (folder, below) in places)
            {
                var entries = below ? store.ListFiles(folder) : store.List(folder).Where(e => !e.IsFolder);
                foreach (var entry in entries)
                {
                    target.Existing[MirrorPath(store, target.Root, entry.Path)] = new MirrorEntry(entry.Size, entry.ModifiedUtc);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            target.Existing.Clear();
            _log.Write(RunLogLevel.Detail, Messages.Format(Messages.FolderUnreadable, target.Root, ex.Message));
        }

        if (!run.State.SharedWritePending && target.Existing.Count != 0 && target.Previous.Count == 0 && target.SharedManifest is { } last
            && last.TaskId == run.Task.Id && last.RunId == run.State.LastRunId && !target.SharedNeedsFull)
        {
            try
            {
                using var manifest = store.OpenRead(store.Combine(target.Root, SetManifest.FileName));
                foreach (var entry in SetManifest.ReadFiles(manifest).Where(f => f.Sha256 is not null))
                {
                    target.Previous[entry.Path] = entry;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Without a usable manifest, compare files directly before deciding to keep them.
                target.Previous.Clear();
            }
        }
    }

    private void CopyFiles(RunContext run)
    {
        var buffer = new byte[BufferSize];
        foreach (var (context, file) in run.ToCopy)
        {
            run.Pause.WaitWhilePaused(run.Cancellation);
            run.Cancellation.ThrowIfCancellationRequested();
            if (run.ActiveTargets.Count == 0)
            {
                break;
            }

            _progress.CurrentFile = file.OriginalPath;
            Report(force: false);
            if (CopyFile(run, context, file, StoredPath(context, file), buffer, out bool written) is { } hash)
            {
                if (SeparateSets(run.Task) && run.MixedSourceHashes is null
                    && run.Copied.TryGetValue(file.OriginalPath, out var previous) && previous != hash)
                {
                    throw new BackupException(Messages.CopyIncomplete);
                }
                RememberCopied(run, file, hash);
                run.FolderFilesCopied++;
                run.StoredBytes += file.Size;
                if (written)
                {
                    run.Result.FilesProcessed++;
                    run.Result.BytesWritten += file.Size;
                }

                if (run.Request.LogEveryFile)
                {
                    _log.Write(RunLogLevel.Detail, written
                        ? Messages.Format(Messages.FileCopied, file.OriginalPath, Sizes.Format(file.Size))
                        : Messages.Format(Messages.FileAlreadyThere, file.OriginalPath));
                }
            }

            _progress.FilesDone++;
        }

        if (SeparateSets(run.Task) && run.MixedSourceHashes is null
            && (run.Failed.Overlaps(run.Copied.Keys) || run.Vanished.Overlaps(run.Copied.Keys)))
        {
            throw new BackupException(Messages.CopyIncomplete);
        }
        _progress.CurrentFile = null;
        Report(force: true);
        foreach (var target in run.ActiveTargets.Where(t => t.HeldFiles > 0))
        {
            _log.Write(RunLogLevel.Info, Messages.Format(Messages.HeldFilesKept, target.Label, target.HeldFiles, Sizes.Format(target.HeldBytes)));
        }
    }

    /// <summary>Copies one file to every active destination. Returns its SHA-256, or null if no destination has it now.</summary>
    /// <param name="written">The file was written somewhere; false when every destination had it already.</param>
    private string? CopyFile(RunContext run, SourceContext context, ScannedFile file, string targetPath, byte[] buffer, out bool written)
    {
        written = false;
        int attempts = 1 + Math.Clamp(run.Task.Copy.ReadRetries, 0, 5);
        long progressAtStart = _progress.BytesDone;
        for (int attempt = 1; ; attempt++)
        {
            _progress.BytesDone = progressAtStart;
            var outputs = new List<Output>();
            try
            {
                using var input = run.Task.Application is null
                    ? OpenSourceFile(context, file, 1) : Lowered(ApplicationFiles.Open(file.ReadPath));
                string? compared = null;
                if (run.BackupType == BackupTypes.Full && !SeparateSets(run.Task) && run.ActiveTargets.Any(t =>
                    t.Existing.TryGetValue(t.Physical(targetPath), out var existing) && SameFile(existing, file.Size, file.LastWriteUtc)))
                {
                    // A shared folder can already hold this file, including before the first CUSTOS run.
                    compared = CompareDigest(run, input, buffer);
                }
                var held = OpenOutputs(run, targetPath, file, outputs, compared, buffer);
                if (outputs.Count == 0 && held.Count == 0)
                {
                    return null;
                }
                if (compared is not null)
                {
                    if (outputs.Count == 0)
                    {
                        _progress.BytesDone += file.Size;
                        RecordHeld(held, file.Size);
                        return compared;
                    }
                    input.Position = 0;
                }

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (true)
                {
                    run.Pause.WaitWhilePaused(run.Cancellation);
                    run.Cancellation.ThrowIfCancellationRequested();
                    int read = ReadSource(input, buffer);
                    if (read == 0)
                    {
                        break;
                    }

                    hash.AppendData(buffer, 0, read);
                    WriteOutputs(run, outputs, buffer, read);
                    if (outputs.Count == 0 && held.Count == 0)
                    {
                        return null;
                    }

                    _progress.BytesDone += read;
                    _speed.Add(read);
                    Report(force: false);
                }

                string copied = SetManifest.ToHex(hash.GetHashAndReset());
                if (held.Count != 0 && copied != compared ||
                    run.BackupType == BackupTypes.Mirror && file.ComparedSha256 is { } expected && copied != expected
                        && run.ActiveTargets.Any(t => !t.Needed.Contains(targetPath)))
                {
                    // Never record a digest for bytes different from those we retained on another destination.
                    throw new BackupException(Messages.CopyIncomplete);
                }
                byte[]? security = KeepsSecurity(run) && outputs.Count > 0 ? context.Session.Run(() => _platform.ReadSecurity(file.ReadPath, folder: false)) : null;
                CompleteOutputs(run, outputs, file, targetPath, security);
                if (outputs.Count == 0 && held.Count == 0)
                {
                    return null;
                }

                RecordHeld(held, file.Size);
                written = outputs.Count > 0;
                return copied;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && outputs.Count == 0)
            {
                // Deleted after the scan: not a problem, it is simply no longer part of the source.
                run.Vanished.Add(file.OriginalPath);
                ReportVanishedSource(file);
                return null;
            }
            catch (SourceReadException ex) when (attempt < attempts)
            {
                AbandonOutputs(outputs);
                _log.Write(RunLogLevel.Detail, Messages.Format(Messages.FileRetry, file.OriginalPath, ex.Message));
                Delay(run);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && ex is not SourceReadException && attempt < attempts && outputs.Count == 0)
            {
                // Opening the source failed: locked or gone for a moment.
                _log.Write(RunLogLevel.Detail, Messages.Format(Messages.FileRetry, file.OriginalPath, ex.Message));
                Delay(run);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AbandonOutputs(outputs);
                _progress.BytesDone = progressAtStart;
                run.Result.Warnings++;
                run.FailedFiles++;
                run.Failed.Add(file.OriginalPath);
                _log.Write(RunLogLevel.Warning, Messages.Format(Messages.FileFailed, file.OriginalPath, ex.Message));
                return null;
            }
            catch
            {
                AbandonOutputs(outputs);
                throw;
            }
        }
    }

    private static void RecordHeld(List<Target> held, long size)
    {
        foreach (var target in held)
        {
            target.HeldFiles++;
            target.HeldBytes += size;
        }
    }

    private void ReportVanishedSource(ScannedFile file) =>
        _log.Write(CustosEdition.IsLinux ? RunLogLevel.Info : RunLogLevel.Detail, Messages.Format(Messages.FileVanished, file.OriginalPath));

    /// <returns>The destinations that hold this version of the file already (a full copy into a shared folder): they
    /// are not written.</returns>
    private List<Target> OpenOutputs(RunContext run, string targetPath, ScannedFile file, List<Output> outputs, string? compared, byte[] buffer)
    {
        var held = new List<Target>();
        foreach (var target in run.ActiveTargets)
        {
            if (run.BackupType == BackupTypes.Mirror)
            {
                if (!target.Needed.Contains(targetPath))
                {
                    // This mirror holds the file already.
                    continue;
                }
            }
            else if (compared is not null && target.Existing.TryGetValue(target.Physical(targetPath), out var there)
                && SameFile(there, file.Size, file.LastWriteUtc) && MatchesHeld(run, target, targetPath, file, compared, buffer))
            {
                held.Add(target);
                continue;
            }

            var store = target.Store;
            try
            {
                string final = target.CombinePhysical(target.WriteFolder, targetPath);
                try
                {
                    outputs.Add(Open(final));
                }
                catch (IOException ex) when (CanRetryLength(target, ex))
                {
                    outputs.Add(Open(OverflowPath(target, targetPath, isDirectory: false)));
                }

                Output Open(string path)
                {
                    if (store.Parent(path) is { } folder)
                    {
                        CreateFolder(target, folder);
                    }
                    return new Output(target, store.BeginWrite(path, TempSuffix), path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _diagnostics?.Error("open_file_output", ex);
                FailWriteTarget(run, target, ex);
            }
        }

        return held;
    }

    private void WriteOutputs(RunContext run, List<Output> outputs, byte[] buffer, int count)
    {
        for (int i = outputs.Count - 1; i >= 0; i--)
        {
            var output = outputs[i];
            try
            {
                output.Target.SnapshotSpace?.BeforeWrite(count);
                output.Writer.Stream.Write(buffer, 0, count);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                outputs.RemoveAt(i);
                Abandon(output);
                _diagnostics?.Error("write_file", ex);
                FailWriteTarget(run, output.Target, ex);
            }
        }
    }

    private void CompleteOutputs(RunContext run, List<Output> outputs, ScannedFile file, string targetPath, byte[]? security)
    {
        for (int i = outputs.Count - 1; i >= 0; i--)
        {
            var output = outputs[i];
            try
            {
                var store = output.Target.Store;
                if (IsSafeMirror(run) && store.FileExists(output.Final))
                {
                    // A safe mirror keeps the version it replaces (section 6.1).
                    MoveToBin(run, output.Target, output.Final);
                }

                string final = output.Final;
                // Some SMB servers only reveal a path limit when assigning the final name. The file is already
                // closed in this same set, so we can publish the complete bytes at a short location without a reread.
                output.Writer.Close();
                try
                {
                    if (output.Target.PathMap?.IsMapped(targetPath) == true)
                    {
                        ((LocalStore)store).CommitMapped(output.Writer, final, output.Target.PathMap.AlreadyOwned(targetPath));
                    }
                    else
                    {
                        output.Writer.Commit();
                    }
                }
                catch (IOException ex) when (CanRetryLength(output.Target, ex))
                {
                    final = OverflowPath(output.Target, targetPath, isDirectory: false);
                    CreateFolder(output.Target, store.Parent(final)!);
                    ((LocalStore)store).CommitMapped(output.Writer, final, output.Target.PathMap!.AlreadyOwned(targetPath));
                }
                store.SetFileTimes(final, file.CreationUtc, file.LastWriteUtc, file.Attributes);
                if (security is not null)
                {
                    ApplySecurity(run, output.Target, final, folder: false, security);
                }

                if (output.Target.PathMap?.IsMapped(targetPath) == true)
                {
                    output.Target.AdaptedFiles++;
                }
                output.Target.Files++;
                output.Target.Bytes += file.Size;
            }
            catch (ReplaceDeniedException ex)
            {
                // The file that was there stays; the destination goes on with the other files (section 6.4).
                outputs.RemoveAt(i);
                Abandon(output);
                output.Target.Refused.Add(targetPath);
                run.Refused.Add(file.OriginalPath);
                run.Result.Warnings++;
                _log.Write(RunLogLevel.Warning, Messages.Format(Messages.FileReplaceRefused, output.Target.Label, ex.Path, ex.Message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                outputs.RemoveAt(i);
                Abandon(output);
                FailWriteTarget(run, output.Target, ex);
            }
        }
    }

    private static int ReadSource(FileStream input, byte[] buffer)
    {
        try
        {
            return input.Read(buffer, 0, buffer.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SourceReadException(ex.Message, ex);
        }
    }

    private static void AbandonOutputs(List<Output> outputs)
    {
        foreach (var output in outputs)
        {
            Abandon(output);
        }

        outputs.Clear();
    }

    /// <summary>Gives up a file being written. Never throws: if the destination is gone, the temporary file stays, and
    /// it never looks like a finished copy anyway.</summary>
    private static void Abandon(Output output) => output.Writer.Abort();

    private void FinishSets(RunContext run)
    {
        // A set missing a whole source is not a backup of the task. A destination that failed does not stop the
        // others from finishing theirs (section 6.3), but then the run is an error and nothing is committed.
        if (run.SourceErrors > 0 || StopIncompleteFirstSnapshot(run))
        {
            return;
        }

        var finished = DateTimeOffset.UtcNow;
        string status = SetStatus(run);

        if (run.VerifyNew)
        {
            Phase(BackupPhases.Verify);
        }

        var remoteFiles = run.Remote is not null ? RemoteManifestFiles(run, out _, out _) : null;
        if (!SnapshotPublicationReady(run, remoteFiles, finished))
        {
            return;
        }
        foreach (var target in run.ActiveTargets)
        {
            var files = run.BackupType == BackupTypes.Mirror ? MirrorFiles(run, target)
                : remoteFiles ?? (target.Refused.Count > 0 ? [.. ManifestFiles(run, target: target)] : null);
            var header = target.SnapshotManifest?.Header ?? FolderHeader(run, target, files, finished, status);

            try
            {
                var store = target.Store;
                string? digest = null;
                if (run.Task.Application is not null)
                {
                    digest = WriteApplicationSet(run, target, header, files ?? ManifestFiles(run, target: target));
                    RequireApplicationMounts(run, target.Destination.Path, ReadMounts(target.Destination.Path));
                }
                else if (target.SnapshotManifest is { } staged)
                {
                    run.Request.SnapshotGuard?.Invoke();
                    target.SnapshotSpace!.Recheck();
                    staged.Writer.Commit();
                }
                else
                {
                    if (run.VerifyNew && run.Request.Snapshot is null)
                    {
                        VerifyNewFolder(run, target);
                    }
                    run.Request.SnapshotGuard?.Invoke();
                    run.Request.WorkspaceDatabaseGuard?.Invoke(run.Task, run.Cancellation);

                    using var writer = store.BeginWrite(store.Combine(target.WriteFolder, SetManifest.FileName), TempSuffix, StoreWriteMode.Stream);
                    writer.Durable = true;
                    target.RecoverySha256 = WriteRecoveryManifest(run, writer.Stream, header, files ?? ManifestFiles(run, target: target));
                    writer.Commit();
                }

                if (SeparateSets(run.Task) || (run.BackupType != BackupTypes.Mirror && (target.MappedFormat || target.SharedManifest?.InPlace == true)))
                {
                    UnfinishedMarker.TryRemove(store, target.WriteFolder);
                    if (digest is not null && store.FileExists(store.Combine(target.WriteFolder, UnfinishedMarker.FileName)))
                    {
                        throw new BackupException(Messages.CopyIncomplete);
                    }
                }

                if (!string.Equals(target.WriteFolder, target.SetFolder, StringComparison.Ordinal))
                {
                    store.MoveFolder(target.WriteFolder, target.SetFolder);
                }

                if (run.Task.Layout.DeleteEmptyDirs && !SeparateSets(run.Task) && store.HasFolders)
                {
                    RemoveEmptyFolders(store, target.SetFolder);
                }

                target.Completed = true;
                if (digest is not null)
                {
                    run.Result.ApplicationManifests[target.Destination.Id] = digest;
                }
                if (target.AdaptedFiles > 0)
                {
                    _log.Write(RunLogLevel.Info, Messages.Format(Messages.CopyPathsMapped, target.Label, target.AdaptedFiles));
                }
                target.NewSet = new StoredSet(target.SetFolder, header);
                target.Progress.State = DestinationStates.Done;
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.SetWritten, target.SetName, target.Label, target.Files, Sizes.Format(target.Bytes)));
            }
            catch (BackupException ex)
            {
                FailTarget(run, target, ex.Message);
            }
            catch (ReplaceDeniedException ex)
            {
                // The manifest of a shared folder is rewritten at every run, and such storage does not let it be.
                FailTarget(run, target, Messages.Format(Messages.ManifestReplaceRefused, target.Label, ex.Path, ex.Message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                FailWriteTarget(run, target, ex);
            }
            if (StopIncompleteFirstSnapshot(run))
            {
                return;
            }
        }

        run.SetsFinished = run.Targets.All(t => t.Completed);
        run.Verified = run.VerifyNew && run.SetsFinished;
    }

    private SetManifestHeader FolderHeader(RunContext run, Target target, List<ManifestFile>? files, DateTimeOffset finished, string status)
    {
        var header = BuildHeader(run, target.SetName, finished, status);
        // A refusal applies only to the destination that retained the old file.
        header.HasMissingSourceData |= target.Refused.Count > 0;
        if (target.MappedFormat)
        {
            header.FormatVersion = run.Task.Application is null
                ? SetManifestHeader.MappedVersionForPlatform : SetManifestHeader.UnixMappedPathsVersion;
            header.InPlace = !SeparateSets(run.Task) && run.BackupType != BackupTypes.Mirror;
        }
        if (files is not null)
        {
            header.SetFileCount = files.Count(f => f.InSet && !f.IsDirectory && f.Posix?.Type is null or "f");
            header.SetBytes = files.Where(f => f.InSet).Sum(f => f.Size);
        }
        else if (SeparateSets(run.Task) && run.Remote is null)
        {
            // Copied only counts distinct original paths, not their names inside the set.
            header.SetFileCount = run.FolderFilesCopied;
        }
        return header;
    }

    private SetManifestHeader BuildHeader(RunContext run, string setName, DateTimeOffset finished, string status) => new()
    {
        SetName = setName,
        TaskId = run.Task.Id,
        Application = run.Task.Application is { } app ? app with { CredentialId = null } : null,
        TaskName = run.Task.Name,
        RunId = run.Request.RunId,
        BackupType = run.BackupType,
        ParentFullRunId = run.BackupType is BackupTypes.Full or BackupTypes.Mirror ? null : run.State.FullRunId,
        ParentFullSetName = run.BackupType is BackupTypes.Full or BackupTypes.Mirror ? null : run.State.FullSetName,
        PreviousRunId = run.BackupType == BackupTypes.Incremental && (SeparateSets(run.Task) || IsArchive(run.Task))
            ? run.State.LastRunId : null,
        Computer = _platform.ComputerName,
        StartedAt = run.Request.StartedAt,
        FinishedAt = finished,
        Status = status,
        HasMissingSourceData = run.UnreadableFolders > 0 || run.FailedFiles > 0,
        Sources = run.Remote is { } remote
            ? [new ManifestSource { Id = remote.Source.Id, Path = RemoteLabel(remote.Source), Target = RemoteTarName }]
            : [.. run.Sources.Where(s => s.Scan is { Found: true }).Select(s => new ManifestSource { Id = s.Source.Id, Path = s.Source.Path, Target = s.Target })],
        SourceKind = run.Remote is null ? null : SourceKinds.Ssh,
        Remote = run.Remote?.Info is null ? null : ManifestRemoteOf(run),
        Databases = ManifestDatabases(run),
        FileCount = run.Result.SourceFiles,
        SetFileCount = run.Copied.Count,
        SetBytes = run.StoredBytes,
    };

    /// <summary>The status a set is written with: an error when a dump failed (the set is kept all the same).</summary>
    private static string SetStatus(RunContext run) =>
        run.DbErrors > 0 ? RunStatuses.Error : run.Result.Warnings > 0 ? RunStatuses.Warning : RunStatuses.Success;

    /// <summary>A path of a source that would land in the «db» folder of the set, which belongs to the dumps.</summary>
    public static bool IsInDbFolder(string relativePath) =>
        string.Equals(relativePath, Databases.DbTools.SetFolder, StringComparison.OrdinalIgnoreCase)
        || relativePath.StartsWith(Databases.DbTools.SetFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || relativePath.StartsWith(Databases.DbTools.SetFolder + "/", StringComparison.OrdinalIgnoreCase);

    /// <param name="pending">Files the archive writer has yet to read (7-Zip packs by name, so the manifest can come
    /// before them): they count as in the set, without a SHA-256.</param>
    /// <param name="target">The destination of a plain copy: a file it would not let replace is not in its set.</param>
    private static IEnumerable<ManifestFile> ManifestFiles(RunContext run, HashSet<string>? pending = null, Target? target = null)
    {
        foreach (var context in run.Sources.Where(s => s.Scan is { Found: true }))
        {
            foreach (var file in context.Scan!.Files)
            {
                if (run.Vanished.Contains(file.OriginalPath))
                {
                    continue;
                }

                string stored = StoredPath(context, file);
                bool inSet = run.Copied.TryGetValue(file.OriginalPath, out string? hash) || pending?.Contains(file.OriginalPath) == true;
                if (!inSet)
                {
                    // Bind an inherited payload to this scan, including when a legacy chain has no previous run ID.
                    hash = file.ComparedSha256;
                }
                if (!inSet && target is { MappedFormat: true } && !SeparateSets(run.Task)
                    && run.BackupType != BackupTypes.Full && target.Previous.TryGetValue(stored, out var previous)
                    && previous.InSet && previous.Size == file.Size && previous.ModifiedUtc == file.LastWriteUtc
                    && target.Physical(stored) == (previous.PhysicalPath ?? stored))
                {
                    inSet = true;
                    hash = previous.Sha256;
                }
                if (target?.Refused.Contains(stored) == true)
                {
                    (inSet, hash) = (false, null);
                }

                string? physical = target?.Physical(stored);
                yield return new ManifestFile(stored, file.Size, file.LastWriteUtc, inSet, hash)
                {
                    PhysicalPath = physical != stored ? physical : null,
                };
            }
        }

        if (target is { MappedFormat: true } && !run.Task.Layout.DeleteEmptyDirs)
        {
            foreach (string folder in run.Sources.Where(s => s.Scan is { Found: true, IsFile: false }).SelectMany(LogicalFolders).Distinct(PathNames.Comparer))
            {
                string physical = target.Physical(folder);
                yield return new ManifestFile(folder, 0, DateTime.UnixEpoch, true, null)
                {
                    IsDirectory = true,
                    PhysicalPath = physical == folder ? null : physical,
                };
            }
        }
    }

    /// <summary>Where a file goes inside the set: a file source under its (unique) name, a folder source below its
    /// top folder or directly in the set folder.</summary>
    private static string StoredPath(SourceContext context, ScannedFile file) =>
        context.Scan!.IsFile ? context.Target
            : context.Target.Length == 0 ? file.RelativePath
            : Path.Combine(context.Target, file.RelativePath);

    // ---- After a successful run --------------------------------------------------------------------------------

    private void Commit(RunContext run)
    {
        var files = new List<KeyValuePair<string, FileStamp>>();
        var selected = run.ToCopy.Select(c => c.File.OriginalPath).ToHashSet(PathNames.Comparer);
        foreach (var context in run.Sources.Where(s => s.Scan is { Found: true }))
        {
            foreach (var file in context.Scan!.Files)
            {
                if (run.Vanished.Contains(file.OriginalPath))
                {
                    continue;
                }

                if (!selected.Contains(file.OriginalPath))
                {
                    files.Add(new(file.OriginalPath, file.Stamp));
                }
                else if (run.Copied.TryGetValue(file.OriginalPath, out string? hash) && !run.Refused.Contains(file.OriginalPath))
                {
                    // Only the bytes that made it into the set define the next comparison.
                    files.Add(new(file.OriginalPath, file.Stamp with { Sha256 = hash }));
                }
                else if (run.LastState.TryGetValue(file.OriginalPath, out var previous))
                {
                    // Not copied this time (or not to every destination): keep what the last copy had, so the next
                    // run tries again.
                    files.Add(new(file.OriginalPath, previous with { Sha256 = null }));
                }
            }
        }

        double? ratio = IsArchive(run.Task) && run.StoredBytes > 0 ? (double)run.ArchiveBytes / run.StoredBytes : null;
        string? mounts = run.SourceMounts is { Count: > 0 }
            ? System.Text.Json.JsonSerializer.Serialize(run.SourceMounts, Json.ConfigJsonContext.Default.SourceMountMap) : null;
        if (run.Request.Snapshot is not null)
        {
            RecordSnapshotHistory(run, files);
        }
        _store.CommitRun(run.Task.Id, new CommittedRun(run.Request.RunId, run.BackupType, run.SetName, run.Request.StartedAt, run.Verified, ratio, mounts), files);
        run.Committed = true;
    }

    private void ApplyRetention(RunContext run)
    {
        var retention = run.Task.Retention;
        if (!(SeparateSets(run.Task) || IsArchive(run.Task))
            || retention.Mode is not (RetentionModes.Count or RetentionModes.Age or RetentionModes.Gfs))
        {
            return;
        }

        Phase(BackupPhases.Retention);
        foreach (var target in run.Targets.Where(t => t.Completed && t.NewSet is not null))
        {
            var plan = retention.Mode switch
            {
                RetentionModes.Age => SetCatalog.PlanAgeRetention(target.Kept, retention.MaxAgeDays, run.Request.StartedAt, run.Request.RunId),
                RetentionModes.Gfs => SetCatalog.PlanGfsRetention(target.Kept, retention.Gfs, run.Request.TimeZone, run.Request.RunId),
                _ => SetCatalog.PlanCountRetention(target.Kept, retention.KeepFull, run.Request.RunId),
            };
            var locked = LockedChains(run, target, plan);
            var removing = new UnfinishedMarker.Info(run.Task.Id, run.Request.RunId, UnfinishedMarker.Removing, DateTimeOffset.UtcNow);
            bool worm = target.Store.Worm is not null;

            // A chain goes from its newest set to its full set: one that breaks off leaves a shorter chain that
            // still restores (section 6.6).
            foreach (var chain in plan.GroupBy(ChainOf, StringComparer.OrdinalIgnoreCase))
            {
                if (locked.Contains(chain.Key))
                {
                    continue;
                }

                foreach (var set in chain.OrderByDescending(s => s.Header.StartedAt))
                {
                    run.Cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        SetCatalog.DeleteSet(set, target.Store, removing);
                        target.Kept.Remove(set);
                        run.Result.DeletedSets++;
                        _log.Write(RunLogLevel.Info, Messages.Format(Messages.SetDeleted, set.Header.SetName, target.Label));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        run.Result.Warnings++;
                        _log.Write(RunLogLevel.Warning, Messages.Format(worm ? Messages.SetDeleteRefusedWorm : Messages.SetDeleteFailed,
                            set.Header.SetName, target.Label, ex.Message));
                        break;
                    }
                }
            }
        }
    }

    /// <summary>A time for the run log, in the time zone of the run.</summary>
    private static string LocalTime(RunContext run, DateTimeOffset time) =>
        TimeZoneInfo.ConvertTime(time, run.Request.TimeZone).ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The full set a set belongs to: sets are only ever deleted as whole chains (section 6.6).</summary>
    private static string ChainOf(StoredSet set) => set.Header.ParentFullRunId ?? set.Header.RunId;

    /// <summary>
    /// The chains retention has to leave for now, because the destination still refuses to delete one of their sets
    /// (S3 Object Lock, section 6.3). That is not an error: the first run after the time deletes them.
    /// </summary>
    private HashSet<string> LockedChains(RunContext run, Target target, List<StoredSet> plan)
    {
        var chains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var set in plan)
        {
            DateTimeOffset? until;
            try
            {
                until = target.Store.LockedUntil(SetCatalog.LastWritten(set, target.Store));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The destination does not tell: deleting will.
                until = null;
            }

            if (until is { } time)
            {
                chains.Add(ChainOf(set));
                _log.Write(RunLogLevel.Info, Messages.Format(target.Store.Worm is not null ? Messages.SetLockedWorm : Messages.SetLocked,
                    set.Header.SetName, target.Label, LocalTime(run, time)));
            }
        }

        return chains;
    }

    // ---- Finishing ---------------------------------------------------------------------------------------------

    private void Cleanup(RunContext run)
    {
        foreach (var dump in run.Dumps.Where(d => d.Staged is not null))
        {
            try
            {
                dump.Staged!.Dispose();
            }
            catch (IOException ex)
            {
                _log.Write(RunLogLevel.Warning, ex.Message);
            }
        }

        foreach (var target in run.Targets)
        {
            target.SnapshotManifest?.Writer.Dispose();
            if (!target.Completed)
            {
                RemoveArchiveLeftovers(target);
            }
        }

        foreach (var target in run.Targets.Where(t => !t.Completed && t.OwnsWriteFolder))
        {
            // Our own unfinished set folder: remove it, it is not a backup.
            try
            {
                target.Store.Cancellation = CancellationToken.None;
                target.Store.DeleteFolder(target.WriteFolder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                _log.Write(RunLogLevel.Warning, Messages.Format(Messages.PartialNotRemoved, target.WriteFolder, ex.Message));
            }
        }

        foreach (var target in run.Targets)
        {
            try
            {
                target.Store.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The connection was gone already.
            }
        }

        run.Snapshots.Dispose();
        run.Remote?.Exports?.Dispose();
        run.Remote?.Session?.Dispose();
        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }

        _sessions.Clear();
    }

    private static void FinishResult(RunContext run)
    {
        var result = run.Result;
        // Before aggregating destination errors this captures cancellation or a run-wide failure,
        // including a source mount that disappeared during the final checks.
        bool allowReceipts = RunStatuses.IsSuccessful(result.Status);
        if ((run.Request.Snapshot is not null || run.Task.Application is not null) && !run.SetsFinished)
        {
            // Staging checks precede the final rename. Only published sets may be recorded as verified.
            // Keep failed checks, prior sets and any successfully committed destinations.
            result.Verify.Checks.RemoveAll(check => check.Ok && check.RunId == run.Request.RunId
                && !run.Targets.Any(t => t.Completed && t.Destination.Id == check.DestinationId));
        }
        if (result.Status != RunStatuses.Aborted)
        {
            result.Status = result.Status == RunStatuses.Error ? RunStatuses.Error : ComputeStatus(run);
            if (RunStatuses.IsSuccessful(result.Status) && !result.NothingToDo && !run.SetsFinished)
            {
                result.Status = RunStatuses.Error;
            }
        }

        result.SetName = run.SetName;
        FinishDatabases(run);
        foreach (var target in run.Targets)
        {
            bool invalid = run.DbErrors > 0 || result.Verify.Checks.Any(check =>
                !check.Ok && check.DestinationId == target.Destination.Id && (check.RunId == run.Request.RunId || result.NothingToDo));
            if (allowReceipts && !invalid && target.Completed && !target.Failed)
            {
                AddRecoveryReceipt(run, target);
            }
            result.Destinations.Add(new DestinationResult
            {
                DestinationId = target.Destination.Id,
                Status = !invalid && (target.Completed || (result.NothingToDo && !target.Failed)) ? RunStatuses.Success : RunStatuses.Error,
                SetName = target.Completed ? target.SetName : null,
                Bytes = target.Bytes,
                Error = target.Error ?? (invalid ? result.ErrorMessage : null),
            });
        }

        if (result.Status == RunStatuses.Error && result.ErrorMessage is null)
        {
            result.ErrorMessage = run.Targets.FirstOrDefault(t => t.Error is not null)?.Error ?? Messages.CopyIncomplete;
        }
    }

    private static string ComputeStatus(RunContext run)
    {
        if (run.Result.Errors > 0 || run.Targets.Any(t => t.Failed))
        {
            return RunStatuses.Error;
        }

        return run.Result.Warnings > 0 ? RunStatuses.Warning : RunStatuses.Success;
    }

    private void Fail(RunContext run, string message)
    {
        run.Result.Status = RunStatuses.Error;
        run.Result.Errors++;
        run.Result.ErrorMessage ??= message;
        _log.Write(RunLogLevel.Error, message);
    }

    private void RecordError(RunContext run, string message)
    {
        run.SourceErrors++;
        run.Result.Errors++;
        run.Result.ErrorMessage ??= message;
        _log.Write(RunLogLevel.Error, message);
    }

    private void FailWriteTarget(RunContext run, Target target, Exception error)
    {
        // Another process may fill the disk between measurements. The failure can surface
        // at flush or close, after the last block was accepted into a file buffer.
        bool full = target.SnapshotSpace is not null && error is IOException && (OperatingSystem.IsWindows()
            ? error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027) // DISK_FULL, HANDLE_DISK_FULL
            : error.HResult == 28); // ENOSPC on Linux and macOS
        FailTarget(run, target, Messages.Format(Messages.DestinationWriteFailed, target.Label, error.Message), outOfSpace: full);
    }

    private void FailTarget(RunContext run, Target target, string message, bool outOfSpace = false)
    {
        lock (_sync)
        {
            if (target.Failed)
            {
                return;
            }

            outOfSpace |= target.SnapshotSpace?.Insufficient == true;
            run.Result.OutOfSpace |= outOfSpace;
            string reason = run.Request.Snapshot is not null && outOfSpace ? Messages.HelperDestinationFull
                : run.Request.Snapshot?.Scope?.Engine == DbEngines.Sqlite
                    ? Monitor.RunReports.SafeSqliteReason(message) ?? Messages.HelperCheckLog : message;
            target.Failed = true;
            target.Error = reason;
            run.Result.Errors++;
            target.Progress.State = DestinationStates.Failed;
            target.Progress.Error = reason;
            run.Result.ErrorMessage ??= reason;
            _log.Write(RunLogLevel.Error, message);
            _diagnostics?.Write($"Destination failed: index={run.Targets.IndexOf(target) + 1}, kind={target.Destination.Kind}, completed={target.Completed}");
            Report(force: true);
        }
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------

    private INetworkSession Session(string? credentialId)
    {
        if (credentialId is null)
        {
            return ProcessSession.Instance;
        }

        if (!_sessions.TryGetValue(credentialId, out var session))
        {
            session = _platform.OpenSession(credentialId);
            _sessions.Add(credentialId, session);
        }

        return session;
    }

    /// <summary>Low I/O priority for the files of a run (section 6.6): the user's programs read and write first.</summary>
    private FileStream Lowered(FileStream stream)
    {
        if (_lowIo)
        {
            _platform.LowerIoPriority(stream.SafeFileHandle);
        }

        return stream;
    }

    private static void CreateFolder(Target target, string folder)
    {
        if (target.Store.HasFolders && target.CreatedFolders.Add(folder))
        {
            target.Store.CreateFolder(folder);
        }
    }

    /// <summary>Removes the folders below <paramref name="root"/> that hold nothing; links are left alone.</summary>
    private static void RemoveEmptyFolders(DestinationStore store, string root)
    {
        foreach (var folder in store.List(root).Where(e => e.IsFolder))
        {
            RemoveEmptyFolders(store, folder.Path);
            store.RemoveEmptyFolder(folder.Path);
        }
    }

    /// <summary>Bytes free in a destination; null if it does not tell.</summary>
    private static long? FreeSpace(Target target)
    {
        try
        {
            return target.Store.GetSpace(target.Root).FreeBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Delay(RunContext run)
    {
        if (run.Cancellation.WaitHandle.WaitOne(RetryDelay))
        {
            run.Cancellation.ThrowIfCancellationRequested();
        }
    }

    private void Phase(string phase)
    {
        _diagnostics?.Stage(phase);
        _progress.Phase = phase;
        Report(force: true);
    }

    private void Report(bool force)
    {
        if (_onProgress is null && _diagnostics is null)
        {
            return;
        }

        lock (_sync)
        {
            var now = _progressClock.Elapsed;
            if (!force && now - _lastProgress < ProgressInterval)
            {
                return;
            }

            _lastProgress = now;
            _progress.SpeedBps = _speed.BytesPerSecond;
            long remaining = Math.Max(0, _progress.BytesTotal - _progress.BytesDone);
            _progress.EtaS = _progress.SpeedBps > 0 && _progress.Phase == BackupPhases.Copy ? remaining / _progress.SpeedBps : null;
            _diagnostics?.Sample(_progress);
            _onProgress?.Invoke(_progress.Copy());
        }
    }

    private static string AccountText(string? account) =>
        account is not null ? Messages.Format(Messages.AsAccount, account) : string.Empty;

    /// <summary>A UNC path (<c>\\server\share</c>): read through a network logon, never through VSS.</summary>
    public static bool IsNetworkPath(string path) =>
        (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal))
        || (path.StartsWith("//", StringComparison.Ordinal) && path.Length > 2 && path[2] != '/');

    // ---- Types -------------------------------------------------------------------------------------------------

    private sealed class RunContext(BackupRequest request, PauseGate pause, CancellationToken cancellation)
    {
        public BackupRequest Request { get; } = request;

        /// <summary>The task with the variables in its paths filled in.</summary>
        public TaskDefinition Task { get; set; } = request.Task;

        public PathVariables Variables { get; set; } = new(_ => null, hasProfile: false, request.Task.Name, string.Empty, request.Task.BackupType, DateTime.Now);

        public PauseGate Pause { get; } = pause;

        public CancellationToken Cancellation { get; } = cancellation;

        public BackupResult Result { get; } = new() { BackupType = request.Task.BackupType };

        public string BackupType { get; set; } = request.Task.BackupType;

        public TaskBackupState State { get; set; } = TaskBackupState.Empty;

        public ISnapshotSet Snapshots { get; set; } = NoSnapshots.Instance;

        public List<Target> Targets { get; } = [];

        public List<Target> ActiveTargets => [.. Targets.Where(t => !t.Failed)];

        public List<SourceContext> Sources { get; } = [];

        public Dictionary<string, List<SourceMount>>? SourceMounts { get; set; }

        public Dictionary<string, FileStamp> LastState { get; set; } = new(PathNames.Comparer);

        public bool StoredNamesChanged { get; set; }

        public int FolderFilesCopied { get; set; }

        public List<(SourceContext Context, ScannedFile File)> ToCopy { get; } = [];

        public long BytesToCopy { get; set; }

        /// <summary>Copied files: original path → SHA-256.</summary>
        public Dictionary<string, string> Copied { get; } = new(PathNames.Comparer);

        // For staged mixed backups only. Never persisted as proof of application consistency.
        public Dictionary<string, string>? MixedSourceHashes { get; set; }

        public bool MixedSourceChanged { get; set; }

        public int FailedFiles { get; set; }

        /// <summary>Sources that were missing or could not be read at all.</summary>
        public int SourceErrors { get; set; }

        /// <summary>The events before were started, so the events after run too.</summary>
        public bool EventsStarted { get; set; }

        /// <summary>The database dumps of the run, planned at its start (section 6.2).</summary>
        public List<PlannedDump> Dumps { get; } = [];

        /// <summary>Database servers that could not be reached and dumps that failed.</summary>
        public int DbErrors { get; set; }

        /// <summary>A Linux server as the source (stage 2a); null for the other tasks.</summary>
        public RemoteRun? Remote { get; set; }

        /// <summary>Folders of the sources that could not be read: their files look deleted, but are not.</summary>
        public int UnreadableFolders { get; set; }

        /// <summary>Files deleted between the scan and the copy.</summary>
        public HashSet<string> Vanished { get; } = new(PathNames.Comparer);

        /// <summary>Original names that could not be read on at least one attempt after retries.</summary>
        public HashSet<string> Failed { get; } = new(PathNames.Comparer);

        /// <summary>Files a destination would not let replace (original paths): the next run copies them again.</summary>
        public HashSet<string> Refused { get; } = new(PathNames.Comparer);

        public string? SetName { get; set; }

        public bool SetsFinished { get; set; }

        public bool Committed { get; set; }

        /// <summary>Source bytes stored in the set (plain or packed).</summary>
        public long StoredBytes { get; set; }

        // ---- Archives

        public ArchiveAccess? Access { get; set; }

        public IArchiveWriter? Writer { get; set; }

        /// <summary>The manifest packed into the archive; set when the writer gets to it.</summary>
        public SetManifestHeader? Header { get; set; }

        public string? ArchiveRecoverySha256 { get; set; }

        /// <summary>Completed local archive entries, counting each stored path even for overlapping sources.</summary>
        public int ArchivedFiles { get; set; }

        /// <summary>A size or digest changed while the archive writer was reading the source.</summary>
        public string? ChangedArchiveSource { get; set; }

        /// <summary>Size of the archive (all volumes).</summary>
        public long ArchiveBytes { get; set; }

        /// <summary>This run verifies its new copy (section 6.5).</summary>
        public bool VerifyNew { get; set; }

        /// <summary>The new copy was verified in every destination.</summary>
        public bool Verified { get; set; }
    }

    private sealed class SourceContext(TaskSource source)
    {
        public TaskSource Source { get; } = source;

        public INetworkSession Session { get; set; } = ProcessSession.Instance;

        public SourceScan? Scan { get; set; }

        /// <summary>Folder (or file name) of this source inside the set; "" = the set folder itself.</summary>
        public string Target { get; set; } = string.Empty;

        /// <summary>The path read: inside the shadow copy when there is one.</summary>
        public string ReadRoot { get; set; } = string.Empty;
    }

    private sealed class Target(TaskDestination destination, string label)
    {
        public TaskDestination Destination { get; } = destination;

        public string Label { get; } = label;

        public DestinationProgress Progress { get; } = new() { DestinationId = destination.Id, Label = label };

        /// <summary>Where the files go; until the destination is opened, a stand-in that is never written to.</summary>
        public DestinationStore Store { get; set; } = LocalStore.Default;

        public string Root { get; set; } = string.Empty;

        public List<StoredSet> Sets { get; set; } = [];

        public SetManifestHeader? SharedManifest { get; set; }

        public SnapshotSpace? SnapshotSpace { get; set; }
        public (StoreWriter Writer, SetManifestHeader Header)? SnapshotManifest { get; set; }

        public string SetName { get; set; } = string.Empty;

        public string SetFolder { get; set; } = string.Empty;

        public string WriteFolder { get; set; } = string.Empty;

        /// <summary><see cref="WriteFolder"/> is a set folder this run made: removed if the run does not finish it.</summary>
        public bool OwnsWriteFolder { get; set; }

        public FilePathLimits? PathLimits { get; set; }
        public FilePathMap? PathMap { get; set; }
        public bool MappedFormat { get; set; }
        public bool SharedNeedsFull { get; set; }
        public int AdaptedFiles { get; set; }
        public string Physical(string logical) => PathMap?.Resolve(logical) ?? logical;
        public string CombineNative(string root, string relative) => FilePathMap.IsUnix && Store is LocalStore
            ? Store.CombineUnixPath(root, relative) : Store.Combine(root, relative);
        public string CombinePhysical(string root, string logical) => CombineNative(root, Physical(logical));

        public HashSet<string> CreatedFolders { get; } = new(PathNames.Comparer);

        /// <summary>Permissions could not be set here: no more tries in this run.</summary>
        public bool SecurityFailed { get; set; }

        public bool Failed { get; set; }

        public string? Error { get; set; }

        public bool Completed { get; set; }

        public StoredSet? NewSet { get; set; }

        public string? RecoverySha256 { get; set; }

        /// <summary>Sets of the task in this destination after retention, the new one included.</summary>
        public List<StoredSet> Kept { get; set; } = [];

        public int Files { get; set; }

        public long Bytes { get; set; }

        // ---- Archives

        /// <summary>The archive being written here (a file or the volumes).</summary>
        public Stream? Output { get; set; }

        /// <summary>Final names of the archive files, in order.</summary>
        public List<string> Parts { get; } = [];

        /// <summary>The files of the archive as they are written, in the order of <see cref="Parts"/>.</summary>
        public List<StoreWriter> Writers { get; } = [];

        /// <summary>Where each of them is read before it has its name (<see cref="StoreWriter.ReadPath"/>).</summary>
        public List<string> Temps => [.. Writers.Select(w => w.ReadPath)];

        /// <summary>Files already given their final name.</summary>
        public List<string> Renamed { get; } = [];

        /// <summary>The names in the destination folder, read once when a free set name is looked for.</summary>
        public HashSet<string>? TakenNames { get; set; }

        /// <summary>Files of the run this destination would not let replace (paths in the set): it keeps its own.</summary>
        public HashSet<string> Refused { get; } = new(PathNames.Comparer);

        /// <summary>Files a full copy into a shared folder found there in the same version and did not write.</summary>
        public int HeldFiles { get; set; }

        public long HeldBytes { get; set; }

        // ---- Mirror

        /// <summary>The files in the mirror before the run (or, for a full copy into a shared folder, in the folders its
        /// sources go to): path in the destination → size and time.</summary>
        public Dictionary<string, MirrorEntry> Existing { get; } = new(PathNames.Comparer);

        /// <summary>The files the last run put into the mirror (its manifest): only these are ever deleted.</summary>
        public Dictionary<string, ManifestFile> Previous { get; } = new(PathNames.Comparer);

        /// <summary>Files this mirror lacks or holds in another version.</summary>
        public HashSet<string> Needed { get; } = new(PathNames.Comparer);

        /// <summary>Where a safe mirror puts what this run replaces or deletes; made when first needed.</summary>
        public string? Bin { get; set; }

        public int MirrorRemoved { get; set; }
    }

    private readonly record struct MirrorEntry(long Size, DateTime ModifiedUtc);

    private sealed record Output(Target Target, StoreWriter Writer, string Final);

    private sealed class SourceReadException(string message, Exception inner) : IOException(message, inner);

    /// <summary>Speed over the last few seconds.</summary>
    private sealed class SpeedMeter
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Queue<(TimeSpan Time, long Bytes)> _samples = new();
        private long _total;

        public long BytesPerSecond
        {
            get
            {
                Trim();
                if (_samples.Count < 2)
                {
                    return 0;
                }

                var first = _samples.Peek();
                double seconds = (_clock.Elapsed - first.Time).TotalSeconds;
                return seconds <= 0.2 ? 0 : (long)((_total - first.Bytes) / seconds);
            }
        }

        public void Add(long bytes)
        {
            _total += bytes;
            _samples.Enqueue((_clock.Elapsed, _total));
            Trim();
        }

        private void Trim()
        {
            var limit = _clock.Elapsed - TimeSpan.FromSeconds(5);
            while (_samples.Count > 2 && _samples.Peek().Time < limit)
            {
                _samples.Dequeue();
            }
        }
    }
}
