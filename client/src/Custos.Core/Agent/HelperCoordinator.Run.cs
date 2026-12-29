#if !CUSTOS_LEGACY
using System.Security.Cryptography;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;
using Connection = Custos.Core.Agent.HelperRegistry.Connection;

namespace Custos.Core.Agent;

public sealed partial class HelperCoordinator
{
    private const long TransferLimit = 64L * 1024 * 1024 * 1024;

    private HelperResult Preview(HelperRequest request, Connection connection, Actor actor, PanelSelection? selection,
        Action check, CancellationToken token)
    {
        if (connection.Source is null || _plans.Count >= 64)
        {
            return Error(Messages.SnapshotRequired);
        }
        TaskDefinition task;
        if (actor.Workspace is not null)
        {
            if (request.Task is not null || request.BaseRevision is not null
                || selection is not { Name.Length: > 0 and <= 128, Hour: >= -1 and <= 23 }
                || selection.Name.Any(char.IsControl) || selection.Name != selection.Name.Trim())
            {
                return Error(Messages.NotAllowed);
            }
            task = new TaskDefinition
            {
                Name = selection.Name, BackupType = BackupTypes.Full,
                Sources = [connection.Describe().ToSource()],
                Destinations = [new TaskDestination { Path = selection.Destination }],
                Filters = new TaskFilters { Exclude = [], SkipSystem = false, SkipTemp = false },
                Archive = new ArchiveOptions { Format = ArchiveFormats.Zip },
                Verify = new VerifyOptions { EveryRuns = 1 },
                Retention = new RetentionOptions { Mode = RetentionModes.None },
                Schedule = selection.Hour < 0
                    ? new ScheduleOptions { Type = ScheduleTypes.Manual, Times = [] }
                    : new ScheduleOptions { Times = [FormattableString.Invariant($"{selection.Hour:00}:00")] },
            };
        }
        else
        {
            task = request.Task ?? throw new ConfigException(Messages.NotAllowed);
        }

        long revision = _config.ConfigRevision;
        task = _config.PreviewSnapshotTask(task, request.BaseRevision, revision);
        if (selection is not null && (task.Name != selection.Name || task.Destinations.Single().Path != selection.Destination))
        {
            return Error(Messages.NotAllowed);
        }
        _ = Grant(task, connection);
        string? volume = Volume(task, connection);
        if (!_health(token))
        {
            return Error(Messages.SnapshotIsolation);
        }
        var fresh = Verify(connection, token);
        check();
        _registry.Save(fresh);
        string id = Guid.NewGuid().ToString("N");
        _plans[id] = new Plan(actor, Now.AddMinutes(5), task.Clone(), request.BaseRevision, revision, volume, connection.Source);
        return new HelperResult { Ok = true, Connection = fresh.Describe(), Task = task, Confirmation = id };
    }

    private string? Volume(TaskDefinition task, Connection connection)
    {
        if (connection.Workspace is not { } revision)
        {
            return null;
        }
        // Re-evaluate the independent local allowlist and mount identity at every use.
        return task.Destinations is [{ Kind: DestinationKinds.Local, Path: var path }]
            && _volume(revision, path) is { Length: > 0 } volume ? volume : throw new ConfigException(Messages.NotAllowed);
    }

    private SnapshotGrant Grant(TaskDefinition task, Connection connection)
    {
        if (connection.Source is not { } info || task.Sources is not [var source]
            || info.Root != connection.Root || info.TimeoutSeconds != connection.Timeout
            || (connection.Scope is null ? info.Scope is not null || info.DatabaseIds is not null
                : !connection.Scope.SameAs(info.Scope) || info.DatabaseIds is null)
            || source.SnapshotGrantId != connection.Id || source.CredentialId != connection.Key
            || source.Host != connection.Host || source.User != SnapshotSetup.LoginName(connection.Id)
            || source.Port != connection.Port || source.HostKeySha256 != connection.Pin || !_config.IsSnapshotKey(connection.Key))
        {
            throw new ConfigException(Messages.SnapshotRequired);
        }
        byte[] seed = _config.GetSshKey(connection.Key);
        try
        {
            return SnapshotGrant.Approve(task, seed, info.Mount, info.RelativeRoot, Convert.FromHexString(info.PolicySha256),
                TransferLimit, TimeSpan.FromSeconds(info.TimeoutSeconds), info.Method, scope: info.Scope, databaseIds: info.DatabaseIds);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    private SnapshotGrant Permission(TaskDefinition task, Connection connection)
    {
        var grant = Grant(task, connection);
        var expected = new HelperRegistry.Permit(task.Id, task.Revision, connection.Id, grant.ReviewScope, Volume(task, connection));
        if (_registry.GetPermit(grant.ReviewScope) != expected)
        {
            throw new ConfigException(Messages.SnapshotRequired);
        }
        return grant;
    }

    /// <summary>The executor obtains authority after dequeuing, never from a saved or supplied reference.</summary>
    public BackupResult Run(BackupEngine engine, BackupRequest request, QueuedRun entry, PauseGate pause, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(engine);
        var task = request.Task;
        var grant = Authorize(task, entry);
        request.Snapshot = grant;
        request.SnapshotApproval = grant is null ? null : TakeApproval(task.Id, grant.ReviewScope, entry);
        request.SnapshotGuard = () =>
        {
            if (grant is null || Authorize(task, entry)?.ReviewScope != grant.ReviewScope)
            {
                throw new BackupException(Messages.SnapshotRequired);
            }
        };
        // A missing grant is an explicit refusal in BackupEngine before any destination opens.
        var result = engine.Run(request, pause, token);
        if (grant is not null)
        {
            ProtectSqliteResult(grant.Scope, result);
            Record(task.Id, grant.ReviewScope, result.SnapshotReview, result.Status == RunStatuses.Success);
        }
        return result;
    }

    // The local history and event log are not restricted like the detailed run log.
    // A transfer can fail before the first database was registered in the result.
    internal static void ProtectSqliteResult(SnapshotScope? scope, BackupResult result)
    {
        if (scope?.Engine != DbEngines.Sqlite)
        {
            return;
        }

        result.ErrorMessage = RunReports.SafeSqliteReason(result.ErrorMessage);
        foreach (var destination in result.Destinations)
        {
            destination.Error = RunReports.SafeSqliteReason(destination.Error);
        }
        foreach (var database in result.Databases)
        {
            database.Error = RunReports.SafeSqliteReason(database.Error);
        }
    }

    /// <summary>Check the live permit before recording a scheduled start. Run checks again before opening any store.</summary>
    public bool CanStart(TaskDefinition task, QueuedRun entry) => Authorize(task, entry) is not null;

    internal SnapshotGrant? Authorize(TaskDefinition task, QueuedRun entry)
    {
        try
        {
            if (task.Sources is not [{ SnapshotGrantId: { } id }] || entry.HelperPermission != (task.Revision, id)
                || entry.TaskId != task.Id || _config.GetTask(task.Id) is not { } current)
            {
                return null;
            }
            var connection = _registry.Get(id);
            if (entry.Trigger == RunTriggers.Remote && (connection.Workspace is null || string.IsNullOrEmpty(entry.HelperOperator)))
            {
                return null;
            }
            var grant = Permission(task, connection);
            _ = grant.Verify(current);
            return grant;
        }
#pragma warning disable CA1031 // A missing, corrupt or inaccessible authority must never imply consent.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}
#endif
