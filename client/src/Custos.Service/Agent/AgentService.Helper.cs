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

    internal HelperResult HandleLocalHelper(HelperRequest request, string user, string? sid)
    {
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
