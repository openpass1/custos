using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Scheduling;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

/// <summary>Database-specific operations on a machine that has explicitly opted in.
/// The workspace journal serializes commands. Only read-only validation runs on backup threads.</summary>
internal sealed class WorkspaceDatabases(ConfigStore config, IWorkspaceDatabaseCatalog catalog,
    WorkspaceDatabaseVault vault, Func<string, WorkspaceGrant?> permission, TimeProvider clock)
{
    private sealed record Choice(string Id, string Name);
    private sealed record Pending(string Actor, string Revision, DateTimeOffset Until, long ConfigRevision,
        TaskDefinition Task, string[] Selection, string[] Volumes);
    private readonly Dictionary<string, Pending> _plans = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions ReplyOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private static JsonElement Reply(object value)
    {
        var result = JsonSerializer.SerializeToElement(value, ReplyOptions);
        if (Encoding.UTF8.GetByteCount(result.GetRawText()) > 47 * 1024)
        {
            throw new WorkspaceDatabaseException("too_many");
        }
        return result;
    }

    private static JsonElement Failure(string code) => Reply(new { ok = false, code });

    internal JsonElement Handle(JsonElement body, string revision, DateTimeOffset expires, string user,
        Action<TaskChange> saved, Func<TaskDefinition, bool> start, Func<string, bool> stop, CancellationToken token)
    {
        try
        {
            var request = WorkspaceDatabaseRequest.Parse(body);
            var remaining = expires - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromMinutes(5))
            {
                return Failure("expired");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(remaining);
            var deadline = timeout.Token;
            Check(revision, expires, deadline);
            foreach (var old in _plans.Where(p => p.Value.Until <= clock.GetUtcNow()).ToArray())
            {
                _plans.Remove(old.Key);
            }
            switch (request.Action)
            {
                case "discover":
                    var instances = catalog.Discover(deadline);
                    if (instances.Count > 32)
                    {
                        return Failure("too_many");
                    }
                    Check(revision, expires, deadline);
                    return Reply(new { ok = true, instances });
                case "inspect":
                case "trial":
                case "plan":
                    var info = catalog.Inspect(request.Instance!, deadline);
                    if (info.Instance.Id != request.Instance)
                    {
                        return Failure("stale_source");
                    }
                    var databases = Select(info, request.Ids);
                    if (request.Action == "plan")
                    {
                        return Plan(request, revision, expires, info, databases, deadline);
                    }
                    if (request.Action == "trial")
                    {
                        Check(revision, expires, deadline);
                        catalog.Trial(Bind(info, databases), deadline);
                        var after = catalog.Inspect(request.Instance!, deadline);
                        if (after.Instance.Id != request.Instance || !Select(after, request.Ids).SequenceEqual(databases))
                        {
                            return Failure("stale_source");
                        }
                    }
                    Check(revision, expires, deadline);
                    return Reply(new { ok = true, info.Instance, databases });
                case "save":
                    return Save(request, revision, expires, user, saved, deadline);
                case "run":
                case "stop":
                    if (config.GetTask(request.TaskId!) is not { } task || !WorkspaceDatabasePolicy.IsTask(task))
                    {
                        return Failure("task_missing");
                    }
                    var permit = vault.Read(task);
                    if (permit.Revision != revision)
                    {
                        return Failure("stale_revision");
                    }
                    Check(revision, expires, deadline);
                    if (request.Action == "stop")
                    {
                        return stop(task.Id) ? Reply(new { ok = true }) : Failure("not_running");
                    }
                    // The run itself performs full source validation even when started by the scheduler.
                    RequireVolumes(task, permit, deadline);
                    Check(revision, expires, deadline);
                    return start(task) ? Reply(new { ok = true }) : Failure("busy");
                default:
                    return Failure("bad_request");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Failure("timeout");
        }
        catch (WorkspaceDatabaseException ex)
        {
            return Failure(ex.Code);
        }
        catch (ConfigException ex)
        {
            return Failure(ex.IsConflict ? "conflict" : "bad_request");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Failure("unavailable");
        }
    }

    private WorkspaceGrant Grant(string revision) =>
        permission(revision) is { Database: true, Revoked: false } grant ? grant : throw new WorkspaceDatabaseException("stale_revision");

    private void Check(string revision, DateTimeOffset expires, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (clock.GetUtcNow() >= expires)
        {
            throw new WorkspaceDatabaseException("expired");
        }
        _ = Grant(revision);
    }

    private static Choice[] Select(WorkspaceDatabaseInspection info, string[] ids)
    {
        if (info.Databases.Count > 128)
        {
            throw new WorkspaceDatabaseException("too_many");
        }
        var entries = new Dictionary<string, Choice>(StringComparer.Ordinal);
        foreach (string name in info.Databases)
        {
            if (!WorkspaceDatabasePolicy.IsDatabaseName(info.Instance.Engine, name))
            {
                throw new WorkspaceDatabaseException("unsupported");
            }
            // PostgreSQL includes the database OID. Recreating a database with the same name changes its ID.
            string id = WorkspaceFiles.Hash(info.Instance.Id + "\0" + info.Identities.GetValueOrDefault(name) + "\0" + name);
            if (!entries.TryAdd(id, new Choice(id, name)))
            {
                throw new WorkspaceDatabaseException("stale_source");
            }
        }
        return ids.Length == 0 ? [.. entries.Values]
            : [.. ids.Select(id => entries.GetValueOrDefault(id) ?? throw new WorkspaceDatabaseException("missing_database"))];
    }

    private static TaskDatabaseServer Bind(WorkspaceDatabaseInspection info, Choice[] databases)
    {
        // Copy only the vetted program directory and local socket parameters, never an arbitrary task shape.
        var db = new TaskDatabaseServer
        {
            Engine = info.Instance.Engine,
            Port = info.Instance.Port,
            Host = "localhost",
            WorkspaceInstanceId = info.Instance.Id,
            BinDir = info.Server.BinDir,
            AllDatabases = false,
            Include = [.. databases.Select(d => d.Name)],
        };
        return WorkspaceDatabasePolicy.IsServer(db) ? db : throw new WorkspaceDatabaseException("unsupported");
    }

    private JsonElement Plan(WorkspaceDatabaseRequest request, string revision, DateTimeOffset expires,
        WorkspaceDatabaseInspection info, Choice[] databases, CancellationToken token)
    {
        if (_plans.Count >= 64)
        {
            return Failure("busy");
        }
        long version = config.ConfigRevision;
        var task = config.PreviewWorkspaceDatabaseTask(new TaskDefinition
        {
            Name = request.Name,
            WorkspaceDatabaseId = Guid.NewGuid().ToString("N"),
            BackupType = BackupTypes.Full,
            DbServers = [Bind(info, databases)],
            Destinations = [.. request.Destinations.Select(p => new TaskDestination { Path = p })],
            Archive = new ArchiveOptions { Format = request.Format },
            Verify = new VerifyOptions { EveryRuns = 1 },
            Retention = new RetentionOptions { Mode = RetentionModes.None },
            Vss = new VssOptions { Enabled = false },
            Schedule = request.Hour < 0
                ? new ScheduleOptions { Type = ScheduleTypes.Manual, Times = [], CatchUp = false }
                : new ScheduleOptions { Times = [FormattableString.Invariant($"{request.Hour:00}:00")], CatchUp = false },
        }, null, version);
        if (task.Name != request.Name || !task.Destinations.Select(d => d.Path).SequenceEqual(request.Destinations, StringComparer.Ordinal)
            || !task.DbServers[0].Include.SequenceEqual(databases.Select(d => d.Name), StringComparer.Ordinal))
        {
            return Failure("bad_request");
        }
        var (volumes, freeBytes) = Probe(task, revision, token);
        Check(revision, expires, token);
        string confirmation = Guid.NewGuid().ToString("N");
        var now = clock.GetUtcNow();
        var zone = clock.LocalTimeZone;
        var next = ScheduleCalculator.Next(task.Schedule, now, zone);
        var reply = Reply(new
        {
            ok = true, info.Instance, databases, request.Name, request.Destinations, request.Hour, request.Format,
            confirmation, zone = zone.Id, next_utc = next?.UtcDateTime, free_bytes = freeBytes,
        });
        _plans.Add(confirmation, new Pending(request.Actor, revision, now.AddMinutes(5), version, task, request.Ids, volumes));
        return reply;
    }

    private JsonElement Save(WorkspaceDatabaseRequest request, string revision, DateTimeOffset expires,
        string user, Action<TaskChange> saved, CancellationToken token)
    {
        if (!_plans.TryGetValue(request.Confirmation!, out var plan) || plan.Actor != request.Actor || plan.Revision != revision)
        {
            return Failure("expired");
        }
        // Consume before any side effect. A replay of this command ID is handled by the agent journal.
        _plans.Remove(request.Confirmation!);
        var task = plan.Task;
        RequireSource(task, plan.Selection, token);
        if (!Probe(task, revision, token).Volumes.SequenceEqual(plan.Volumes, StringComparer.Ordinal))
        {
            return Failure("volume_changed");
        }
        var until = expires < plan.Until ? expires : plan.Until;
        Check(revision, until, token);
        var change = config.SaveWorkspaceDatabaseTask(task, null, plan.ConfigRevision, user, clock.GetUtcNow(), stamped =>
        {
            var expected = task.Clone();
            expected.Revision = stamped.Revision;
            expected.UpdatedBy = stamped.UpdatedBy;
            expected.UpdatedAt = stamped.UpdatedAt;
            if (WorkspaceDatabasePermit.Hash(expected) != WorkspaceDatabasePermit.Hash(stamped))
            {
                throw new WorkspaceDatabaseException("conflict");
            }
            Check(revision, until, token);
            vault.Create(stamped, new WorkspaceDatabasePermit(revision, WorkspaceDatabasePermit.Hash(stamped), plan.Selection, plan.Volumes));
        });
        saved(change);
        return Reply(new { ok = true, task_id = change.Saved.Id });
    }

    private (string[] Volumes, long[] FreeBytes) Probe(TaskDefinition task, string revision, CancellationToken token)
    {
        var grant = Grant(revision);
        var volumes = new List<string>();
        var free = new List<long>();
        foreach (var destination in task.Destinations)
        {
            var probe = WorkspaceFiles.Execute(grant, revision, CommandKinds.WorkspaceCheck, destination.Path, token).Workspace;
            if (probe is not { Volume: { } identity, FreeBytes: > 0 })
            {
                throw new WorkspaceDatabaseException(probe?.Code ?? "not_writable");
            }
            volumes.Add(identity);
            free.Add(probe.FreeBytes.Value);
        }
        return ([.. volumes], [.. free]);
    }

    private void RequireSource(TaskDefinition task, string[] selection, CancellationToken token)
    {
        var server = task.DbServers[0];
        var info = catalog.Inspect(server.WorkspaceInstanceId!, token);
        var current = Bind(info, Select(info, selection));
        if (server.WorkspaceInstanceId != current.WorkspaceInstanceId || server.Engine != current.Engine
            || server.Port != current.Port || server.BinDir != current.BinDir
            || !server.Include.SequenceEqual(current.Include, StringComparer.Ordinal))
        {
            throw new WorkspaceDatabaseException("stale_source");
        }
    }

    private void RequireVolumes(TaskDefinition task, WorkspaceDatabasePermit permit, CancellationToken token)
    {
        var grant = Grant(permit.Revision);
        for (int i = 0; i < permit.Volumes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (WorkspaceFiles.VolumeId(grant, task.Destinations[i].Path) != permit.Volumes[i])
            {
                throw new WorkspaceDatabaseException("volume_changed");
            }
        }
    }

    internal void AuthorizeRun(TaskDefinition task, CancellationToken token)
    {
        try
        {
            var permit = vault.Read(task);
            RequireVolumes(task, permit, token);
            RequireSource(task, permit.Selection, token);
            RequireVolumes(task, permit, token);
        }
        catch (WorkspaceDatabaseException ex)
        {
            throw new BackupException(ex.Code switch
            {
                "not_allowed" or "stale_revision" => Messages.WorkspaceDbPermission,
                "volume_changed" => Messages.WorkspaceDbStorage,
                _ => Messages.WorkspaceDbSource,
            });
        }
    }

    // Permission to act on this exact task, even if a disk or the database server is offline.
    // The restore path additionally verifies the identity of each store before reading it.
    internal bool OwnsTask(TaskDefinition task, string? revision)
    {
        try
        {
            return revision is not null && vault.Read(task).Revision == revision && Grant(revision).Database;
        }
        catch (WorkspaceDatabaseException)
        {
            return false;
        }
    }

    internal bool CanRestore(TaskDefinition task, string? revision, string root)
    {
        try
        {
            var permit = vault.Read(task);
            int index = task.Destinations.FindIndex(d => d.Path == root);
            return index >= 0 && permit.Revision == revision
                && WorkspaceFiles.VolumeId(Grant(permit.Revision), root) == permit.Volumes[index];
        }
        catch (WorkspaceDatabaseException)
        {
            return false;
        }
    }

    internal void Forget(TaskDefinition task) => vault.Forget(task);
}
