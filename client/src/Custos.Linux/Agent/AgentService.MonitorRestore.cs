using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Service.Platform;
using Microsoft.Extensions.Logging;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private const int MonitorRestoreSetLimit = 100;
    private int _exportingRestore;

    private CommandOutcome ExecuteMonitorRestore(MonitorCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? binding = command.RestoreBinding;
        if (binding is null || !CanMonitorRestore(binding))
        {
            return MonitorRestoreError("not_allowed", rejected: true);
        }

        try
        {
            var payload = command.Payload;
            int fieldCount = command.Kind switch
            {
                CommandKinds.RestoreList => 1,
                CommandKinds.RestoreStart => 3,
                _ => 2,
            };
            if (payload.ValueKind != JsonValueKind.Object || payload.EnumerateObject().Count() != fieldCount
                || !ReadRestoreId(payload, "task_id", out Guid task))
            {
                return MonitorRestoreError("bad_request", rejected: true);
            }

            string taskId = task.ToString("D");
            if (command.Kind is CommandKinds.RestoreStatus or CommandKinds.RestoreStop)
            {
                return ReadRestoreId(payload, "job_id", out Guid id)
                    ? MonitorRestoreStatus(binding, taskId, id, command.Kind == CommandKinds.RestoreStop)
                    : MonitorRestoreError("bad_request", rejected: true);
            }

            if (_config.GetTask(taskId) is not { Application: null } taskDefinition)
            {
                return MonitorRestoreError("task_missing");
            }

            bool database = ConfigStore.IsWorkspaceDatabaseTask(taskDefinition);
            if (database && !DatabaseWorkspace.OwnsTask(taskDefinition, command.WorkspaceRevision))
            {
                return MonitorRestoreError("not_allowed", rejected: true);
            }

            void Prepare(DestinationStore store)
            {
                if (database && (store is not LocalStore || !DatabaseWorkspace.CanRestore(taskDefinition, command.WorkspaceRevision, store.Root)))
                {
                    // Report this store as unavailable. Other verified stores remain usable.
                    throw new IOException("Unapproved restore location.");
                }
                ConfineMonitorRestoreStore(store);
            }

            if (command.Kind == CommandKinds.RestoreList)
            {
                return MonitorRestoreList(taskId, Prepare, database ? taskDefinition : null);
            }

            return TryRestoreGuid(command.Id, out Guid job) && ReadRestoreId(payload, "set_run_id", out Guid set)
                && ReadRestoreId(payload, "destination_id", out Guid destination)
                ? MonitorRestoreStart(binding, taskId, taskDefinition.Revision, job, set, destination, command.ExpiresAt, command.WorkspaceRevision, Prepare, cancellationToken)
                : MonitorRestoreError("bad_request", rejected: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AgentRequestException ex)
        {
            return MonitorRestoreError(ex.Code == PipeProtocol.Errors.NotFound ? "task_missing" : "scan_failed");
        }
#pragma warning disable CA1031 // Raw filesystem and provider errors must not leave the agent through this command.
        catch (Exception)
#pragma warning restore CA1031
        {
            return MonitorRestoreError("internal_error");
        }
    }

    private bool CanMonitorRestore(string binding) => _link?.RestoreBinding == binding
        && _linkStore?.Get().Status == ServerLinkStates.Approved && _config.GetSettings().AllowRemoteEdit;

    private CommandOutcome MonitorRestoreList(string taskId, Action<DestinationStore> prepare, TaskDefinition? database)
    {
        var result = ListRestoreSets(new RestoreListRequest { TaskId = taskId }, prepare);
        var available = new List<MonitorRestoreSet>();
        bool partial = result.Problems.Count != 0;
        foreach (var set in result.Sets)
        {
            string name = set.Header.SetName;
            if (!TryRestoreGuid(set.Header.RunId, out Guid run) || !TryRestoreGuid(set.DestinationId, out Guid destination)
                || set.Header.BackupType is not (BackupTypes.Full or BackupTypes.Incremental or BackupTypes.Differential or BackupTypes.Mirror)
                || set.Storage is not ("folder" or ArchiveFormats.Zip or ArchiveFormats.SevenZip) || string.IsNullOrWhiteSpace(name)
                || name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal) || name.Any(char.IsControl))
            {
                partial = true;
                continue;
            }

            if (name.Length > 120)
            {
                name = name[..119] + "…";
            }

            int? number = database?.Destinations.FindIndex(d => d.Id == set.DestinationId) + 1;
            if (number is <= 0 or > 4)
            {
                partial = true;
                continue;
            }
            available.Add(new MonitorRestoreSet(run.ToString("D"), destination.ToString("D"), name, set.Header.StartedAt,
                set.Header.BackupType, set.Storage, set.Parts, Math.Max(0, set.Bytes))
            {
                DestinationNumber = number,
                Incomplete = set.IsIncomplete,
            });
        }

        var groups = available.GroupBy(set => (set.SetRunId, set.DestinationId)).ToList();
        partial |= groups.Any(group => group.Count() > 1);
        var distinct = groups.Where(group => group.Count() == 1)
            .Select(group => group.First()).Take(MonitorRestoreSetLimit + 1).ToList();
        bool truncated = distinct.Count > MonitorRestoreSetLimit;
        if (truncated)
        {
            distinct.RemoveAt(MonitorRestoreSetLimit);
        }

        return CommandOutcome.Done() with
        {
            Restore = new MonitorRestoreResult { Sets = distinct, Truncated = truncated, Partial = partial },
        };
    }

    private CommandOutcome MonitorRestoreStart(string binding, string taskId, int taskRevision, Guid id, Guid set, Guid destination,
        DateTimeOffset? expiresAt, string? revision, Action<DestinationStore> prepare, CancellationToken cancellationToken)
    {
        lock (_restoreLock)
        {
            if (ReadMonitorRestoreRecord(id) is not null)
            {
                return MonitorRestoreStatus(binding, taskId, id, stop: false);
            }
        }

        string jobId = id.ToString("D");
        long configRevision = _config.ConfigRevision;
        var record = new MonitorRestoreRecord(binding, taskId, new MonitorRestoreJob(jobId, "running"),
            taskRevision, revision, destination.ToString("D"));
        var managed = new ManagedRestore(jobId, Path.Combine(MonitorRestoreFiles.RecordFolder(id), "logs"), prepare, () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CanMonitorRestore(binding) || configRevision != _config.ConfigRevision
                || _config.GetTask(taskId) is not { } current || current.Revision != taskRevision
                || ConfigStore.IsWorkspaceDatabaseTask(current) && !current.Destinations.Exists(d =>
                    d.Id == destination.ToString("D") && DatabaseWorkspace.CanRestore(current, revision, d.Path))
                || expiresAt is not { } deadline || deadline <= DateTimeOffset.UtcNow)
            {
                throw new AgentRequestException(PipeProtocol.Errors.Forbidden, "Remote restore is no longer allowed.");
            }

            MonitorRestoreFiles.Reserve(id);
            SaveMonitorRestoreRecord(id, record);
        }, status => SaveCompletedMonitorRestore(id, record, status));

        try
        {
            _ = StartRestore(new RestoreStartRequest
            {
                TaskId = taskId,
                Location = string.Empty, // The service finds the set by its run id in the named configured destination.
                SetRunId = set.ToString("D"),
                DestinationId = destination.ToString("D"),
                TargetFolder = MonitorRestoreFiles.Output(id),
                Existing = RestoreExisting.Skip,
            }, ServerUser, managed, preparation: cancellationToken);
        }
        catch (AgentRequestException ex)
        {
            return ex.Code switch
            {
                PipeProtocol.Errors.Forbidden => MonitorRestoreError("not_allowed", rejected: true),
                PipeProtocol.Errors.NotFound => MonitorRestoreError("set_missing"),
                _ => MonitorRestoreError("busy"),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MonitorRestoreError("output_unavailable");
        }

        return MonitorRestoreAnswer(record.Job);
    }

    private CommandOutcome MonitorRestoreStatus(string binding, string taskId, Guid id, bool stop)
    {
        lock (_restoreLock)
        {
            var record = ReadMonitorRestoreRecord(id);
            if (record is null || record.Binding != binding || record.TaskId != taskId)
            {
                return MonitorRestoreError("job_missing");
            }

            string jobId = id.ToString("D");
            if (_restore is { } current && current.Id == jobId && (current.Running || record.Job.State == "running"))
            {
                if (stop && current.Running)
                {
                    current.Cancel();
                }

                return MonitorRestoreAnswer(DescribeMonitorRestore(jobId, current.Describe()));
            }

            return MonitorRestoreAnswer(record.Job.State == "running" ? record.Job with { State = "interrupted" } : record.Job);
        }
    }

    private static void ConfineMonitorRestoreStore(DestinationStore store)
    {
        if (store is LocalStore local)
        {
            MonitorRestoreFiles.CheckSource(local.Root);
            local.OpenConfinedFile = path => MonitorRestoreFiles.OpenSource(local.Root, path);
        }
    }

    private static MonitorRestoreJob DescribeMonitorRestore(string jobId, RestoreStatusResult status)
    {
        var progress = status.Progress;
        var result = status.Result;
        string state = status.Running ? "running"
            : result?.Status is RunStatuses.Success or RunStatuses.Warning or RunStatuses.Error or RunStatuses.Aborted ? result.Status : "interrupted";
        return new MonitorRestoreJob(jobId, state)
        {
            Incomplete = result?.SourceIncomplete == true,
            FilesDone = progress?.FilesDone,
            FilesTotal = progress?.FilesTotal,
            BytesDone = progress is null ? null : Math.Max(0, progress.BytesDone),
            BytesTotal = progress is null ? null : Math.Max(0, progress.BytesTotal),
            FilesRestored = result?.FilesRestored,
            FilesSkipped = result?.FilesSkipped,
            FilesFailed = result?.FilesFailed,
            Warnings = result?.Warnings,
        };
    }

    private static MonitorRestoreRecord? ReadMonitorRestoreRecord(Guid id)
    {
        string folder = MonitorRestoreFiles.RecordFolder(id);
        string path = Path.Combine(folder, "job.json");
        if (Native.Stat(path) is null)
        {
            return null;
        }

        using var file = MonitorRestoreFiles.OpenSource(folder, path);
        return JsonSerializer.Deserialize(file, MonitorRestoreJsonContext.Default.MonitorRestoreRecord);
    }

    private static void SaveMonitorRestoreRecord(Guid id, MonitorRestoreRecord record)
    {
        string path = Path.Combine(MonitorRestoreFiles.RecordFolder(id), "job.json");
        string temp = path + ".new";
        using (var file = new FileStream(temp, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            JsonSerializer.Serialize(file, record, MonitorRestoreJsonContext.Default.MonitorRestoreRecord);
        }
        File.Move(temp, path, overwrite: true);
    }

    private void SaveCompletedMonitorRestore(Guid id, MonitorRestoreRecord record, RestoreStatusResult status)
    {
        try
        {
            var job = DescribeMonitorRestore(record.Job.JobId, status);
            RestoreInventory? inventory = null;
            if (job is { State: "success", FilesFailed: 0, FilesSkipped: 0, Warnings: 0, FilesRestored: > 0 }
                && RestoreExportFiles.LocalApproval() is not null)
            {
                try
                {
                    inventory = RestoreExportFiles.Inventory(id);
                    job = job with { ExportTaskRevision = record.TaskRevision };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
                {
                    // A restore can succeed even when a secure handoff of the output is unavailable.
                }
            }
            SaveMonitorRestoreRecord(id, record with { Job = job, Inventory = inventory });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServiceLog.MonitorMessage(logger, LogLevel.Warning, "Could not save the result of a remote restore.");
        }
    }

    private async Task<CommandOutcome?> MonitorRestoreExportAsync(MonitorCommand command, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _exportingRestore, 1) != 0)
        {
            return MonitorRestoreError("busy");
        }
        try
        {
            var payload = command.Payload;
            if (payload.ValueKind != JsonValueKind.Object || payload.EnumerateObject().Count() != 4
                || !ReadRestoreId(payload, "task_id", out Guid task) || !ReadRestoreId(payload, "job_id", out Guid job)
                || !payload.TryGetProperty("task_revision", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out int revision) || revision <= 0 || !TryRestoreGuid(command.Id, out _)
                || Text(payload, "approval") is not { Length: 64 } approval || approval != command.OfferedRestoreExport
                || command.ExpiresAt is not { } expires || expires > DateTimeOffset.UtcNow.AddMinutes(10)
                || expires <= DateTimeOffset.UtcNow || command.RestoreBinding is not { } binding || _link is not { } link)
            {
                return MonitorRestoreError("bad_request", rejected: true);
            }
            MonitorRestoreRecord? Receipt()
            {
                using var file = MonitorRestoreFiles.OpenExportRecord(job);
                return JsonSerializer.Deserialize(file, MonitorRestoreJsonContext.Default.MonitorRestoreRecord);
            }
            var record = Receipt();
            if (record?.Inventory is not { } inventory || RestoreExportFiles.Local() is not { } export)
            {
                return MonitorRestoreError("export_denied", rejected: true);
            }
            bool Current() => expires > DateTimeOffset.UtcNow && CanUseApplicationBinding(command.ApplicationBinding)
                && CanMonitorRestore(binding) && DescribeWorkspace() == command.OfferedWorkspace
                && RestoreExportFiles.LocalApproval() == approval && Receipt() == record
                && _config.GetTask(task.ToString("D")) is { Application: null } definition
                && definition.Revision == revision && !ConfigStore.IsSnapshotTask(definition)
                && record.CanExport(binding, command.WorkspaceRevision, task, job, revision)
                && definition.Destinations.Exists(d => d.Id == record.DestinationId && (!ConfigStore.IsWorkspaceDatabaseTask(definition)
                    || command.WorkspaceRevision is { } grant && IsWorkspaceDatabaseAllowed(grant)
                        && DatabaseWorkspace.CanRestore(definition, grant, d.Path)));

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, (expires - DateTimeOffset.UtcNow).TotalMilliseconds)));
            var result = await export.PublishAsync(job, inventory, approval, ct => link.ConfirmRestoreExportAsync(command, ct),
                Current, timeout.Token).ConfigureAwait(false);
            return CommandOutcome.Done() with { Restore = new MonitorRestoreResult { Export = result } };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (InsufficientExportSpaceException)
        {
            return MonitorRestoreError("export_space");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or OperationCanceledException)
        {
            return MonitorRestoreError("export_denied", rejected: true);
        }
#pragma warning disable CA1031 // Do not expose paths, raw I/O errors or an authorization response.
        catch (Exception)
#pragma warning restore CA1031
        {
            return MonitorRestoreError("export_failed");
        }
        finally
        {
            Interlocked.Exchange(ref _exportingRestore, 0);
        }
    }

    private static CommandOutcome MonitorRestoreAnswer(MonitorRestoreJob job) =>
        CommandOutcome.Done() with { Restore = new MonitorRestoreResult { Job = job } };

    private static CommandOutcome MonitorRestoreError(string error, bool rejected = false) =>
        new(rejected ? CommandStatuses.Rejected : CommandStatuses.Failed, null) { Restore = new MonitorRestoreResult { Error = error } };

    private static bool ReadRestoreId(JsonElement data, string name, out Guid id) => TryRestoreGuid(Text(data, name), out id);

    private static bool TryRestoreGuid(string? text, out Guid id) => Guid.TryParseExact(text, "D", out id) && id != Guid.Empty;
}

internal sealed record MonitorRestoreRecord(string Binding, string TaskId, MonitorRestoreJob Job,
    int TaskRevision = 0, string? WorkspaceRevision = null, string? DestinationId = null, RestoreInventory? Inventory = null)
{
    internal bool CanExport(string binding, string? workspaceRevision, Guid task, Guid job, int revision) =>
        Binding == binding && WorkspaceRevision == workspaceRevision && TaskId == task.ToString("D")
        && Job.JobId == job.ToString("D") && revision > 0 && TaskRevision == revision && Job.ExportTaskRevision == revision
        && Job is { State: "success", FilesRestored: > 0, FilesSkipped: 0, FilesFailed: 0, Warnings: 0 }
        && Inventory is not null && DestinationId is not null;
}

[JsonSerializable(typeof(MonitorRestoreRecord))]
internal sealed partial class MonitorRestoreJsonContext : JsonSerializerContext;
