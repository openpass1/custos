using System.Diagnostics;
using System.Threading.Channels;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Core.Model;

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

    private sealed class SourceVolumeWork(TaskDefinition task, SourceVolumeInfo info)
    {
        public TaskDefinition Task { get; } = task;
        public SourceVolumeInfo Info { get; set; } = info;
    }

    private static bool CanMeasureSourceVolume(TaskDefinition task) =>
        task.Sources.Count > 0 && task.Sources.All(s => s.Kind is SourceKinds.Folder or SourceKinds.File or SourceKinds.Unc);

    private void SourceVolumeTaskChanged(TaskDefinition? saved, string? deletedTaskId)
    {
        if (!SourceVolumesEnabled || (saved is null && deletedTaskId is null))
        {
            return;
        }

        lock (_lock)
        {
            if (deletedTaskId is not null)
            {
                _sourceVolumes.Remove(deletedTaskId);
            }
            else if (saved is not null && _config.GetTask(saved.Id)?.Revision == saved.Revision)
            {
                if (_sourceVolumes.TryGetValue(saved.Id, out var previous) && previous.Task.Revision == saved.Revision)
                {
                    return;
                }

                if (CanMeasureSourceVolume(saved))
                {
                    _sourceVolumes[saved.Id] = new SourceVolumeWork(saved, new SourceVolumeInfo(null, Queued: true));
                }
                else
                {
                    _sourceVolumes.Remove(saved.Id);
                }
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

    private SourceVolumeInfo? DescribeSourceVolume(TaskDefinition task, RunRecord? lastRun, RunRecord? lastSuccess)
    {
        if (!SourceVolumesEnabled || task.Sources.Count == 0)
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

        if (OperatingSystem.IsWindows() && CanMeasureSourceVolume(task))
        {
            // A snapshot can see a save before its scan is queued. Run history has no revision proving it used these filters.
            return volume ?? new SourceVolumeInfo(null, Queued: true);
        }

        if (volume is not null && (!volume.Queued || volume.Bytes is not null))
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
        if (!SourceVolumesEnabled || bytes is null)
        {
            return;
        }

        lock (_lock)
        {
            if (_config.GetTask(task.Id)?.Revision == task.Revision)
            {
                _sourceVolumes[task.Id] = new SourceVolumeWork(task, new SourceVolumeInfo(bytes));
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
                        work = _current is null ? _sourceVolumes.Values.FirstOrDefault(job => job.Info.Queued) : null;
                        if (work is null)
                        {
                            break;
                        }

                        _sourceVolumeCurrent = work;
                        _sourceVolumeCancel = cancel;
                        work.Info = new SourceVolumeInfo(null, Checking: true);
                    }

                    long? total = null;
                    try
                    {
                        PublishSnapshot();
                        var measurement = Task.Run(() => MeasureSourceVolume(work, cancel.Token));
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
                                work.Info = cancel.IsCancellationRequested
                                    ? new SourceVolumeInfo(null, Queued: true)
                                    : new SourceVolumeInfo(total);
                            }
                        }
                    }

                    if (!stoppingToken.IsCancellationRequested)
                    {
                        PublishSnapshot();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private long? MeasureSourceVolume(SourceVolumeWork work, CancellationToken cancellationToken)
    {
        var task = work.Task;
        var variables = PathVariables.For(Platform, task, DateTime.Now);
        var filter = new FileFilter(task.Filters);
        var excluded = CustosEdition.IsLinux ? LocalDestinationRoots(task, variables) : [];
        long total = 0;
        var update = Stopwatch.StartNew();
        foreach (var source in task.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = variables.Expand(source.Path, out string? problem);
            if (problem is not null || !Path.IsPathFullyQualified(path))
            {
                return null;
            }

            // Use the source account and filters of the backup. Only metadata is read.
            using var session = Platform.OpenSession(BackupEngine.IsNetworkPath(path) ? source.CredentialId : null);
            var expanded = new TaskSource { Path = path, Recursive = source.Recursive };
            bool complete = true;
            bool found = session.Run(() =>
            {
                string readRoot = session.LocalPath(path);
                string? canonical = excluded.Count == 0 ? null : Platform.CanonicalLocalPath(Path.GetFullPath(readRoot));
                return SourceScanner.Measure(expanded, readRoot, filter, AddFile, (_, _) => complete = false,
                    cancellationToken, Platform.SkipFolder, Platform.IsRegularSourceFile,
                    (read, _) => canonical is not null && excluded.Contains(Path.Combine(canonical, Path.GetRelativePath(readRoot, read))));
            });
            if (!found || !complete)
            {
                return null;
            }
        }

        return total;

        void AddFile(long bytes)
        {
            total = checked(total + bytes);
            if (update.Elapsed < SourceVolumeUpdateInterval)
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
