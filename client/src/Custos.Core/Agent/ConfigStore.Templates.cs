using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Core.Agent;

public sealed partial class ConfigStore
{
    // Platform.OpenStore and TestDatabase may read the user and password separately, on different
    // workers. Bind each lookup to the same revision without holding the store lock across I/O.
    private readonly AsyncLocal<TemplateAccountScope?> _templateAccounts = new();
    private sealed class TemplateAccountScope(long revision, CredentialsFile accounts, CancellationToken token)
    {
        public long Revision { get; } = revision;
        public CredentialsFile Accounts { get; set; } = accounts;
        public CancellationToken Token { get; } = token;
    }

    public T WithTemplateAccounts<T>(long revision, Func<T> check, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(check);
        token.ThrowIfCancellationRequested();
        var previous = _templateAccounts.Value;
        lock (_lock)
        {
            CheckTemplateAccounts();
            CheckConfigRevision(revision);
            _templateAccounts.Value = new(revision, _credentials, token);
        }
        try
        {
            T result = check();
            lock (_lock)
            {
                CheckTemplateAccounts();
            }
            return result;
        }
        finally
        {
            _templateAccounts.Value = previous;
        }
    }

    // Called with _lock held, including on workers which inherit the logical call context.
    private void CheckTemplateAccounts()
    {
        if (_templateAccounts.Value is { } scope)
        {
            scope.Token.ThrowIfCancellationRequested();
            CheckConfigRevision(scope.Revision);
            if (!ReferenceEquals(scope.Accounts, _credentials))
            {
                throw new ConfigException(Messages.TemplateChanged) { IsConflict = true };
            }
        }
    }

    /// <summary>Validate the agent's bound plan without reserving the template or changing any task.</summary>
    public TaskDefinition PreviewTemplateTask(TrustedTemplate template, TaskDefinition task, long expectedConfigRevision)
    {
        lock (_lock)
        {
            return PrepareTemplateTask(template, task, expectedConfigRevision);
        }
    }

    /// <summary>Install once. The service supplies its retained plan, never a task submitted by the recipient.</summary>
    public TaskChange SaveTemplateTask(TrustedTemplate template, TaskDefinition task, long expectedConfigRevision,
        string updatedBy, DateTimeOffset now)
    {
        lock (_lock)
        {
            var copy = PrepareTemplateTask(template, task, expectedConfigRevision);
            copy.Revision = 1;
            copy.ImportStamp = checked(_tasks.ConfigRevision + 1);
            copy.UpdatedAt = Truncate(now);
            copy.UpdatedBy = updatedBy;
            var link = new TemplateTaskLink(template.Definition.Id, template.Publisher, template.Digest,
                template.Definition.Revision, copy.Id, copy.Revision);
            var history = new TemplateHistoryEntry(TemplateHistoryFormat, link, link.Revision, copy.Revision,
                template.CopyPackage(), InitialSlotIds(template.Definition, copy), null, null, null);

            // Write both lists through the same file replacement. A failed write must not reserve the ID.
            WriteTasks([.. _tasks.Tasks, copy], [.. _tasks.TemplateLinks ?? [], link], WithTemplateHistory(history));
            return new TaskChange(copy.Clone(), null);
        }
    }

    private TaskDefinition PrepareTemplateTask(TrustedTemplate template, TaskDefinition task, long expectedConfigRevision)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(task);
        CheckConfigRevision(expectedConfigRevision);
        var definition = template.Definition;
        if (_tasks.TemplateLinks?.Find(link => link?.TemplateId == definition.Id) is { } installed)
        {
            if (!string.Equals(installed.Publisher, template.Publisher, StringComparison.OrdinalIgnoreCase))
            {
                throw new TemplateException("publisher_changed");
            }
            // Updates have a separate review of the installed revision and any subsequent local edits.
            throw new ConfigException(Messages.Format(Messages.ConfigTaskExists, Find(installed.TaskId)?.Name ?? "?")) { IsConflict = true };
        }

        if (_tasks.TemplateHistory?.ContainsKey(definition.Id.ToString()) == true
            || !Guid.TryParseExact(task.Id, "D", out var id) || id == Guid.Empty || id == definition.Id
            || task is not { Enabled: false, Revision: 0, ImportStamp: 0, UpdatedAt: null, UpdatedBy: null, ProfileSid: null, ExtensionData: null }
            || IsProtected(task) || task.BackupType != BackupTypes.Full || task.Archive is not { Encrypt: false, PasswordCredentialId: null }
            || task.Retention is not { Mode: RetentionModes.None } || task.Verify is not { EveryRuns: 1 }
            || task.Vss is not { Enabled: false } || task.Copy is not { PreserveAcl: false }
            || task.Events is not { Pre.Count: 0, Post.Count: 0, After: AfterActions.None, ExtensionData: null }
            || task.Destinations is not { Count: > 0 } || task.Destinations.Any(d => d is null || d.ExtensionData is not null
                || !DestinationKinds.IsSupported(d.Kind))
            || !MatchesTemplate(task, definition))
        {
            throw new ConfigException(Messages.NotAllowed);
        }
        if (_tasks.Tasks.Find(t => Guid.TryParse(t.Id, out var other) && other == id) is { } existing)
        {
            throw new ConfigException(Messages.Format(Messages.ConfigTaskExists, existing.Name)) { IsConflict = true };
        }

        return ValidateTemplateTask(task, null);
    }

    private TaskDefinition ValidateTemplateTask(TaskDefinition task, int? baseRevision)
    {
        // Disabled drafts normally skip schedule and provider compatibility checks. Validate a detached
        // copy as enabled, then reject legacy repairs that would change the reviewed plan.
        var candidate = task.Clone();
        candidate.Enabled = true;
        var copy = PrepareTask(candidate, baseRevision, TaskAuthority.Ordinary).Copy;
        copy.Enabled = false;
        var type = ConfigJsonContext.Default.TaskDefinition;
        if (JsonSerializer.Serialize(copy, type) != JsonSerializer.Serialize(task, type))
        {
            throw new ConfigException(Messages.NotAllowed);
        }

        // Never introduce an application or Helper account into an ordinary task (and its Panel snapshot).
        if (copy.Sources.Select(s => s.CredentialId).Concat(copy.DbServers.Select(db => db.CredentialId))
            .Concat(copy.Destinations.Select(d => d.CredentialId)).OfType<string>().Any(ProtectedCredential))
        {
            throw new ConfigException(Messages.NotAllowed);
        }
        // Ordinary tasks can refer to an existing account of the wrong type, in particular on SQL dumps.
        if (copy.Sources.Any(s => s.CredentialId is { } key && (s.Kind != SourceKinds.Unc
                || FindCredential(key)?.Credential.Kind != CredentialKinds.Windows))
            || copy.DbServers.Any(db => db.CredentialId is { } key && FindCredential(key)?.Credential.Kind != CredentialKinds.Db)
            || copy.Destinations.Any(d => d.CredentialId is { } key && (DestinationKinds.CredentialKind(d.Kind) is not { } kind
                || FindCredential(key)?.Credential.Kind != kind)))
        {
            throw new ConfigException(Messages.TransferAccountKind) { IsConflict = true };
        }
        CheckTemplateArchive(copy.Archive);
        return copy;
    }

    // A user may have enabled local encryption since installation. Keep that setting and confirm
    // that the account is usable without copying the password into a review, string or history entry.
    private void CheckTemplateArchive(ArchiveOptions archive)
    {
        if (archive.PasswordCredentialId is { } id && (ProtectedCredential(id)
            || FindCredential(id)?.Credential.Kind != CredentialKinds.ArchivePassword))
        {
            throw new ConfigException(Messages.ArchivePasswordNotSet);
        }
        if (!archive.Encrypt)
        {
            return;
        }
        if (archive.Format == ArchiveFormats.None || archive.PasswordCredentialId is not { } password
            || FindCredential(password)?.SecretDpapi is not { } secret)
        {
            throw new ConfigException(Messages.ArchivePasswordNotSet);
        }
        try
        {
            byte[] plain = _protector.Unprotect(Convert.FromBase64String(secret));
            CryptographicOperations.ZeroMemory(plain);
            if (plain.Length == 0)
            {
                throw new ConfigException(Messages.ArchivePasswordNotSet);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigException(Messages.ArchivePasswordNotSet, ex);
        }
    }

    private static bool MatchesTemplate(TaskDefinition task, TemplateDefinition definition)
    {
        if (task.Sources is null || task.Sources.Count != definition.Sources.Count
            || task.DbServers is null || task.DbServers.Count != definition.Databases.Count
            || task.Schedule is not { ExtensionData: null } || definition.Consistency == "quiesce"
                && task.Schedule is not { Type: ScheduleTypes.Manual, CatchUp: false }
            || task.Filters is not { Include: not null, Exclude: not null, ExcludeDirs: not null, ExtensionData: null } filters)
        {
            return false;
        }
        for (int i = 0; i < definition.Sources.Count; i++)
        {
            var rule = definition.Sources[i];
            if (task.Sources[i] is not { Helper: null, Databases: null, ExtensionData: null } source
                || string.IsNullOrWhiteSpace(source.Path) || source.Recursive != rule.Recursive
                || (BackupEngine.IsNetworkPath(source.Path)
                    ? rule.Kind != SourceKinds.Folder || source.Kind != SourceKinds.Unc
                    : source.Kind != rule.Kind))
            {
                return false;
            }
        }
        return task.DbServers.All(db => db is { ExtensionData: null })
            && task.DbServers.Select(db => db.Engine).SequenceEqual(definition.Databases.Select(db => db.Engine))
            && filters.Include.SequenceEqual(definition.Filters.Include) && filters.Exclude.SequenceEqual(definition.Filters.Exclude)
            && filters.ExcludeDirs.SequenceEqual(definition.Filters.ExcludeDirs) && filters.SkipHidden == definition.Filters.SkipHidden
            && filters.SkipSystem == definition.Filters.SkipSystem && filters.SkipTemp == definition.Filters.SkipTemp;
    }
}
