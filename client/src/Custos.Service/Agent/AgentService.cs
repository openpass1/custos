using System.Globalization;
using System.Runtime.Versioning;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Storage;
using Custos.Core.Text;
using Custos.Service.Platform;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Custos.Service.Agent;

/// <summary>A request the agent refused; <see cref="Code"/> is one of <see cref="PipeProtocol.Errors"/>.</summary>
internal sealed class AgentRequestException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// The heart of the service: the configuration, the schedule with catch-up runs, the queue and the run in progress,
/// the live log and the history (sections 6.7 and 6.10). The interfaces talk to it through <see cref="Ipc.PipeServer"/>.
/// </summary>
/// <remarks>
/// Threads: the schedule is checked in <see cref="ExecuteAsync"/>; runs execute one at a time on their own thread
/// (the copy engine is synchronous); requests of the interfaces come from the thread pool. Everything shared is
/// guarded by <see cref="_lock"/> or is thread-safe by itself.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed partial class AgentService(ServiceInfo info, AgentEvents events, ILogger<AgentService> logger) : BackgroundService
{
    private const int HistoryLimit = 5000;
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;
    private static readonly TimeSpan MaxSleep = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LogFlushInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan RunnerStopTimeout = TimeSpan.FromSeconds(20);

    private readonly ConfigStore _config = new(DataFolders.Config, new HostSecretProtector());
    private readonly PendingRuns _queue = new();
    private readonly LiveLog _liveLog = new();
    private readonly JournalFile _journal = new(DataFolders.Journal);
    private readonly SemaphoreSlim _scheduleWake = new(0);
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly Lock _lock = new();
    private readonly Lock _publishLock = new();
    private readonly Dictionary<string, DateTimeOffset> _lastSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LogLine> _pendingLines = [];
    private readonly List<string> _problems = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AgentDatabase? _database;
    private HostPlatform? _platform;
    private ActiveRun? _current;
    private string? _sevenZipProblem;
    private long _version;
    private CancellationToken _stopping;

    /// <summary>Completes once the configuration and the database are loaded.</summary>
    public Task Ready => _ready.Task;

    private AgentDatabase Database => _database ?? throw new AgentRequestException(PipeProtocol.Errors.Internal, "The service is starting.");

    private HostPlatform Platform => _platform ?? throw new AgentRequestException(PipeProtocol.Errors.Internal, "The service is starting.");

    /// <summary>
    /// Whether users other than administrators may change tasks and settings (section 4). Off by default:
    /// the service runs as SYSTEM, so this is as good as making every user an administrator.
    /// </summary>
    public bool AllUsersMayEdit => _config.GetSettings().AllowAllUsersEdit;

    /// <summary>The hash of the program password (section 4), or null when none is set.</summary>
    public string? ProgramPasswordHash => _config.GetSettings().ProgramPasswordHash;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave the start of the host at once; loading the configuration and the database may take a while.
        await Task.Yield();
        _stopping = stoppingToken;
        Thread? runner = null;
        Task sourceVolumes = Task.CompletedTask;
        try
        {
            Start();
#if CUSTOS_LINUX
            try
            {
                await StrictLvmSnapshot.RecoverAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                // Capture retries recovery under its own lock. An unavailable VG must not disable unrelated tasks.
                Log(LogLineLevels.Warning, LinuxStrings.AppStrictStorageError);
            }
#endif
            if (SourceVolumesEnabled)
            {
                foreach (var task in _config.GetTasks())
                {
                    SourceVolumeTaskChanged(task, null, probe: false);
                }

                sourceVolumes = MeasureSourceVolumesAsync(stoppingToken);
            }

            runner = new Thread(RunnerLoop) { Name = "CUSTOS runs", IsBackground = true };
            runner.Start();
            _ = FlushLogLoopAsync(stoppingToken);
            _ = ProgramUpdateLoopAsync(stoppingToken);

            var lastCleanup = DateTimeOffset.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = ScheduleClock.GetUtcNow();
                if (now - lastCleanup > CleanupInterval)
                {
                    lastCleanup = now;
                    Cleanup(now);
                }

                TimeSpan sleep;
                try
                {
                    sleep = CheckSchedule(now);
                }
#pragma warning disable CA1031 // A broken schedule check must not stop the service; it is retried.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    ServiceLog.ScheduleFailed(logger, ex);
                    sleep = MaxSleep;
                }

                await ((Task)_scheduleWake.WaitAsync(sleep, stoppingToken)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            // A failed startup must not let IPC requests run against default permissions.
            _ready.TrySetCanceled(stoppingToken);
            StopRuns(runner);
            await sourceVolumes.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _linkLoop.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _journal.Dispose();
        }
    }

    // ---- Requests from the interfaces --------------------------------------------------------------------------

    public AgentSnapshot GetSnapshot()
    {
        // The number is taken before the state is read: a snapshot that read older data always has a lower
        // number than the one published after the change, and the interface keeps the highest.
        long version = Interlocked.Increment(ref _version);
        // A change during this read can invalidate a review, never make an older task look current.
        long revision = _config.ConfigRevision;
        var tasks = _config.GetTasks();
        var lastRuns = TryDatabase(db => db.GetLastRuns()) ?? [];
        var lastSuccess = TryDatabase(db => db.GetLastSuccessfulRuns()) ?? [];
        var priorities = Priorities(tasks);
        var queue = _queue.Snapshot(id => priorities.TryGetValue(id, out int p) ? p : null);
        var now = ScheduleClock.GetUtcNow();
        var zone = TimeZoneInfo.Local;
        ActiveRun? current;
        Dictionary<string, DateTimeOffset> slots;
        List<string> problems;
        PowerCountdown? power;
        lock (_lock)
        {
            current = _current;
            power = _powerCountdown;
            slots = new Dictionary<string, DateTimeOffset>(_lastSlots, StringComparer.OrdinalIgnoreCase);
            problems = [.. _problems];
        }

        var settings = _config.GetSettings();
        bool passwordSet = settings.ProgramPasswordHash is not null;
        settings.ProgramPasswordHash = null;
        // Unknown keys may belong to a newer service. Never publish them to every local session.
        settings.ExtensionData = null;
        var snapshot = new AgentSnapshot
        {
            ProgramPasswordSet = passwordSet,
            Version = version,
            ConfigRevision = revision,
            ComputerName = Environment.MachineName,
            Tasks = tasks,
            Credentials = _config.GetCredentials(),
            Settings = settings,
            States =
            [
                .. tasks.Select(t =>
                {
                    var success = lastSuccess.GetValueOrDefault(t.Id);
                    var last = lastRuns.GetValueOrDefault(t.Id);
                    var next = SlotPlanner.NextRun(t, slots.TryGetValue(t.Id, out var slot) ? slot : null, now, zone);
                    bool queued = queue.Any(q => SameId(q.TaskId, t.Id));
                    return new TaskState
                    {
                        TaskId = t.Id,
                        LastRun = last,
                        LastSuccess = success,
                        NextRun = next,
                        Queued = queued,
                        Running = current is not null && SameId(current.Task.Id, t.Id),
                        SourceVolume = DescribeSourceVolume(t, last, success),
                    };
                }),
            ],
            Queue = queue,
            Current = current?.Describe(),
            Problems = [.. problems, .. _config.Problems],
            SevenZipVersion = _platform?.Archives.SevenZipVersion,
            SevenZipProblem = _sevenZipProblem,
            SevenZipPhysicalCores = _platform?.CompressionPhysicalCores,
            Power = power,
            Server = _link?.Describe(revision) ?? new ServerLinkInfo
            {
                State = settings.ServerUrl is null ? ServerLinkStates.Off : ServerLinkStates.Offline,
                ServerUrl = settings.ServerUrl,
                Detail = _monitorProblem,
            },
            ProgramUpdate = DescribeProgramUpdate(),
        };
        AddPlatformState(snapshot);
        return snapshot;
    }

    /// <summary>What only one system adds to the state of the service (Linux: whether snapshots can be made).</summary>
    partial void AddPlatformState(AgentSnapshot snapshot);

    /// <summary>Called on the thread of the runs when a run has ended, before it is reported.</summary>
    partial void AfterRun(TaskDefinition task);

    public List<LogLine> GetRecentLog() => _liveLog.Recent();

    public HistoryResult GetHistory(HistoryRequest request)
    {
        int limit = Math.Clamp(request.Limit, 1, HistoryLimit);
        var runs = Database.GetHistory(request.TaskId, limit + 1, request.Before, request.ProblemsOnly);
        bool more = runs.Count > limit;
        if (more)
        {
            runs.RemoveAt(runs.Count - 1);
        }

        return new HistoryResult { Runs = runs, More = more };
    }

    /// <summary>The log file of a run, the lines that match (section 6.10). Detailed application logs require a local administrator.</summary>
    public RunLogResult ReadRunLog(RunLogRequest request, bool isAdmin = false)
    {
        int retention = _config.GetSettings().LogRetentionDays;
        if (!Guid.TryParse(request.RunId, out _))
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.Format(Messages.MonitorPayloadMissing, "run_id"));
        }

        if (request.Offset is < 0)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.Format(Messages.MonitorPayloadMissing, "offset"));
        }

        string? path = RunLogFile.Find(DataFolders.RunLogs, request.RunId);
        if (path is null || !isAdmin && path.StartsWith(Path.Combine(DataFolders.RunLogs, "applications")
            + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return new RunLogResult { RetentionDays = retention };
        }

        var filter = new LogFilter(LogFilterLevels.IsKnown(request.Level) ? request.Level : LogFilterLevels.All, request.Search);
        try
        {
            if (request.Offset is { } offset)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long length = stream.Length;
                stream.Position = Math.Min(offset, length);
                var bytes = new byte[Math.Min(length - stream.Position, RunLogResult.MaxCopyChunkBytes)];
                stream.ReadExactly(bytes);
                return new RunLogResult { Found = true, RetentionDays = retention, LogBytes = bytes, FileLength = length };
            }

            var excerpt = LogText.Read(path, filter.Matches, RunLogResult.MaxLines);
            return new RunLogResult
            {
                Found = true,
                Path = path,
                Lines = excerpt.Lines,
                Total = excerpt.Total,
                Matched = excerpt.Matched,
                RetentionDays = retention,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Internal, ex.Message);
        }
    }

    public OkResult RunTask(TaskRequest request, string user, bool isAdmin = false)
    {
        var task = _config.GetTask(request.TaskId) ?? throw NotFound();
#if CUSTOS_LINUX
        if (!request.MatchesRun(task, isAdmin))
        {
            return new OkResult { Ok = false, Message = LinuxStrings.AppStrictDenied };
        }
#endif
        string? refused = Enqueue(task, RunTriggers.Manual, null, user, individualAdmin: isAdmin);
        return new OkResult { Ok = refused is null, Message = refused };
    }

    public OkResult RunAll(string user)
    {
        int queued = 0;
        foreach (var task in _config.GetTasks().Where(t => t.Enabled).OrderByDescending(t => t.Priority))
        {
            if (Enqueue(task, RunTriggers.Manual, null, user, quiet: true) is null)
            {
                queued++;
            }
        }

        return new OkResult { Ok = queued > 0 };
    }

    public OkResult Stop(string? taskId, string user)
    {
        ActiveRun? current;
        bool removed;
        lock (_queueGate)
        {
            lock (_lock)
            {
                current = _current;
            }
            removed = taskId is not null && (current is null || !SameId(taskId, current.Task.Id)) && RemoveQueued(taskId);
        }

        if (current is not null && (taskId is null || SameId(taskId, current.Task.Id)))
        {
            current.Stopping = true;
            current.Cancel();
            Log(LogLineLevels.Warning, Messages.Format(Messages.RunStopping, current.Task.Name, user), current.Task.Id, current.RunId);
            PublishSnapshot();
            return OkResult.Instance;
        }

        if (taskId is not null && removed)
        {
            Log(LogLineLevels.Info, Messages.Format(Messages.RemovedFromQueue, _config.GetTask(taskId)?.Name ?? taskId, user), taskId);
            PublishSnapshot();
            return OkResult.Instance;
        }

        return new OkResult { Ok = false };
    }

    /// <summary>
    /// «Stop all tasks» of the tray: empties the queue first (or the next run would start the moment the current one
    /// stops), then stops the run in progress. Ok when there was something to stop.
    /// </summary>
    public OkResult StopAll(string user)
    {
        List<QueuedRun> removed;
        bool stopped;
        try
        {
            lock (_queueGate)
            {
                if (_queue.Snapshot(_ => null).Any(q => q.PendingSlot is not null))
                {
                    Database.CancelAllScheduledRuns();
                }
                removed = _queue.Clear();
            }
        }
        finally
        {
            // A storage failure must not prevent cancellation of the run in progress.
            stopped = Stop(null, user).Ok;
        }
        foreach (var run in removed)
        {
            Log(LogLineLevels.Info, Messages.Format(Messages.RemovedFromQueue, _config.GetTask(run.TaskId)?.Name ?? run.TaskId, user), run.TaskId);
        }

        if (removed.Count > 0 && !stopped)
        {
            PublishSnapshot();
        }

        return new OkResult { Ok = stopped || removed.Count > 0 };
    }

    public OkResult SetPaused(string? taskId, bool paused, string user)
    {
        ActiveRun? current;
        lock (_lock)
        {
            current = _current;
        }

        if (current is null || (taskId is not null && !SameId(taskId, current.Task.Id)) || current.Pause.IsPaused == paused
            || ApplicationPolicy.RequiresManualApproval(current.Task.Application))
        {
            return new OkResult { Ok = false };
        }

        if (paused)
        {
            current.Pause.Pause();
        }
        else
        {
            current.Pause.Resume();
        }

        Log(LogLineLevels.Info, Messages.Format(paused ? Messages.RunPaused : Messages.RunResumed, current.Task.Name, user), current.Task.Id, current.RunId);
        PublishSnapshot();
        return OkResult.Instance;
    }

    public TaskDefinition SaveTask(TaskSaveRequest request, string user, string? sid)
    {
        // %USERPROFILE% and the like in the paths refer to whoever made the task (section 6.2).
        if (!request.PreserveUnassignedProfile)
        {
            request.Task.ProfileSid ??= sid;
        }

        TaskChange change;
        try
        {
            change = _config.SaveTask(request.Task, request.BaseRevision, "local:" + user, DateTimeOffset.UtcNow);
        }
        catch (ConfigException ex)
        {
            throw Refused(ex);
        }

        return OnTaskSaved(change, user);
    }

    private TaskDefinition OnTaskSaved(TaskChange change, string user)
    {
        if (change.ScheduleReset)
        {
            SetLastSlot(change.Saved.Id, DateTimeOffset.UtcNow);
        }

        Log(LogLineLevels.Info, Messages.Format(change.Previous is null ? Messages.TaskCreatedBy : Messages.TaskChangedBy, change.Saved.Name, user), change.Saved.Id);
        NoteConfigChange(change.Saved);
        PublishSnapshot();
        _scheduleWake.Release();
        return change.Saved;
    }

    /// <summary>
    /// Switches several tasks on or off (the group action of the main window). Each goes through the same checks as
    /// a save in the editor; one that fails is named in the result and the others still change. A task switched on
    /// counts its schedule from now, so the tasks do not all catch up at once.
    /// </summary>
    public TasksEnableResult EnableTasks(TasksEnableRequest request, string user)
    {
        var result = new TasksEnableResult();
        foreach (string taskId in request.TaskIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var task = _config.GetTask(taskId);
            if (task is null || task.Enabled == request.Enabled)
            {
                continue;
            }

            int revision = task.Revision;
            task.Enabled = request.Enabled;
            TaskChange change;
            try
            {
                change = _config.SaveTask(task, revision, "local:" + user, DateTimeOffset.UtcNow);
            }
            catch (ConfigException ex)
            {
                result.Problems.Add(task.Name + ": " + ex.Message);
                continue;
            }

            if (change.ScheduleReset)
            {
                SetLastSlot(change.Saved.Id, DateTimeOffset.UtcNow);
            }

            Log(LogLineLevels.Info, Messages.Format(request.Enabled ? Messages.TaskEnabledBy : Messages.TaskDisabledBy, change.Saved.Name, user), change.Saved.Id);
            NoteConfigChange(change.Saved);
            result.Changed++;
        }

        if (result.Changed > 0)
        {
            PublishSnapshot();
            _scheduleWake.Release();
        }

        return result;
    }

    public OkResult DeleteTask(string taskId, string user, bool allowApplication = false, bool allowWorkspaceDatabase = false,
        ServerTaskRevision? panelRevision = null)
    {
        TaskDefinition removed;
        lock (_queueGate)
        {
            lock (_lock)
            {
                if (_current is not null && SameId(_current.Task.Id, taskId))
                {
                    throw new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.DeleteWhileRunning);
                }
            }

            try
            {
                removed = _config.DeleteTask(taskId, allowApplication, allowWorkspaceDatabase, panelRevision)
                    ?? throw NotFound();
            }
            catch (ConfigException ex)
            {
                throw Refused(ex);
            }
            RemoveQueued(taskId, invalidated: true);
        }
#if CUSTOS_LINUX
        if (removed.Application is not null)
        {
            ApplicationVault.Forget(removed);
        }
        if (ConfigStore.IsWorkspaceDatabaseTask(removed))
        {
            DatabaseWorkspace.Forget(removed);
        }
#endif
        TryDatabase(db =>
        {
            db.ForgetTask(taskId);
            return true;
        });
        lock (_lock)
        {
            _lastSlots.Remove(taskId);
        }

        Log(LogLineLevels.Info, Messages.Format(Messages.TaskDeletedBy, removed.Name, user), taskId);
        NoteConfigChange(deletedTaskId: removed.Id, deletedProfile: removed.Application?.Version == 2);
        PublishSnapshot();
        return OkResult.Instance;
    }

    public OkResult Import(TasksImportRequest request, string user, string? sid)
    {
        if (request.Tasks.Any(ConfigStore.IsWorkspaceDatabaseTask))
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.WorkspaceDbProtected);
        }
        if (request.Tasks.Any(ConfigStore.IsSnapshotTask))
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.HelperLocalOnly);
        }
        foreach (var task in request.Tasks)
        {
            // %USERPROFILE% and the like refer to whoever made the task (section 6.2). A task from a file keeps that
            // person while their profile is on this computer; on a reinstalled one it is gone, and whoever imports
            // takes their place.
            if (request.KeepIds && task.ProfileSid is { } profile && !ProfileVariables.HasProfile(profile))
            {
                task.ProfileSid = null;
            }

            task.ProfileSid ??= sid;
        }

        List<TaskChange> changes;
        try
        {
            changes = _config.Import(request.Tasks, [.. request.Credentials.Select(c => (c.Credential, c.Password))], "local:" + user, DateTimeOffset.UtcNow,
                keepIds: request.KeepIds, cloudApps: request.CloudApps, expectedConfigRevision: request.ExpectedConfigRevision);
        }
        catch (ConfigException ex)
        {
            throw Refused(ex);
        }

        RecheckCredentials(request.Credentials.Select(c => c.Credential.Id));
        foreach (var credential in request.Credentials)
        {
            Core.Cloud.OAuthTokens.Forget(credential.Credential.Id);
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var change in changes)
        {
            if (RemoveQueued(change.Saved.Id, beforeImport: change.Saved.ImportStamp, invalidated: true))
            {
                Log(LogLineLevels.Warning, Messages.TransferRunExpired, change.Saved.Id);
            }

            if (change.ScheduleReset)
            {
                SetLastSlot(change.Saved.Id, now);
            }

            NoteConfigChange(change.Saved);
        }

        Log(LogLineLevels.Info, Messages.Format(request.KeepIds ? Messages.TasksLoadedBy : Messages.TasksImportedBy, changes.Count, user));
        PublishSnapshot();
        _scheduleWake.Release();
        return OkResult.Instance;
    }

    /// <summary>
    /// The file of exported tasks (section 9a). With a password, the secrets of their accounts go in encrypted with it:
    /// this is the only way a password stored here ever leaves the service, so only administrators may ask.
    /// </summary>
    public TasksExportResult ExportTasks(TasksExportRequest request, string user)
    {
        List<TaskDefinition> tasks;
        List<Credential> credentials;
        try
        {
            (tasks, credentials) = _config.GetExportSelection(request.TaskIds, request.AllAccounts, request.ExpectedConfigRevision);
        }
        catch (ConfigException ex)
        {
            throw Refused(ex);
        }

        var unreadable = new List<string>();
        string? Secret(string credentialId)
        {
            try
            {
                return _config.GetPassword(credentialId);
            }
            catch (ConfigException)
            {
                unreadable.Add(_config.GetCredential(credentialId)?.DisplayName ?? credentialId);
                return null;
            }
        }

        Core.Transfer.ExportFile file;
        try
        {
            bool secrets = request.Password is not null;
            file = Core.Transfer.TaskExport.Create(tasks, credentials, secrets ? Secret : null, secrets ? _config.GetCloudApps() : null,
                request.Password, Environment.MachineName, DateTimeOffset.UtcNow, request.AllAccounts);
        }
        catch (Core.Transfer.ExportException ex)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, ex.Message);
        }

        // The individual passwords were read after selecting the accounts. Discard a mixed revision.
        if (request.ExpectedConfigRevision is { } reviewed && reviewed != _config.ConfigRevision)
        {
            throw Refused(new ConfigException(Messages.TransferChanged) { IsConflict = true });
        }

        Log(LogLineLevels.Info, Messages.Format(request.Password is null ? Messages.TasksExportedBy : Messages.TasksExportedWithSecretsBy, tasks.Count, user));
        return new TasksExportResult
        {
            Content = System.Text.Encoding.UTF8.GetString(Core.Transfer.TaskExport.Serialize(file)),
            Tasks = tasks.Count,
            Unreadable = unreadable,
        };
    }

    public Credential SaveCredential(CredentialInput input)
    {
        try
        {
            var saved = _config.SaveCredential(input.Credential, input.Password);
            RecheckCredentials([saved.Id]);
            NoteConfigChange();
            PublishSnapshot();
            return saved;
        }
        catch (ConfigException ex)
        {
            throw Refused(ex);
        }
    }

    public OkResult DeleteCredential(string credentialId)
    {
        try
        {
            if (!_config.DeleteCredential(credentialId))
            {
                throw NotFound();
            }

            Core.Cloud.OAuthTokens.Forget(credentialId);
            RecheckCredentials([credentialId]);
        }
        catch (ConfigException ex)
        {
            throw Refused(ex);
        }

        NoteConfigChange();
        PublishSnapshot();
        return OkResult.Instance;
    }

    /// <param name="isAdmin">False for a user who may change settings only because everybody may: the rights
    /// (who may change things and what users see of the interface) stay as an administrator set them.</param>
    public OkResult SaveSettings(AgentSettings settings, string user, bool isAdmin)
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            // Recheck local authorization at the write, including when a previous
            // administrator request completed after the IPC permission check.
            lock (_bindingLock)
            {
                var current = _config.GetSettings();
                settings.ExtensionData = current.ExtensionData;
                if (!isAdmin)
                {
                    if (!current.AllowAllUsersEdit)
                    {
                        throw new AgentRequestException(PipeProtocol.Errors.Forbidden, Messages.NotAllowed);
                    }
                    settings.AllowAllUsersEdit = current.AllowAllUsersEdit;
                    settings.TrayMode = current.TrayMode;
                    settings.AllowRemoteEdit = current.AllowRemoteEdit;
                    settings.CheckUpdates = current.CheckUpdates;
                    settings.DebugLogging = current.DebugLogging;
                }
#if CUSTOS_LINUX
                bool enabled = current.AllowRemoteEdit;
                if (isAdmin && !enabled && settings.AllowRemoteEdit && _monitorProblem is not null)
                {
                    throw new AgentRequestException(PipeProtocol.Errors.Internal, _monitorProblem);
                }
                if (isAdmin && (!settings.AllowRemoteEdit || !enabled) && _linkStore?.Get().Workspace is { Revoked: false })
                {
                    _linkStore.Update(state => state.Workspace = state.Workspace?.Suspend());
                }
#endif
                _config.SaveSettings(settings);
            }
        }
        catch (ConfigException ex)
        {
            throw Refused(ex);
        }

        ApplyLanguage();
        Log(LogLineLevels.Info, Messages.Format(Messages.SettingsChangedBy, user));
        NoteConfigChange();
        PublishSnapshot();
        return OkResult.Instance;
    }

    /// <summary>Sets, changes or removes (null) the program password (section 4). The site learns from the next
    /// configuration snapshot that a password is set, never the password or its hash.</summary>
    public OkResult SetProgramPassword(string? password, string user, string? expectedHash, out string? savedHash)
    {
        if (password is not null && ProgramPassword.Problem(password) is { } problem)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, problem);
        }

        savedHash = password is null ? null : ProgramPassword.Hash(password);
        if (!_config.TrySetProgramPasswordHash(expectedHash, savedHash))
        {
            throw new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.PasswordChanged);
        }
        Log(LogLineLevels.Info, Messages.Format(password is null ? Messages.PasswordRemovedBy : Messages.PasswordSetBy, user));
        NoteConfigChange();
        PublishSnapshot();
        return OkResult.Instance;
    }

    /// <summary>A wrong program password was typed: noted in the live log, where an administrator sees it.</summary>
    public void NoteWrongPassword(string user) => Log(LogLineLevels.Warning, Messages.Format(Messages.PasswordWrongBy, user));

    /// <summary>"Find" in the database server dialog: running servers and folders of their programs.</summary>
    public DbFindResult FindDatabases() => DbFinder.Find(_stopping);

    /// <summary>Connects to a database server as the task would and lists its databases ("Test connection").</summary>
    public DbTestResult TestDatabase(DbTestRequest request, string? sid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? profile = request.ProfileSid ?? sid;
        var variables = new PathVariables(Platform.Variables(profile), profile is not null, request.TaskName ?? string.Empty,
            Platform.ComputerName, BackupTypes.Full, DateTime.Now);
        return TestDatabase(request, variables, cancellationToken, out _);
    }

    // Keep the unfiltered inventory and the server's case rules local to the service.
    private DbTestResult TestDatabase(DbTestRequest request, PathVariables variables, CancellationToken cancellationToken, out DbServerInfo? inventory)
    {
        inventory = null;
        var server = request.Server;
        server.BinDir = variables.Expand(server.BinDir ?? string.Empty, out string? problem);
        if (problem is not null)
        {
            return new DbTestResult { Error = problem };
        }

        if (DbProviderSettings.Problem(server) is { } reason)
        {
            return new DbTestResult { Error = reason };
        }

        if (server.Engine != DbEngines.Sqlite && !Path.IsPathFullyQualified(server.BinDir))
        {
            return new DbTestResult { Error = Messages.Format(Messages.PathNotAbsolute, server.BinDir) };
        }

        try
        {
            DbAccount? account;
            if (request.Credential is { } typed)
            {
                string? password = typed.Password;
                if (password is null && _config.GetCredential(typed.Credential.Id) is not null)
                {
                    password = _config.GetPassword(typed.Credential.Id);
                }

                account = new DbAccount(typed.Credential.User, password ?? string.Empty);
            }
            else
            {
                account = server.CredentialId is { } id ? Platform.GetDbAccount(id) : null;
            }

            var client = Platform.CreateDbClient(server, account);
            (client as ProcessDbClient)?.CheckTools();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping, cancellationToken);
            var info = client.Inspect(timeout.Token);
            inventory = info;
            var system = DbTools.SystemDatabases(server.Engine);
            var comparer = DbTools.NameComparer(server.Engine, info.CaseSensitiveNames);
            return new DbTestResult
            {
                Ok = true,
                Version = info.Version,
                Databases = [.. info.Databases.Where(n => !system.Contains(n, comparer))],
                DataDir = info.DataDir,
            };
        }
        catch (Exception ex) when (ex is DbException or BackupException or ConfigException)
        {
            return new DbTestResult { Error = ex.Message };
        }
    }

    /// <summary>Tries to write to a destination as the task would ("Check access" in the editor).</summary>
    public DestinationTestResult TestDestination(DestinationTestRequest request, string? sid)
    {
        var destination = request.Destination;
        string? profile = request.ProfileSid ?? sid;
        var variables = new PathVariables(Platform.Variables(profile), profile is not null, request.TaskName ?? string.Empty,
            Platform.ComputerName, request.BackupType ?? BackupTypes.Full, DateTime.Now);
        destination.Path = variables.Expand(destination.Path ?? string.Empty, out string? problem);
        if (problem is not null)
        {
            return new DestinationTestResult { Error = problem };
        }

        if (!DestinationKinds.IsSupported(destination.Kind))
        {
            return new DestinationTestResult { Error = CustosEdition.DestinationNotSupported(destination.Kind) };
        }

        if (DestinationStores.Problem(destination) is { } lacking)
        {
            return new DestinationTestResult { Error = lacking };
        }

        NetworkLogon? session = null;
        DestinationStore? store = null;
        string? folder = null;
        try
        {
            if (destination.Kind == DestinationKinds.Unc && request.Credential is { Password: { } password } logon)
            {
                session = NetworkLogon.Open(logon.Credential.User, logon.Credential.Domain, password);
            }

            // An account typed in the editor and not saved yet is tried as it is.
            var account = !DestinationKinds.IsFileSystem(destination.Kind) && request.Credential is { Password: { } secret } typed
                ? new StoreAccount(typed.Credential.User, secret)
                : null;
            store = DestinationStores.Open(Platform, destination, session, account);
            // Unix SMB mount points are private to this operation and disappear when the session is disposed.
            folder = destination.Kind == DestinationKinds.Unc ? destination.Path
                : DestinationKinds.IsFileSystem(destination.Kind) ? store.Root : store.Label;
            store.CheckReady();
            List<string> details;
            bool writeSkipped = false;
            bool cleanupFailed = false;
            if (store is LocalStore local)
            {
                var profileLimits = local.GetPathLimits(probe: true, refresh: true, _stopping);
                writeSkipped = !profileLimits.WriteTested;
                cleanupFailed = profileLimits.CleanupWarning is not null;
                details = [.. profileLimits.Details];
                if (!cleanupFailed && (!writeSkipped || local.Worm is not null))
                {
                    details.AddRange(local.Describe());
                }
            }
            else
            {
                store.Probe();
                details = [.. store.Describe()];
            }

            return new DestinationTestResult
            {
                Ok = true,
                Folder = folder,
                FreeBytes = store.GetSpace(store.Root).FreeBytes,
                Fingerprint = (store as RemoteStore)?.SeenFingerprint,
                WriteTestSkipped = writeSkipped,
                ProbeCleanupFailed = cleanupFailed,
                Details = details,
            };
        }
        catch (ServerTrustException ex)
        {
            return new DestinationTestResult
            {
                Folder = folder,
                Error = ex.Message,
                Fingerprint = ex.Seen.Length > 0 ? ex.Seen : null,
                TrustNeeded = ex.Seen.Length > 0,
                FingerprintChanged = ex.Expected is not null,
            };
        }
        catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new DestinationTestResult { Folder = folder, Error = ex.Message };
        }
        finally
        {
            store?.Dispose();
            session?.Dispose();
        }
    }

    // ---- Start and stop ----------------------------------------------------------------------------------------

    private void Start()
    {
        foreach (string problem in DataFolders.Prepare())
        {
            ServiceLog.FolderNotProtected(logger, problem);
        }

        _config.Load();
        ApplyLanguage();
        foreach (string problem in _config.Problems)
        {
            ServiceLog.ConfigProblem(logger, problem);
        }

        _database = OpenDatabase();
        int interrupted = _database.CloseInterruptedRuns(Messages.RunInterrupted);
        if (interrupted > 0)
        {
            ServiceLog.InterruptedRunsClosed(logger, interrupted);
        }

        var shadows = new ShadowCopies(DataFolders.PendingShadowsFile);
        int leftovers = shadows.DeleteLeftovers();
        if (leftovers > 0)
        {
            ServiceLog.LeftoverShadowsDeleted(logger, leftovers);
        }

        _platform = new HostPlatform(_config, shadows);
        Core.Archives.SevenZip.SevenZipInstaller.CleanUp(AppContext.BaseDirectory, DataFolders.Updates);
        LoadSevenZip();

        // A task the database has no slot for starts counting now; the others catch up what they missed.
        var now = ScheduleClock.GetUtcNow();
        foreach (var task in _config.GetTasks())
        {
            if (_database.GetLastSlot(task.Id) is { } slot)
            {
                lock (_lock)
                {
                    _lastSlots[task.Id] = slot;
                }
            }
            else
            {
                SetLastSlot(task.Id, now);
            }
        }

        // The run logs of versions before 0.5 lay in one folder; the journal of the last days comes back into the window.
        RunLogFile.MoveToMonthFolders(DataFolders.RunLogs);
        _liveLog.Restore(JournalFile.ReadRecent(DataFolders.Journal, _liveLog.Capacity, _config.FindTaskId));
        _liveLog.Added += line =>
        {
            _journal.Write(line);
            lock (_pendingLines)
            {
                _pendingLines.Add(line);
            }
        };
        Log(LogLineLevels.Info, Messages.Format(Messages.AgentStarted, info.Version));
        foreach (string problem in _config.Problems)
        {
            Log(LogLineLevels.Error, problem);
        }

        RecoverScheduledRuns(now);
        StartMonitor(_stopping);
        _ready.TrySetResult();
    }

    /// <summary>
    /// Opens the database. A damaged one is put aside and a new one started: the history and the change tracking
    /// start over (the next run of each task is a full copy), but the backups go on.
    /// </summary>
    private AgentDatabase OpenDatabase()
    {
        try
        {
            return new AgentDatabase(DataFolders.DatabaseFile);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase)
        {
            ServiceLog.DatabaseFailed(logger, ex);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            foreach (string suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                string file = DataFolders.DatabaseFile + suffix;
                if (File.Exists(file))
                {
                    File.Move(file, $"{DataFolders.DatabaseFile}.damaged-{stamp}{suffix}");
                }
            }

            var database = new AgentDatabase(DataFolders.DatabaseFile);
            lock (_lock)
            {
                _problems.Add(Messages.DatabaseRecreated);
            }

            return database;
        }
    }

    private void StopRuns(Thread? runner)
    {
        ActiveRun? current;
        lock (_lock)
        {
            current = _current;
        }

        if (current is not null)
        {
            Log(LogLineLevels.Warning, Messages.ServiceStopping, current.Task.Id, current.RunId);
            current.Cancel();
        }

        _queueSignal.Release();
        if (runner is not null && !runner.Join(RunnerStopTimeout))
        {
            ServiceLog.RunnerDidNotStop(logger, (int)RunnerStopTimeout.TotalSeconds);
        }
    }

    private void ApplyLanguage()
    {
        Messages.Culture = _config.GetSettings().Language switch
        {
            "ru" => CultureInfo.GetCultureInfo("ru-RU"),
            "en" => CultureInfo.GetCultureInfo("en-US"),
            _ => null,
        };
    }

    private void Cleanup(DateTimeOffset now)
    {
        var settings = _config.GetSettings();
        var logsBefore = now.AddDays(-Math.Clamp(settings.LogRetentionDays, 1, 3650));
        var historyBefore = now.AddDays(-Math.Clamp(settings.HistoryRetentionDays, 1, 3650));
        int files = RunLogFile.DeleteOld(DataFolders.RunLogs, logsBefore)
            + JournalFile.DeleteOld(DataFolders.Journal, logsBefore)
            + DeleteOldServiceLogs(logsBefore);
        int runs = TryDatabase(db => db.DeleteRunsBefore(historyBefore));
        if (files + runs > 0)
        {
            ServiceLog.OldLogsDeleted(logger, files, runs);
        }
    }

    /// <summary>The service log of each day (<see cref="LoggingSetup"/>) is kept as long as the other logs.</summary>
    private static int DeleteOldServiceLogs(DateTimeOffset before)
    {
        int deleted = 0;
        try
        {
            foreach (var file in new DirectoryInfo(CustosInfo.LogsDirectory).EnumerateFiles(LoggingSetup.ServiceLogPattern))
            {
                try
                {
                    if (file.LastWriteTimeUtc < before.UtcDateTime)
                    {
                        file.Delete();
                        deleted++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return deleted;
    }

    // ---- Schedule and queue ------------------------------------------------------------------------------------

    /// <summary>Queues what is due and says how long to sleep until the next slot.</summary>
    private TimeSpan CheckSchedule(DateTimeOffset now)
    {
        // The time zone or its rules may have changed since the last check.
        TimeZoneInfo.ClearCachedData();
        CheckRecoveredSlots(now);
        var zone = TimeZoneInfo.Local;
        var sleep = MaxSleep;
        foreach (var task in _config.GetTasks().Where(t => t.Enabled))
        {
            DateTimeOffset? last;
            lock (_lock)
            {
                last = _lastSlots.TryGetValue(task.Id, out var slot) ? slot : null;
            }

            if (last is null)
            {
                SetLastSlot(task.Id, now);
                last = now;
            }

            var check = SlotPlanner.Check(task.Schedule, last, now, zone);
            if (check.Slot is { } due)
            {
                string at = due.ToLocalTime().ToString("g", Messages.FormatCulture);
                bool accepted = false;
                try
                {
                    if (check.Decision == SlotDecision.Missed)
                    {
                        Log(LogLineLevels.Warning, Messages.Format(task.Schedule.CatchUp ? Messages.MissedTooOld : Messages.MissedNoCatchUp, task.Name, at), task.Id);
                    }
                    else
                    {
                        string trigger = check.Decision == SlotDecision.CatchUp ? RunTriggers.CatchUp : RunTriggers.Schedule;
                        accepted = Enqueue(task, trigger, due, null) is null;
                        if (accepted && check.Decision == SlotDecision.CatchUp)
                        {
                            Log(LogLineLevels.Info, Messages.Format(Messages.CatchUpRun, task.Name, at), task.Id);
                            ServiceLog.CatchUpRun(logger, task.Name, at);
                        }
                    }
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                {
                    // Retry this slot next time without consuming it or starving the rest of the schedule.
                    ServiceLog.DatabaseFailed(logger, ex);
                    continue;
                }

                // An accepted slot was saved in the same transaction as the queue entry.
                if (!accepted)
                {
                    SkipSlot(task, due);
                }
                last = due;
            }

            if (SlotPlanner.NextRun(task, last, now, zone) is { } next && next - now < sleep)
            {
                sleep = next - now;
            }
        }

        return sleep < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : sleep;
    }

    /// <returns>Null if queued, otherwise why not, in words.</returns>
    private string? Enqueue(TaskDefinition task, string trigger, DateTimeOffset? scheduledFor, string? requestedBy, bool quiet = false,
        ApplicationCommandReference? applicationCommand = null, bool individualAdmin = false, string? helperOperator = null,
        bool databaseCommand = false, ScheduledRun? recovered = null, int? panelRevision = null)
    {
        bool database = ConfigStore.IsWorkspaceDatabaseTask(task);
        if (database && (!CustosEdition.IsLinux || task.WorkspaceDatabaseId is null
            || trigger == RunTriggers.Remote && !databaseCommand || trigger == RunTriggers.Manual && !individualAdmin)
            || !database && databaseCommand)
        {
            return Messages.WorkspaceDbPermission;
        }
#if CUSTOS_LINUX
        if (ApplicationPolicy.RequiresManualApproval(task.Application) && (!individualAdmin || trigger != RunTriggers.Manual))
        {
            return LinuxStrings.AppStrictDenied;
        }
#endif
        var queuedAt = recovered?.QueuedAt ?? ScheduleClock.GetUtcNow();
        var entry = new QueuedRun
        {
            TaskId = task.Id,
            Trigger = trigger,
            ScheduledFor = scheduledFor,
            RequestedBy = requestedBy,
            QueuedAt = queuedAt,
            PendingSlot = recovered ?? (scheduledFor is { } slot ? ScheduledRun.For(task, trigger, slot, queuedAt) : null),
            ImportStamp = task.ImportStamp,
            PanelRevision = panelRevision,
            ApplicationCommand = applicationCommand,
            HelperPermission = HelperStamp(task),
            DatabasePermission = task.WorkspaceDatabaseId is { } permit ? (task.Revision, permit) : null,
            HelperOperator = helperOperator ?? (individualAdmin && trigger == RunTriggers.Manual ? "local:" + requestedBy : null),
#if CUSTOS_LINUX
            StrictApproval = task.Application is { } app && ApplicationPolicy.RequiresManualApproval(app) ? (task.Revision, app.PlanId) : null,
#endif
        };
        if (!AddQueued(entry, recovered is not null))
        {
            string message = trigger == RunTriggers.Manual
                ? Messages.Format(Messages.AlreadyQueued, task.Name)
                : Messages.Format(Messages.SlotSkippedBusy, task.Name, scheduledFor?.ToLocalTime().ToString("g", Messages.FormatCulture));
            if (!quiet)
            {
                Log(LogLineLevels.Warning, message, task.Id);
            }

            return message;
        }

        Log(LogLineLevels.Info, Messages.Format(Messages.Queued, task.Name, Words.Trigger(trigger, scheduledFor, requestedBy)), task.Id);
        _queueSignal.Release();
        if (recovered is null)
        {
            PublishSnapshot();
        }
        return null;
    }

    private void RunnerLoop()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                // With an action after a run waiting, the wait ends when its countdown is over.
                if (!_queueSignal.Wait(PowerWait(), _stopping))
                {
                    FirePowerIfDue();
                    continue;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }

            const int retryDelayMs = 5_000;
            var deferred = new HashSet<QueuedRun>();
            long retryAt = 0;
            void DeferIfQueued(QueuedRun entry)
            {
                if (_queue.Find(entry.TaskId) != entry)
                {
                    return;
                }
                if (deferred.Count == 0)
                {
                    retryAt = Environment.TickCount64 + retryDelayMs;
                }
                deferred.Add(entry);
            }

            while (!_stopping.IsCancellationRequested)
            {
                // New arrivals can wake the runner, but must not reset the retry deadline.
                if (deferred.Count > 0 && Environment.TickCount64 >= retryAt)
                {
                    deferred.Clear();
                }
                var priorities = Priorities(_config.GetTasks());
                var queue = _queue.Snapshot(id => priorities.TryGetValue(id, out int p) ? p : null);
                var now = ScheduleClock.GetUtcNow();
                if (queue.FirstOrDefault(entry => !deferred.Contains(entry)
                    && (entry.PendingSlot is not { } slot || slot.ScheduledFor <= now)) is not { } next)
                {
                    if (queue.Count == 0)
                    {
                        break;
                    }
                    // Future slots and failed writes stay cancellable. A new task or shutdown wakes
                    // the runner immediately, without forcing a retry of the failed writes.
                    int wait = deferred.Count == 0 ? retryDelayMs : (int)Math.Max(0, retryAt - Environment.TickCount64);
                    _queueSignal.Wait(wait);
                    continue;
                }

                // Decide lateness when selected, before a pending update can delay the start.
                if (!CheckRecoveredSlot(next, now))
                {
                    DeferIfQueued(next);
                    continue;
                }

                try
                {
                    // An update of 7z.dll or of the program finishes first; one sent by the server goes before this run.
                    while (Volatile.Read(ref _sevenZipWanted) > 0 && !_stopping.IsCancellationRequested)
                    {
                        Thread.Sleep(200);
                    }

                    _sevenZipGate.Wait(_stopping);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                PostponePower();
                try
                {
                    Execute(next);
                }
#pragma warning disable CA1031 // One broken run must not stop the queue.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    ServiceLog.RunCrashed(logger, ex, next.TaskId);
                    lock (_lock)
                    {
                        _current = null;
                    }

                    WakeSourceVolumes();
                    PublishSnapshot();
                    // Failed before the durable hand-off. Let unrelated requests proceed.
                    DeferIfQueued(next);
                }
                finally
                {
                    _sevenZipGate.Release();
                }
            }
        }
    }

    // ---- One run -----------------------------------------------------------------------------------------------

    private void Execute(QueuedRun queued)
    {
        if (_queue.Find(queued.TaskId) != queued || _stopping.IsCancellationRequested)
        {
            return;
        }
        var task = _config.GetTask(queued.TaskId);
        if (task is null)
        {
            RefuseQueued(queued, Messages.ConfigTaskGone);
            return;
        }

        if (queued.ImportStamp != task.ImportStamp)
        {
            RefuseQueued(queued, Messages.TransferRunExpired);
            return;
        }

        if (queued.DatabasePermission != (task.WorkspaceDatabaseId is { } permit ? (task.Revision, permit) : ((int, string)?)null))
        {
            RefuseQueued(queued, Messages.WorkspaceDbPermission);
            return;
        }

        if (HelperStamp(task) != queued.HelperPermission || !CanStartScheduled(task, queued))
        {
            RefuseQueued(queued, Messages.HelperPlanExpired);
            return;
        }

#if CUSTOS_LINUX
        // Never start a different approval, even when an ID was reused while queued.
        if (!Custos.Linux.Analysis.StrictApplicationPlanner.CanStart(task, queued))
        {
            RefuseQueued(queued, Messages.NotAllowed);
            return;
        }
        // An ordinary entry cannot become a remote application run (or vice versa) while waiting.
        if (queued.Trigger == RunTriggers.Remote && (task.Application is not null || queued.ApplicationCommand is not null)
            && !CanStartRemoteApplication(task, queued))
        {
            RefuseQueued(queued, Messages.NotAllowed);
            return;
        }
#endif

        var settings = _config.GetSettings();
        string level = task.LogLevel is LogLevels.Summary or LogLevels.Files ? task.LogLevel : settings.DefaultLogLevel;
        string runId = Guid.NewGuid().ToString();
        var startedAt = ScheduleClock.GetUtcNow();
        bool privateLog = task.Application is not null || ConfigStore.IsSnapshotTask(task) || ConfigStore.IsWorkspaceDatabaseTask(task);
        using var pause = new PauseGate();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        var active = new ActiveRun(runId, task, queued, startedAt, pause, cancel);
        var record = new RunRecord
        {
            RunId = runId,
            TaskId = task.Id,
            TaskName = task.Name,
            BackupType = task.BackupType,
            Trigger = queued.Trigger,
            ScheduledFor = queued.ScheduledFor,
            RequestedBy = queued.RequestedBy,
            StartedAt = startedAt,
        };

        // The dumps of the last run tell how many bytes the dumps will add now: their size is unknown until taken.
        long dumpBytesHint = task.DbServers.Count == 0 ? 0
            : TryDatabase(db => db.GetHistory(task.Id, 10).FirstOrDefault(r => r.Databases.Count > 0)?.Databases.Sum(d => d.Bytes) ?? 0);
        if (!BeginQueued(queued, task, record, active))
        {
            return;
        }
        using var file = RunLogFile.Create(RunLogFolder(privateLog), task.Name, runId, startedAt);
        ReportRunStart(record, task.Revision, task.Application?.Version == 2);

        PublishSnapshot();
        ServiceLog.TaskStarted(logger, task.Name, queued.Trigger, file.Path);
        var log = new RunLog(this, file, task.Id, task.Name, runId, privateLog);
        bool low = settings.ProcessPriority != "normal";
        SetPriority(low);

        BackupResult result;
        string? protectedApplicationReceipts = null;
        try
        {
            var engine = new BackupEngine(Platform, Database, log, progress => OnProgress(active, progress));
#if CUSTOS_LINUX
            var approved = task.Application is not null ? PrepareApplicationRun(task, cancel.Token) : null;
#else
            if (task.Application is not null)
            {
                throw new BackupException(Messages.NotAllowed);
            }
#endif
            result =
#if CUSTOS_LINUX
                approved?.Strict is not null
                ? StrictApplicationRun.RunAsync(approved, runId, log, progress => OnProgress(active, progress), cancel.Token)
                    .GetAwaiter().GetResult()
                :
#endif
                RunWithHelper(engine, queued, new BackupRequest
            {
#if CUSTOS_LINUX
                Task = approved?.Task ?? task,
                WorkspaceDatabaseGuard = ConfigStore.IsWorkspaceDatabaseTask(task) ? DatabaseWorkspace.AuthorizeRun : null,
                ApprovedTargets = approved?.Targets,
                ApplicationMounts = approved?.Mounts,
                ApplicationGuard = approved?.Guard,
                ApplicationPaths = approved?.Paths ?? new Dictionary<string, string>(StringComparer.Ordinal),
                ApplicationLinks = approved?.Links ?? new Dictionary<string, string>(StringComparer.Ordinal),
#else
                Task = task,
#endif
                RunId = runId,
                Trigger = queued.Trigger,
                ScheduledFor = queued.ScheduledFor,
                StartedAt = startedAt,
                LogEveryFile = level == LogLevels.Files,
                DebugLogging = settings.DebugLogging,
                TimeZone = TimeZoneInfo.Local,
                LowPriority = low,
                DumpBytesHint = dumpBytesHint,
            }, pause, cancel.Token);
#if CUSTOS_LINUX
            if (approved is not null)
            {
                protectedApplicationReceipts = FinishApplicationRun(task, result, runId);
            }
#endif
        }
#if CUSTOS_LINUX
        catch (Custos.Linux.Analysis.ApplicationPlanException ex)
        {
            string message = ex.Detail ?? ApplicationMessage(ex.Reason);
            log.Write(RunLogLevel.Error, message);
            result = new BackupResult { BackupType = task.BackupType, Status = RunStatuses.Error, Errors = 1, ErrorMessage = message };
        }
        catch (OperationCanceledException) when (task.Application is not null && cancel.IsCancellationRequested)
        {
            result = new BackupResult { BackupType = task.BackupType, Status = RunStatuses.Aborted };
        }
#endif
#pragma warning disable CA1031 // Whatever broke, the run ends with an error and the queue goes on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ServiceLog.RunCrashed(logger, ex, task.Name);
            string message = Messages.Format(Messages.InternalError, ex.Message);
            log.Write(RunLogLevel.Error, message);
            result = new BackupResult { BackupType = task.BackupType, Status = RunStatuses.Error, Errors = 1, ErrorMessage = message };
        }
        finally
        {
            SetPriority(low: false);
        }

        if (result.Status == RunStatuses.Aborted)
        {
            bool serviceStopping = _stopping.IsCancellationRequested;
            if (serviceStopping)
            {
                result.ErrorMessage ??= Messages.ServiceStopping;
            }

            if (settings.DebugLogging)
            {
                string reason = serviceStopping ? "service_stopping" : active.Stopping ? "stop_requested" : "unspecified";
                log.Write(RunLogLevel.Debug, $"Cancellation: reason={reason}");
            }
        }

        var finishedAt = ScheduleClock.GetUtcNow();
        record.BackupType = result.BackupType;
        record.FinishedAt = finishedAt;
        record.Status = result.Status;
        record.SourceFiles = result.SourceFiles;
        record.SourceBytes = result.SourceBytes;
        record.SourceVolumeBytes = result.SourceVolumeBytes;
        record.FilesProcessed = result.FilesProcessed;
        record.BytesWritten = result.BytesWritten;
        record.Errors = result.Errors;
        record.Warnings = result.Warnings;
        if (task.Application is not null)
        {
            // History and live progress are visible to other local sessions as well.
            result.Databases.Clear();
            foreach (var destination in result.Destinations)
            {
                destination.Error = null;
            }
            if (result.ErrorMessage is not null && result.Destinations.Count != 0)
            {
                result.ErrorMessage = Messages.CopyIncomplete;
            }
        }
        record.ErrorMessage = result.ErrorMessage;
        record.SetName = result.SetName;
        record.Destinations = result.Destinations;
        record.Databases = result.Databases;
        record.Remote = result.Remote;
        record.Verify = result.Verify.ToRecord();
        bool historySaved = TryDatabase(db =>
        {
            db.SaveRun(record, protectedApplicationReceipts, task, result.RecoveryReceipts);
            return true;
        });
        if (!historySaved && (protectedApplicationReceipts is not null || result.RecoveryReceipts.Count != 0))
        {
            // The sets are still usable, but a later restore cannot rely on the history receipt.
            string warning = Messages.RecoveryReceiptMissing;
#if CUSTOS_LINUX
            if (protectedApplicationReceipts is not null)
            {
                warning = LinuxStrings.AppReceiptMissing;
            }
#endif
            log.Write(RunLogLevel.Warning, warning);
            record.Warnings = ++result.Warnings;
            if (result.Status == RunStatuses.Success)
            {
                record.Status = result.Status = RunStatuses.Warning;
            }
        }

        log.Write(result.Status switch
        {
            RunStatuses.Success => RunLogLevel.Info,
            RunStatuses.Warning or RunStatuses.Aborted => RunLogLevel.Warning,
            _ => RunLogLevel.Error,
        }, Messages.Format(Messages.RunFinished, task.Name, Words.Status(result.Status), result.FilesProcessed,
            Sizes.Format(result.BytesWritten), Sizes.FormatDuration(finishedAt - startedAt)));
        AfterRun(task);
        RecordSourceVolume(task, result.SourceVolumeBytes);
        ReportRunFinish(record, result, file.WrittenPath, task);
        ReportToEventLog(task, result);
        NotePowerAction(task, result);

        lock (_lock)
        {
            _current = null;
        }

        WakeSourceVolumes();
        PublishSnapshot();
    }

    /// <summary>
    /// "Low" priority (section 6.6): the whole service, with the threads 7-Zip starts, runs below normal while a run
    /// lasts, so the processor is used fully only while nobody else needs it. Files get low I/O priority in the engine.
    /// </summary>
    private void SetPriority(bool low)
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            self.PriorityClass = low ? System.Diagnostics.ProcessPriorityClass.BelowNormal : System.Diagnostics.ProcessPriorityClass.Normal;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            ServiceLog.PriorityNotSet(logger, ex.Message);
        }
    }

    private void ReportToEventLog(TaskDefinition task, BackupResult result)
    {
        if (result.VssFailed)
        {
            ServiceLog.VssFailed(logger, task.Name);
        }

        if (result.OutOfSpace)
        {
            ServiceLog.DestinationFull(logger, task.Name);
        }

        switch (result.Status)
        {
            case RunStatuses.Success:
                string written = Sizes.Format(result.BytesWritten);
                ServiceLog.TaskSucceeded(logger, task.Name, result.FilesProcessed, written);
                break;
            case RunStatuses.Warning:
                ServiceLog.TaskCompletedWithWarnings(logger, task.Name, result.Warnings);
                break;
            case RunStatuses.Aborted:
                ServiceLog.TaskAborted(logger, task.Name, result.ErrorMessage ?? string.Empty);
                break;
            default:
                ServiceLog.TaskFailed(logger, task.Name, result.ErrorMessage ?? string.Empty);
                break;
        }
    }

    private void OnProgress(ActiveRun run, BackupProgress progress)
    {
        if (run.Task.Application is not null)
        {
            progress = progress.Copy();
            progress.CurrentFile = null;
            progress.Destinations.Clear();
        }
        run.Progress = progress;
        events.Publish(PipeMessage.Notification(
            PipeProtocol.Events.RunProgress,
            new RunProgressEvent { RunId = run.RunId, TaskId = run.Task.Id, Paused = run.Pause.IsPaused, Progress = progress },
            IpcJsonContext.Default.RunProgressEvent));
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------

    private void PublishSnapshot()
    {
        if (!_ready.Task.IsCompleted)
        {
            return;
        }

        // One at a time, so that a newer version never carries older data.
        lock (_publishLock)
        {
            events.Publish(PipeMessage.Notification(PipeProtocol.Events.AgentChanged, GetSnapshot(), IpcJsonContext.Default.AgentSnapshot));
        }
    }

    private async Task FlushLogLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(LogFlushInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                List<LogLine> lines;
                lock (_pendingLines)
                {
                    if (_pendingLines.Count == 0)
                    {
                        continue;
                    }

                    lines = [.. _pendingLines];
                    _pendingLines.Clear();
                }

                events.Publish(PipeMessage.Notification(PipeProtocol.Events.LogLines, new LogResult { Lines = lines }, IpcJsonContext.Default.LogResult));
            }
        }
        catch (OperationCanceledException)
        {
            // The service is stopping.
        }
    }

    private void Log(string level, string text, string? taskId = null, string? runId = null) =>
        _liveLog.Add(level, text, taskId, runId, taskId is null ? null : _config.GetTaskName(taskId));

    private void SetLastSlot(string taskId, DateTimeOffset slot)
    {
        lock (_queueGate)
        {
            lock (_lock)
            {
                _lastSlots[taskId] = slot;
            }

            TryDatabase(db =>
            {
                db.SetLastSlot(taskId, slot);
                return true;
            });
        }
    }

    /// <summary>Runs a database call; a failure is logged and gives null, so a broken database does not stop the backups.</summary>
    private T? TryDatabase<T>(Func<AgentDatabase, T> action)
    {
        if (_database is null)
        {
            return default;
        }

        try
        {
            return action(_database);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            ServiceLog.DatabaseFailed(logger, ex);
            return default;
        }
    }

    private static Dictionary<string, int> Priorities(List<TaskDefinition> tasks)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in tasks)
        {
            result[task.Id] = task.Priority;
        }

        return result;
    }

    private static AgentRequestException NotFound() => new(PipeProtocol.Errors.NotFound, Messages.ConfigTaskGone);

    private static AgentRequestException Refused(ConfigException ex) => new(
        ex.IsConflict ? PipeProtocol.Errors.Conflict : ex.IsNotFound ? PipeProtocol.Errors.NotFound : PipeProtocol.Errors.Invalid,
        ex.Message);

    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The run in progress.</summary>
    private sealed class ActiveRun(string runId, TaskDefinition task, QueuedRun queued, DateTimeOffset startedAt, PauseGate pause, CancellationTokenSource cancel)
    {
        public string RunId { get; } = runId;

        public TaskDefinition Task { get; } = task;

        public PauseGate Pause { get; } = pause;

        public volatile bool Stopping;

        public BackupProgress? Progress { get; set; }

        public void Cancel()
        {
            try
            {
                cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run has just ended.
            }
        }

        public CurrentRun Describe() => new()
        {
            RunId = RunId,
            TaskId = Task.Id,
            TaskName = Task.Name,
            Trigger = queued.Trigger,
            ScheduledFor = queued.ScheduledFor,
            RequestedBy = queued.RequestedBy,
            StartedAt = startedAt,
            Paused = Pause.IsPaused,
            Stopping = Stopping,
            Progress = Progress,
        };
    }

    private static string RunLogFolder(bool privateLog)
    {
        if (!privateLog)
        {
            return DataFolders.RunLogs;
        }
        string folder = Path.Combine(DataFolders.RunLogs, "applications");
#if CUSTOS_LINUX
        const UnixFileMode closed = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(folder, closed);
        File.SetUnixFileMode(folder, closed);
#endif
        return folder;
    }

    /// <summary>
    /// The log of a run: every line goes to its file; the window and the journal of the day get all but the details
    /// (per-file details and debug telemetry), so that one verbose run does not push the rest out.
    /// </summary>
    private sealed class RunLog(AgentService agent, RunLogFile file, string? taskId, string? taskName, string runId, bool localOnly = false) : IRunLog
    {
        public void Write(RunLogLevel level, string message)
        {
            file.Write(level, message);
            if (!localOnly && level is not (RunLogLevel.Detail or RunLogLevel.Debug))
            {
                agent._liveLog.Add(LogLineLevels.From(level), message, taskId, runId, taskName);
            }
        }
    }
}
