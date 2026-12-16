using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Core.Agent;

public sealed partial class ConfigStore
{
    private enum TaskAuthority { Ordinary, Application, Snapshot, WorkspaceDatabase }

    private static bool IsProtected(TaskDefinition task) =>
        task.Application is not null || IsSnapshotTask(task) || IsWorkspaceDatabaseTask(task);

    private static ConfigException ProtectedTaskError(TaskDefinition task) =>
        new(IsWorkspaceDatabaseTask(task) ? Messages.WorkspaceDbProtected : Messages.NotAllowed);

    // Test all markers, even on a task with another protected type. Combining references cannot
    // authorize a second operation. Neither of the public, redacted projections is an input.
    private static bool MatchesAuthority(TaskDefinition task, TaskAuthority authority) =>
        (task.Application is not null) == (authority == TaskAuthority.Application)
        && IsSnapshotTask(task) == (authority == TaskAuthority.Snapshot)
        && IsWorkspaceDatabaseTask(task) == (authority == TaskAuthority.WorkspaceDatabase)
        && task.ExtensionData?.ContainsKey(HelperMarker) != true
        && task.ExtensionData?.ContainsKey(DatabaseMarker) != true;

    // Every task writer, including import and server upsert, checks both sides of the edit and
    // alternate spellings of the same UUID used by the scheduler and history database.
    private void ValidateAuthority(TaskDefinition task, TaskAuthority authority)
    {
        var existing = Find(task.Id);
        if (!MatchesAuthority(task, authority) || existing is not null && !MatchesAuthority(existing, authority)
            || Guid.TryParse(task.Id, out var id) && _tasks.Tasks.Any(t => !ReferenceEquals(t, existing)
                && (authority != TaskAuthority.Ordinary || IsProtected(t)) && Guid.TryParse(t.Id, out var other) && other == id)
            || _tasks.Tasks.Any(t => !ReferenceEquals(t, existing)
                && (authority is TaskAuthority.Snapshot or TaskAuthority.WorkspaceDatabase || IsSnapshotTask(t) || IsWorkspaceDatabaseTask(t))
                && string.Equals(t.Name, task.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw ProtectedTaskError(existing ?? task);
        }

        if (authority == TaskAuthority.WorkspaceDatabase
            && (!WorkspaceDatabasePolicy.IsTask(task)
                || existing is not null && (existing.Id != task.Id || existing.WorkspaceDatabaseId != task.WorkspaceDatabaseId)
                || _tasks.Tasks.Any(t => !ReferenceEquals(t, existing)
                    && string.Equals(t.WorkspaceDatabaseId, task.WorkspaceDatabaseId, StringComparison.OrdinalIgnoreCase))))
        {
            throw new ConfigException(Messages.NotAllowed);
        }

        if (authority == TaskAuthority.Snapshot)
        {
            ValidateSnapshotTask(task);
        }
        else if (_credentials.Credentials.Any(c => IsSnapshotKey(c.Credential) && UsesCredential(task, c.Credential.Id)))
        {
            throw new ConfigException(Messages.NotAllowed);
        }
    }
}
