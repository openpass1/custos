using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Text;
using Custos.Service.Platform;
using Microsoft.Extensions.Logging;

namespace Custos.Service.Agent;

/// <summary>
/// The connection to the monitoring server (section 8, appendix A): the agent side of <see cref="ServerLink"/>, the
/// commands of the server and the reports of runs and destinations.
/// </summary>
internal sealed partial class AgentService : IMonitorHost
{
    /// <summary>Who the live log names for the commands of the server.</summary>
    private const string ServerUser = "server";

    /// <summary>A file in <c>config</c> the installer leaves with the address and the registration code (section 10.1).</summary>
    private static readonly string ServerSetupFile = Path.Combine(DataFolders.Config, "server-setup.json");

    private LinkStore? _linkStore;
    private readonly Lock _bindingLock = new();
    private ServerLink? _link;
    private string? _monitorProblem;
    private Task _linkLoop = Task.CompletedTask;
    private int _fullInventoryRunning;

    /// <summary>Update policy and the outbox still belong to the configured site during a local key failure.</summary>
    private bool ServerConfigured => _config.GetSettings().ServerUrl is not null;

    // ---- Start -------------------------------------------------------------------------------------------------

    // Integration tests supply a signed, in-memory panel without changing the agent protocol or opening sockets.
    internal MonitorClient? TestMonitorClient { private get; init; }

    private void StartMonitor(CancellationToken stoppingToken)
    {
        if (!_config.CredentialsAvailable)
        {
            _monitorProblem = Messages.CredentialFileUnavailable;
            return;
        }

        var store = new LinkStore(DataFolders.Config, new HostSecretProtector());
        if (!store.Load(expectBinding: _config.GetSettings().ServerUrl is not null))
        {
            // Local jobs can still run. Leave any installer request and pending update for a healthy restart.
            _monitorProblem = store.Problems.Single();
            _config.BlockCredentialChanges(_monitorProblem);
            ServiceLog.ConfigProblem(logger, _monitorProblem);
            Log(LogLineLevels.Error, _monitorProblem);
            lock (_lock)
            {
                _problems.Add(_monitorProblem);
            }
            return;
        }

        _linkStore = store;
        _link = new ServerLink(store, Database, this, TestMonitorClient ?? new MonitorClient());
        TakeServerSetup();
        FinishPendingUpdate();
        _linkLoop = Task.Run(async () =>
        {
            try
            {
                await _link.RunAsync(stoppingToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The backups go on without the server.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ServiceLog.MonitorCrashed(logger, ex);
            }
        }, CancellationToken.None);
    }

    /// <summary>The address and the code typed into the installer: taken once, the file with the code in it is deleted.</summary>
    private void TakeServerSetup()
    {
        if (!File.Exists(ServerSetupFile))
        {
            return;
        }

        ServerSetup? setup = null;
        try
        {
            // As text: the installer writes it in UTF-8 with a BOM, which the byte reader of JSON does not skip.
            setup = JsonSerializer.Deserialize(File.ReadAllText(ServerSetupFile), MonitorJsonContext.Default.ServerSetup);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Log(LogLineLevels.Error, Messages.Format(Messages.MonitorSetupUnreadable, ex.Message));
        }
        finally
        {
            TryDeleteFile(ServerSetupFile);
        }

        if (setup?.ServerUrl is not { } url || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            ConnectServer(url, setup.RegistrationCode ?? string.Empty, Messages.MonitorByInstaller);
        }
        catch (AgentRequestException ex)
        {
            Log(LogLineLevels.Error, Messages.Format(Messages.MonitorSetupUnreadable, ex.Message));
        }
    }

    // ---- Requests from the interface ---------------------------------------------------------------------------

    /// <summary>«Connect» in the settings: the address of the server and the registration code (A.3).</summary>
    public OkResult ConnectServer(string url, string code, string user, List<string>? workspaceRoots = null, bool? workspaceHelper = null,
        bool? workspaceDatabase = null, List<string>? workspaceApplications = null, List<string>? applicationRoots = null,
        bool? workspaceCloud = null, List<string>? workspaceSftpTasks = null, string? expectedWorkspaceChangeStamp = null,
        string? expectedBindingStamp = null)
    {
        var link = _link ?? throw new AgentRequestException(PipeProtocol.Errors.Internal, _monitorProblem ?? "The service is starting.");

        // The connection string of the site (address#code) may come in either field.
        if (RegistrationCode.TrySplitConnection(code, out string urlFromCode, out string codeOnly))
        {
            (url, code) = (urlFromCode, codeOnly);
        }
        else if (RegistrationCode.TrySplitConnection(url, out string urlOnly, out string codeFromUrl))
        {
            (url, code) = (urlOnly, codeFromUrl.Length > 0 ? codeFromUrl : code);
        }

        if (!MonitorClient.IsValidServerUrl(url, out string normalized))
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.Format(Messages.MonitorUrlBad, url));
        }

        if (RegistrationCode.TryParse(code, out string? problem) is not { } parsed)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, problem ?? Messages.MonitorCodeBad);
        }

        if (expectedWorkspaceChangeStamp is not null && (workspaceRoots is null || workspaceDatabase is null
            || workspaceApplications is null || applicationRoots is null || workspaceCloud is null || workspaceSftpTasks is null))
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.MonitorNotAllowed);
        }

        WorkspaceGrant? workspace = null;
        if (workspaceRoots is not null || workspaceHelper.HasValue || workspaceDatabase.HasValue
            || workspaceApplications is not null || applicationRoots is not null || workspaceCloud.HasValue || workspaceSftpTasks is not null)
        {
#if CUSTOS_LINUX
            workspace = WorkspaceFiles.CreateGrant(normalized, parsed.Fingerprint, workspaceRoots, workspaceHelper == true,
                _config.GetSettings().AllowRemoteEdit, database: workspaceDatabase == true, cloud: workspaceCloud == true)
                ?? throw new AgentRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.CliWorkspaceInvalid);
            workspace = WorkspaceFiles.GrantApplications(workspace, workspaceApplications, applicationRoots, _config)
                ?? throw new AgentRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.CliWorkspaceApplicationInvalid);
            if (workspaceSftpTasks is not null)
            {
                workspace = WorkspaceFiles.GrantSftp(workspace, workspaceSftpTasks, _config)
                    ?? throw new AgentRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.CliWorkspaceSftpInvalid);
            }
#else
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.MonitorNotAllowed);
#endif
        }

        lock (_bindingLock)
        {
#if CUSTOS_LINUX
            var settings = _config.GetSettings();
            bool newServer = !MonitorClient.HaveSameServerUrl(settings.ServerUrl, normalized);
            // Changing the server is a separate, destructive operation with its own confirmation.
            if (expectedWorkspaceChangeStamp is not null && newServer && (settings.ServerUrl is not null || workspace is { Revoked: true }))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.CliWorkspaceInvalid);
            }
            if (workspace is { Revoked: false } && !settings.AllowRemoteEdit)
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.CliWorkspaceInvalid);
            }
            // A previous CLI cannot confirm whether a permission it does not know should be removed.
            // Plain reconnects and explicit revocation of the entire grant remain possible.
            if (!newServer && workspace is { Revoked: false } && _linkStore?.Get().Workspace is { } previous
                && ((workspaceDatabase is null && previous.Database) || (workspaceApplications is null && previous.Application is not null)
                    || (workspaceCloud is null && previous.Cloud) || (workspaceSftpTasks is null && previous.Sftp is not null)))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.CliWorkspaceNotApplied);
            }
            // A reconnect keeps the pinned key. Do not silently replace the grant with one bound
            // to an unrelated fingerprint supplied on the command line.
            if (!newServer && workspace is not null && _linkStore?.Get().ServerPublicKey is { } key
                && (MonitorCrypto.Fingerprint(key) is not { } fingerprint || MonitorCrypto.NormalizeFingerprint(fingerprint) != workspace.Fingerprint))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.CliWorkspaceInvalid);
            }
            if (!link.TryConnect(_config, normalized, code.Trim(), workspace, expectedWorkspaceChangeStamp, expectedBindingStamp))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Conflict,
                    expectedBindingStamp is null ? LinuxStrings.WorkspaceChanged : LinuxStrings.CliPanelChanged);
            }
#else
            link.Connect(_config, normalized, code.Trim(), workspace);
#endif
        }
        Log(LogLineLevels.Info, Messages.Format(Messages.MonitorConnectedBy, normalized, user));
        PublishSnapshot();
        return OkResult.Instance;
    }

    /// <summary>«Reset the binding to the server» (A.3): local, administrators only.</summary>
    public OkResult ResetServer(string user, string? expectedBindingStamp = null)
    {
        var link = _link ?? throw new AgentRequestException(PipeProtocol.Errors.Internal, _monitorProblem ?? "The service is starting.");
        lock (_bindingLock)
        {
            if (!link.TryReset(_config, expectedBindingStamp))
            {
#if CUSTOS_LINUX
                throw new AgentRequestException(PipeProtocol.Errors.Conflict, LinuxStrings.CliPanelChanged);
#else
                throw new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.MonitorNotAllowed);
#endif
            }
        }
        Log(LogLineLevels.Warning, Messages.Format(Messages.MonitorResetBy, user));
        PublishSnapshot();
        return OkResult.Instance;
    }

    // ---- What the configuration and the runs report -------------------------------------------------------------

    /// <summary>A change of the configuration here or by a command: noted for the next snapshot (A.6).</summary>
    private void NoteConfigChange(TaskDefinition? saved = null, string? deletedTaskId = null, bool deletedProfile = false)
    {
        if (saved is not null)
        {
            DiscardChangedSlot(saved.Id);
        }
        SourceVolumeTaskChanged(saved, deletedTaskId);
        if (!ServerConfigured || _linkStore is null)
        {
            return;
        }

        try
        {
            if (saved is not null)
            {
                _linkStore.NoteChanged(new TaskChangeNote { TaskId = saved.Id, Revision = saved.Revision, UpdatedBy = saved.UpdatedBy, UpdatedAt = saved.UpdatedAt });
            }

            if (deletedTaskId is not null)
            {
                _linkStore.NoteDeleted(deletedTaskId, deletedProfile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServiceLog.ConfigProblem(logger, ex.Message);
        }

        _link!.ConfigChanged();
    }

    private void ReportRunStart(RunRecord record, int taskRevision, bool profileRun)
    {
        if (ServerConfigured)
        {
            Queue(RunReports.StartPath, JsonSerializer.SerializeToUtf8Bytes(RunReports.Start(record, taskRevision),
                MonitorJsonContext.Default.RunStartBody), profileRun: profileRun);
        }
    }

    private void ReportRunFinish(RunRecord record, BackupResult result, string? logFile, TaskDefinition task)
    {
        if (result.Verify.Checks.Count > 0)
        {
            TryDatabase(db =>
            {
                db.SaveSetChecks(record.TaskId, result.Verify.Checks, record.FinishedAt ?? DateTimeOffset.UtcNow);
                return true;
            });
        }

        if (!ServerConfigured)
        {
            return;
        }

        bool helper = ConfigStore.IsSnapshotTask(task);
        bool database = ConfigStore.IsWorkspaceDatabaseTask(task);
        var report = database ? RunReports.FinishWorkspaceDatabase(record, result, task)
            : helper ? RunReports.FinishHelper(record, result)
            : RunReports.Finish(record, result, logFile, task.Application is not null);
        bool profileRun = task.Application?.Version == 2;
        if (profileRun)
        {
            // Only A.4 carries per-destination status for these profiles.
            report.Destinations.Clear();
        }
        Queue(RunReports.FinishPath, JsonSerializer.SerializeToUtf8Bytes(report, MonitorJsonContext.Default.RunFinishBody),
            profileRun: profileRun);
        if (task.Application is null && !helper && !database)
        {
            StartInventory(record.TaskId);
        }
    }

    private void Queue(string path, byte[] body, string? key = null, bool profileRun = false)
    {
        try
        {
            if (_link is { } link)
            {
                link.Enqueue(path, body, key, profileRun);
            }
            else
            {
                ServerLink.QueueOffline(Database, path, body, key, profileRun);
            }
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            ServiceLog.DatabaseFailed(logger, ex);
        }
    }

    // ---- IMonitorHost ------------------------------------------------------------------------------------------

    // Read the registry, plist or Linux system metadata once per service start, not on every heartbeat.
    private static readonly Lazy<string?> ReportedOs = new(() =>
    {
        try
        {
            string os = MachineInfo.OsDescription().Trim();
            return os.Length is > 0 and <= 255 ? os : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // An unavailable OS description must not prevent monitoring or clear the previous one.
            return null;
        }
    });

    string? IMonitorHost.ServerUrl => _config.GetSettings().ServerUrl;

    bool IMonitorHost.AllowRemoteEdit => _config.GetSettings().AllowRemoteEdit;

    RegisterBody IMonitorHost.DescribeMachine(string publicKeyPem) => new()
    {
        Hostname = Environment.MachineName,
        MachineGuid = MachineInfo.MachineGuid(),
        Os = ReportedOs.Value ?? string.Empty,
        AgentVersion = info.Version,
#if CUSTOS_LINUX
        LinuxClient = MachineInfo.LinuxClient(ProgramManagedByPackage, File.Exists),
#endif
        TimeZone = MachineInfo.TimeZone(),
        PublicKey = publicKeyPem,
    };

    HeartbeatBody IMonitorHost.DescribeState()
    {
        ActiveRun? current;
        long configRevision;
        List<HeartbeatTaskPathCheck>? checks;
        List<HeartbeatTaskTest>? tests;
        lock (_lock)
        {
            current = _current;
            (configRevision, checks, tests) = HeartbeatPathChecks();
        }

#if CUSTOS_LINUX
        var workspace = WorkspacePermission();
#endif
        return new HeartbeatBody
        {
            AgentVersion = info.Version,
            Queue = [.. _queue.Snapshot(_ => null).Select(q => q.TaskId)],
#if CUSTOS_LINUX
            LinuxClient = MachineInfo.LinuxClient(ProgramManagedByPackage, File.Exists),
            ProfileTaskIds = _config.GetProfileTaskIds(),
            ApplicationChecks = HeartbeatApplicationChecks(configRevision),
            RestoreExport = RestoreExportFiles.LocalApproval(),
            Workspace = DescribeWorkspace(workspace),
            WorkspaceRevoked = workspace is { Revoked: true, Helper: false, Database: false, Application: null, Cloud: false, Sftp: null, Roots.Count: 0 },
#endif
            Os = ReportedOs.Value,
            SevenzipVersion = _platform?.Archives.SevenZipVersion,
            ConfigRevision = configRevision,
            TimeZone = MachineInfo.TimeZone(),
            ServiceStartedAt = info.StartedAt,
            State = current is null ? HeartbeatStates.Idle : current.Pause.IsPaused ? HeartbeatStates.Paused : HeartbeatStates.Running,
            Running = current is null ? null : new HeartbeatRun { RunId = current.RunId, TaskId = current.Task.Id, PausedAt = current.Pause.PausedAt },
            TaskPathChecks = checks,
            TaskTests = tests,
        };
    }

    // Called with _lock held. A local save can update the config before its new scan reaches the queue.
    private (long ConfigRevision, List<HeartbeatTaskPathCheck>? Checks, List<HeartbeatTaskTest>? Tests) HeartbeatPathChecks()
    {
        if (!SourceVolumesEnabled)
        {
            return (_config.ConfigRevision, null, null);
        }

        var (configRevision, tasks) = _config.GetTaskRevisions();
        var checks = new List<HeartbeatTaskPathCheck>();
        var tests = new List<HeartbeatTaskTest>();
        foreach (var (id, revision) in tasks)
        {
            if (revision < 1 || !_sourceVolumes.TryGetValue(id, out var work) || work.Task.Revision != revision
                || !Guid.TryParseExact(id, "D", out var taskId))
            {
                continue;
            }

            if (work.PanelCommand is { } command && command.ApplicationBinding == _link?.ApplicationBinding)
            {
                string state = work.Cancelled ? "cancelled" : work.Info.Queued ? "queued"
                    : work.Info.Checking ? "checking" : "complete";
                long? bytes = state == "complete" && CanMeasureSourceVolume(work.Task) ? work.SelectedBytes : null;
                tests.Add(new(taskId, revision, Guid.Parse(command.Id), state, bytes.HasValue ? work.SelectedFiles : null, bytes));
            }
            if (work.Info is not { Queued: false, Checking: false, PathCheck: { } check })
            {
                continue;
            }
            checks.Add(new HeartbeatTaskPathCheck(taskId, revision, check.CheckedAt, check.Issues,
                check.UnresolvedIssues, check.Incomplete, check.CheckFailed));
        }
        return (configRevision, checks, CustosEdition.IsLegacy ? null : tests);
    }

#if CUSTOS_LINUX
    private static bool LinuxDesktopSettings => MachineInfo.LinuxClient(ProgramManagedByPackage, File.Exists) is "desktop" or "cli_gui";
#else
    private const bool LinuxDesktopSettings = false;
#endif

    byte[] IMonitorHost.BuildConfigSnapshot(LinkState notes) => _config.BuildSnapshot(notes, LinuxDesktopSettings);

    RunProgressBody? IMonitorHost.Progress()
    {
        ActiveRun? current;
        lock (_lock)
        {
            current = _current;
        }

        if (current is null || current.Pause.IsPaused || current.Progress is not { } progress)
        {
            return null;
        }

        string? file = current.Task.Application is null && !ConfigStore.IsSnapshotTask(current.Task)
            && !ConfigStore.IsWorkspaceDatabaseTask(current.Task) ? progress.CurrentFile : null;
        return new RunProgressBody
        {
            ProfileRun = current.Task.Application?.Version == 2,
            RunId = current.RunId,
            Phase = progress.Phase,
            Percent = Math.Round(progress.Percent, 1),
            FilesDone = progress.FilesDone,
            FilesTotal = progress.FilesTotal,
            BytesDone = progress.BytesDone,
            BytesTotal = progress.BytesTotal,
            SpeedBps = progress.SpeedBps,
            EtaS = progress.EtaS,
            CurrentFile = file is { Length: > 4096 } ? file[..4096] : file,
        };
    }

    void IMonitorHost.RequestInventory() => StartInventory(null);

    Task<CommandOutcome?> IMonitorHost.ExecuteAsync(MonitorCommand command, CancellationToken cancellationToken) => command.Kind switch
    {
        CommandKinds.TaskTest => Sync(() => RemoteTaskTest(command)),
        CommandKinds.TaskRun => Sync(() => RemoteRun(command)),
        CommandKinds.TaskStop => Sync(() => RemoteStop(command)),
        CommandKinds.TaskPause => Sync(() => RemotePause(command, paused: true)),
        CommandKinds.TaskResume => Sync(() => RemotePause(command, paused: false)),
        CommandKinds.TaskEnable => Sync(() => RemoteEnable(command, enabled: true)),
        CommandKinds.TaskDisable => Sync(() => RemoteEnable(command, enabled: false)),
        CommandKinds.TaskUpsert => Sync(() => RemoteUpsert(command)),
        CommandKinds.TaskSchedule => Sync(() => RemoteSchedule(command)),
        CommandKinds.TaskDelete => Sync(() => RemoteDelete(command)),
        CommandKinds.SettingsUpdate => Sync(() => RemoteSettings(command)),
        CommandKinds.LogFetch => SendLogAsync(command, cancellationToken),
        CommandKinds.InventoryRefresh => Sync(() => RemoteInventory()),
        CommandKinds.UpdateInstall => InstallUpdateAsync(command, cancellationToken),
        CommandKinds.SevenZipUpdate => RemoteSevenZipAsync(command, cancellationToken),
#if CUSTOS_LINUX
        CommandKinds.ApplicationAnalyze => RemoteAnalyzeAsync(command, cancellationToken),
        CommandKinds.WorkspaceList or CommandKinds.WorkspaceCheck or CommandKinds.WorkspaceHelper or CommandKinds.WorkspaceDatabase
            or CommandKinds.WorkspaceApplication or CommandKinds.WorkspaceCloud or CommandKinds.WorkspaceSftp =>
            ExecuteWorkspaceAsync(command, cancellationToken),
        CommandKinds.RestoreExport => MonitorRestoreExportAsync(command, cancellationToken),
        CommandKinds.RestoreList or CommandKinds.RestoreStart or CommandKinds.RestoreStatus or CommandKinds.RestoreStop =>
            Sync(() => ExecuteMonitorRestore(command, cancellationToken)),
#endif
        _ => Sync(() => CommandOutcome.Rejected(Messages.Format(Messages.MonitorCommandUnknown, command.Kind))),
    };

    void IMonitorHost.Report(LinkEvent kind, string text)
    {
        switch (kind)
        {
            case LinkEvent.ConnectionLost:
                ServiceLog.ServerConnectionLost(logger, text);
                Log(LogLineLevels.Warning, text);
                break;
            case LinkEvent.ConnectionRestored:
                ServiceLog.ServerConnectionRestored(logger, text);
                Log(LogLineLevels.Info, text);
                break;
            case LinkEvent.Error:
                ServiceLog.MonitorMessage(logger, LogLevel.Error, text);
                Log(LogLineLevels.Error, text);
                break;
            case LinkEvent.Warning:
                ServiceLog.MonitorMessage(logger, LogLevel.Warning, text);
                Log(LogLineLevels.Warning, text);
                break;
            default:
                ServiceLog.MonitorMessage(logger, LogLevel.Information, text);
                Log(LogLineLevels.Info, text);
                break;
        }
    }

    void IMonitorHost.LinkChanged() => PublishSnapshot();

    // ---- Commands (A.4) ----------------------------------------------------------------------------------------

    private static Task<CommandOutcome?> Sync(Func<CommandOutcome> action) => Task.FromResult<CommandOutcome?>(action());

    private CommandOutcome RemoteTaskTest(MonitorCommand command)
    {
        var input = command.Payload;
        if (_link?.CanStartTaskTest(command) != true || !SourceVolumesEnabled
            || !Guid.TryParseExact(command.Id, "D", out var job) || job == Guid.Empty
            || input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Count() != 2
            || !input.TryGetProperty("task_id", out var id) || id.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(id.GetString(), "D", out var task) || task == Guid.Empty
            || !input.TryGetProperty("task_revision", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out int revision) || revision < 1)
        {
            return new(CommandStatuses.Rejected, null);
        }
        try
        {
            QueueTaskTest(task.ToString("D"), revision, command);
            // Done means the request was accepted. Only a subsequent heartbeat
            // with this command id and revision contains the actual result.
            _link.TaskTestChanged();
            return CommandOutcome.Done();
        }
        catch (AgentRequestException)
        {
            return new(CommandStatuses.Rejected, null);
        }
    }

    // Missing is distinct from a malformed revision. Only a new upsert can name revision zero.
    private static bool ReadBaseRevision(JsonElement payload, out int? revision, bool allowZero = false)
    {
        revision = null;
        foreach (var field in payload.EnumerateObject())
        {
            if (!field.NameEquals("base_revision"))
            {
                continue;
            }
            if (revision.HasValue || field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetInt32(out int value)
                || value < (allowZero ? 0 : 1))
            {
                return false;
            }
            revision = value;
        }
        return true;
    }

    private CommandOutcome RemoteRun(MonitorCommand command)
    {
        if (TaskOf(command) is not { } task)
        {
            return CommandOutcome.Failed(Messages.ConfigTaskGone);
        }

        if (ConfigStore.IsSnapshotTask(task) || ConfigStore.IsWorkspaceDatabaseTask(task))
        {
            return CommandOutcome.Rejected(Messages.NotAllowed);
        }

        if (task.Application is not null || command.HasApplicationReference)
        {
#if CUSTOS_LINUX
            if (ApplicationPolicy.CanRemote(task.Application) && ApplicationCommand(command) is { } reference
                && CanUseApplication(task, command.Kind, reference))
            {
                return Enqueue(task, RunTriggers.Remote, null, ServerUser, applicationCommand: reference) is null
                    ? CommandOutcome.Done() : new CommandOutcome(CommandStatuses.Rejected, null);
            }
#endif
            return new CommandOutcome(CommandStatuses.Rejected, null);
        }

        if (!ReadBaseRevision(command.Payload, out var revision) || !new ServerTaskRevision(revision).Matches(task))
        {
            return CommandOutcome.Rejected(ServerTaskRevision.Conflict);
        }
        try
        {
            return CommandOutcome.Done(Enqueue(task, RunTriggers.Remote, null, ServerUser, panelRevision: task.Revision));
        }
        catch (ConfigException ex) when (ex.IsConflict)
        {
            return CommandOutcome.Rejected(ServerTaskRevision.Conflict);
        }
    }

    private CommandOutcome RemoteStop(MonitorCommand command)
    {
        string? taskId = Text(command.Payload, "task_id");
        if (taskId is null)
        {
            return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "task_id"));
        }

        if (_config.GetTask(taskId) is { } task && (ConfigStore.IsSnapshotTask(task) || ConfigStore.IsWorkspaceDatabaseTask(task)
            || task.Application is { } app && !ApplicationPolicy.CanRemote(app)))
        {
            return new CommandOutcome(CommandStatuses.Rejected, null);
        }
        return Stop(taskId, ServerUser).Ok ? CommandOutcome.Done() : CommandOutcome.Done(Messages.MonitorNothingToStop);
    }

    private CommandOutcome RemotePause(MonitorCommand command, bool paused)
    {
        string? taskId = Text(command.Payload, "task_id");
        if (taskId is null)
        {
            return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "task_id"));
        }

        if (_config.GetTask(taskId) is { } task && (ConfigStore.IsSnapshotTask(task) || ConfigStore.IsWorkspaceDatabaseTask(task)
            || task.Application is { } app && !ApplicationPolicy.CanRemote(app)))
        {
            return new CommandOutcome(CommandStatuses.Rejected, null);
        }
        return SetPaused(taskId, paused, ServerUser).Ok ? CommandOutcome.Done() : CommandOutcome.Failed(Messages.MonitorTaskNotRunning);
    }

    private CommandOutcome RemoteEnable(MonitorCommand command, bool enabled)
    {
        string? taskId = Text(command.Payload, "task_id");
        if (taskId is null)
        {
            return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "task_id"));
        }

        if (!ReadBaseRevision(command.Payload, out var revision))
        {
            return CommandOutcome.Rejected(ServerTaskRevision.Conflict);
        }
        TaskChange? change;
        try
        {
            change = _config.SetEnabled(taskId, enabled, "server:site", DateTimeOffset.UtcNow, new(revision));
        }
        catch (ConfigException ex)
        {
            return ex.IsConflict ? CommandOutcome.Rejected(ServerTaskRevision.Conflict) : CommandOutcome.Failed(ex.Message);
        }

        if (change is null)
        {
            return CommandOutcome.Done();
        }

        if (change.ScheduleReset)
        {
            SetLastSlot(change.Saved.Id, DateTimeOffset.UtcNow);
        }

        Log(LogLineLevels.Info, Messages.Format(enabled ? Messages.MonitorTaskEnabled : Messages.MonitorTaskDisabled, change.Saved.Name), change.Saved.Id);
        NoteConfigChange(change.Saved);
        PublishSnapshot();
        _scheduleWake.Release();
        return CommandOutcome.Done();
    }

    private CommandOutcome RemoteSchedule(MonitorCommand command)
    {
        var payload = command.Payload;
        if (payload.ValueKind != JsonValueKind.Object
            || Text(payload, "task_id") is not { } id
            || !ReadBaseRevision(payload, out var revision) || revision is not { } expected
            || !payload.TryGetProperty("times", out var times) || times.ValueKind != JsonValueKind.Array)
        {
            return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "task_id, base_revision, times"));
        }

        var task = _config.GetTask(id);
        if (task is null)
        {
            return CommandOutcome.Failed(Messages.ConfigTaskGone);
        }

        if (task.Application is not null || ConfigStore.IsSnapshotTask(task) || ConfigStore.IsWorkspaceDatabaseTask(task))
        {
            return CommandOutcome.Rejected(Messages.NotAllowed);
        }

        if (task.Revision != expected)
        {
            return CommandOutcome.Failed("schedule_revision_conflict");
        }

        var newTimes = new List<string>();
        foreach (var time in times.EnumerateArray())
        {
            if (time.ValueKind != JsonValueKind.String
                || !TimeSpan.TryParseExact(time.GetString(), @"hh\:mm", System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "times"));
            }
            newTimes.Add(time.GetString()!);
        }
        if (newTimes.Count != task.Schedule.Times.Count || newTimes.Distinct(StringComparer.Ordinal).Count() != newTimes.Count)
        {
            return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "times"));
        }

        task.Schedule.Times = newTimes;
        TaskChange change;
        string by = Text(payload, "login") ?? ServerUser;
        try
        {
            change = _config.SaveTask(task, expected, "server:" + by, DateTimeOffset.UtcNow);
        }
        catch (ConfigException ex)
        {
            return CommandOutcome.Failed(ex.IsConflict ? "schedule_revision_conflict" : ex.Message);
        }

        if (change.ScheduleReset)
        {
            SetLastSlot(id, DateTimeOffset.UtcNow);
        }
        Log(LogLineLevels.Info, Messages.Format(Messages.MonitorTaskChanged, change.Saved.Name, by), id);
        NoteConfigChange(change.Saved);
        PublishSnapshot();
        _scheduleWake.Release();
        return CommandOutcome.Done();
    }

    private CommandOutcome RemoteUpsert(MonitorCommand command)
    {
        var payload = command.Payload;
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("task", out var taskJson) || taskJson.ValueKind != JsonValueKind.Object)
        {
            return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "task"));
        }

        if (payload.TryGetProperty("require_base_revision", out var check) && check.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return CommandOutcome.Rejected(Messages.Format(Messages.MonitorPayloadMissing, "require_base_revision"));
        }
        bool strict = check.ValueKind == JsonValueKind.True;
        if (payload.TryGetProperty("cloud_bindings", out var cloudBindings)
            && (!strict || cloudBindings.ValueKind != JsonValueKind.Object
                || payload.EnumerateObject().Count(p => p.NameEquals("cloud_bindings")) != 1))
        {
            return CommandOutcome.Rejected(ServerTaskRevision.Conflict);
        }
        if (!ReadBaseRevision(payload, out var revision, allowZero: true) || revision == int.MaxValue || (strict && revision is null))
        {
            return CommandOutcome.Rejected(Messages.Format(Messages.MonitorPayloadMissing, "base_revision"));
        }
        int baseRevision = revision ?? 0;
        var credentials = new List<ServerCredential>();
        if (payload.TryGetProperty("secrets", out var secrets) && secrets.ValueKind == JsonValueKind.Object)
        {
            foreach (var secret in secrets.EnumerateObject())
            {
                var item = secret.Value;
                string? encrypted = Text(item, "secret_enc");
                string plain;
                try
                {
                    plain = MonitorCrypto.DecryptSecret(_linkStore!.AgentKey, encrypted ?? string.Empty);
                }
                catch (CryptographicException ex)
                {
                    return CommandOutcome.Failed(Messages.Format(Messages.MonitorSecretUnreadable, secret.Name, ex.Message));
                }

                credentials.Add(new ServerCredential(secret.Name, Text(item, "kind") ?? string.Empty, Text(item, "user") ?? string.Empty, Text(item, "domain"), plain));
            }
        }

        ServerTaskChange change;
        try
        {
            change = _config.UpsertFromServer(taskJson, baseRevision, credentials, DateTimeOffset.UtcNow, strict, cloudBindings);
        }
        catch (ConfigException ex) when (ex.IsConflict)
        {
            return CommandOutcome.Rejected(ServerTaskRevision.Conflict);
        }
        catch (ConfigException ex)
        {
            return CommandOutcome.Failed(ex.Message);
        }

        var saved = change.Saved;
        if (change.Change.ScheduleReset)
        {
            SetLastSlot(saved.Id, DateTimeOffset.UtcNow);
        }

        string? message = null;
        if (change.Overwritten is { } overwritten)
        {
            _linkStore!.NoteOverwritten(JsonSerializer.SerializeToElement(overwritten, Core.Json.ConfigJsonContext.Default.TaskDefinition));
            message = $"conflict: local revision {overwritten.Revision} overwritten";
            Log(LogLineLevels.Warning, Messages.Format(Messages.MonitorTaskOverwritten, saved.Name, overwritten.Revision, overwritten.UpdatedBy), saved.Id);
        }

        string by = saved.UpdatedBy?.StartsWith("server:", StringComparison.Ordinal) == true ? saved.UpdatedBy["server:".Length..] : ServerUser;
        Log(LogLineLevels.Info, Messages.Format(change.Previous is null ? Messages.MonitorTaskCreated : Messages.MonitorTaskChanged, saved.Name, by), saved.Id);
        NoteConfigChange(saved);
        PublishSnapshot();
        _scheduleWake.Release();
        return CommandOutcome.Done(message);
    }

    private CommandOutcome RemoteDelete(MonitorCommand command)
    {
        string? taskId = Text(command.Payload, "task_id");
        if (taskId is null)
        {
            return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "task_id"));
        }

        var task = _config.GetTask(taskId);
        if (task is null)
        {
            return CommandOutcome.Done(Messages.ConfigTaskGone);
        }
        if (task.Application is not null || ConfigStore.IsSnapshotTask(task))
        {
            return CommandOutcome.Rejected(Messages.NotAllowed);
        }

        bool database = ConfigStore.IsWorkspaceDatabaseTask(task);
        if (database || command.Payload.TryGetProperty("workspace_database", out _))
        {
#if CUSTOS_LINUX
            if (!database || !CanDeleteWorkspaceDatabase(command, task))
#endif
            {
                return CommandOutcome.Rejected(Messages.WorkspaceDbPermission);
            }
        }

        if (!ReadBaseRevision(command.Payload, out var revision))
        {
            return CommandOutcome.Rejected(ServerTaskRevision.Conflict);
        }
        // CanDeleteWorkspaceDatabase already checked its dedicated task_revision. Preserve it until the write.
        var panelRevision = new ServerTaskRevision(database ? task.Revision : revision);
        try
        {
            DeleteTask(taskId, ServerUser, allowWorkspaceDatabase: database, panelRevision: panelRevision);
        }
        catch (AgentRequestException ex) when (ex.Code == PipeProtocol.Errors.Conflict && ex.Message == ServerTaskRevision.Conflict)
        {
            return CommandOutcome.Rejected(ServerTaskRevision.Conflict);
        }
        catch (AgentRequestException ex)
        {
            return CommandOutcome.Failed(ex.Message);
        }

        return CommandOutcome.Done();
    }

    private CommandOutcome RemoteSettings(MonitorCommand command)
    {
        if (command.Payload.ValueKind != JsonValueKind.Object || !command.Payload.TryGetProperty("settings", out var settings))
        {
            return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "settings"));
        }

        // Older panels did not send a revision. A supplied revision must always match the current
        // configuration under the same lock as the write, even if a local edit happened after delivery.
        long? expected = null;
        if (command.Payload.TryGetProperty("base_revision", out var revision))
        {
            if (revision.ValueKind != JsonValueKind.Number || !revision.TryGetInt64(out long value) || value < 0)
            {
                return CommandOutcome.Rejected(Messages.Format(Messages.MonitorPayloadMissing, "base_revision"));
            }
            expected = value;
        }

        List<string> changed;
        try
        {
            changed = _config.UpdateSettingsFromServer(settings, expected, LinuxDesktopSettings);
            if (changed.Count == 0)
            {
                return CommandOutcome.Rejected(Messages.NotAllowed);
            }
        }
        catch (ConfigException ex)
        {
            return ex.IsConflict ? CommandOutcome.Rejected(Messages.MonitorSettingsStale) : CommandOutcome.Failed(ex.Message);
        }

        ApplyLanguage();
        Log(LogLineLevels.Info, Messages.Format(Messages.MonitorSettingsChanged, string.Join(", ", changed)));
        NoteConfigChange();
        PublishSnapshot();
        return CommandOutcome.Done();
    }

    private CommandOutcome RemoteInventory()
    {
        StartInventory(null);
        return CommandOutcome.Done();
    }

    /// <summary><c>log.fetch</c> (A.7): the whole log of a run, if it is still kept.</summary>
    private async Task<CommandOutcome?> SendLogAsync(MonitorCommand command, CancellationToken cancellationToken)
    {
        string? runId = Text(command.Payload, "run_id");
        if (runId is null || !Guid.TryParse(runId, out Guid id))
        {
            return CommandOutcome.Failed(Messages.Format(Messages.MonitorPayloadMissing, "run_id"));
        }

        string? file = RunLogFile.Find(DataFolders.RunLogs, runId);
        // Application, database workspace and Helper 2.0 logs stay local, including after deletion of their tasks.
        if (file is null || file.StartsWith(Path.Combine(DataFolders.RunLogs, "applications") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return CommandOutcome.Failed(Messages.MonitorLogGone);
        }

        string? packed = RunReports.Pack(file);
        if (packed is null)
        {
            return CommandOutcome.Failed("too_large");
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(new RunLogBody { LogGzB64 = packed }, MonitorJsonContext.Default.RunLogBody);
        return await _link!.SendLogAsync(command, id, body, cancellationToken).ConfigureAwait(false);
    }

    // ---- Inventory (A.8) ---------------------------------------------------------------------------------------

    /// <summary>Builds the inventory in the background and queues it: of one task after its run, of all otherwise.</summary>
    private void StartInventory(string? taskId)
    {
        if (!ServerConfigured || _link is null)
        {
            return;
        }

        if (taskId is null && Interlocked.Exchange(ref _fullInventoryRunning, 1) == 1)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var tasks = taskId is null ? _config.GetTasks() : _config.GetTask(taskId) is { } one ? [one] : [];
                var body = new InventoryBody();
                foreach (var task in tasks)
                {
                    if (task.Application is null && !ConfigStore.IsSnapshotTask(task) && !ConfigStore.IsWorkspaceDatabaseTask(task))
                    {
                        body.Destinations.AddRange(InventoryOf(task));
                    }
                }

                AddPlatformInventory(body);
                if (taskId is null || body.Destinations.Count > 0)
                {
                    Queue(ServerLink.InventoryPath, JsonSerializer.SerializeToUtf8Bytes(body, MonitorJsonContext.Default.InventoryBody),
                        taskId is null ? ServerLink.InventoryKey : ServerLink.InventoryKey + ":" + taskId.ToLowerInvariant());
                }
            }
#pragma warning disable CA1031 // An inventory that failed is made again in 6 hours.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ServiceLog.MonitorMessage(logger, LogLevel.Warning, Messages.Format(Messages.MonitorInventoryFailed, ex.Message));
            }
            finally
            {
                if (taskId is null)
                {
                    Interlocked.Exchange(ref _fullInventoryRunning, 0);
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>What only one system adds to the inventory (Linux: whether snapshots can be made, A.8).</summary>
    partial void AddPlatformInventory(InventoryBody body);

    /// <summary>
    /// The destinations of a task with their sets and free space. A destination that cannot be reached now is left
    /// out, so that the server keeps what it knew about it rather than seeing it empty.
    /// </summary>
    private List<InventoryDestination> InventoryOf(TaskDefinition task)
    {
        var result = new List<InventoryDestination>();
        var checks = TryDatabase(db => db.GetSetChecks(task.Id)) ?? [];
        string? password = null;
        if (task.Archive.Encrypt && task.Archive.PasswordCredentialId is { } credentialId)
        {
            try
            {
                password = Platform.GetArchivePassword(credentialId);
            }
            catch (BackupException)
            {
                // Archives with encrypted names are then not listed.
            }
        }

        var variables = PathVariables.For(Platform, task, DateTime.Now);
        foreach (var destination in task.Clone().Destinations)
        {
            if (!DestinationKinds.IsSupported(destination.Kind))
            {
                continue;
            }

            // What the server shows: the path as it was typed, or the address of a remote destination.
            string shownPath = DestinationKinds.IsFileSystem(destination.Kind) && destination.Kind != DestinationKinds.Usb
                ? destination.Path
                : DestinationStores.Label(destination);
            destination.Path = variables.Expand(destination.Path, out string? problem);
            if (problem is not null)
            {
                continue;
            }

            try
            {
                using var store = Platform.OpenStore(destination);
                if (store.HasFolders && !store.FolderExists(store.Root))
                {
                    continue;
                }

                var sets = SetCatalog.Scan(store, store.Root, task.Id, new ArchiveAccess(Platform.Archives, password, store), mirror: true);
                var space = store.GetSpace(store.Root);
                var broken = SetCatalog.ChainProblems(sets);
                var inspectedAt = DateTimeOffset.UtcNow;
                result.Add(new InventoryDestination
                {
                    TaskId = task.Id,
                    TaskRevision = task.Revision,
                    DestinationId = destination.Id,
                    Kind = destination.Kind,
                    Path = shownPath,
                    TotalBytes = space.TotalBytes,
                    FreeBytes = space.FreeBytes,
                    Sets =
                    [
                        .. sets.Select(set =>
                        {
                            bool missing = broken.ContainsKey(set);
                            bool found = checks.TryGetValue((destination.Id.ToUpperInvariant(), set.Header.SetName), out var check)
                                && string.Equals(check.RunId, set.Header.RunId, StringComparison.OrdinalIgnoreCase);
                            return InventorySet.FromSet(set, missing ? inspectedAt : found ? check.CheckedAt : null,
                                missing ? false : found ? check.Ok : null);
                        }),
                    ],
                });
            }
            catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Not reachable now (a USB disk that is not plugged in, a share or a server that is down).
            }
        }

        return result;
    }

    // ---- 7-Zip from the server (A.10) --------------------------------------------------------------------------

    /// <summary><c>sevenzip.update</c>: the official installer the server keeps, checked by its SHA-256 and the signature.</summary>
    private async Task<CommandOutcome?> RemoteSevenZipAsync(MonitorCommand command, CancellationToken cancellationToken)
    {
        string? version = Text(command.Payload, "version");
        string? sha256 = Text(command.Payload, "sha256")?.ToLowerInvariant();
        string? signature = Text(command.Payload, "signature");
        if (CustosEdition.IsLegacy)
        {
            // The site keeps the 64-bit installer of 7-Zip; the 32-bit program updates 7z.dll with its own button.
            return CommandOutcome.Rejected(Messages.SevenZipRemoteNotInLegacy);
        }

        if (!OperatingSystem.IsWindows())
        {
            // The 7z.so of macOS and Linux comes with CUSTOS: nothing to download (the site sends no such command to them).
            return CommandOutcome.Rejected(Messages.SevenZipMacBundled);
        }

        if (version is null || sha256 is null || !IsSha256(sha256) || !SevenZipVersionPattern().IsMatch(version))
        {
            return CommandOutcome.Rejected(Messages.MonitorPackageBadCommand);
        }

        if (!_link!.VerifyServerSignature($"7zip\n{version}\n{sha256}", signature))
        {
            return CommandOutcome.Rejected(Messages.MonitorPackageBadSignature);
        }

        Directory.CreateDirectory(DataFolders.Updates);
        string installer = Path.Combine(DataFolders.Updates, $"7z-server-{Guid.NewGuid():N}.exe");
        try
        {
            Log(LogLineLevels.Info, Messages.Format(Messages.MonitorSevenZipDownloading, version));
            var answer = await _link.DownloadAsync($"agent/sevenzip/{version}", installer, 100L * 1024 * 1024, cancellationToken).ConfigureAwait(false);
            if (!answer.Ok)
            {
                return CommandOutcome.Failed(Messages.Format(Messages.MonitorDownloadFailed, answer.Describe()));
            }

            if (!string.Equals(FileSha256(installer), sha256, StringComparison.Ordinal))
            {
                return CommandOutcome.Rejected(Messages.MonitorPackageBadHash);
            }

            // Like the button, but waiting for the tasks with 7z rather than refusing (A.10).
            var result = await Task.Run(() => InstallSevenZip(installer, ServerUser, cancellationToken, waitForRuns: true), cancellationToken).ConfigureAwait(false);
            return result.Ok ? CommandOutcome.Done(result.Message) : CommandOutcome.Failed(result.Message ?? Messages.SevenZipWindowsOnly);
        }
        finally
        {
            TryDeleteFile(installer);
        }
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------

    private TaskDefinition? TaskOf(MonitorCommand command) => Text(command.Payload, "task_id") is { } id ? _config.GetTask(id) : null;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsSha256(string text) => text.Length == 64 && text.All(Uri.IsHexDigit);

    private static string FileSha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static readonly System.Text.RegularExpressions.Regex SevenZipVersionPatternRegex = new(@"^\d{1,3}\.\d{1,3}$");

    private static System.Text.RegularExpressions.Regex SevenZipVersionPattern() => SevenZipVersionPatternRegex;
}
