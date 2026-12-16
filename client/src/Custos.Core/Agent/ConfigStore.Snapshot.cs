using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Agent;

public sealed partial class ConfigStore
{
    private const string HelperMarker = "workspace_helper";
    private const string SnapshotKeyPrefix = " custos2-";

    /// <summary>Validate the exact task to present for local approval. Nothing is stamped or written.</summary>
    public TaskDefinition PreviewSnapshotTask(TaskDefinition task, int? baseRevision, long expectedConfigRevision)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_lock)
        {
            CheckConfigRevision(expectedConfigRevision);
            return PrepareTask(task, baseRevision, application: false, snapshot: true).Copy;
        }
    }

    /// <summary>Only the approval endpoint can commit a Helper 2.0 task. Persist its permission
    /// against a detached copy of the exact stamped revision before publishing the task.</summary>
    public TaskChange SaveSnapshotTask(TaskDefinition task, int? baseRevision, long expectedConfigRevision,
        string updatedBy, DateTimeOffset now, Action<TaskDefinition> beforeWrite)
    {
        ArgumentNullException.ThrowIfNull(beforeWrite);
        lock (_lock)
        {
            CheckConfigRevision(expectedConfigRevision);
            return SaveTaskCore(task, baseRevision, updatedBy, now, application: false, beforeWrite);
        }
    }

    private void CheckConfigRevision(long expected)
    {
        if (_tasks.ConfigRevision != expected)
        {
            throw new ConfigException(Messages.NotAllowed) { IsConflict = true };
        }
    }

    /// <summary>Reserved as soon as the connection is created, even before it has a task.</summary>
    public bool IsSnapshotKey(string credentialId)
    {
        lock (_lock)
        {
            return IsSnapshotKey(FindCredential(credentialId)?.Credential);
        }
    }

    private static bool IsSnapshotKey(Credential? credential) =>
        credential is { Kind: CredentialKinds.SshKey, PublicKey: { } key } && key.Contains(SnapshotKeyPrefix, StringComparison.Ordinal);

    private bool ProtectedCredential(string id) =>
        IsSnapshotKey(id) || ApplicationUsesCredential(id) || _tasks.Tasks.Any(t => IsSnapshotTask(t) && UsesCredential(t, id));

    // A NAS may already be shared with a regular task. The server may keep that task working
    // but must not reuse the account at another endpoint or switch its role to a source or DB.
    private bool KeepsSnapshotAccounts(TaskDefinition task, TaskDefinition? existing)
    {
        bool Protected(string? id) => id is not null && _tasks.Tasks.Any(t => IsSnapshotTask(t) && UsesCredential(t, id));
        if (Protected(task.Archive.PasswordCredentialId) && task.Archive.PasswordCredentialId != existing?.Archive.PasswordCredentialId
            || task.DbServers.Any(db => Protected(db.CredentialId)))
        {
            return false;
        }

        foreach (var source in task.Sources.Where(s => Protected(s.CredentialId)))
        {
            if (existing?.Sources.Any(s => s.CredentialId == source.CredentialId && s.Id == source.Id && s.Kind == source.Kind
                && s.Path == source.Path && s.Host == source.Host && s.Port == source.Port && s.User == source.User) != true)
            {
                return false;
            }
        }

        foreach (var destination in task.Destinations.Where(d => Protected(d.CredentialId)))
        {
            if (existing?.Destinations.Any(d => d.CredentialId == destination.CredentialId && d.Id == destination.Id
                && d.Kind == destination.Kind && d.Path == destination.Path && d.Host == destination.Host && d.Port == destination.Port
                && d.Endpoint == destination.Endpoint && d.Region == destination.Region && d.Bucket == destination.Bucket) != true)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Even an invalid or empty reference cannot fall back to the original SSH protocol.</summary>
    public static bool IsSnapshotTask(TaskDefinition task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Sources?.Any(s => s?.SnapshotGrantId is not null) == true;
    }

    private static bool IsProtected(TaskDefinition task) => task.Application is not null || IsSnapshotTask(task);

    // Called by every task writer, including import and server upsert. Check both sides of the
    // edit and alternate spellings of the same UUID used by the scheduler and history database.
    private void ValidateAuthority(TaskDefinition task, bool application, bool snapshot)
    {
        var existing = Find(task.Id);
        if ((task.Application is not null) != application || IsSnapshotTask(task) != snapshot
            || task.ExtensionData?.ContainsKey(HelperMarker) == true
            || existing is not null && ((existing.Application is not null) != application || IsSnapshotTask(existing) != snapshot)
            || Guid.TryParse(task.Id, out var id) && _tasks.Tasks.Any(t => !ReferenceEquals(t, existing)
                && (application || snapshot || IsProtected(t)) && Guid.TryParse(t.Id, out var other) && other == id)
            || _tasks.Tasks.Any(t => !ReferenceEquals(t, existing) && (snapshot || IsSnapshotTask(t))
                && string.Equals(t.Name, task.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ConfigException(Messages.NotAllowed);
        }

        if (snapshot)
        {
            ValidateSnapshotTask(task);
        }
        else if (_credentials.Credentials.Any(c => IsSnapshotKey(c.Credential) && UsesCredential(task, c.Credential.Id)))
        {
            throw new ConfigException(Messages.NotAllowed);
        }
    }

    private void ValidateSnapshotTask(TaskDefinition task)
    {
        if (CustosEdition.IsLegacy || !Guid.TryParseExact(task.Id, "D", out var taskId) || taskId == Guid.Empty
            || task.BackupType != BackupTypes.Full || task.Archive.Format is not (ArchiveFormats.Zip or ArchiveFormats.None)
            || task.Verify is not { EveryRuns: 1 } || task.Retention.Mode != RetentionModes.None
            || task.Events is not { Pre.Count: 0, Post.Count: 0, After: AfterActions.None } || task.DbServers.Count != 0
            || task.Filters is not { Include.Count: 0, Exclude.Count: 0, ExcludeDirs.Count: 0, SkipTemp: false, SkipSystem: false, SkipHidden: false }
            || task.Sources is not [{ Kind: SourceKinds.Ssh, Path: "", Recursive: true, SnapshotGrantId: { Length: 32 } grant,
                Helper: null, Databases: null, Preset: null, OfficeIp: null, SpeedLimitKbps: null or 0, CredentialId: { Length: > 0 } keyId } source]
            || !Guid.TryParseExact(grant, "N", out var grantId) || grantId == Guid.Empty || grant != grantId.ToString("N")
            || source.User != SnapshotSetup.LoginName(grant) || !SshKeys.IsFingerprint(source.HostKeySha256)
            || FindCredential(keyId) is not { SecretDpapi: not null, Credential: { Kind: CredentialKinds.SshKey, PublicKey: { } key } account }
            || !key.EndsWith(SnapshotKeyPrefix + grant, StringComparison.Ordinal) || account.User != source.User + "@" + source.Host
            || task.Destinations.Count == 0 || task.Destinations.Any(d => !DestinationKinds.IsSupported(d.Kind)
                || d.Path is null || PathVariables.HasVariables(d.Path)
                || d.CredentialId is { } accountId && FindCredential(accountId)?.Credential.Kind != DestinationKinds.CredentialKind(d.Kind))
            || task.Archive.PasswordCredentialId is { } password && FindCredential(password)?.Credential.Kind != CredentialKinds.ArchivePassword)
        {
            throw new ConfigException(Messages.NotAllowed);
        }
    }
}
