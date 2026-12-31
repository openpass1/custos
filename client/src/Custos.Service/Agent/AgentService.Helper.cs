using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private static (int, string)? HelperStamp(TaskDefinition task) =>
        task.Sources is [{ SnapshotGrantId: { } id }] ? (task.Revision, id) : null;

#if !CUSTOS_LEGACY
    private HelperCoordinator? _helper;
    private HelperCoordinator Helper => LazyInitializer.EnsureInitialized(ref _helper, () =>
        new HelperCoordinator(DataFolders.Config, new HostSecretProtector(), _config, Platform.Ssh,
#if CUSTOS_LINUX
            (revision, path) => IsWorkspaceHelperAllowed(revision) ? WorkspaceVolumeId(path) : null
#else
            static (_, _) => null
#endif
        ));

    private void HelperChanged(HelperRequest request, HelperResult result)
    {
        if (result.Ok && request.Action is "prepare" or "revoke")
        {
            if (request.Action == "revoke")
            {
                ActiveRun? active;
                lock (_lock)
                {
                    active = _current;
                }
                if (active?.Task.Sources.Any(s => s.SnapshotGrantId == request.ConnectionId) == true)
                {
                    active.Cancel();
                }
                Log(LogLineLevels.Info, Messages.HelperRevoked);
            }
            NoteConfigChange();
            PublishSnapshot();
        }
    }

    private long _runGeneration;

    private sealed class RotationLog(AgentService service, string taskId) : IRunLog
    {
        public void Write(RunLogLevel level, string message) =>
            service.Log(level == RunLogLevel.Info ? LogLineLevels.Info : LogLineLevels.Warning, message, taskId);
    }

    private long IdleGeneration()
    {
        lock (_queueGate)
        {
            lock (_lock)
            {
                return _current is null && _queue.Count == 0 ? _runGeneration : -1;
            }
        }
    }

    private void WhileIdle(Action action)
    {
        // The same gate covers the complete execution of each run, including the hand-off
        // from the queue. Do not wait and silently act after another run has completed.
        if (!_sevenZipGate.Wait(0))
        {
            throw new ConfigException(Messages.HelperBusy);
        }
        try
        {
            lock (_queueGate)
            {
                action();
            }
        }
        finally
        {
            _sevenZipGate.Release();
        }
    }

    internal HelperResult HandleLocalHelper(HelperRequest request, string user, string? sid, string session,
        Func<bool> allowed, CancellationToken token)
    {
        if (request.Action is "rotation-plan" or "rotation-remove" or "rotation-cancel")
        {
            if (!Guid.TryParseExact(request.TaskId, "D", out _))
            {
                return new HelperResult { Error = Messages.NotAllowed };
            }
            bool removing = request.Action == "rotation-remove";
            bool reserved = removing && TryReserveRecoveryReader(out _);
            try
            {
                // Rotate consumes the confirmation before checking for a busy service.
                // Keep the reservation until it has closed the exclusive ZIP handle.
                return Helper.Rotate(request, session, Platform, Database, new RotationLog(this, request.TaskId),
                    removing && !reserved ? static () => -1 : IdleGeneration, WhileIdle, allowed, token);
            }
            finally
            {
                if (reserved)
                {
                    ReleaseRecoveryReader();
                }
            }
        }
        if (request.Task is not null)
        {
            request.Task.ProfileSid ??= sid;
        }
        var result = Helper.Handle(request, "local:" + user, "local:" + user, null, null,
            change => OnTaskSaved(change, user), static _ => false, () => !_stopping.IsCancellationRequested, _stopping);
        HelperChanged(request, result);
        return result;
    }
#endif

    private BackupResult RunWithHelper(BackupEngine engine, QueuedRun entry, BackupRequest request, PauseGate pause, CancellationToken token)
    {
#if !CUSTOS_LEGACY
        if (ConfigStore.IsSnapshotTask(request.Task))
        {
            return Helper.Run(engine, request, entry, pause, token);
        }
#endif
        if (request.Task.Sources.Any(s => s.CredentialId is { } id && _config.IsSnapshotKey(id)))
        {
            // Even a manually stripped reference must not let Bash use a restricted key.
            return new BackupResult
            {
                BackupType = request.Task.BackupType, Status = RunStatuses.Error, Errors = 1, ErrorMessage = Messages.SnapshotRequired,
            };
        }
        return engine.Run(request, pause, token);
    }
}
