using Custos.Core.Model;

namespace Custos.Core.Agent;

public sealed partial class ConfigStore
{
    private const string DatabaseMarker = "workspace_database";

    /// <summary>A partial or malformed reference must never turn into an ordinary database task.</summary>
    public static bool IsWorkspaceDatabaseTask(TaskDefinition task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.WorkspaceDatabaseId is not null || task.ExtensionData?.Keys.Any(DatabaseReference) == true
            || task.DbServers?.Any(db => db?.WorkspaceInstanceId is not null || db?.ExtensionData?.Keys.Any(DatabaseReference) == true) == true;
    }

    private static bool DatabaseReference(string key) =>
        string.Equals(key, DatabaseMarker, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "workspace_database_id", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "workspace_instance_id", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, nameof(TaskDefinition.WorkspaceDatabaseId), StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, nameof(TaskDatabaseServer.WorkspaceInstanceId), StringComparison.OrdinalIgnoreCase);

    /// <summary>Prepare a detached, normalized database plan without changing its revision or the store.</summary>
    public TaskDefinition PreviewWorkspaceDatabaseTask(TaskDefinition task, int? baseRevision, long expectedConfigRevision)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_lock)
        {
            CheckConfigRevision(expectedConfigRevision);
            return PrepareTask(task, baseRevision, TaskAuthority.WorkspaceDatabase).Copy;
        }
    }

    /// <summary>The executor consumes the operator's single-use confirmation, then persists permission
    /// for the exact stamped revision in the callback. Failed approval never publishes a task.</summary>
    public TaskChange SaveWorkspaceDatabaseTask(TaskDefinition task, int? baseRevision, long expectedConfigRevision,
        string updatedBy, DateTimeOffset now, Action<TaskDefinition> beforeWrite)
    {
        ArgumentNullException.ThrowIfNull(beforeWrite);
        lock (_lock)
        {
            CheckConfigRevision(expectedConfigRevision);
            return SaveTaskCore(task, baseRevision, updatedBy, now, TaskAuthority.WorkspaceDatabase, beforeWrite);
        }
    }
}
