using Custos.Core;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Ipc;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    // Called only by the local administrator pipe. No remote command or shared preview token can start a restore.
    public PipeMessage HandleRecovery(string user, long id, PipeMessage message, Func<bool> unlocked, CancellationToken closing)
    {
        var json = IpcJsonContext.Default;
        try
        {
            CheckAccess();
            if (message.Method == PipeProtocol.Methods.RecoveryExport)
            {
                var ids = message.GetData(json.RecoveryExportRequest);
                if (!Valid(ids.TaskId) || !Valid(ids.RunId) || !Valid(ids.DestinationId))
                {
                    throw Invalid();
                }
                // Never reconstruct evidence from a destination, even when the history has expired.
                var bundle = TryDatabase(db => db.GetRecoveryBundle(ids.TaskId, ids.RunId, ids.DestinationId))
                    ?? throw new AgentRequestException(PipeProtocol.Errors.NotFound, Messages.RecoveryReceiptMissing);
                var result = new RecoveryExportResult(RecoveryFile.Write(bundle));
                CheckAccess();
                return PipeMessage.Success(id, result, json.RecoveryExportResult);
            }

            var input = message.GetData(json.RecoveryRequest);
            var request = input.Restore;
            bool start = message.Method == PipeProtocol.Methods.RecoveryStart;
            if ((!start && message.Method != PipeProtocol.Methods.RecoveryPreview)
                || request is null || request.ManifestSha256 is not null || !Valid(request.SetRunId)
                || string.IsNullOrWhiteSpace(request.Location) || !Enum.IsDefined(request.Existing)
                || !UniqueSource(request) || start && input.Receipt is null)
            {
                throw Invalid();
            }
            var receipt = input.Receipt is null ? null : RecoveryFile.Read(input.Receipt);
            if (receipt is not null)
            {
                var last = receipt.Sets[^1];
                if (last.RunId != request.SetRunId || request.TaskId is not null
                    && (last.TaskId != request.TaskId || last.DestinationId != request.DestinationId))
                {
                    throw Invalid();
                }
                if (request.Existing != RestoreExisting.Skip || request.DumpsFolder is not null
                    || request.TargetFolder is not { } target || !Path.IsPathFullyQualified(target)
                    || BackupEngine.IsNetworkPath(target) || target.StartsWith(@"\\", StringComparison.Ordinal)
#if CUSTOS_LINUX
                    || !PrivateRestoreTarget(Path.TrimEndingDirectorySeparator(target))
#endif
                    )
                {
                    throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RecoveryTarget);
                }
            }

            // Reserve the reader, without holding the scheduler or the restore lock during network I/O.
            lock (_restoreLock)
            {
                if (_readingRecovery || _restore is { Running: true } || _sevenZipUpdating)
                {
                    throw new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.RecoveryPreviewBusy);
                }
                _readingRecovery = true;
            }
            try
            {
                CheckAccess();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closing, _stopping);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                if (start)
                {
                    var job = StartRestore(request, user, null, receipt, unlocked, timeout.Token);
                    return PipeMessage.Success(id, job, json.RestoreStartResult);
                }
                var plan = PreviewRecovery(request, receipt, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                CheckAccess();
                return PipeMessage.Success(id, plan, json.RecoveryPreviewResult);
            }
            finally
            {
                lock (_restoreLock)
                {
                    _readingRecovery = false;
                }
            }
        }
        catch (InvalidDataException ex) when (ex.Message == Messages.RecoveryTarget)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RecoveryTarget);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or BackupException
            or ArchiveException or ArgumentException or NotSupportedException or OverflowException or System.Text.Json.JsonException
            || ex is OperationCanceledException && !closing.IsCancellationRequested)
        {
            throw Invalid();
        }

        void CheckAccess()
        {
            closing.ThrowIfCancellationRequested();
            if (!unlocked())
            {
                throw new AgentRequestException(PipeProtocol.Errors.PasswordRequired, Messages.PasswordRequired);
            }
        }

        static AgentRequestException Invalid() => new(PipeProtocol.Errors.Invalid, Messages.RecoveryUnverified);

        static bool Valid(string? id) => id is { Length: <= 64 } && !string.IsNullOrWhiteSpace(id);

        static bool UniqueSource(RestoreStartRequest source) => source.TaskId is not null
            ? Valid(source.TaskId) && Valid(source.DestinationId) && source.Folder is null && source.Destination is null
            : source.DestinationId is null && (source.Destination is not null
                ? source.Folder is null
                : source.Folder is { } folder && Path.IsPathFullyQualified(folder));
    }

    private RecoveryPreviewResult PreviewRecovery(RestoreStartRequest request, RecoveryBundle? receipt, CancellationToken token)
    {
        var (place, set) = SelectRestoreSet(request, false, store => PrepareRecoveryStore(store, token), strict: true);
        using (place)
        {
            var restore = new RestoreRequest
            {
                Sets = place.Sets,
                Set = set,
                Receipt = receipt,
                ConfinedSource = receipt is not null,
                TargetFolder = request.TargetFolder,
                DumpsFolder = request.DumpsFolder,
                Existing = request.Existing,
                Access = place.Access,
            };
            var plan = new RestoreEngine(new RecoveryLog()).Preview(restore, token);
            return new RecoveryPreviewResult(RecoveryGuide.Build(plan));
        }

    }

    private static void PrepareRecoveryStore(DestinationStore store, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        store.Cancellation = token;
#if CUSTOS_LINUX
        ConfineMonitorRestoreStore(store);
#endif
    }

    private sealed class RecoveryLog : IRunLog
    {
        public void Write(RunLogLevel level, string message) { }
    }
}
