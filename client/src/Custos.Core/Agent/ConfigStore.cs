using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Custos.Core.Archives.SevenZip;
using Custos.Core.Backup;
using Custos.Core.Cobian;
using Custos.Core.Databases;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Core.Scheduling;

namespace Custos.Core.Agent;

/// <summary>Protects stored passwords. The service uses DPAPI under SYSTEM (section 3.3).</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] data);

    /// <exception cref="System.Security.Cryptography.CryptographicException">The data cannot be decrypted here.</exception>
    byte[] Unprotect(byte[] data);
}

/// <summary>A change the store refused, with the reason in words for the user.</summary>
public sealed class ConfigException : Exception
{
    public ConfigException()
    {
    }

    public ConfigException(string message)
        : base(message)
    {
    }

    public ConfigException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The task was changed by someone else meanwhile.</summary>
    public bool IsConflict { get; init; }

    /// <summary>No such task or account.</summary>
    public bool IsNotFound { get; init; }
}

/// <summary>A saved task and what it was before (null for a new one).</summary>
public sealed record TaskChange(TaskDefinition Saved, TaskDefinition? Previous)
{
    /// <summary>The slots of the schedule may have moved: the schedule changed, or the task was created or enabled.</summary>
    public bool ScheduleReset => Previous is null || (Saved.Enabled && !Previous.Enabled)
        || !JsonEquals(Saved.Schedule, Previous.Schedule, ConfigJsonContext.Default.ScheduleOptions);

    private static bool JsonEquals<T>(T a, T b, JsonTypeInfo<T> type) =>
        JsonSerializer.Serialize(a, type) == JsonSerializer.Serialize(b, type);
}

/// <summary>
/// The configuration of the agent: <c>config\tasks.json</c>, <c>config\settings.json</c> and
/// <c>config\credentials.json</c> (sections 3.3 and A.9). Every change is written at once, through a temporary file,
/// keeping the previous version as <c>.bak</c>. Thread-safe; the objects it returns are copies.
/// </summary>
public sealed partial class ConfigStore
{
    public const string TasksFileName = "tasks.json";
    public const string SettingsFileName = "settings.json";
    public const string CredentialsFileName = "credentials.json";


    private readonly string _directory;
    private readonly ISecretProtector _protector;
    private readonly Lock _lock = new();
    private readonly List<string> _problems = [];
    private TasksFile _tasks = new();
    private AgentSettings _settings = new();
    private CredentialsFile _credentials = new();
    private string? _credentialWriteError;

    /// <summary>A temporarily unreadable account file must not be sent to the panel as an empty list.</summary>
    public bool CredentialsAvailable
    {
        get
        {
            lock (_lock)
            {
                return _credentialWriteError is null;
            }
        }
    }

    /// <summary>Permit local reads, but never mix accounts protected by different machine keys.</summary>
    public void BlockCredentialChanges(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        lock (_lock)
        {
            _credentialWriteError ??= reason;
        }
    }

    public ConfigStore(string directory, ISecretProtector protector)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    /// <summary>Problems found while loading (a damaged file and what was done about it), for the log and the interface.</summary>
    public IReadOnlyList<string> Problems
    {
        get
        {
            lock (_lock)
            {
                return [.. _problems];
            }
        }
    }

    /// <summary>Grows with every change of tasks, accounts or settings (A.4, A.6).</summary>
    public long ConfigRevision
    {
        get
        {
            lock (_lock)
            {
                return _tasks.ConfigRevision;
            }
        }
    }

    /// <summary>Reads the three files. A missing file means defaults; a damaged one is set aside and its backup used.</summary>
    public void Load()
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            _problems.Clear();
            _tasks = Read(TasksFileName, ConfigJsonContext.Default.TasksFile) ?? new TasksFile();
            if (_problems.Count > 0 && _tasks.TemplateHistory is { } restored)
            {
                // Only tasks.json has been read so far. Persist the warning on the next configuration
                // write so an ordinary edit cannot turn a recovered baseline back into a trusted one.
                foreach (string key in restored.Keys.ToArray())
                {
                    if (restored[key] is { } entry)
                    {
                        restored[key] = entry with { FromBackup = true };
                    }
                }
            }
            // The previous settings can have a different panel address, password or remote permissions.
            // Do not mistake a sharing violation or denied access for a damaged JSON file.
            _settings = Read(SettingsFileName, ConfigJsonContext.Default.AgentSettings) ?? new AgentSettings();
            _credentialWriteError = null;
            try
            {
                _credentials = Read(CredentialsFileName, ConfigJsonContext.Default.CredentialsFile) ?? new CredentialsFile();
                if (_credentials.Credentials is null || _credentials.Credentials.Any(item => item?.Credential is null))
                {
                    throw new IOException(Messages.CredentialFileUnavailable);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A temporary access failure must not promote a stale .bak or allow an empty store to overwrite accounts.
                _credentials = new CredentialsFile();
                _credentialWriteError = Messages.CredentialFileUnavailable;
                _problems.Add(Messages.CredentialFileUnavailable);
            }
            bool repairCobianMasks = !_tasks.CobianMasksRepaired && !CustosEdition.IsMac && !CustosEdition.IsLinux;
            var imported = new HashSet<string>(_tasks.ImportedTaskIds ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var link in _tasks.TemplateLinks ?? [])
            {
                if (link?.TaskId is { } id)
                {
                    imported.Add(id);
                }
            }
            foreach (var task in _tasks.Tasks)
            {
                Normalize(task);
                if (imported.Contains(task.Id))
                {
                    task.ImportStamp = Math.Max(1, _tasks.ConfigRevision);
                }
                if (repairCobianMasks)
                {
                    RepairImportedMasks(task.Filters.Include);
                    RepairImportedMasks(task.Filters.Exclude);
                    RepairImportedMasks(task.Filters.ExcludeDirs);
                }
            }

            _tasks.CobianMasksRepaired |= repairCobianMasks;
        }
    }

    // ---- Tasks -------------------------------------------------------------------------------------------------

    public List<TaskDefinition> GetTasks()
    {
        lock (_lock)
        {
            return [.. _tasks.Tasks.Select(t => t.Clone())];
        }
    }

    /// <summary>Validate the selection and collect account metadata under the same lock. An empty
    /// selection means all tasks. A machine-local task may have appeared while the export dialog was open.</summary>
    public (List<TaskDefinition> Tasks, List<Credential> Credentials) GetExportSelection(IReadOnlyCollection<string> taskIds, bool allAccounts,
        long? expectedConfigRevision = null)
    {
        ArgumentNullException.ThrowIfNull(taskIds);
        lock (_lock)
        {
            CheckTransferRevision(expectedConfigRevision);
            var ids = new HashSet<string>(taskIds, StringComparer.OrdinalIgnoreCase);
            var tasks = _tasks.Tasks.Where(t => ids.Count == 0 || ids.Contains(t.Id)).ToList();
            if (tasks.Count == 0)
            {
                throw new ConfigException(Messages.ExportNoTasks);
            }
            if (tasks.Any(IsWorkspaceDatabaseTask))
            {
                throw new ConfigException(Messages.WorkspaceDbProtected);
            }
            if (tasks.Any(IsSnapshotTask) || Transfer.TaskExport.UsedCredentialIds(tasks).Any(IsSnapshotKey))
            {
                throw new ConfigException(Messages.HelperLocalOnly);
            }
            if (tasks.Any(t => t.Application is not null) || (allAccounts && _tasks.Tasks.Any(IsProtected))
                || (ids.Count != 0 && ids.Count != tasks.Count))
            {
                throw new ConfigException(Messages.ExportLocalTasks);
            }
            return ([.. tasks.Select(t => t.Clone())], GetCredentials());
        }
    }

    private void CheckTransferRevision(long? expected)
    {
        if (expected is not null && _tasks.ConfigRevision != expected)
        {
            throw new ConfigException(Messages.TransferChanged) { IsConflict = true };
        }
    }

    /// <summary>The saved task versions and their configuration revision at one instant, without copying task settings.</summary>
    public (long ConfigRevision, Dictionary<string, int> Tasks) GetTaskRevisions()
    {
        lock (_lock)
        {
            var revisions = new Dictionary<string, int>(_tasks.Tasks.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var task in _tasks.Tasks)
            {
                revisions.TryAdd(task.Id, task.Revision);
            }
            return (_tasks.ConfigRevision, revisions);
        }
    }

    public TaskDefinition? GetTask(string taskId)
    {
        lock (_lock)
        {
            return Find(taskId)?.Clone();
        }
    }

    /// <summary>The name of a task without a copy of it (for the lines of the log), or null when there is none.</summary>
    public string? GetTaskName(string taskId)
    {
        lock (_lock)
        {
            return Find(taskId)?.Name;
        }
    }

    /// <summary>The id of the first task with this name, or null.</summary>
    public string? FindTaskId(string name)
    {
        lock (_lock)
        {
            return _tasks.Tasks.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal))?.Id;
        }
    }

    /// <summary>Creates or replaces a task.</summary>
    /// <param name="baseRevision">The revision the editor started from; null for a new task.</param>
    /// <param name="updatedBy"><c>local:DOMAIN\user</c> (A.9).</param>
    /// <exception cref="ConfigException">The task is not valid, or was changed meanwhile.</exception>
    public TaskChange SaveTask(TaskDefinition task, int? baseRevision, string updatedBy, DateTimeOffset now) =>
        SaveTaskCore(task, baseRevision, updatedBy, now, TaskAuthority.Ordinary);

    // Only the local application approval endpoint calls this. The task left on disk deliberately
    // has no executable sources. Even a client ignoring the reference refuses an empty task.
    public TaskChange SaveApplication(TaskDefinition task, int? baseRevision, long expectedConfigRevision, string updatedBy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_lock)
        {
            CheckConfigRevision(expectedConfigRevision);
            bool strict = ApplicationPolicy.IsStrict(task.Application);
            if (task.Application is not { } reference || !strict && !ApplicationPolicy.IsLogical(reference)
                || !Guid.TryParseExact(task.Id, "D", out _)
                || task.Sources is not { Count: 0 } || task.DbServers is not { Count: 0 } || task.BackupType != BackupTypes.Full
                || task.Events is not { Pre.Count: 0, Post.Count: 0 }
                || ApplicationTargets.FromLocal(task.Destinations) is not { } targets || !targets.Matches(task.Destinations)
                || ApplicationPolicy.RequiresManualApproval(reference)
                    && task.Schedule is not { Type: ScheduleTypes.Manual, CatchUp: false }
                || strict && task.Vss is not { Enabled: true, OnFailure: VssFailureActions.Abort }
                || Find(task.Id)?.Application is { } previous
                    && !(strict ? ApplicationPolicy.IsStrict(previous) : ApplicationPolicy.IsLogical(previous))
                || (reference.CredentialId is { } id && FindCredential(id)?.Credential.Kind != CredentialKinds.Db)
                || (baseRevision is null && _tasks.Tasks.Count(t => t.Application is not null) >= 128)
                || _tasks.Tasks.Any(t => !string.Equals(t.Id, task.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.Name, task.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                throw new ConfigException(Messages.NotAllowed);
            }
            return SaveTaskCore(task, baseRevision, updatedBy, now, TaskAuthority.Application);
        }
    }

    // Both preview and commit take this path under _lock. Only a fresh approval can change
    // a protected task. In particular removing the reference from the submitted copy is not an edit.
    private (TaskDefinition Copy, TaskDefinition? Existing) PrepareTask(TaskDefinition task, int? baseRevision, TaskAuthority authority)
    {
        if (!MatchesAuthority(task, authority))
        {
            throw ProtectedTaskError(task);
        }
        var copy = task.Clone();
        if (authority == TaskAuthority.WorkspaceDatabase && !WorkspaceDatabasePolicy.IsTask(copy))
        {
            // Legacy normalization fixes missing or duplicate ids and removes empty database names.
            // A reviewed database selection must already be unambiguous before any such repairs.
            throw new ConfigException(Messages.NotAllowed);
        }
        Normalize(copy);
        Validate(copy, authority: authority);
        var existing = Find(copy.Id);
        if (existing is not null && baseRevision is null)
        {
            throw new ConfigException(Messages.Format(Messages.ConfigTaskExists, existing.Name)) { IsConflict = true };
        }

        if (existing is null && baseRevision is not null)
        {
            throw new ConfigException(Messages.ConfigTaskGone) { IsNotFound = true };
        }

        if (existing is not null && existing.Revision != baseRevision)
        {
            throw new ConfigException(Messages.Format(Messages.ConfigTaskChanged, existing.UpdatedBy ?? "?")) { IsConflict = true };
        }

        return (copy, existing);
    }

    private static int NextTaskRevision(long previous)
    {
        if (previous is < 0 or >= int.MaxValue)
        {
            throw new ConfigException(ServerTaskRevision.Conflict) { IsConflict = true };
        }
        return (int)previous + 1;
    }

    private TaskChange SaveTaskCore(TaskDefinition task, int? baseRevision, string updatedBy, DateTimeOffset now, TaskAuthority authority,
        Action<TaskDefinition>? beforeWrite = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_lock)
        {
            var (copy, existing) = PrepareTask(task, baseRevision, authority);
            copy.ImportStamp = existing?.ImportStamp ?? 0;
            copy.Revision = NextTaskRevision(existing?.Revision ?? 0);
            copy.UpdatedAt = Truncate(now);
            copy.UpdatedBy = updatedBy;
            var tasks = new List<TaskDefinition>(_tasks.Tasks);
            int index = existing is null ? -1 : tasks.IndexOf(existing);
            if (index >= 0)
            {
                tasks[index] = copy;
            }
            else
            {
                tasks.Add(copy);
            }

            if (beforeWrite is not null)
            {
                var previous = _tasks;
                beforeWrite(copy.Clone());
                if (!ReferenceEquals(previous, _tasks))
                {
                    throw new ConfigException(Messages.NotAllowed) { IsConflict = true };
                }
            }
            WriteTasks(tasks);
            return new TaskChange(copy.Clone(), existing?.Clone());
        }
    }

    /// <summary>Removes a task. Its copies in the destinations stay where they are.</summary>
    /// <returns>The removed task, or null if there was none.</returns>
    public TaskDefinition? DeleteTask(string taskId, bool allowApplication = false, bool allowWorkspaceDatabase = false,
        ServerTaskRevision? panelRevision = null)
    {
        lock (_lock)
        {
            var existing = Find(taskId);
            if (existing is null)
            {
                return null;
            }

            if (IsWorkspaceDatabaseTask(existing) ? !allowWorkspaceDatabase || existing.Id != taskId
                : IsProtected(existing) && !allowApplication)
            {
                throw ProtectedTaskError(existing);
            }
            panelRevision?.RequireMatch(existing);
            WriteTasks([.. _tasks.Tasks.Where(t => !ReferenceEquals(t, existing))],
                _tasks.TemplateLinks?.Where(link => link is not null && !string.Equals(link.TaskId, existing.Id, StringComparison.OrdinalIgnoreCase)).ToList(),
                WithoutTemplateHistory(existing.Id), deleted: existing);
            return existing.Clone();
        }
    }

    /// <summary>Adds imported tasks and their accounts in one go (sections 9 and 9a).</summary>
    /// <param name="keepIds">
    /// False (Cobian Backup): every task and account is new; a task whose id is taken gets a new one. True (a file of
    /// exported tasks): ids are kept, so the sets made before are found again. A task with an id already here replaces it;
    /// an account with an id already here stays as it is and only takes a secret it does not have.
    /// </param>
    /// <param name="cloudApps">Optional cloud drive applications from the same export, applied only after validation.</param>
    /// <param name="expectedConfigRevision">The review must still match the tasks and accounts on this computer.</param>
    public List<TaskChange> Import(IReadOnlyList<TaskDefinition> tasks, IReadOnlyList<(Credential Credential, string? Password)> credentials,
        string updatedBy, DateTimeOffset now, bool keepIds = false, Cloud.CloudAppsFile? cloudApps = null, long? expectedConfigRevision = null)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(credentials);
        lock (_lock)
        {
            CheckTransferRevision(expectedConfigRevision);
            // Even a task-only import writes credentials. Reject a blocked store before TakeCloudApps can change it.
            EnsureCredentialWritesAllowed();
            var stored = new List<StoredCredential>(_credentials.Credentials);
            foreach (var (credential, password) in credentials)
            {
                var copy = CopyCredential(credential);
                ValidateCredential(copy);
                if (IsSnapshotKey(copy) || IsSnapshotKey(copy.Id))
                {
                    throw new ConfigException(Messages.HelperLocalOnly);
                }
                if (ProtectedCredential(copy.Id))
                {
                    throw new ConfigException(Messages.NotAllowed);
                }
                int index = stored.FindIndex(c => string.Equals(c.Credential.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    stored.Add(Protect(copy, password));
                    continue;
                }

                var existing = stored[index];
                if (!keepIds || existing.Credential.Kind != copy.Kind)
                {
                    throw new ConfigException(Messages.Format(Messages.ConfigCredentialExists, copy.DisplayName)) { IsConflict = true };
                }

                if (existing.SecretDpapi is null && !string.IsNullOrEmpty(password))
                {
                    // Older clients may send a file password for an unrelated login with the same id.
                    if (!Transfer.TaskImport.SameRecipient(copy, existing.Credential))
                    {
                        throw new ConfigException(Messages.TransferAccountConflict) { IsConflict = true };
                    }
                    stored[index] = Protect(CopyCredential(existing.Credential), password);
                }
            }

            var known = AccountKinds(stored);
            var list = new List<TaskDefinition>(_tasks.Tasks);
            var changes = new List<TaskChange>();
            var imported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var task in tasks)
            {
                if (IsWorkspaceDatabaseTask(task))
                {
                    throw new ConfigException(Messages.WorkspaceDbProtected);
                }
                var copy = task.Clone();
                Normalize(copy);
                Validate(copy, known);
                // Old clients omit credentials that already have a secret. Check their type even when
                // no CredentialInput was sent, so importing an SFTP destination cannot reuse an FTP login.
                if (keepIds && (copy.Destinations.Any(d => d.CredentialId is { } id
                        && DestinationKinds.CredentialKind(d.Kind) is { } kind && known[id] != kind)
                    || copy.Sources.Any(s => s.Kind == SourceKinds.Unc && s.CredentialId is { } id && known[id] != CredentialKinds.Windows)
                    || copy.DbServers.Any(d => d.CredentialId is { } id && known[id] != CredentialKinds.Db)))
                {
                    throw new ConfigException(Messages.TransferAccountKind) { IsConflict = true };
                }
                int index = list.FindIndex(t => string.Equals(t.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
                var previous = keepIds && index >= 0 && !imported.Contains(copy.Id) ? list[index] : null;
                if (previous is null && index >= 0)
                {
                    copy.Id = TaskDefinition.NewId();
                }

                imported.Add(copy.Id);
                // Re-import after deletion must not reuse revision one of the same ID. Do not trust the file's counter.
                long floor = keepIds && previous is null ? Math.Max(_tasks.ConfigRevision,
                    _tasks.DeletedTaskRevisions?.GetValueOrDefault(copy.Id.ToLowerInvariant()) ?? 0) : 0;
                copy.Revision = NextTaskRevision(previous?.Revision ?? floor);
                copy.ImportStamp = checked(_tasks.ConfigRevision + 1);
                copy.UpdatedAt = Truncate(now);
                copy.UpdatedBy = updatedBy;
                if (previous is not null)
                {
                    list[index] = copy;
                }
                else
                {
                    list.Add(copy);
                }

                changes.Add(new TaskChange(copy.Clone(), previous?.Clone()));
            }

            if (keepIds && cloudApps is not null)
            {
                TakeCloudApps(cloudApps);
            }
            // Accounts first: a task must never point to an account that is not stored.
            WriteCredentials(stored, bump: false);
            WriteTasks(list);
            return changes;
        }
    }

    // ---- Settings ----------------------------------------------------------------------------------------------

    public AgentSettings GetSettings()
    {
        lock (_lock)
        {
            return CopySettings(_settings);
        }
    }

    /// <exception cref="ConfigException">A value is out of range.</exception>
    public void SaveSettings(AgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_lock)
        {
            var copy = CopySettings(settings);
            // The program password is set through its own dialog (stage 5), never by a plain settings save.
            copy.ProgramPasswordHash = _settings.ProgramPasswordHash;

            // The server address changes only with the registration code (server.connect, server.reset).
            copy.ServerUrl = _settings.ServerUrl;
            copy.HeartbeatIntervalS = _settings.HeartbeatIntervalS;
            // Setting the update channel is a separate administrator request.
            copy.ProgramUpdateChannel = _settings.ProgramUpdateChannel;
            if (copy.LogRetentionDays is < 1 or > 3650)
            {
                throw new ConfigException(Messages.Format(Messages.ConfigBadRetentionDays, 1, 3650));
            }

            if (copy.HistoryRetentionDays is < 1 or > 3650)
            {
                throw new ConfigException(Messages.Format(Messages.ConfigBadHistoryDays, 1, 3650));
            }

            if (copy.DefaultLogLevel is not (LogLevels.Summary or LogLevels.Files))
            {
                copy.DefaultLogLevel = LogLevels.Summary;
            }

            if (!TrayModes.IsKnown(copy.TrayMode))
            {
                copy.TrayMode = TrayModes.Full;
            }

            if (!Themes.IsKnown(copy.Theme))
            {
                copy.Theme = Themes.Auto;
            }

            WriteJson(SettingsFileName, copy, ConfigJsonContext.Default.AgentSettings);
            _settings = copy;
            BumpRevision();
        }
    }

    /// <summary>Changes the channel atomically with respect to other settings and to a site connection.</summary>
    public bool TrySetProgramUpdateChannel(string channel)
    {
        lock (_lock)
        {
            if (_settings.ServerUrl is not null)
            {
                return false;
            }

            if (_settings.ProgramUpdateChannel != channel)
            {
                var copy = CopySettings(_settings);
                copy.ProgramUpdateChannel = channel;
                WriteJson(SettingsFileName, copy, ConfigJsonContext.Default.AgentSettings);
                _settings = copy;
                BumpRevision();
            }

            return true;
        }
    }

    /// <summary>Sets the program password (section 4) as a hash of A.2, or removes it (null).</summary>
    public void SetProgramPasswordHash(string? hash)
    {
        lock (_lock)
        {
            WriteProgramPasswordHash(hash);
        }
    }

    /// <summary>Only replace the password that the caller was authorized to change, including the first set.</summary>
    public bool TrySetProgramPasswordHash(string? expected, string? hash)
    {
        lock (_lock)
        {
            if (_settings.ProgramPasswordHash != expected)
            {
                return false;
            }
            WriteProgramPasswordHash(hash);
            return true;
        }
    }

    private void WriteProgramPasswordHash(string? hash)
    {
        if (hash is not null && !IsPasswordHash(hash))
        {
            throw new ArgumentException("Not a program password hash.", nameof(hash));
        }

        var copy = CopySettings(_settings);
        copy.ProgramPasswordHash = hash;
        WriteJson(SettingsFileName, copy, ConfigJsonContext.Default.AgentSettings);
        _settings = copy;
        BumpRevision();
    }

    // ---- Credentials -------------------------------------------------------------------------------------------

    /// <summary>The stored accounts, without secrets.</summary>
    public List<Credential> GetCredentials()
    {
        lock (_lock)
        {
            return [.. _credentials.Credentials.Select(c => CopyCredential(c.Credential))];
        }
    }

    public Credential? GetCredential(string credentialId)
    {
        lock (_lock)
        {
            CheckTemplateAccounts();
            return FindCredential(credentialId) is { } stored ? CopyCredential(stored.Credential) : null;
        }
    }

    /// <summary>Creates or changes an account.</summary>
    /// <param name="password">The new password; null keeps the stored one.</param>
    public Credential SaveCredential(Credential credential, string? password)
    {
        ArgumentNullException.ThrowIfNull(credential);
        lock (_lock)
        {
            var copy = CopyCredential(credential);
            ValidateCredential(copy);
            var list = new List<StoredCredential>(_credentials.Credentials);
            var existing = FindCredential(copy.Id);
            if (IsSnapshotKey(copy) || ProtectedCredential(copy.Id))
            {
                throw new ConfigException(Messages.NotAllowed);
            }
            if ((copy.Kind == CredentialKinds.SshKey || existing?.Credential.Kind == CredentialKinds.SshKey)
                && (copy.Kind != existing?.Credential.Kind || password is not null
                    || copy.PublicKey is not null && copy.PublicKey != existing?.Credential.PublicKey))
            {
                // The private key is made by the agent and never comes in from outside (CUSTOS-remote-pull.md 4.1).
                throw new ConfigException(Messages.ConfigSshKeyOnlyMade);
            }

            if ((CredentialKinds.IsCloud(copy.Kind) || CredentialKinds.IsCloud(existing?.Credential.Kind))
                && (existing?.Credential.Kind != copy.Kind || password is not null))
            {
                // A cloud account is connected through the browser only (section 6.3): its token never comes in here.
                throw new ConfigException(Messages.CloudAccountOnlyConnected);
            }

            StoredCredential updated;
            if (existing is not null && copy.PublicKey is null)
            {
                // The editor of an account does not send the public key of an SSH key back.
                copy.PublicKey = existing.Credential.PublicKey;
            }

            if (existing is not null)
            {
                // Which application issued a token is known here only.
                copy.ClientId = existing.Credential.ClientId;
            }

            if (existing is not null && password is null)
            {
                copy.HasSecret = existing.SecretDpapi is not null;
                updated = new StoredCredential { Credential = copy, SecretDpapi = existing.SecretDpapi, CloudIdentity = existing.CloudIdentity };
            }
            else
            {
                updated = Protect(copy, password);
            }

            int index = existing is null ? -1 : list.IndexOf(existing);
            if (index >= 0)
            {
                list[index] = updated;
            }
            else
            {
                list.Add(updated);
            }

            WriteCredentials(list);
            return CopyCredential(updated.Credential);
        }
    }

    /// <exception cref="ConfigException">A task still uses the account.</exception>
    public bool DeleteCredential(string credentialId)
    {
        lock (_lock)
        {
            var existing = FindCredential(credentialId);
            if (existing is null)
            {
                return false;
            }

            var users = _tasks.Tasks.Where(t => UsesCredential(t, credentialId)).Select(t => t.Name).ToList();
            if (users.Count > 0)
            {
                throw new ConfigException(Messages.Format(Messages.ConfigCredentialInUse, existing.Credential.DisplayName, string.Join(", ", users)));
            }

            WriteCredentials([.. _credentials.Credentials.Where(c => !ReferenceEquals(c, existing))]);
            return true;
        }
    }

    /// <summary>The password of an account, or null if it has none.</summary>
    /// <exception cref="ConfigException">No such account, or its password cannot be decrypted on this machine.</exception>
    public string? GetPassword(string credentialId) => ReadSecret(credentialId, ssh: false);

    private string? ReadSecret(string credentialId, bool ssh)
    {
        StoredCredential stored;
        lock (_lock)
        {
            CheckTemplateAccounts();
            stored = FindCredential(credentialId) ?? throw new ConfigException(Messages.CredentialNotFound) { IsNotFound = true };
            if (ssh ? stored.Credential.Kind != CredentialKinds.SshKey : IsSnapshotKey(stored.Credential))
            {
                throw new ConfigException(Messages.NotAllowed);
            }
        }

        if (stored.SecretDpapi is null)
        {
            return null;
        }

        try
        {
            byte[] secret = _protector.Unprotect(Convert.FromBase64String(stored.SecretDpapi));
            try
            {
                return Encoding.UTF8.GetString(secret);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigException(Messages.Format(Messages.CredentialUnreadable, stored.Credential.DisplayName), ex);
        }
    }

    /// <summary>
    /// Makes a new Ed25519 key for a Linux server (CUSTOS-remote-pull.md 4.1). The private part is stored like a
    /// password, under DPAPI, and never leaves the agent; the public one is in <see cref="Credential.PublicKey"/>.
    /// </summary>
    /// <param name="user">The account on the server, as people see it ("custos@vps.example.org").</param>
    /// <param name="comment">The comment of the key in authorized_keys (which agent it belongs to).</param>
    public Credential CreateSshKey(string user, string comment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        byte[] seed = SshKeys.NewSeed();
        try
        {
            var credential = new Credential
            {
                Kind = CredentialKinds.SshKey,
                User = user.Trim(),
                PublicKey = SshKeys.PublicKeyLine(seed, comment),
            };
            lock (_lock)
            {
                var stored = Protect(credential, Convert.ToBase64String(seed));
                WriteCredentials([.. _credentials.Credentials, stored]);
                return CopyCredential(stored.Credential);
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>The private key of an SSH key account (its 32-byte seed).</summary>
    /// <exception cref="ConfigException">No such key, or it cannot be decrypted on this machine.</exception>
    public byte[] GetSshKey(string credentialId)
    {
        string? secret = ReadSecret(credentialId, ssh: true);
        try
        {
            byte[] seed = secret is null ? [] : Convert.FromBase64String(secret);
            return seed.Length == SshKeys.SeedLength ? seed : throw new ConfigException(Messages.RemoteKeyMissing);
        }
        catch (FormatException ex)
        {
            throw new ConfigException(Messages.RemoteKeyMissing, ex);
        }
    }

    // Bind approval to the existing protected account, including changes between preview and confirm.
    // No password is decrypted here. The stamp is used only in the machine-local approval.
    public string? ApplicationAccountStamp(string? id)
    {
        lock (_lock)
        {
            if (id is null || FindCredential(id) is not { } entry)
            {
                return null;
            }
            string input = string.Join('\0', entry.Credential.Id, entry.Credential.Kind, entry.Credential.User,
                entry.Credential.Domain, entry.SecretDpapi);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        }
    }

    private bool ApplicationUsesCredential(string credentialId) =>
        _tasks.Tasks.Any(t => string.Equals(t.Application?.CredentialId, credentialId, StringComparison.OrdinalIgnoreCase));

    public static bool UsesCredential(TaskDefinition task, string credentialId)
    {
        ArgumentNullException.ThrowIfNull(task);
        return string.Equals(task.Application?.CredentialId, credentialId, StringComparison.OrdinalIgnoreCase)
            || task.Sources.Any(s => string.Equals(s.CredentialId, credentialId, StringComparison.OrdinalIgnoreCase))
            || task.Destinations.Any(d => string.Equals(d.CredentialId, credentialId, StringComparison.OrdinalIgnoreCase))
            || string.Equals(task.Archive.PasswordCredentialId, credentialId, StringComparison.OrdinalIgnoreCase)
            || task.DbServers.Any(d => string.Equals(d.CredentialId, credentialId, StringComparison.OrdinalIgnoreCase));
    }

    // ---- Plumbing ----------------------------------------------------------------------------------------------

    private TaskDefinition? Find(string taskId) =>
        _tasks.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.OrdinalIgnoreCase));

    private StoredCredential? FindCredential(string credentialId) =>
        _credentials.Credentials.FirstOrDefault(c => string.Equals(c.Credential.Id, credentialId, StringComparison.OrdinalIgnoreCase));

    // Import and Monitor can supply accounts and a task in the same request. Their kinds
    // must be checked against the accounts about to be written, including the new ones.
    private static Dictionary<string, string> AccountKinds(IEnumerable<StoredCredential> accounts)
    {
        var kinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts)
        {
            kinds.TryAdd(account.Credential.Id, account.Credential.Kind);
        }

        return kinds;
    }

    private void Validate(TaskDefinition task, Dictionary<string, string>? knownCredentials = null, TaskAuthority authority = TaskAuthority.Ordinary)
    {
        ValidateAuthority(task, authority);

        if (string.IsNullOrWhiteSpace(task.Name))
        {
            throw new ConfigException(Messages.ConfigNameRequired);
        }

        if (task.Name.Length > 200)
        {
            throw new ConfigException(Messages.Format(Messages.ConfigNameTooLong, 200));
        }

        knownCredentials ??= AccountKinds(_credentials.Credentials);
        var referenced = task.Sources.Select(s => s.CredentialId).Concat(task.Destinations.Select(d => d.CredentialId))
            .Concat(task.DbServers.Select(d => d.CredentialId)).OfType<string>();
        foreach (string id in referenced)
        {
            if (!knownCredentials.ContainsKey(id))
            {
                throw new ConfigException(Messages.Format(Messages.ConfigCredentialMissing, id));
            }
        }

        if (task.Archive.Encrypt && task.Archive.Format != ArchiveFormats.None &&
            (task.Archive.PasswordCredentialId is { } password ? knownCredentials.GetValueOrDefault(password) != CredentialKinds.ArchivePassword : task.Enabled))
        {
            throw new ConfigException(Messages.ArchivePasswordNotSet);
        }

        foreach (var server in task.DbServers)
        {
            ValidateDbServer(server);
            if (DbEngines.IsBinary(server.Engine) &&
                (server.CredentialId is { } dbId ? knownCredentials[dbId] != CredentialKinds.Db || server.Engine == DbEngines.Sqlite
                    : server.Engine is DbEngines.Firebird or DbEngines.Oracle))
            {
                throw new ConfigException(Messages.DbAccountMissing);
            }
        }

        if (task.Sources.Any(s => s.Kind == SourceKinds.Ssh))
        {
            ValidateRemote(task, knownCredentials);
        }

        var schedule = task.Schedule;
        foreach (string time in schedule.Times)
        {
            if (ScheduleCalculator.ParseTime(time) is null)
            {
                throw new ConfigException(Messages.Format(Messages.ConfigBadTime, time));
            }
        }

        if (schedule.Type == ScheduleTypes.Interval && schedule.IntervalMinutes is < 1 or > 1440)
        {
            throw new ConfigException(Messages.Format(Messages.ConfigBadInterval, 1, 1440));
        }

        // Disabled imports may need editing. An enabled schedule must actually run.
        // Empty daily and interval filters mean every day, but invalid days must not
        // silently turn into every day when the scheduler filters them out.
        if (task.Enabled && schedule.Type != ScheduleTypes.Manual)
        {
            if (schedule.Type is ScheduleTypes.Daily or ScheduleTypes.Weekly or ScheduleTypes.Interval
                && schedule.DaysOfWeek.Any(day => day is < 1 or > 7))
            {
                throw new ConfigException(Messages.ConfigBadWeekday);
            }

            if (schedule.Type == ScheduleTypes.Monthly && schedule.DaysOfMonth.Any(day => day is not (-1 or (>= 1 and <= 31))))
            {
                throw new ConfigException(Messages.ConfigBadMonthDay);
            }

            if (!ScheduleCalculator.HasSlots(schedule))
            {
                throw new ConfigException(Messages.ConfigNoSlots);
            }
        }

        if (task.Retention.KeepFull < 1)
        {
            throw new ConfigException(Messages.ConfigBadKeepFull);
        }

        if (task.BackupType == BackupTypes.Mirror && task.Archive.Format != ArchiveFormats.None)
        {
            throw new ConfigException(Messages.MirrorNeedsPlainFiles);
        }

        if (task.Archive.SevenZipThreads is < 1 or > SevenZipCompression.MaxThreads)
        {
            throw new ConfigException(Messages.Format(Messages.ConfigSevenZipThreads, SevenZipCompression.MaxThreads));
        }

        if (task.Archive.SevenZipDictionaryBytes is { } dictionary && !SevenZipCompression.IsDictionarySize(dictionary))
        {
            throw new ConfigException(Messages.ConfigSevenZipDictionary);
        }

        foreach (var destination in task.Destinations.Where(d => DestinationKinds.IsCloudDrive(d.Kind)))
        {
            if (task.BackupType == BackupTypes.Mirror)
            {
                throw new ConfigException(Messages.Format(Messages.CloudNoMirror, Destinations.DestinationStores.Label(destination)));
            }

            // A cloud destination logs in with an account of its own service only.
            if (destination.CredentialId is { } account && knownCredentials[account] != DestinationKinds.CredentialKind(destination.Kind))
            {
                throw new ConfigException(Messages.Format(Messages.CloudWrongAccount, Destinations.DestinationStores.Label(destination)));
            }
        }

        if (task.Retention.Mode == RetentionModes.Age && task.Retention.MaxAgeDays < 1)
        {
            throw new ConfigException(Messages.ConfigBadMaxAge);
        }

        var gfs = task.Retention.Gfs;
        if (task.Retention.Mode == RetentionModes.Gfs && (gfs.Daily < 0 || gfs.Weekly < 0 || gfs.Monthly < 0 || gfs.Daily + gfs.Weekly + gfs.Monthly == 0))
        {
            throw new ConfigException(Messages.ConfigBadGfs);
        }

        // Check the combination with the same rules as a run (e.g. 7z needs seeking,
        // a protected destination needs separate sets). Incomplete drafts can still be edited.
        if (task.Enabled && task.Destinations.Count != 0 && (task.Sources.Count != 0 || task.DbServers.Count != 0))
        {
            try
            {
                BackupEngine.CheckSupported(task);
            }
            catch (BackupException ex)
            {
                throw new ConfigException(ex.Message, ex);
            }
        }
    }

    private static void ValidateDbServer(TaskDatabaseServer server)
    {
        if (DbProviderSettings.Problem(server) is { } problem)
        {
            throw new ConfigException(problem);
        }
        if (server.Engine == DbEngines.Sqlite)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(server.BinDir))
        {
            throw new ConfigException(Messages.ConfigDbBinDirRequired);
        }

        if (string.IsNullOrWhiteSpace(server.Host) || server.Host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new ConfigException(Messages.ConfigDbHostRequired);
        }

        if (server.Port is < 1 or > 65535)
        {
            throw new ConfigException(Messages.Format(Messages.ConfigDbBadPort, 1, 65535));
        }

        if (!server.AllDatabases && server.Include.Count == 0)
        {
            throw new ConfigException(Messages.ConfigDbNothingChosen);
        }
    }

    /// <summary>A task with a Linux server as its source (CUSTOS-remote-pull.md 4.1).</summary>
    private static void ValidateRemote(TaskDefinition task, Dictionary<string, string> knownCredentials)
    {
        if (task.Sources.Count != 1)
        {
            throw new ConfigException(Messages.RemoteOnlySource);
        }

        if (task.BackupType == BackupTypes.Mirror)
        {
            throw new ConfigException(Messages.RemoteNoMirror);
        }

        if (task.DbServers.Count > 0)
        {
            throw new ConfigException(Messages.RemoteNoDbServers);
        }

        var source = task.Sources[0];
        if (string.IsNullOrWhiteSpace(source.Host) || source.Host.Length > 253 || source.Host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '@' or '/' or '\\'))
        {
            throw new ConfigException(Messages.ConfigSshHostRequired);
        }

        if (source.Port is < 1 or > 65535)
        {
            throw new ConfigException(Messages.Format(Messages.ConfigDbBadPort, 1, 65535));
        }

        if (string.IsNullOrWhiteSpace(source.User) || source.User.Length > 32 || source.User.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '@' or ':'))
        {
            throw new ConfigException(Messages.ConfigUserRequired);
        }

        if (string.IsNullOrEmpty(source.CredentialId) || knownCredentials[source.CredentialId] != CredentialKinds.SshKey)
        {
            throw new ConfigException(Messages.ConfigSshKeyRequired);
        }

        if (source.HostKeySha256 is not null && !SshKeys.IsFingerprint(source.HostKeySha256))
        {
            throw new ConfigException(Messages.Format(Messages.ConfigSshBadHostKey, source.HostKeySha256));
        }

        if (source.SpeedLimitKbps is < 0)
        {
            throw new ConfigException(Messages.ConfigSshBadSpeed);
        }

        if (!HelperSetup.IsValidFrom(source.OfficeIp))
        {
            throw new ConfigException(Messages.Format(Messages.ConfigSshBadOfficeIp, source.OfficeIp));
        }

        if (source.Helper is { } helper && HelperSetup.Problem(helper) is { } problem)
        {
            throw new ConfigException(problem);
        }

        if (source.Databases is { } databases)
        {
            foreach (string key in databases.Exclude.Concat(databases.Include))
            {
                if (!RemoteDatabaseChoice.TrySplit(key, out _, out string name) || !HelperClient.DatabaseName().IsMatch(name))
                {
                    throw new ConfigException(Messages.Format(Messages.ConfigSshBadDatabase, key));
                }
            }

            if (!databases.AllDatabases && databases.Include.Count == 0)
            {
                throw new ConfigException(Messages.ConfigDbNothingChosen);
            }
        }
    }

    private static void ValidateCredential(Credential credential)
    {
        if (string.IsNullOrWhiteSpace(credential.User))
        {
            throw new ConfigException(Messages.ConfigUserRequired);
        }
    }

    /// <summary>Fills in what an older or hand-written file may lack, so the rest of the program can rely on it.</summary>
    private static void Normalize(TaskDefinition task)
    {
        task.Name = (task.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(task.Id))
        {
            task.Id = TaskDefinition.NewId();
        }

        task.Sources ??= [];
        task.Destinations ??= [];
        task.Filters ??= new TaskFilters();
        task.Schedule ??= new ScheduleOptions();
        task.Schedule.Times ??= [];
        task.Schedule.DaysOfWeek ??= [];
        task.Schedule.DaysOfMonth ??= [];
        task.Retention ??= new RetentionOptions();
        task.Retention.Gfs ??= new GfsOptions();
        task.MirrorMode = task.BackupType != BackupTypes.Mirror ? null
            : task.MirrorMode == MirrorModes.Safe ? MirrorModes.Safe : MirrorModes.Exact;
        task.Layout ??= new LayoutOptions();
        task.Archive ??= new ArchiveOptions();
        task.Copy ??= new CopyOptions();
        task.Copy.ReadRetries = Math.Clamp(task.Copy.ReadRetries, 0, 5);
        UniqueIds(task.Sources, s => s.Id, (s, id) => s.Id = id);
        UniqueIds(task.Destinations, d => d.Id, (d, id) => d.Id = id);
        foreach (var destination in task.Destinations)
        {
            destination.ServerFingerprint = string.IsNullOrWhiteSpace(destination.ServerFingerprint) ? null : destination.ServerFingerprint.Trim();
            destination.ObjectLockDays = destination.Kind == DestinationKinds.S3 ? Math.Clamp(destination.ObjectLockDays, 0, 36500) : 0;
            destination.ObjectLockMode = destination.ObjectLockDays > 0 && destination.ObjectLockMode is ObjectLockModes.Governance or ObjectLockModes.Compliance
                ? destination.ObjectLockMode
                : null;
            destination.PartMb = DestinationKinds.IsCloudDrive(destination.Kind) ? Math.Clamp(destination.PartMb, 0, 1_000_000) : 0;
            destination.WormDays = DestinationKinds.IsFileSystem(destination.Kind) ? Math.Clamp(destination.WormDays, 0, 36500) : 0;
            destination.WormLockHours = destination.WormDays > 0 ? Math.Clamp(destination.WormLockHours, 0, WormSettings.MaxLockHours) : 0;
        }

        task.DbServers ??= [];
        foreach (var server in task.DbServers)
        {
            server.Engine = (server.Engine ?? string.Empty).Trim().ToLowerInvariant();
            server.BinDir = (server.BinDir ?? string.Empty).Trim();
            server.Host = string.IsNullOrWhiteSpace(server.Host) ? "127.0.0.1" : server.Host.Trim();
            server.Exclude = [.. (server.Exclude ?? []).Where(n => !string.IsNullOrEmpty(n))];
            server.Include = [.. (server.Include ?? []).Where(n => !string.IsNullOrEmpty(n))];
            server.DataDir = string.IsNullOrWhiteSpace(server.DataDir) ? null : server.DataDir;
        }

        UniqueIds(task.DbServers, d => d.Id, (d, id) => d.Id = id);
        foreach (var source in task.Sources.Where(s => s?.Databases is not null))
        {
            var databases = source.Databases!;
            databases.Exclude = [.. (databases.Exclude ?? []).Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal)];
            databases.Include = [.. (databases.Include ?? []).Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal)];
        }
    }

    private static void RepairImportedMasks(List<string>? masks)
    {
        if (masks is null)
        {
            return;
        }

        // Existing tasks have no import marker. Limit the repair to the old Cobian suffix on wildcard masks.
        for (int i = 0; i < masks.Count; i++)
        {
            if (masks[i] is { } stored && CobianListParser.TryReadUnconditionalMask(stored, out string mask)
                && (mask.Contains('*', StringComparison.Ordinal) || mask.Contains('?', StringComparison.Ordinal)))
            {
                masks[i] = mask;
            }
        }
    }

    private static void UniqueIds<T>(List<T> items, Func<T, string> get, Action<T, string> set)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            string id = get(item);
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
            {
                id = TaskDefinition.NewId();
                set(item, id);
                seen.Add(id);
            }
        }
    }

    private StoredCredential Protect(Credential credential, string? password)
    {
        EnsureCredentialWritesAllowed();
        credential.HasSecret = !string.IsNullOrEmpty(password);
        string? secret = null;
        if (!string.IsNullOrEmpty(password))
        {
            byte[] data = Encoding.UTF8.GetBytes(password);
            try
            {
                secret = Convert.ToBase64String(_protector.Protect(data));
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                throw new ConfigException(Messages.CredentialNotSaved, ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }

        return new StoredCredential { Credential = credential, SecretDpapi = secret };
    }

    private void WriteTasks(List<TaskDefinition> tasks, List<TemplateTaskLink>? templateLinks = null,
        Dictionary<string, ProtectedTemplateHistory>? templateHistory = null, TaskDefinition? deleted = null)
    {
        templateLinks ??= _tasks.TemplateLinks;
        var imported = tasks.Where(t => t.ImportStamp != 0).Select(t => t.Id)
            .Except((templateLinks ?? []).OfType<TemplateTaskLink>().Select(link => link.TaskId), StringComparer.OrdinalIgnoreCase).ToList();
        long revision = checked(_tasks.ConfigRevision + 1);
        // A panel edit can advance a single task past the local counter. Keep only those exceptional IDs
        // until the counter catches up. A high revision on one task must not block importing unrelated tasks.
        var removed = _tasks.DeletedTaskRevisions?.Where(item => item.Value > revision)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, int>(StringComparer.Ordinal);
        if (deleted is not null && deleted.Revision > revision)
        {
            string key = deleted.Id.ToLowerInvariant();
            removed[key] = Math.Max(removed.GetValueOrDefault(key), deleted.Revision);
        }
        var file = new TasksFile
        {
            ConfigRevision = revision,
            Tasks = tasks,
            ImportedTaskIds = imported.Count == 0 ? null : imported,
            DeletedTaskRevisions = removed.Count == 0 ? null : removed,
            TemplateLinks = templateLinks,
            TemplateHistory = templateHistory ?? _tasks.TemplateHistory,
            CobianMasksRepaired = _tasks.CobianMasksRepaired,
            ExtensionData = _tasks.ExtensionData,
        };
        WriteJson(TasksFileName, file, ConfigJsonContext.Default.TasksFile);
        _tasks = file;
    }

    private void EnsureCredentialWritesAllowed()
    {
        if (_credentialWriteError is { } problem)
        {
            throw new ConfigException(problem);
        }
    }

    /// <param name="bump">Count it as a change of the configuration (A.4): false when the tasks are written next anyway.</param>
    private void WriteCredentials(List<StoredCredential> credentials, bool bump = true)
    {
        EnsureCredentialWritesAllowed();
        var file = new CredentialsFile { Credentials = credentials, ExtensionData = _credentials.ExtensionData };
        WriteJson(CredentialsFileName, file, ConfigJsonContext.Default.CredentialsFile);
        _credentials = file;
        if (bump)
        {
            BumpRevision();
        }
    }

    private void WriteJson<T>(string name, T value, JsonTypeInfo<T> type)
    {
        string path = Path.Combine(_directory, name);
        string temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, value, type);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
        {
            File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, path);
        }
    }

    private T? Read<T>(string name, JsonTypeInfo<T> type)
        where T : class
    {
        string path = Path.Combine(_directory, name);
        string backup = path + ".bak";
        bool credentials = name == CredentialsFileName;
        // A temporary read error must not revive an older enabled task or discard its template history.
        bool requireAccess = credentials || name == SettingsFileName || name == TasksFileName;
        bool Exists(string file) => requireAccess ? ExistsOrThrow(file) : File.Exists(file);
        if (!Exists(path))
        {
            if (!Exists(backup))
            {
                return null;
            }

            if (!TryRead(backup, type, out var restored, out _, requireAccess))
            {
                if (credentials)
                {
                    throw new IOException(Messages.CredentialFileUnavailable);
                }
                return null;
            }
            _problems.Add(Messages.Format(Messages.ConfigRestoredFromBackup, name));
            return restored;
        }

        if (TryRead(path, type, out var value, out string? error, requireAccess))
        {
            return value;
        }

        // Never start with writable empty accounts when neither copy can be read.
        T? fromBackup = null;
        bool useBackup = Exists(backup) && TryRead(backup, type, out fromBackup, out _, requireAccess);
        if (credentials && !useBackup)
        {
            throw new IOException(Messages.CredentialFileUnavailable);
        }

        // Keep the damaged file for a human to look at; never write over it.
        string kept = path + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        try
        {
            File.Move(path, kept);
        }
        catch (Exception ex) when (!requireAccess && ex is IOException or UnauthorizedAccessException)
        {
            kept = path;
        }

        if (useBackup)
        {
            _problems.Add(Messages.Format(Messages.ConfigDamagedUsedBackup, name, error, kept));
            return fromBackup;
        }

        _problems.Add(Messages.Format(Messages.ConfigDamaged, name, error, kept));
        return null;
    }

    private static bool ExistsOrThrow(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static bool TryRead<T>(string path, JsonTypeInfo<T> type, out T? value, out string? error, bool requireAccess)
        where T : class
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            value = JsonSerializer.Deserialize(stream, type);
            error = value is null ? "null" : null;
            return value is not null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException || (!requireAccess && ex is IOException or UnauthorizedAccessException))
        {
            value = null;
            error = ex.Message;
            return false;
        }
    }

    private static Credential CopyCredential(Credential credential) => new()
    {
        Id = string.IsNullOrWhiteSpace(credential.Id) ? TaskDefinition.NewId() : credential.Id,
        Kind = credential.Kind,
        User = credential.User?.Trim() ?? string.Empty,
        Domain = string.IsNullOrWhiteSpace(credential.Domain) ? null : credential.Domain.Trim(),
        HasSecret = credential.HasSecret,
        PublicKey = string.IsNullOrWhiteSpace(credential.PublicKey) ? null : credential.PublicKey.Trim(),
        ClientId = string.IsNullOrWhiteSpace(credential.ClientId) ? null : credential.ClientId.Trim(),
        ExtensionData = credential.ExtensionData is null ? null : new Dictionary<string, JsonElement>(credential.ExtensionData),
    };

    private static AgentSettings CopySettings(AgentSettings settings) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(settings, ConfigJsonContext.Default.AgentSettings), ConfigJsonContext.Default.AgentSettings)!;

    private static DateTimeOffset Truncate(DateTimeOffset time) => new(time.UtcTicks - (time.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
}
