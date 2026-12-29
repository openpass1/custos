using System.Diagnostics;
using System.Threading.Channels;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Text;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private static readonly TimeSpan SourceVolumeUpdateInterval = TimeSpan.FromSeconds(1);
    private readonly Dictionary<string, SourceVolumeWork> _sourceVolumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<bool> _sourceVolumeWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    // Both fields are protected by _lock. A save, a delete or a backup can supersede an active walk.
    private SourceVolumeWork? _sourceVolumeCurrent;
    private CancellationTokenSource? _sourceVolumeCancel;

    private bool SourceVolumesEnabled => _platform?.SupportsSourceVolume == true;

    private sealed class SourceVolumeWork(TaskDefinition task, SourceVolumeInfo info, bool manual = false, bool probe = true)
    {
        public TaskDefinition Task { get; } = task;
        public bool Manual { get; } = manual;
        public MonitorCommand? PanelCommand { get; init; }
        public Dictionary<string, string>? TemplateUsbRoots { get; set; }
        public bool IncludePreview { get; init; }
        public TaskPreviewResult? Preview { get; set; }
        public bool Cancelled { get; set; }
        public long SelectedFiles { get; set; }
        public long? SelectedBytes { get; set; }
        public bool Probe { get; } = probe;
        public SourceVolumeInfo Info { get; set; } = info;
    }

    private static bool CanMeasureSourceVolume(TaskDefinition task) =>
        task.Sources.Count > 0 && task.Sources.All(s => s.Kind is SourceKinds.Folder or SourceKinds.File or SourceKinds.Unc);

    public OkResult QueueTaskTest(string taskId, bool includePreview) => QueueTaskTest(taskId, null, null, includePreview);

    private OkResult QueueTaskTest(string taskId, int? revision, MonitorCommand? command, bool includePreview = false)
    {
        if (!SourceVolumesEnabled)
        {
            throw new AgentRequestException(PipeProtocol.Errors.UnknownMethod, Messages.PathCheckUnsupported);
        }

        lock (_lock)
        {
            var task = _config.GetTask(taskId) ?? throw NotFound();
            if (command is not null && (task.Revision != revision || task.Application is not null
                || task.Sources.Exists(s => s.Kind == SourceKinds.Ssh)))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Forbidden, Messages.NotAllowed);
            }
            if (ConfigStore.IsWorkspaceDatabaseTask(task))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.WorkspaceDbProtected);
            }
            if (ConfigStore.IsSnapshotTask(task))
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.HelperCheckConnection);
            }
            includePreview = includePreview && command is null && task.Application is null;
            if (_sourceVolumes.TryGetValue(taskId, out var previous) && previous.Task.Revision == task.Revision && previous.Manual &&
                (previous.Info.Queued || previous.Info.Checking))
            {
                if (command is not null && command.Id != previous.PanelCommand?.Id)
                {
                    throw new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.NotAllowed);
                }
                if (includePreview && !previous.IncludePreview)
                {
                    throw new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.SelectionBusy);
                }
                return new OkResult { Ok = true };
            }

            _sourceVolumes[taskId] = new SourceVolumeWork(task, new SourceVolumeInfo(previous?.Info.Bytes, Queued: true), manual: true)
            {
                PanelCommand = command,
                IncludePreview = includePreview,
            };
            if (_sourceVolumeCurrent is { } current && SameId(current.Task.Id, taskId))
            {
                _sourceVolumeCancel?.Cancel();
            }
        }

        WakeSourceVolumes();
        PublishSnapshot();
        return new OkResult { Ok = true };
    }

    private void SourceVolumeTaskChanged(TaskDefinition? saved, string? deletedTaskId, bool probe = true, bool credentialsChanged = false)
    {
        // A Helper 2.0 or database grant is checked by the executor. A background probe has no such grant
        // and must not open the target, even on startup or after a credential change.
        if (!SourceVolumesEnabled || (saved is null && deletedTaskId is null) ||
            saved is not null && (ConfigStore.IsSnapshotTask(saved) || ConfigStore.IsWorkspaceDatabaseTask(saved)))
        {
            return;
        }

        lock (_lock)
        {
            if (deletedTaskId is not null)
            {
                _sourceVolumes.Remove(deletedTaskId);
                TaskPathCheck.DeleteReport(deletedTaskId);
            }
            else if (saved is not null && _config.GetTask(saved.Id)?.Revision == saved.Revision)
            {
                if (!credentialsChanged && _sourceVolumes.TryGetValue(saved.Id, out var previous) && previous.Task.Revision == saved.Revision)
                {
                    return;
                }

                _sourceVolumes[saved.Id] = new SourceVolumeWork(saved, new SourceVolumeInfo(null, Queued: true), probe: probe);
            }
            else
            {
                return;
            }

            if (_sourceVolumeCurrent is { } current && SameId(current.Task.Id, deletedTaskId ?? saved!.Id))
            {
                _sourceVolumeCancel?.Cancel();
            }
        }

        WakeSourceVolumes();
    }

    // Called only for a newly committed, checked draft, immediately before OnTaskSaved.
    // Neither expose the administrator's preview nor queue the same scan again on save.
    internal void SkipInitialSourceCheck(TaskDefinition saved)
    {
        lock (_lock)
        {
            if (SourceVolumesEnabled && _config.GetTask(saved.Id)?.Revision == saved.Revision)
            {
                _sourceVolumes.TryAdd(saved.Id, new SourceVolumeWork(saved, new SourceVolumeInfo(null)));
            }
        }
    }

    private void RecheckCredentials(IEnumerable<string> changed)
    {
        if (!SourceVolumesEnabled)
        {
            return;
        }

        var ids = changed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0)
        {
            return;
        }

        foreach (string id in ids)
        {
            LocalStore.ForgetPathProfiles(id);
        }

        foreach (var task in _config.GetTasks().Where(task =>
            task.Sources.Any(s => s.CredentialId is { } id && ids.Contains(id)) ||
            task.Destinations.Any(d => d.CredentialId is { } id && ids.Contains(id)) ||
            task.DbServers.Any(db => db.CredentialId is { } id && ids.Contains(id))))
        {
            SourceVolumeTaskChanged(task, null, credentialsChanged: true);
        }
    }

    private SourceVolumeInfo? DescribeSourceVolume(TaskDefinition task, RunRecord? lastRun, RunRecord? lastSuccess)
    {
        if (!SourceVolumesEnabled)
        {
            return null;
        }

        SourceVolumeInfo? volume = null;
        lock (_lock)
        {
            if (_sourceVolumes.TryGetValue(task.Id, out var work) && work.Task.Revision == task.Revision)
            {
                volume = work.Info;
            }
        }

        if (CanMeasureSourceVolume(task))
        {
            // A snapshot can see a save before its scan is queued. Run history has no revision proving it used these filters.
            return volume ?? new SourceVolumeInfo(null, Queued: true);
        }

        if (volume?.Bytes is not null)
        {
            return volume;
        }

        long? history = VolumeFromHistory(task, lastRun) ?? VolumeFromHistory(task, lastSuccess);
        return volume is not null ? volume with { Bytes = history } : history is { } bytes ? new SourceVolumeInfo(bytes) : null;
    }

    private static long? VolumeFromHistory(TaskDefinition task, RunRecord? run)
    {
        if (run is null || run.StartedAt < task.UpdatedAt)
        {
            return null;
        }

        // Earlier clients counted database dumps in SourceBytes. Only use that counter on file-only tasks.
        return run.SourceVolumeBytes ?? (task.DbServers.Count == 0 && run.Status == RunStatuses.Success ? run.SourceBytes : null);
    }

    private void WakeSourceVolumes()
    {
        if (SourceVolumesEnabled)
        {
            _sourceVolumeWake.Writer.TryWrite(true);
        }
    }

    private void RecordSourceVolume(TaskDefinition task, long? bytes)
    {
        if (!SourceVolumesEnabled || bytes is null || ConfigStore.IsSnapshotTask(task) || ConfigStore.IsWorkspaceDatabaseTask(task))
        {
            return;
        }

        lock (_lock)
        {
            if (_config.GetTask(task.Id)?.Revision == task.Revision)
            {
                if (_sourceVolumes.TryGetValue(task.Id, out var work) && work.Task.Revision == task.Revision)
                {
                    work.Info = work.Info with { Bytes = bytes };
                }
                else
                {
                    _sourceVolumes[task.Id] = new SourceVolumeWork(task, new SourceVolumeInfo(bytes, Queued: true));
                }
            }
        }
    }

    private async Task MeasureSourceVolumesAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _sourceVolumeWake.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                _sourceVolumeWake.Reader.TryRead(out _);
                while (!stoppingToken.IsCancellationRequested)
                {
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    SourceVolumeWork? work;
                    lock (_lock)
                    {
                        work = _current is null
                            ? _sourceVolumes.Values.FirstOrDefault(job => job.Info.Queued && job.Manual)
                                ?? _sourceVolumes.Values.FirstOrDefault(job => job.Info.Queued)
                            : null;
                        if (work is null)
                        {
                            break;
                        }

                        _sourceVolumeCurrent = work;
                        _sourceVolumeCancel = cancel;
                        work.Info = new SourceVolumeInfo(null, Checking: true);
                    }

                    if (work.PanelCommand is { } command)
                    {
                        if (_link?.CanStartTaskTest(command) != true || _config.GetTask(work.Task.Id)?.Revision != work.Task.Revision)
                        {
                            lock (_lock)
                            {
                                work.Info = new SourceVolumeInfo(null);
                                work.Cancelled = true;
                                _sourceVolumeCancel = null;
                                _sourceVolumeCurrent = null;
                            }
                            _link?.TaskTestChanged();
                            PublishSnapshot();
                            continue;
                        }
                        work.SelectedFiles = 0;
                        _link.TaskTestChanged();
                    }
                    using var check = new TaskPathCheck(work.Task, work.IncludePreview);
                    long? total = null;
                    try
                    {
                        PublishSnapshot();
                        var measurement = Task.Run(() => MeasureSourceVolume(work, check, cancel.Token));
                        long? published = null;
                        while (await Task.WhenAny(measurement, Task.Delay(SourceVolumeUpdateInterval, stoppingToken)).ConfigureAwait(false) != measurement
                            && !stoppingToken.IsCancellationRequested)
                        {
                            long? measured;
                            lock (_lock)
                            {
                                measured = ReferenceEquals(_sourceVolumes.GetValueOrDefault(work.Task.Id), work) ? work.Info.Bytes : null;
                            }

                            if (measured is { } bytes && bytes != published)
                            {
                                PublishSnapshot();
                                published = bytes;
                            }
                        }

                        total = await measurement.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                    {
                    }
#pragma warning disable CA1031 // An optional estimate must not stop subsequent scans or the service.
                    catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
                    {
                        check.Unavailable(work.Task.Name, ex.Message);
                        ServiceLog.SourceVolumeFailed(logger, ex, work.Task.Id);
                    }
                    finally
                    {
                        lock (_lock)
                        {
                            _sourceVolumeCurrent = null;
                            _sourceVolumeCancel = null;
                            if (_sourceVolumes.TryGetValue(work.Task.Id, out var latest) && ReferenceEquals(latest, work))
                            {
                                work.SelectedBytes = total;
                                work.Info = cancel.IsCancellationRequested
                                    ? new SourceVolumeInfo(null, Queued: true)
                                    : new SourceVolumeInfo(total) { PathCheck = check.Finish((level, line) => Log(level, line, work.Task.Id), work.Manual) };
                                work.Preview = work.Info.PathCheck is null ? null : check.CompletePreview(total);
                            }
                        }
                    }

                    if (!stoppingToken.IsCancellationRequested)
                    {
                        if (work.PanelCommand is not null)
                        {
                            _link?.TaskTestChanged();
                        }
                        PublishSnapshot();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private long? MeasureSourceVolume(SourceVolumeWork work, TaskPathCheck check, CancellationToken cancellationToken)
    {
        var task = work.Task;
        var now = DateTime.Now;
        var variables = PathVariables.For(Platform, task, now);
        var filter = new FileFilter(task.Filters);
        var excluded = CustosEdition.IsLinux ? LocalDestinationRoots(task, variables) : [];
        var usedTargets = new HashSet<string>(task.Archive.Format == ArchiveFormats.None && FilePathMap.IsUnix
            ? PathNames.Comparer : StringComparer.OrdinalIgnoreCase);
        if (task.DbServers.Count > 0)
        {
            usedTargets.Add(Custos.Core.Databases.DbTools.SetFolder);
        }

        PreparePathCheck(work, check, variables, now, cancellationToken);

        long total = 0;
        long fileBytes = 0;
        bool complete = task.Sources.Count > 0;
        var update = Stopwatch.StartNew();
        foreach (var source in task.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = variables.Expand(source.Path, out string? problem);
            if (work.IncludePreview)
            {
                check.PreviewLine(Messages.Format(Messages.SelectionSource, path));
            }
            if (source.Kind is not (SourceKinds.File or SourceKinds.Folder or SourceKinds.Unc))
            {
                check.Unavailable(source.Host ?? path, Messages.PathCheckRemoteFiles, failed: false);
                complete = false;
                continue;
            }

            if (problem is not null || (!Path.IsPathFullyQualified(path) && !BackupEngine.IsNetworkPath(path)))
            {
                SourceProblem(path, problem ?? Messages.Format(Messages.PathNotAbsolute, path));
                continue;
            }

            try
            {
                // Impersonation matches the actual run; only the metadata selected by the backup filters is read.
                long previousCount = work.SelectedFiles;
                using var session = Platform.OpenSession(BackupEngine.IsNetworkPath(path) ? source.CredentialId : null);
                bool found = session.Run(() =>
                {
                    // Measure the same live source that the backup opens, including native System32 under WOW64.
                    string readRoot = session.LocalPath(NoSnapshots.Instance.Map(path));
                    if (check.IsTemplate && source.Kind == SourceKinds.Unc)
                    {
                        CheckTemplateFolder(readRoot, mayCreate: false);
                    }
                    bool isFile = File.Exists(readRoot);
                    if (check.IsTemplate && (isFile != (source.Kind == SourceKinds.File)
                        || (File.GetAttributes(readRoot) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0))
                    {
                        throw new BackupException(Messages.SourceNotRegular);
                    }
                    string? canonical = excluded.Count == 0 ? null : Platform.CanonicalLocalPath(Path.GetFullPath(readRoot));
                    string prefix = string.Empty;
                    if (isFile || task.Layout.KeepTopDir && Directory.Exists(readRoot))
                    {
                        prefix = SourceScanner.UniqueTargetName(usedTargets,
                            isFile ? Path.GetFileName(readRoot) : SourceScanner.TopFolderName(path));
                    }

                    if (!isFile && prefix.Length > 0 && !task.Layout.DeleteEmptyDirs)
                    {
                        check.Check(path, prefix, directory: true);
                    }

                    // The engine reserves db/ in a flattened tree even when empty folders are removed.
                    bool checkDatabaseRoot = prefix.Length == 0 && task.DbServers.Count != 0;
                    void CheckDatabaseName(string relative)
                    {
                        if (checkDatabaseRoot && BackupEngine.IsInDbFolder(relative))
                        {
                            checkDatabaseRoot = false;
                            SourceProblem(path, Messages.Format(Messages.DbFolderTaken, path));
                        }
                    }

                    var expanded = new TaskSource { Path = path, Recursive = source.Recursive };
                    return SourceScanner.Measure(expanded, readRoot, filter, AddFile, SourceProblem,
                        cancellationToken, Platform.SkipFolder, check.IsTemplate ? TemplateFile : Platform.IsRegularSourceFile,
                        (read, _) => canonical is not null && excluded.Contains(Path.Combine(canonical, Path.GetRelativePath(readRoot, read))),
                        (relative, original) =>
                        {
                            CheckDatabaseName(relative);
                            check.Check(original, isFile ? prefix : Path.Combine(prefix, relative), false, fileBytes);
                            check.PreviewSelected(original, isFile);
                        },
                        task.Layout.DeleteEmptyDirs && !checkDatabaseRoot ? null : relative =>
                        {
                            CheckDatabaseName(relative);
                            if (!task.Layout.DeleteEmptyDirs)
                            {
                                check.Check(Path.Combine(path, relative), Path.Combine(prefix, relative), true);
                            }
                        },
                        work.IncludePreview ? check.PreviewExcluded : null);
                });

                if (!found)
                {
                    SourceProblem(path, Messages.Format(Messages.SourceNotFound, path));
                }
                else if (check.IsTemplate && previousCount == work.SelectedFiles)
                {
                    SourceProblem(path, Messages.Format(Messages.CopyPlanned, 0, Sizes.Format(0)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupException or ArgumentException)
            {
                SourceProblem(path, ex.Message);
            }
        }

        return complete ? total : null;

        void SourceProblem(string path, string reason)
        {
            complete = false;
            check.Unavailable(path, reason);
        }

        bool TemplateFile(string path)
        {
            // A file link can leave the chosen tree. Refuse it before the platform
            // regular-file check and SourceScanner.FileContentInfo can follow it.
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && Platform.IsRegularSourceFile(path))
            {
                return true;
            }

            SourceProblem(path, Messages.SourceNotRegular);
            return false;
        }

        void AddFile(long bytes)
        {
            fileBytes = bytes;
            work.SelectedFiles++;
            total = checked(total + bytes);
            if (check.IsTemplate || update.Elapsed < SourceVolumeUpdateInterval)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                work.Info = new SourceVolumeInfo(total, Checking: true);
            }

            update.Restart();
        }
    }

    // On Linux the backup's walk avoids a local destination placed below a source.
    private HashSet<string> LocalDestinationRoots(TaskDefinition task, PathVariables variables)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var destination in task.Destinations.Where(d => d.Kind is DestinationKinds.Local or DestinationKinds.Usb))
        {
            string path = variables.Expand(destination.Path, out string? problem);
            if (problem is not null)
            {
                continue;
            }

            try
            {
                string root = DestinationStores.ResolveRoot(Platform, new TaskDestination
                {
                    Kind = destination.Kind,
                    Path = path,
                    UsbLabel = destination.UsbLabel,
                });
                root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                roots.Add(root);
                roots.Add(Path.TrimEndingDirectorySeparator(Platform.CanonicalLocalPath(root)));
            }
            catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                // An unavailable destination does not prevent measuring the sources.
            }
        }

        return roots;
    }
}
