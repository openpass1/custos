using System.Text.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private WorkspaceDatabases? _workspaceDatabases;
    private WorkspaceDatabases DatabaseWorkspace => LazyInitializer.EnsureInitialized(ref _workspaceDatabases, () =>
        new WorkspaceDatabases(_config, new WorkspaceDatabaseCatalog(),
            new WorkspaceDatabaseVault(DataFolders.Config, new KeyFileProtector()),
            revision =>
            {
                var grant = WorkspacePermission();
                return DescribeWorkspace(grant) is { Database: true } current && current.Revision == revision ? grant : null;
            }, TimeProvider.System));

    private Task<JsonElement> HandleWorkspaceDatabaseAsync(JsonElement database, string operationId, string revision,
        DateTimeOffset expiresAt, CancellationToken token) => Task.Run(() =>
    {
        if (!Guid.TryParseExact(operationId, "D", out _) || !IsWorkspaceDatabaseAllowed(revision))
        {
            return JsonSerializer.SerializeToElement(new { ok = false, code = "not_allowed" });
        }
        return DatabaseWorkspace.Handle(database, revision, expiresAt, ServerUser,
            change => OnTaskSaved(change, ServerUser),
            task => Enqueue(task, RunTriggers.Remote, null, ServerUser, databaseCommand: true) is null,
            taskId => Stop(taskId, ServerUser).Ok, token);
    }, token);

    // This is an ordinary owner-only command. A queued delete for an older task, even with the
    // same name or an old panel registration, cannot delete the newly approved version.
    private bool CanDeleteWorkspaceDatabase(MonitorCommand command, TaskDefinition task) =>
        command.WorkspaceRevision is { } revision && IsWorkspaceDatabaseAllowed(revision)
        && command.Payload.EnumerateObject().Count() == 3
        && command.Payload.TryGetProperty("workspace_database", out var marker) && marker.ValueKind == JsonValueKind.True
        && command.Payload.TryGetProperty("task_revision", out var version) && version.ValueKind == JsonValueKind.Number
        && version.TryGetInt32(out int expected) && expected == task.Revision
        && DatabaseWorkspace.OwnsTask(task, revision);
}
