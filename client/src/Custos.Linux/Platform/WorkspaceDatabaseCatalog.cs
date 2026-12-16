using System.Text.Json.Serialization;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Service.Platform;

internal sealed record WorkspaceDatabaseInstance(string Id, string Engine, int Port, string Version, bool Ready)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
}

internal sealed record WorkspaceDatabaseInspection(WorkspaceDatabaseInstance Instance, TaskDatabaseServer Server,
    IReadOnlyList<string> Databases)
{
    internal IReadOnlyDictionary<string, string> Identities { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

internal interface IWorkspaceDatabaseCatalog
{
    IReadOnlyList<WorkspaceDatabaseInstance> Discover(CancellationToken token);
    WorkspaceDatabaseInspection Inspect(string instanceId, CancellationToken token);
    void Trial(TaskDatabaseServer server, CancellationToken token);
}

internal sealed class WorkspaceDatabaseException(string code) : Exception(code)
{
    internal string Code { get; } = code;
}

/// <summary>Local installation only. No path, host, port, account or tool is accepted from the panel.</summary>
internal sealed partial class WorkspaceDatabaseCatalog : IWorkspaceDatabaseCatalog
{
    internal WorkspaceDatabaseCatalog() : this(DbFinder.WorkspaceEndpoints) { }

    private readonly Func<CancellationToken, IEnumerable<WorkspaceDatabaseEndpoint>> _endpoints;

    internal WorkspaceDatabaseCatalog(Func<CancellationToken, IEnumerable<WorkspaceDatabaseEndpoint>> endpoints) =>
        _endpoints = endpoints;

    private sealed record Candidate(WorkspaceDatabaseInstance Instance,
        WorkspaceDatabaseInspection? Inspection = null, ProcessDbClient? Client = null);

    public IReadOnlyList<WorkspaceDatabaseInstance> Discover(CancellationToken token) =>
        Guard(TimeSpan.FromSeconds(30), deadline => Candidates(null, deadline).Select(c => c.Instance)
            .OrderBy(x => x.Engine, StringComparer.Ordinal).ThenBy(x => x.Port).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray(),
            "unavailable", token);

    public WorkspaceDatabaseInspection Inspect(string instanceId, CancellationToken token) =>
        Guard(TimeSpan.FromSeconds(30), deadline => Find(instanceId, null, deadline).Inspection!, "unavailable", token);

    public void Trial(TaskDatabaseServer server, CancellationToken token)
    {
        Guard(TimeSpan.FromMinutes(10), deadline =>
        {
            var selection = Selected(server, deadline);
            foreach (string name in server.Include)
            {
                deadline.ThrowIfCancellationRequested();
                using var stream = new DumpStream(selection.Client!.StartDump(name, selection.Instance.Version, deadline),
                    server.Engine, deadline.ThrowIfCancellationRequested);
                stream.CopyTo(Stream.Null);
                deadline.ThrowIfCancellationRequested();
                if (!stream.Finished || stream.Error is not null || stream.Bytes == 0)
                {
                    throw new WorkspaceDatabaseException("export_failed");
                }
            }
            CheckIdentity(selection, Selected(server, deadline), server.Include);
            return true;
        }, "export_failed", token);
    }

    private Candidate Find(string id, TaskDatabaseServer? filter, CancellationToken token)
    {
        if (!WorkspaceDatabasePolicy.IsInstanceId(id))
        {
            throw new WorkspaceDatabaseException("unsupported");
        }
        foreach (var candidate in Candidates(filter, token))
        {
            if (candidate.Instance.Id == id)
            {
                return candidate.Instance.Code is null ? candidate : throw new WorkspaceDatabaseException(candidate.Instance.Code);
            }
        }
        throw new WorkspaceDatabaseException("stale_source");
    }

    private Candidate Selected(TaskDatabaseServer server, CancellationToken token)
    {
        if (!WorkspaceDatabasePolicy.IsServer(server))
        {
            throw new WorkspaceDatabaseException("unsupported");
        }
        var result = Find(server.WorkspaceInstanceId!, server, token);
        var actual = result.Inspection!.Server;
        if (server.Engine != actual.Engine || server.Port != actual.Port || server.Host != actual.Host || server.BinDir != actual.BinDir)
        {
            throw new WorkspaceDatabaseException("stale_source");
        }
        if (server.Include.Any(name => !result.Inspection.Databases.Contains(name, StringComparer.Ordinal)))
        {
            throw new WorkspaceDatabaseException("missing_database");
        }
        return result;
    }

    private static void CheckIdentity(Candidate first, Candidate second, IEnumerable<string> names)
    {
        if (first.Instance.Id != second.Instance.Id || names.Any(name =>
            first.Inspection!.Identities.GetValueOrDefault(name) != second.Inspection!.Identities.GetValueOrDefault(name)))
        {
            throw new WorkspaceDatabaseException("stale_source");
        }
    }

    private static T Guard<T>(TimeSpan timeout, Func<CancellationToken, T> action, string failure, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        try
        {
            var result = action(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (ex is IOException or DbException or OperationCanceledException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or WorkspaceDatabaseException or FormatException)
        {
            token.ThrowIfCancellationRequested();
            if (cts.IsCancellationRequested)
            {
                throw new WorkspaceDatabaseException("timeout");
            }
            if (ex is WorkspaceDatabaseException)
            {
                throw;
            }
            throw new WorkspaceDatabaseException(failure);
        }
    }
}
