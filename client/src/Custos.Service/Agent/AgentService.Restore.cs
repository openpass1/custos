using System.Runtime.Versioning;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service.Platform;
using Microsoft.Extensions.Logging;

namespace Custos.Service.Agent;

/// <summary>Restore (section 6.11) and the 7z.dll of the service (section 6.5).</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class AgentService
{
    private readonly Lock _restoreLock = new();
    private RestoreJob? _restore;
    // Reserve the reader before selecting a set or opening a ZIP for removal. Never
    // hold the restore lock while scanning a destination or checking archive data.
    private bool _readingRecovery;

    private bool TryReserveRecoveryReader(out bool updating)
    {
        lock (_restoreLock)
        {
            updating = _sevenZipUpdating;
            if (_readingRecovery || _restore is { Running: true } || updating)
            {
                return false;
            }
            _readingRecovery = true;
            return true;
        }
    }

    private void ReleaseRecoveryReader()
    {
        lock (_restoreLock)
        {
            _readingRecovery = false;
        }
    }

    /// <summary>Loads 7z.dll at start, so that its version is in the log and a missing or broken one is known before a
    /// task needs it. Without it only the tasks with 7z fail.</summary>
    private void LoadSevenZip()
    {
        if (Platform.Archives is not ArchiveProvider provider)
        {
            return;
        }

        try
        {
            string version = provider.LoadSevenZip();
            _sevenZipProblem = null;
            ServiceLog.SevenZipLoaded(logger, version, provider.SevenZipPath);
        }
        catch (ArchiveException ex)
        {
            _sevenZipProblem = ex.Message;
            ServiceLog.SevenZipUnavailable(logger, ex.Message);
        }
    }

    public RestoreListResult ListRestoreSets(RestoreListRequest request) => ListRestoreSets(request, null);

    private RestoreListResult ListRestoreSets(RestoreListRequest request, Action<DestinationStore>? prepareStore, bool applicationOnly = false)
    {
        var result = new RestoreListResult();
        foreach (var place in Places(request, result.Problems, prepareStore: prepareStore, applicationOnly: applicationOnly))
        {
            using (place)
            {
                foreach (var set in place.Sets)
                {
                    result.Sets.Add(new RestoreSetInfo
                    {
                        Location = place.Location(set),
                        Where = place.Label,
                        DestinationId = place.DestinationId,
                        Header = set.Header,
                        Storage = set.Storage == SetStorage.Folder ? "folder" : set.Format ?? ArchiveFormats.SevenZip,
                        Bytes = set.Bytes,
                        Parts = Math.Max(1, set.Parts.Count),
                    });
                }
            }
        }

        result.Sets.Sort((a, b) => b.Header.StartedAt.CompareTo(a.Header.StartedAt));
        return result;
    }

    public RestoreStartResult StartRestore(RestoreStartRequest request, string user) =>
        request.ManifestSha256 is null ? StartRestore(request, user, null)
            : throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RestoreReceiptMismatch);

#if CUSTOS_LINUX
    public RestoreListResult ListApplicationSets(RestoreListRequest request) =>
        ListRestoreSets(request, null, applicationOnly: true);

    public RestoreStartResult StartApplicationRestore(RestoreStartRequest request, string user)
    {
        if (request.ManifestSha256 is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit)
            || request.DestinationId is not null || string.IsNullOrWhiteSpace(request.SetRunId)
            || request.DumpsFolder is not null || request.Existing != RestoreExisting.Skip)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RestoreReceiptMismatch);
        }

        if (request.TargetFolder is not { } target || !Path.IsPathFullyQualified(target) || !PrivateRestoreTarget(target))
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RestoreReceiptTarget);
        }
        return StartRestore(request, user, null);
    }

    private static bool PrivateRestoreTarget(string target)
    {
        try
        {
            using var directory = MonitorRestoreFiles.OpenDirectory(target, requireProtected: true);
            return Native.Stat(directory) is { Mode: 0x41c0 } stat && stat.Uid == Native.geteuid();
        }
        catch (IOException)
        {
            return false;
        }
    }
#endif

    private (Place Found, StoredSet Set) SelectRestoreSet(RestoreStartRequest request, bool managed,
        Action<DestinationStore>? prepareStore, bool strict)
    {
        foreach (string? folder in (string?[])[request.TargetFolder, request.DumpsFolder])
        {
            if (folder is not null && !Path.IsPathFullyQualified(folder))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.Format(Messages.PathNotAbsolute, folder));
            }
        }

        var problems = new List<string>();
        Place? found = null;
        StoredSet? set = null;
        bool ambiguous = false;
        bool applicationOnly = request.ManifestSha256 is not null;
        foreach (var place in Places(request, problems, request.Where, request.DestinationId, prepareStore, applicationOnly))
        {
            bool byRun = managed || applicationOnly || strict;
            var matches = place.Sets.Where(s => (byRun || string.Equals(place.Location(s), request.Location, PathNames.Comparison))
                && (request.SetRunId is null || string.Equals(s.Header.RunId, request.SetRunId, StringComparison.OrdinalIgnoreCase)));
            var match = found is null || byRun ? matches.FirstOrDefault() : null;
            ambiguous |= byRun && match is not null && (found is not null || matches.Skip(1).Any()
                || (applicationOnly || strict) && !string.Equals(place.Location(match), request.Location, PathNames.Comparison));
            if (found is null && match is not null)
            {
                found = place;
                set = match;
            }
            else
            {
                place.Dispose();
            }
        }

        if (strict && (ambiguous || found is null || set is null || set.Header.Application is not null
            || RestoreEngine.IsRemote(set.Header) || request.TaskId is not null
                && (!string.Equals(request.TaskId, set.Header.TaskId, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(request.DestinationId, found.DestinationId, StringComparison.OrdinalIgnoreCase))))
        {
            found?.Dispose();
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RecoveryUnverified);
        }
        if (ambiguous || found is null || set is null)
        {
            found?.Dispose();
            throw new AgentRequestException(PipeProtocol.Errors.NotFound, problems.FirstOrDefault()
                ?? Messages.Format(Messages.RestoreSetGone, request.SetRunId ?? request.Location));
        }

        // The same run at the same path can have a different manifest by the time the user confirms.
        if (request.ExpectedIncomplete is { } expected && expected != SetCatalog.IsIncomplete(set.Header))
        {
            found.Dispose();
            throw new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.Format(Messages.ManifestChanged, set.Location));
        }

        return (found, set);
    }

    private RestoreStartResult StartRestore(RestoreStartRequest request, string user, ManagedRestore? managed,
        RecoveryBundle? receipt = null, Func<bool>? unlocked = null, CancellationToken preparation = default)
    {
        // A receipt restore already owns the reservation in HandleRecovery. Other
        // starts need it from SelectRestoreSet until the running job is registered.
        if (receipt is null && !TryReserveRecoveryReader(out bool updating))
        {
            throw updating
                ? new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.SevenZipBusyUpdate)
                : new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RestoreAlreadyRunning);
        }
        try
        {
            return StartReservedRestore(request, user, managed, receipt, unlocked, preparation);
        }
        finally
        {
            if (receipt is null)
            {
                ReleaseRecoveryReader();
            }
        }
    }

    private RestoreStartResult StartReservedRestore(RestoreStartRequest request, string user, ManagedRestore? managed,
        RecoveryBundle? receipt, Func<bool>? unlocked, CancellationToken preparation)
    {
        bool applicationOnly = request.ManifestSha256 is not null;
        Action<DestinationStore>? prepare = managed?.PrepareStore;
        if (receipt is not null)
        {
            prepare = store => PrepareRecoveryStore(store, preparation);
        }
        var (found, set) = SelectRestoreSet(request, managed is not null, prepare, receipt is not null);
        if (receipt is not null && !string.Equals(set.Header.TaskId, receipt.Sets[^1].TaskId, StringComparison.OrdinalIgnoreCase))
        {
            found.Dispose();
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RecoveryUnverified);
        }

        var started = DateTimeOffset.UtcNow;
        string jobId = managed?.JobId ?? Guid.NewGuid().ToString("N");
        string runId = "restore-" + jobId;
        RunLogFile file;
        RestoreJob job;
        lock (_restoreLock)
        {
            if (_restore is { Running: true } || _sevenZipUpdating || !_readingRecovery)
            {
                found.Dispose();
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, _sevenZipUpdating ? Messages.SevenZipBusyUpdate : Messages.RestoreAlreadyRunning);
            }

            try
            {
                preparation.ThrowIfCancellationRequested();
                if (unlocked is not null && !unlocked())
                {
                    throw new AgentRequestException(PipeProtocol.Errors.PasswordRequired, Messages.PasswordRequired);
                }
                managed?.Reserve();
                if (receipt is not null)
                {
                    found.Access.Store.Cancellation = default;
                }
                string logDirectory = managed?.LogDirectory ?? RunLogFolder(applicationOnly || receipt is not null);
#if !CUSTOS_LINUX && !CUSTOS_MAC && !CUSTOS_LEGACY
                if (receipt is not null)
                {
                    DataFolders.ProtectRestoreLog(logDirectory, started);
                }
#endif
                file = RunLogFile.Create(logDirectory, Messages.RestoreLogName, jobId, started);
            }
            catch
            {
                found.Dispose();
                throw;
            }

            job = new RestoreJob(jobId, set.Header.SetName, request.TargetFolder ?? Messages.RestoreToOriginal, started, file.Path);
            _restore?.Dispose();
            _restore = job;
        }

        IRunLog log = file;
        if (managed is null && !applicationOnly && receipt is null)
        {
            ServiceLog.RestoreStarted(logger, set.Header.SetName, job.Target, user);
            log = new RunLog(this, file, set.Header.TaskId, _config.GetTaskName(set.Header.TaskId), runId);
        }

        var restoreRequest = new RestoreRequest
        {
            Sets = found.Sets,
            Set = set,
            ManifestSha256 = request.ManifestSha256,
            Receipt = receipt,
            TargetFolder = request.TargetFolder,
            DumpsFolder = request.DumpsFolder,
            Existing = request.Existing,
            ConfinedSource = managed is not null || receipt is not null,
            Access = found.Access,
        };
        var thread = new Thread(() => RunRestore(job, found, file, log, restoreRequest, managed?.Completed)) { Name = "CUSTOS restore", IsBackground = true };
        thread.Start();
        return new RestoreStartResult { JobId = job.Id, LogFile = file.Path };
    }

    public RestoreStatusResult GetRestoreStatus()
    {
        lock (_restoreLock)
        {
            return _restore?.Describe() ?? new RestoreStatusResult();
        }
    }

    public OkResult StopRestore(RestoreStopRequest request, string user)
    {
        lock (_restoreLock)
        {
            if (_restore is not { Running: true } job || (request.JobId is not null && request.JobId != job.Id))
            {
                return new OkResult { Ok = false, Message = Messages.RestoreNotRunning };
            }

            job.Cancel();
        }

        Log(Core.Ipc.LogLineLevels.Warning, Messages.Format(Messages.RestoreStopRequested, user));
        return OkResult.Instance;
    }

    private void RunRestore(RestoreJob job, Place place, RunLogFile file, IRunLog log, RestoreRequest request, Action<RestoreStatusResult>? completed)
    {
        RestoreResult result;
        try
        {
            var engine = new RestoreEngine(log, progress => job.Progress = progress);
            result = engine.Run(request, job.Cancellation);
        }
        catch (OperationCanceledException)
        {
            result = new RestoreResult { Status = RunStatuses.Aborted, ErrorMessage = Messages.RestoreAborted };
            log.Write(RunLogLevel.Warning, Messages.RestoreAborted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArchiveException or BackupException)
        {
            result = new RestoreResult { Status = RunStatuses.Error, ErrorMessage = ex.Message };
            log.Write(RunLogLevel.Error, ex.Message);
        }
#pragma warning disable CA1031 // A failing restore must not take the service down; it is reported.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            result = new RestoreResult { Status = RunStatuses.Error, ErrorMessage = Messages.Format(Messages.InternalError, ex.Message) };
            log.Write(RunLogLevel.Error, result.ErrorMessage);
            if (completed is null && request.ManifestSha256 is null && request.Receipt is null)
            {
                ServiceLog.RunCrashed(logger, ex, Messages.RestoreLogName);
            }
        }
        finally
        {
            place.Dispose();
            file.Dispose();
        }

        // Preserve the selected set's warning even if restore stopped before the engine returned a result.
        result.SourceIncomplete |= SetCatalog.IsIncomplete(request.Set.Header);
        lock (_restoreLock)
        {
            job.Finish(result);
            completed?.Invoke(job.Describe());
        }

        if (completed is null && request.ManifestSha256 is null && request.Receipt is null)
        {
            ServiceLog.RestoreFinished(logger, job.SetName, result.Status, result.FilesRestored, result.FilesFailed);
        }
    }

    private sealed record ManagedRestore(string JobId, string LogDirectory, Action<DestinationStore> PrepareStore, Action Reserve,
        Action<RestoreStatusResult> Completed);

    /// <summary>The places a restore looks in: every destination of the task, or the folder; with their sets.</summary>
    /// <param name="only">The place a set was found in (<see cref="RestoreSetInfo.Where"/>): the others are not opened.</param>
    /// <param name="destinationId">The id of the task destination if one was selected.</param>
    /// <param name="prepareStore">Applies source restrictions before any backup sets are read.</param>
    /// <param name="applicationOnly">Read only local application folders, including during the initial CLI scan.</param>
    private List<Place> Places(RestoreSource request, List<string> problems, string? only = null, string? destinationId = null,
        Action<DestinationStore>? prepareStore = null, bool applicationOnly = false)
    {
        var places = new List<Place>();
#if CUSTOS_LINUX
        if (applicationOnly)
        {
            if (request.Folder is not { } root || !Path.IsPathFullyQualified(root) || BackupEngine.IsNetworkPath(root)
                || request.TaskId is not null || request.Destination is not null || request.CredentialId is not null || request.Password is not null)
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RestoreReceiptMismatch);
            }
            if (request is RestoreStartRequest { TargetFolder: { } target }
                && SnapshotPlan.Inside(Path.GetFullPath(target), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.RestoreReceiptTarget);
            }
            if (OpenPlace(root, () => new LocalStore(root), null, null, problems, prepareStore: ConfineMonitorRestoreStore,
                foldersOnly: true) is { } local)
            {
                places.Add(local);
            }
            return places;
        }
#endif
        if (request.TaskId is { } taskId)
        {
            var task = _config.GetTask(taskId) ?? throw NotFound();
            string? password = request.Password;
            if (password is null && task.Archive.Encrypt && task.Archive.PasswordCredentialId is { } credentialId)
            {
                try
                {
                    password = Platform.GetArchivePassword(credentialId);
                }
                catch (BackupException ex)
                {
                    problems.Add(ex.Message);
                }
            }

            var variables = PathVariables.For(Platform, task, DateTime.Now);
            foreach (var destination in task.Clone().Destinations)
            {
                if (destinationId is not null && !string.Equals(destination.Id, destinationId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Variables in the path are filled in as for a run now; a date in the path finds this month's sets.
                destination.Path = variables.Expand(destination.Path, out string? problem);
                if (problem is not null)
                {
                    problems.Add(problem);
                    continue;
                }

                string label = DestinationStores.Label(destination);
                if (only is not null && !string.Equals(label, only, StringComparison.Ordinal))
                {
                    continue;
                }

                if (OpenPlace(label, () => Platform.OpenStore(destination), password, taskId, problems, destination.Id, prepareStore) is { } place)
                {
                    places.Add(place);
                }
            }
        }
        else if (request.Destination is { } destination)
        {
            // A destination on a server or in a cloud drive, typed for this restore (another computer: the same
            // account, the folder of the sets).
            if (!DestinationKinds.IsSupported(destination.Kind) || DestinationKinds.IsFileSystem(destination.Kind))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.Format(Messages.DestinationKindNotSupported, destination.Kind));
            }

            if (DestinationStores.Problem(destination) is { } lacking)
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, lacking);
            }

            string label = DestinationStores.Label(destination);
            if ((only is null || string.Equals(label, only, StringComparison.Ordinal))
                && OpenPlace(label, () => Platform.OpenStore(destination), request.Password, null, problems, prepareStore: prepareStore) is { } place)
            {
                places.Add(place);
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.Folder) && Path.IsPathFullyQualified(request.Folder))
        {
            var folder = new TaskDestination
            {
                Kind = request.CredentialId is not null || (OperatingSystem.IsLinux() && BackupEngine.IsNetworkPath(request.Folder))
                    ? DestinationKinds.Unc : DestinationKinds.Local,
                Path = request.Folder,
                CredentialId = request.CredentialId,
            };
            if (OpenPlace(request.Folder, () => Platform.OpenStore(folder), request.Password, null, problems, prepareStore: prepareStore) is { } place)
            {
                places.Add(place);
            }
        }
        else
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.Format(Messages.PathNotAbsolute, request.Folder));
        }

        return places;
    }

    private Place? OpenPlace(string label, Func<DestinationStore> open, string? password, string? taskId, List<string> problems, string? destinationId = null,
        Action<DestinationStore>? prepareStore = null, bool foldersOnly = false)
    {
        DestinationStore? store = null;
        try
        {
            store = open();
            prepareStore?.Invoke(store);
            if (store.HasFolders && !store.FolderExists(store.Root))
            {
                throw new DirectoryNotFoundException(Messages.Format(Messages.RestoreFolderMissing, store.Root));
            }

            var access = new ArchiveAccess(Platform.Archives, password, store);
            var sets = SetCatalog.Scan(store, store.Root, taskId, foldersOnly ? null : access,
                (path, reason) => problems.Add(Messages.Format(Messages.ArchiveSkipped, path, reason)), mirror: true);
            if (foldersOnly)
            {
                sets.RemoveAll(set => !ApplicationPolicy.IsLogical(set.Header.Application));
            }
            var place = new Place(label, store, access, sets, destinationId);
            store = null;
            return place;
        }
        catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            problems.Add(Messages.Format(Messages.DestinationUnavailable, label, ex.Message));
            return null;
        }
        finally
        {
            store?.Dispose();
        }
    }

    /// <summary>A destination opened for a restore: its logon or connection stays open until the restore is done.</summary>
    private sealed class Place(string label, DestinationStore store, ArchiveAccess access, List<StoredSet> sets, string? destinationId) : IDisposable
    {
        public string Label { get; } = label;
        public string Location(StoredSet set) => Access.Store is LocalStore local ? local.RestoreLocation(set.Location) : set.Location;
        public string? DestinationId { get; } = destinationId;

        public ArchiveAccess Access { get; } = access;

        public List<StoredSet> Sets { get; } = sets;

        public void Dispose() => store.Dispose();
    }

    /// <summary>The restore in progress, or the last one.</summary>
    private sealed class RestoreJob(string id, string setName, string target, DateTimeOffset startedAt, string logFile) : IDisposable
    {
        private readonly CancellationTokenSource _cancel = new();

        public string Id { get; } = id;
        public string SetName { get; } = setName;

        public string Target { get; } = target;

        public bool Running { get; private set; } = true;

        public CancellationToken Cancellation => _cancel.Token;

        public RestoreProgress? Progress { get; set; }

        private RestoreResult? Result { get; set; }

        private DateTimeOffset? FinishedAt { get; set; }

        public void Cancel() => _cancel.Cancel();

        /// <summary>Called when the next restore replaces this finished one.</summary>
        public void Dispose() => _cancel.Dispose();

        public void Finish(RestoreResult result)
        {
            Result = result;
            FinishedAt = DateTimeOffset.UtcNow;
            Running = false;
        }

        public RestoreStatusResult Describe() => new()
        {
            Running = Running,
            JobId = Id,
            SetName = SetName,
            Target = Target,
            StartedAt = startedAt,
            FinishedAt = FinishedAt,
            Progress = Progress,
            Result = Result,
            LogFile = logFile,
        };
    }
}
