using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Service.Agent;
#if CUSTOS_LINUX
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
#endif
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Custos.Service.Ipc;

/// <summary>
/// Serves the interfaces of all user sessions over <c>\\.\pipe\custos</c>: answers their requests and pushes the
/// events of the agent to every connected interface (section 3.2).
/// </summary>
/// <remarks>
/// Each connection must start with <see cref="PipeProtocol.Methods.Hello"/>; the user is then taken from the pipe
/// (Windows says who it is, not the interface). Requests run side by side, so a slow one (checking a network
/// destination) does not hold up the others. Changes are allowed to administrators only (section 4).
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class PipeServer(ServiceInfo info, AgentService agent, AgentEvents events, ILogger<PipeServer> logger) : BackgroundService
{
    private const int MaxRequestsInFlight = 8;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>An interface that does not take a message within this time is disconnected; it connects again.</summary>
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan StoppingNoticeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Methods that change what the service does as SYSTEM.</summary>
    // Restoring writes anywhere as SYSTEM: only administrators, even when everybody may edit tasks (section 4).
    private static readonly HashSet<string> AdminOnlyMethods =
    [
#if CUSTOS_LINUX
        AgentService.ServiceSettingsMethod,
        AnalysisRequest.Method,
        ApplicationRequest.Method,
        ApplicationWizardRequest.Method,
        ApplicationPresetRequest.Method,
        ProfileRequest.Method,
        PipeProtocol.Methods.RestoreApplication,
        PipeProtocol.Methods.RestoreApplicationList,
#endif
        PipeProtocol.Methods.HelperWorkspace,
        PipeProtocol.Methods.RestoreList,
        PipeProtocol.Methods.RestoreStart,
#if !CUSTOS_MAC && !CUSTOS_LEGACY
        PipeProtocol.Methods.RecoveryExport,
        PipeProtocol.Methods.RecoveryPreview,
        PipeProtocol.Methods.RecoveryStart,
#endif
        PipeProtocol.Methods.RestoreStatus,
        PipeProtocol.Methods.RestoreStop,

        // A new 7z.dll is loaded by SYSTEM.
        PipeProtocol.Methods.SevenZipCheck,
        PipeProtocol.Methods.SevenZipUpdate,

        // The server may change tasks and install updates: who it is, only an administrator decides (A.3).
        PipeProtocol.Methods.ServerConnect,
        PipeProtocol.Methods.ServerReset,

        // The program password guards the administrators' own changes: everybody else is kept out by the rights.
        PipeProtocol.Methods.PasswordSet,

        // An account of a cloud drive lets SYSTEM into somebody's cloud (section 6.3).
        PipeProtocol.Methods.CloudBegin,
        PipeProtocol.Methods.CloudFinish,
        PipeProtocol.Methods.CloudAppsGet,
        PipeProtocol.Methods.CloudAppsSave,

        // The passwords stored here leave the service only this way, encrypted with a password of the person's choice.
        PipeProtocol.Methods.TasksExport,
        PipeProtocol.Methods.TaskPreview,
#if !CUSTOS_MAC && !CUSTOS_LEGACY
        PipeProtocol.Methods.TemplateStatus,
        PipeProtocol.Methods.TemplatePreview,
        PipeProtocol.Methods.TemplateApply,
#endif

        // A new version of the program runs as SYSTEM.
        PipeProtocol.Methods.ProgramCheck,
        PipeProtocol.Methods.ProgramChannelSet,
        PipeProtocol.Methods.ProgramUpdate,

#if CUSTOS_MAC
        PipeProtocol.Methods.SettingsSave,
        PipeProtocol.Methods.CredentialSave,
        PipeProtocol.Methods.CredentialDelete,
        PipeProtocol.Methods.RemoteCreateKey,
#endif
    ];

    private static readonly HashSet<string> AdminMethods =
    [
        PipeProtocol.Methods.TaskSave,
        PipeProtocol.Methods.TaskDelete,
        PipeProtocol.Methods.TasksImport,
        PipeProtocol.Methods.TasksEnable,
        PipeProtocol.Methods.TaskTest,
        PipeProtocol.Methods.DestinationTest,
        PipeProtocol.Methods.DatabasesFind,
        PipeProtocol.Methods.DatabasesTest,
        PipeProtocol.Methods.RemoteTest,
#if !CUSTOS_MAC
        PipeProtocol.Methods.CredentialSave,
        PipeProtocol.Methods.CredentialDelete,
        PipeProtocol.Methods.RemoteCreateKey,
        PipeProtocol.Methods.SettingsSave,
#endif
    ];

    /// <summary>
    /// Methods of administrators that only look, or stop what is running: they do not need the program password.
    /// Every other method of <see cref="AdminOnlyMethods"/> and <see cref="AdminMethods"/> needs it when one is set
    /// (section 4), so a method added to those lists later is guarded without being listed here.
    /// </summary>
    private static readonly HashSet<string> WithoutPassword =
    [
        PipeProtocol.Methods.RestoreStatus,
        PipeProtocol.Methods.RestoreStop,
        PipeProtocol.Methods.SevenZipCheck,
        PipeProtocol.Methods.CloudAppsGet,
        PipeProtocol.Methods.ProgramCheck,
    ];

    /// <summary>A wrong program password costs this long, so that guessing it over the pipe is slow.</summary>
    private static readonly TimeSpan WrongPasswordDelay = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<long, Connection> _connections = new();
    private long _lastConnectionId;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Tell the interfaces before the pipe goes away, so they show "stopping" rather than "not responding".
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(StoppingNoticeTimeout);
            var stopping = new ServiceStateEvent { State = PipeProtocol.ServiceStates.Stopping };
            await BroadcastAsync(
                PipeMessage.Notification(PipeProtocol.Events.ServiceState, stopping, IpcJsonContext.Default.ServiceStateEvent),
                timeout.Token).ConfigureAwait(false);
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var broadcaster = Task.Run(() => BroadcastLoopAsync(stoppingToken), CancellationToken.None);
        NamedPipeServerStream? listener = null;
        bool announced = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // Always keep one instance listening. The next one is created while the just-connected one is
                    // still open, so the service never lets go of the pipe name. FirstPipeInstance is only needed
                    // when no instance of ours exists.
                    listener ??= ServicePipe.CreateServer(PipeProtocol.PipeName, firstInstance: _connections.IsEmpty);
                    if (!announced)
                    {
                        ServiceLog.PipeOpened(logger, PipeProtocol.PipeName);
                        announced = true;
                    }

                    await listener.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                    var connected = listener;
                    listener = ServicePipe.CreateServer(PipeProtocol.PipeName, firstInstance: false);
                    StartConnection(connected, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ServiceLog.PipeFailed(logger, ex, PipeProtocol.PipeName, (int)RetryDelay.TotalSeconds);
                    announced = false;
                    if (listener is not null)
                    {
                        await listener.DisposeAsync().ConfigureAwait(false);
                        listener = null;
                    }

                    await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
        }
        finally
        {
            if (listener is not null)
            {
                await listener.DisposeAsync().ConfigureAwait(false);
            }

            await Task.WhenAll(_connections.Values.Select(c => c.Completion)).ConfigureAwait(false);
            await broadcaster.ConfigureAwait(false);
        }
    }

    // ---- Events ------------------------------------------------------------------------------------------------

    private async Task BroadcastLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var message in events.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await BroadcastAsync(message, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The service is stopping.
        }
    }

    /// <summary>Sends an event to every interface that has said hello.</summary>
    private Task BroadcastAsync(PipeMessage message, CancellationToken cancellationToken) =>
        Task.WhenAll(_connections.Values.Where(c => c.Identity is not null).Select(c => SendAsync(c, message, cancellationToken)));

    /// <summary>
    /// Sends one message. An interface that does not take it in time is disconnected: its pipe may now hold half a
    /// message, and the interface connects again by itself.
    /// </summary>
    private static async Task SendAsync(Connection connection, PipeMessage message, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Closing);
        timeout.CancelAfter(SendTimeout);
        try
        {
            await connection.Channel.SendAsync(message, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            connection.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The interface is gone; its reader loop cleans up.
            connection.Close();
        }
    }

    // ---- Connections -------------------------------------------------------------------------------------------

    private void StartConnection(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        long id = Interlocked.Increment(ref _lastConnectionId);
        var connection = new Connection(id, pipe, stoppingToken);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Completion = completion.Task;
        _connections[id] = connection;
        _ = Task.Run(async () =>
        {
            try
            {
                await ServeAsync(connection).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A broken connection must not take down the service.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ServiceLog.ConnectionFailed(logger, ex, id);
            }
            finally
            {
                _connections.TryRemove(id, out _);
                await connection.DisposeAsync().ConfigureAwait(false);
                completion.SetResult();
            }
        }, CancellationToken.None);
    }

    private async Task ServeAsync(Connection connection)
    {
        var token = connection.Closing;
        using var inFlight = new SemaphoreSlim(MaxRequestsInFlight);
        var running = new List<Task>();
        try
        {
            while (await connection.Channel.ReceiveAsync(token).ConfigureAwait(false) is { } request)
            {
                if (request.Kind != PipeMessageKind.Request || request.Id is not { } requestId || request.Method is null)
                {
                    throw new InvalidDataException($"Expected a request, got a message of kind '{request.Kind}'.");
                }

                if (request.Method == PipeProtocol.Methods.Hello)
                {
                    await SendAsync(connection, Hello(connection, requestId, request), token).ConfigureAwait(false);
                    continue;
                }

                if (connection.Identity is not { } identity)
                {
                    await SendAsync(connection, PipeMessage.Failure(requestId, PipeProtocol.Errors.HelloFirst, "Say hello first."), token).ConfigureAwait(false);
                    continue;
                }

                // A runaway interface waits here rather than piling up work in the service.
                await inFlight.WaitAsync(token).ConfigureAwait(false);
                running.RemoveAll(t => t.IsCompleted);
                running.Add(Task.Run(async () =>
                {
                    try
                    {
                        await HandleAsync(connection, identity, requestId, request).ConfigureAwait(false);
                    }
                    finally
                    {
                        inFlight.Release();
                    }
                }, CancellationToken.None));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The service is stopping, or the interface could not keep up and was disconnected.
        }
        catch (InvalidDataException ex)
        {
            ServiceLog.ClientProtocolError(logger, ex, connection.Id);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The interface closed or crashed: normal end of a connection.
        }
        finally
        {
            connection.Close();
            await Task.WhenAll(running).ConfigureAwait(false);
        }

        if (connection.Identity is not null)
        {
            ServiceLog.ClientDisconnected(logger, connection.Id);
        }
    }

    private PipeMessage Hello(Connection connection, long requestId, PipeMessage request)
    {
        HelloRequest hello;
        try
        {
            hello = request.GetData(IpcJsonContext.Default.HelloRequest);
        }
        catch (InvalidDataException ex)
        {
            return PipeMessage.Failure(requestId, PipeProtocol.Errors.BadRequest, ex.Message);
        }

        if (hello.Protocol != PipeProtocol.Version)
        {
            ServiceLog.ClientProtocolMismatch(logger, connection.Id, hello.Protocol, PipeProtocol.Version);
            return PipeMessage.Failure(requestId, PipeProtocol.Errors.ProtocolMismatch,
                $"The service speaks protocol {PipeProtocol.Version}, the interface {hello.Protocol}.");
        }

        var identity = connection.Identity;
        if (identity is null)
        {
            try
            {
                identity = ClientIdentity.Read(connection.Pipe);
            }
#pragma warning disable CA1031 // Without an identity the interface still works, with the rights of an ordinary user.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ServiceLog.ClientIdentityFailed(logger, ex, connection.Id);
                identity = new ClientIdentity("?", IsAdmin: false, SessionId: null, ProcessId: null);
            }

            connection.Identity = identity;
            ServiceLog.ClientConnected(logger, connection.Id, identity.User, identity.IsAdmin, identity.SessionId, identity.ProcessId, hello.ClientVersion);
        }

        var result = new HelloResult
        {
            Protocol = PipeProtocol.Version,
            ServiceVersion = info.Version,
            State = PipeProtocol.ServiceStates.Running,
            StartedAt = info.StartedAt,
            User = identity.User,
            IsAdmin = identity.IsAdmin,
            SessionId = identity.SessionId,
        };
        return PipeMessage.Success(requestId, result, IpcJsonContext.Default.HelloResult);
    }

    private async Task HandleAsync(Connection connection, ClientIdentity identity, long requestId, PipeMessage request)
    {
        string method = request.Method!;
        PipeMessage response;
        try
        {
            await agent.Ready.WaitAsync(connection.Closing).ConfigureAwait(false);
            bool forbidden = !identity.IsAdmin && (AdminOnlyMethods.Contains(method) || (AdminMethods.Contains(method) && !agent.AllUsersMayEdit));
            bool protectedMethod = !forbidden && NeedsPassword(method);
#if !CUSTOS_LEGACY
            long session = connection.Password.Session;
#endif
            string? passwordHash = protectedMethod || method == PipeProtocol.Methods.PasswordState ? agent.ProgramPasswordHash : null;
            if (forbidden)
            {
                ServiceLog.RequestForbidden(logger, identity.User, connection.Id, method);
                string refusal = method is PipeProtocol.Methods.SevenZipCheck or PipeProtocol.Methods.SevenZipUpdate ? Messages.SevenZipNotAllowed
                    : method is PipeProtocol.Methods.ServerConnect or PipeProtocol.Methods.ServerReset ? Messages.MonitorNotAllowed
                    : method.StartsWith("cloud.", StringComparison.Ordinal) ? Messages.CloudNotAllowed
                    : method is PipeProtocol.Methods.PasswordSet ? Messages.PasswordNotAllowed
                    : method is PipeProtocol.Methods.TasksExport ? Messages.ExportNotAllowed
                    : method is PipeProtocol.Methods.ProgramCheck or PipeProtocol.Methods.ProgramChannelSet or PipeProtocol.Methods.ProgramUpdate
                        ? Messages.ProgramNotAllowed
#if CUSTOS_MAC
                    : method is PipeProtocol.Methods.SettingsSave or PipeProtocol.Methods.CredentialSave or PipeProtocol.Methods.CredentialDelete
                        or PipeProtocol.Methods.RemoteCreateKey ? Messages.NotAllowed
#endif
#if CUSTOS_LINUX
                    : method is AnalysisRequest.Method or ApplicationRequest.Method or ApplicationWizardRequest.Method or ApplicationPresetRequest.Method
                        or ProfileRequest.Method or AgentService.ServiceSettingsMethod ? Messages.NotAllowed
#endif
                    : method is PipeProtocol.Methods.HelperWorkspace or PipeProtocol.Methods.TaskPreview
                        or PipeProtocol.Methods.TemplateStatus or PipeProtocol.Methods.TemplatePreview or PipeProtocol.Methods.TemplateApply
                        ? Messages.NotAllowed
                    : AdminOnlyMethods.Contains(method) ? Messages.RestoreNotAllowed
                    : Messages.NotAllowed;
                response = PipeMessage.Failure(requestId, PipeProtocol.Errors.Forbidden, refusal);
            }
            else if (protectedMethod && !connection.Password.IsOpen(passwordHash, DateTimeOffset.UtcNow))
            {
#if !CUSTOS_MAC && !CUSTOS_LEGACY
                connection.Templates.Invalidate();
#endif
                response = PipeMessage.Failure(requestId, PipeProtocol.Errors.PasswordRequired, Messages.PasswordRequired);
            }
            else if (method == PipeProtocol.Methods.PasswordSet)
            {
                // Only the connection that set the password knows it. Another writer may already have replaced it.
                var result = agent.SetProgramPassword(request.GetData(IpcJsonContext.Default.PasswordRequest).Password,
                    identity.User, passwordHash, out var savedHash);
                connection.Password.Open(savedHash, DateTimeOffset.UtcNow);
                response = Ok(requestId, result);
            }
            else
            {
                response = method switch
                {
#if !CUSTOS_LEGACY
                    PipeProtocol.Methods.HelperWorkspace => PipeMessage.Success(requestId,
                        agent.HandleLocalHelper(request.GetData(IpcJsonContext.Default.HelperRequest), identity.User, identity.Sid,
                            FormattableString.Invariant($"{connection.Id}/{session}/{identity.User}"),
                            () => agent.ProgramPasswordHash == passwordHash && connection.Password.IsOpen(passwordHash, DateTimeOffset.UtcNow, session),
                            connection.Closing), IpcJsonContext.Default.HelperResult),
#endif
#if !CUSTOS_MAC && !CUSTOS_LEGACY
                    PipeProtocol.Methods.RecoveryExport or PipeProtocol.Methods.RecoveryPreview or PipeProtocol.Methods.RecoveryStart =>
                        agent.HandleRecovery(identity.User, requestId, request,
                            () => !connection.Closing.IsCancellationRequested && agent.ProgramPasswordHash == passwordHash
                                && connection.Password.IsOpen(passwordHash, DateTimeOffset.UtcNow, session),
                            connection.Closing),
                    PipeProtocol.Methods.TemplateStatus or PipeProtocol.Methods.TemplatePreview or PipeProtocol.Methods.TemplateApply =>
                        connection.Templates.Handle(agent, info.Version, identity.User, requestId, request,
                            () => agent.ProgramPasswordHash == passwordHash && connection.Password.IsOpen(passwordHash, DateTimeOffset.UtcNow, session),
                            connection.Closing),
#endif
#if CUSTOS_LINUX
                    AgentService.ServiceSettingsMethod => Ok(requestId, agent.ChangeServiceSettings(
                        request.GetData(Custos.Core.Json.ConfigJsonContext.Default.JsonElement), identity.User)),
                    ProfileRequest.Method => PipeMessage.Success(requestId,
                        await agent.ProfilesAsync(request.GetData(ProfileJson.Default.ProfileRequest), connection.Closing).ConfigureAwait(false),
                        ProfileJson.Default.ProfileResponse),
                    ApplicationPresetRequest.Method => PipeMessage.Success(requestId,
                        await agent.ApplicationPresetAsync(request.GetData(ApplicationPresetJson.Default.ApplicationPresetRequest), connection.Closing).ConfigureAwait(false),
                        ApplicationPresetJson.Default.ApplicationPresetResult),
                    ApplicationWizardRequest.Method => PipeMessage.Success(requestId,
                        await agent.ApplicationWizardAsync(request.GetData(ApplicationWizardJson.Default.ApplicationWizardRequest), identity.User, connection.Closing).ConfigureAwait(false),
                        ApplicationWizardJson.Default.ApplicationWizardResult),
                    ApplicationRequest.Method => PipeMessage.Success(requestId,
                        await agent.ApplicationAsync(request.GetData(ApplicationJson.Default.ApplicationRequest), identity.User, connection.Closing).ConfigureAwait(false),
                        ApplicationJson.Default.ApplicationResponse),
                    AnalysisRequest.Method => PipeMessage.Success(requestId,
                        await agent.AnalyzeAsync(request.GetData(AnalysisJson.Default.AnalysisRequest), connection.Closing).ConfigureAwait(false),
                        AnalysisJson.Default.AnalysisReport),
#endif
                    // These wait for GitHub (and the update for a download), so they do not block a thread meanwhile.
                    PipeProtocol.Methods.SevenZipCheck => PipeMessage.Success(requestId,
                        await agent.CheckSevenZipAsync(connection.Closing).ConfigureAwait(false), IpcJsonContext.Default.SevenZipCheckResult),
                    PipeProtocol.Methods.SevenZipUpdate => Ok(requestId,
                        await agent.UpdateSevenZipAsync(identity.User, connection.Closing).ConfigureAwait(false)),
                    PipeProtocol.Methods.ProgramCheck => PipeMessage.Success(requestId,
                        await agent.CheckProgramAsync(connection.Closing).ConfigureAwait(false), IpcJsonContext.Default.ProgramUpdateInfo),
                    PipeProtocol.Methods.ProgramUpdate => Ok(requestId,
                        await agent.UpdateProgramAsync(identity.User, connection.Closing).ConfigureAwait(false)),
                    PipeProtocol.Methods.PasswordUnlock => await UnlockAsync(connection, identity, requestId, request).ConfigureAwait(false),
                    PipeProtocol.Methods.PasswordState => PipeMessage.Success(requestId, new PasswordStateResult
                    {
                        Set = passwordHash is not null,
                        Unlocked = passwordHash is not null && connection.Password.IsOpen(passwordHash, DateTimeOffset.UtcNow),
                    }, IpcJsonContext.Default.PasswordStateResult),
                    PipeProtocol.Methods.PasswordLock => Ok(requestId, Lock(connection)),
                    _ => Dispatch(identity, requestId, request),
                };

                // A slow operation can finish after a lock, expiry or password change on another connection.
                if (protectedMethod && response.Error is null)
                {
                    connection.Password.Renew(passwordHash, DateTimeOffset.UtcNow);
                }
            }
        }
        catch (OperationCanceledException) when (connection.Closing.IsCancellationRequested)
        {
            return;
        }
        catch (InvalidDataException ex)
        {
            response = PipeMessage.Failure(requestId, PipeProtocol.Errors.BadRequest, ex.Message);
        }
        catch (AgentRequestException ex)
        {
            response = PipeMessage.Failure(requestId, ex.Code, ex.Message);
        }
#pragma warning disable CA1031 // One failing request must not take down the connection or the service.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ServiceLog.RequestFailed(logger, ex, method, connection.Id);
            response = PipeMessage.Failure(requestId, PipeProtocol.Errors.Internal, Messages.Format(Messages.InternalError, ex.Message));
        }

        await SendAsync(connection, response, connection.Closing).ConfigureAwait(false);
    }

    private PipeMessage Dispatch(ClientIdentity identity, long id, PipeMessage request)
    {
        var json = IpcJsonContext.Default;
        string user = identity.User;
        return request.Method switch
        {
            PipeProtocol.Methods.Snapshot =>
                PipeMessage.Success(id, agent.GetSnapshot(), json.AgentSnapshot),
            PipeProtocol.Methods.LogRecent =>
                PipeMessage.Success(id, new LogResult { Lines = agent.GetRecentLog() }, json.LogResult),
            PipeProtocol.Methods.HistoryGet =>
                PipeMessage.Success(id, agent.GetHistory(request.GetData(json.HistoryRequest)), json.HistoryResult),
            PipeProtocol.Methods.RunLog =>
                PipeMessage.Success(id, agent.ReadRunLog(request.GetData(json.RunLogRequest), identity.IsAdmin), json.RunLogResult),
            PipeProtocol.Methods.TaskTest =>
                Ok(id, agent.QueueTaskTest(request.GetData(json.TaskRequest).TaskId, identity.IsAdmin)),
            PipeProtocol.Methods.TaskPreview =>
                PipeMessage.Success(id, agent.ReadTaskPreview(request.GetData(json.TaskPreviewRequest)), json.TaskPreviewResult),
            PipeProtocol.Methods.TaskRun =>
                Ok(id, agent.RunTask(request.GetData(json.TaskRequest), user, identity.IsAdmin)),
            PipeProtocol.Methods.RunAll =>
                Ok(id, agent.RunAll(user)),
            PipeProtocol.Methods.RunStop =>
                Ok(id, agent.Stop(request.GetData(json.RunControlRequest).TaskId, user)),
            PipeProtocol.Methods.RunStopAll =>
                Ok(id, agent.StopAll(user)),
            PipeProtocol.Methods.RunPause =>
                Ok(id, agent.SetPaused(request.GetData(json.RunControlRequest).TaskId, paused: true, user)),
            PipeProtocol.Methods.RunResume =>
                Ok(id, agent.SetPaused(request.GetData(json.RunControlRequest).TaskId, paused: false, user)),
            PipeProtocol.Methods.TaskSave =>
                PipeMessage.Success(id, new TaskSaveResult { Task = agent.SaveTask(request.GetData(json.TaskSaveRequest), user, identity.Sid) }, json.TaskSaveResult),
            PipeProtocol.Methods.TaskDelete =>
                Ok(id, agent.DeleteTask(request.GetData(json.TaskRequest).TaskId, user,
                    allowApplication: identity.IsAdmin, allowWorkspaceDatabase: identity.IsAdmin)),
            PipeProtocol.Methods.TasksImport =>
                Ok(id, Import(identity, request.GetData(json.TasksImportRequest))),
            PipeProtocol.Methods.TasksEnable =>
                PipeMessage.Success(id, agent.EnableTasks(request.GetData(json.TasksEnableRequest), user), json.TasksEnableResult),
            PipeProtocol.Methods.TasksExport =>
                PipeMessage.Success(id, agent.ExportTasks(request.GetData(json.TasksExportRequest), user), json.TasksExportResult),
            PipeProtocol.Methods.CredentialSave =>
                PipeMessage.Success(id, new CredentialSaveResult { Credential = agent.SaveCredential(request.GetData(json.CredentialInput)) }, json.CredentialSaveResult),
            PipeProtocol.Methods.CredentialDelete =>
                Ok(id, agent.DeleteCredential(request.GetData(json.CredentialRequest).CredentialId)),
            PipeProtocol.Methods.DestinationTest =>
                PipeMessage.Success(id, agent.TestDestination(request.GetData(json.DestinationTestRequest), identity.Sid), json.DestinationTestResult),
            PipeProtocol.Methods.DatabasesFind =>
                PipeMessage.Success(id, agent.FindDatabases(), json.DbFindResult),
            PipeProtocol.Methods.DatabasesTest =>
                PipeMessage.Success(id, agent.TestDatabase(request.GetData(json.DbTestRequest), identity.Sid), json.DbTestResult),
            PipeProtocol.Methods.RemoteCreateKey =>
                PipeMessage.Success(id, new CredentialSaveResult { Credential = agent.CreateSshKey(request.GetData(json.RemoteKeyRequest), user) }, json.CredentialSaveResult),
            PipeProtocol.Methods.RemoteTest =>
                PipeMessage.Success(id, agent.TestRemote(request.GetData(json.RemoteTestRequest)), json.RemoteTestResult),
            PipeProtocol.Methods.SettingsSave =>
                Ok(id, agent.SaveSettings(request.GetData(json.SettingsSaveRequest).Settings, user, identity.IsAdmin)),
            PipeProtocol.Methods.ProgramChannelSet =>
                Ok(id, agent.SetProgramChannel(request.GetData(json.ProgramChannelRequest).Channel, user)),
            PipeProtocol.Methods.RestoreList =>
                PipeMessage.Success(id, agent.ListRestoreSets(request.GetData(json.RestoreListRequest)), json.RestoreListResult),
            PipeProtocol.Methods.RestoreStart =>
                PipeMessage.Success(id, agent.StartRestore(request.GetData(json.RestoreStartRequest), user), json.RestoreStartResult),
#if CUSTOS_LINUX
            PipeProtocol.Methods.RestoreApplicationList =>
                PipeMessage.Success(id, agent.ListApplicationSets(request.GetData(json.RestoreListRequest)), json.RestoreListResult),
            PipeProtocol.Methods.RestoreApplication =>
                PipeMessage.Success(id, agent.StartApplicationRestore(request.GetData(json.RestoreStartRequest), user), json.RestoreStartResult),
#endif
            PipeProtocol.Methods.RestoreStatus =>
                PipeMessage.Success(id, agent.GetRestoreStatus(), json.RestoreStatusResult),
            PipeProtocol.Methods.RestoreStop =>
                Ok(id, agent.StopRestore(request.GetData(json.RestoreStopRequest), user)),
            PipeProtocol.Methods.PowerCancel =>
                Ok(id, agent.CancelPower(user)),
            PipeProtocol.Methods.ServerConnect => ServerConnect(id, request.GetData(json.ServerConnectRequest), user),
            PipeProtocol.Methods.CloudBegin =>
                PipeMessage.Success(id, agent.BeginCloud(request.GetData(json.CloudBeginRequest)), json.CloudBeginResult),
            PipeProtocol.Methods.CloudFinish =>
                PipeMessage.Success(id, new CredentialSaveResult { Credential = agent.FinishCloud(request.GetData(json.CloudFinishRequest), user) }, json.CredentialSaveResult),
            PipeProtocol.Methods.CloudAppsGet =>
                PipeMessage.Success(id, agent.GetCloudApps(), json.CloudAppsResult),
            PipeProtocol.Methods.CloudAppsSave =>
                Ok(id, agent.SaveCloudApps(request.GetData(json.CloudAppsSaveRequest), user)),
            PipeProtocol.Methods.ServerReset =>
                Ok(id, agent.ResetServer(user, request.GetData(json.ServerResetRequest).ExpectedBindingStamp)),
            _ => PipeMessage.Failure(id, PipeProtocol.Errors.UnknownMethod, $"Unknown method '{request.Method}'."),
        };
    }

    private static OkResult Lock(Connection connection)
    {
        connection.Password.Close();
#if !CUSTOS_MAC && !CUSTOS_LEGACY
        connection.Templates.Invalidate();
#endif
        return OkResult.Instance;
    }

    private OkResult Import(ClientIdentity identity, TasksImportRequest request)
    {
#if CUSTOS_MAC
        if (!identity.IsAdmin && (request.Credentials.Count > 0 || request.CloudApps is not null))
        {
            throw new AgentRequestException(PipeProtocol.Errors.Forbidden, Messages.NotAllowed);
        }
#endif
        return agent.Import(request, identity.User, identity.Sid);
    }

    private static bool NeedsPassword(string method) =>
        (AdminOnlyMethods.Contains(method) || AdminMethods.Contains(method)) && !WithoutPassword.Contains(method);

    /// <summary>The program password typed in the interface: right, the connection is unlocked; wrong, a pause.</summary>
    private async Task<PipeMessage> UnlockAsync(Connection connection, ClientIdentity identity, long requestId, PipeMessage request)
    {
        string password = request.GetData(IpcJsonContext.Default.PasswordRequest).Password ?? string.Empty;
        if (agent.ProgramPasswordHash is not { } hash)
        {
            return Ok(requestId, OkResult.Instance);
        }

        if (ProgramPassword.Verify(password, hash))
        {
            connection.Password.Open(hash, DateTimeOffset.UtcNow);
            ServiceLog.PasswordAccepted(logger, identity.User, connection.Id);
            return Ok(requestId, OkResult.Instance);
        }

        ServiceLog.PasswordRejected(logger, identity.User, connection.Id);
        agent.NoteWrongPassword(identity.User);
        await Task.Delay(WrongPasswordDelay, connection.Closing).ConfigureAwait(false);
        return PipeMessage.Failure(requestId, PipeProtocol.Errors.Invalid, Messages.PasswordWrong);
    }

    private PipeMessage ServerConnect(long id, ServerConnectRequest request, string user) =>
        Ok(id, agent.ConnectServer(request.ServerUrl, request.Code, user, request.WorkspaceRoots, request.WorkspaceHelper,
            request.WorkspaceDatabase, request.WorkspaceApplications, request.ApplicationRoots, request.WorkspaceCloud,
            request.WorkspaceSftpTasks, request.ExpectedWorkspaceChangeStamp, request.ExpectedBindingStamp));

    private static PipeMessage Ok(long id, OkResult result) => PipeMessage.Success(id, result, IpcJsonContext.Default.OkResult);

    /// <summary>One connected interface.</summary>
    private sealed class Connection : IAsyncDisposable
    {
        private readonly CancellationTokenSource _closing;
        private ClientIdentity? _identity;

        public Connection(long id, NamedPipeServerStream pipe, CancellationToken stoppingToken)
        {
            Id = id;
            Pipe = pipe;
            Channel = new PipeChannel(pipe, PipeProtocol.MaxRequestBytes);
            _closing = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Closing = _closing.Token;
        }

        public long Id { get; }

        public NamedPipeServerStream Pipe { get; }

        public PipeChannel Channel { get; }

        /// <summary>Cancelled when the connection is being closed or the service stops.</summary>
        public CancellationToken Closing { get; }

#if !CUSTOS_MAC && !CUSTOS_LEGACY
        public AgentService.TemplateSession Templates { get; } = new();
#endif

        /// <summary>Who is connected; null until the interface has said hello.</summary>
        public ClientIdentity? Identity
        {
            get => Volatile.Read(ref _identity);
            set => Volatile.Write(ref _identity, value);
        }

        public Task Completion { get; set; } = Task.CompletedTask;

        /// <summary>Whether the program password was typed on this connection lately (section 4).</summary>
        public PasswordGate Password { get; } = new();

        public void Close()
        {
            try
            {
                _closing.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already closed.
            }
        }

        public async ValueTask DisposeAsync()
        {
            Close();
            await Channel.DisposeAsync().ConfigureAwait(false);
            _closing.Dispose();
        }
    }
}
