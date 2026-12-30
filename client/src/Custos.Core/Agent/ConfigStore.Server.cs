using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Backup;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;

namespace Custos.Core.Agent;

/// <summary>A task saved by a command of the server (A.4).</summary>
/// <param name="Overwritten">The version that was replaced without the server having seen it (a conflict), or null.</param>
public sealed record ServerTaskChange(TaskDefinition Saved, TaskDefinition? Previous, TaskDefinition? Overwritten)
{
    public TaskChange Change => new(Saved, Previous);
}

/// <summary>An account sent with <c>task.upsert</c>, its secret already decrypted (A.4).</summary>
public sealed record ServerCredential(string Id, string Kind, string User, string? Domain, string Secret);

/// <summary>Older panels omit the revision. Their commands cannot authorize an imported replacement.</summary>
public readonly record struct ServerTaskRevision(int? Value)
{
    public const string Conflict = "task_revision_conflict";

    public bool Matches(TaskDefinition task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return Value is { } revision ? revision > 0 && task.Revision == revision : task.ImportStamp == 0;
    }

    internal void RequireMatch(TaskDefinition task)
    {
        if (!Matches(task))
        {
            throw new ConfigException(Conflict) { IsConflict = true };
        }
    }
}

/// <summary>Changes that come from the monitoring server and the configuration snapshot (A.4, A.6).</summary>
public sealed partial class ConfigStore
{
    /// <summary>Kinds of accounts the server may send. An SSH key is made by the agent only (CUSTOS-remote-pull.md 4.1).</summary>
    public static readonly IReadOnlySet<string> ServerCredentialKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        CredentialKinds.Windows, CredentialKinds.Ftp, CredentialKinds.Sftp, CredentialKinds.S3, CredentialKinds.WebDav,
        CredentialKinds.ArchivePassword, CredentialKinds.Db,
    };

    // Unknown keys in an installed configuration survive edits, but neither a command nor an older UI
    // may use extension data to opt in to a future permission. Debug logging requires a local administrator.
    private static bool CanChangeSetting(string name, bool localService, bool linuxDesktop) => name switch
    {
        "language" or "default_log_level" or "process_priority" or "log_retention_days" or "history_retention_days" => true,
        "debug_logging" => localService,
        "program_password_hash" or "allow_all_users_edit" => !localService && !CustosEdition.IsLinux,
        "theme" => !localService && !CustosEdition.IsLegacy && (!CustosEdition.IsLinux || linuxDesktop),
        "tray_mode" => !localService && !CustosEdition.IsLinux && !CustosEdition.IsMac,
        _ => false,
    };

    /// <summary>The heartbeat needs only local application references, never a clone of every regular task.</summary>
    public List<TaskDefinition> GetApplicationTasks()
    {
        lock (_lock)
        {
            return [.. _tasks.Tasks.Where(t => t.Application is not null).Take(ApplicationChecks.MaxTasks).Select(t => t.Clone())];
        }
    }

    /// <summary>Local IDs for filtering a heartbeat before a server has acknowledged profile support.</summary>
    public HashSet<Guid> GetProfileTaskIds()
    {
        lock (_lock)
        {
            var ids = new HashSet<Guid>();
            foreach (var task in _tasks.Tasks)
            {
                if (task.Application is { Version: 2 } && Guid.TryParseExact(task.Id, "D", out var id))
                {
                    ids.Add(id);
                }
            }
            return ids;
        }
    }

    private static bool Visible(ApplicationReference application, LinkState notes) => application.Version switch
    {
        1 => ApplicationSetCheck.Supported(application) || notes.IncludeCarbonio && ApplicationChecks.IsStrict(application),
        2 => notes.IncludeProfiles && (ApplicationSetCheck.Supported(application) || ApplicationChecks.IsStrict(application)),
        _ => false,
    };

    /// <summary>
    /// The configuration snapshot (A.6): every task, the accounts without secrets and the settings, read at one moment.
    /// </summary>
    public byte[] BuildSnapshot(LinkState notes) => BuildSnapshot(notes, linuxDesktop: false);

    public byte[] BuildSnapshot(LinkState notes, bool linuxDesktop)
    {
        ArgumentNullException.ThrowIfNull(notes);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            lock (_lock)
            {
                var hidden = _tasks.Tasks.Where(t => t.Application is { } app && !Visible(app, notes))
                    .Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                writer.WriteStartObject();
                writer.WriteNumber("config_revision", _tasks.ConfigRevision);
                writer.WriteStartArray("changed");
                foreach (var note in notes.Changed)
                {
                    if (hidden.Contains(note.TaskId))
                    {
                        continue;
                    }
                    writer.WriteStartObject();
                    writer.WriteString("task_id", note.TaskId);
                    writer.WriteNumber("revision", note.Revision);
                    writer.WriteString("updated_by", note.UpdatedBy);
                    if (note.UpdatedAt is { } at)
                    {
                        writer.WriteString("updated_at", UtcTimeConverter.ToText(at));
                    }
                    else
                    {
                        writer.WriteNull("updated_at");
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                // A.6 reports service capabilities and safe values only. Keep the password verifier,
                // connection details and unknown local extensions out of the signed snapshot.
                writer.WriteStartObject("settings");
                writer.WriteString("language", _settings.Language);
                writer.WriteNumber("log_retention_days", _settings.LogRetentionDays);
                writer.WriteNumber("history_retention_days", _settings.HistoryRetentionDays);
                writer.WriteString("default_log_level", _settings.DefaultLogLevel);
                writer.WriteString("process_priority", _settings.ProcessPriority);
                writer.WriteBoolean("debug_logging", _settings.DebugLogging);
                writer.WriteBoolean("allow_remote_edit", _settings.AllowRemoteEdit);
                writer.WriteBoolean("program_password_set", _settings.ProgramPasswordHash is not null);
                if (CanChangeSetting("theme", false, linuxDesktop))
                {
                    writer.WriteString("theme", _settings.Theme);
                }
                if (!CustosEdition.IsLinux)
                {
                    writer.WriteBoolean("allow_all_users_edit", _settings.AllowAllUsersEdit);
                    if (!CustosEdition.IsMac)
                    {
                        writer.WriteString("tray_mode", _settings.TrayMode);
                    }
                }
                writer.WriteEndObject();
                writer.WriteStartArray("credentials");
                foreach (var stored in _credentials.Credentials)
                {
                    var credential = stored.Credential;
                    if (IsSnapshotKey(credential) || ProtectedCredential(credential.Id)
                        && !_tasks.Tasks.Any(t => !IsProtected(t) && UsesCredential(t, credential.Id)))
                    {
                        continue;
                    }
                    writer.WriteStartObject();
                    writer.WriteString("id", credential.Id);
                    writer.WriteString("kind", credential.Kind);
                    writer.WriteString("user", credential.User);
                    writer.WriteString("domain", credential.Domain);
                    writer.WriteBoolean("has_secret", stored.SecretDpapi is not null);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteStartArray("tasks");
                foreach (var task in _tasks.Tasks)
                {
                    if (!hidden.Contains(task.Id))
                    {
                        JsonSerializer.Serialize(writer, SnapshotTask(task), ConfigJsonContext.Default.TaskDefinition);
                    }
                }

                writer.WriteEndArray();
                writer.WriteStartArray("deleted_task_ids");
                foreach (string id in notes.DeletedTaskIds.Where(id => Find(id) is null))
                {
                    writer.WriteStringValue(id);
                }

                writer.WriteEndArray();
                writer.WriteStartArray("overwritten");
                foreach (var task in notes.Overwritten)
                {
                    if (task.ValueKind == JsonValueKind.Object
                        && (task.TryGetProperty("application", out var reference) && reference.ValueKind != JsonValueKind.Null
                            || task.EnumerateObject().Any(p => DatabaseReference(p.Name))
                            || task.TryGetProperty("db_servers", out var databases) && databases.ValueKind == JsonValueKind.Array
                                && databases.EnumerateArray().Any(db => db.ValueKind == JsonValueKind.Object
                                    && db.EnumerateObject().Any(p => DatabaseReference(p.Name)))
                            || task.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array
                                && sources.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object && s.TryGetProperty("snapshot_grant_id", out _))
                            || task.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                                && Find(id.GetString()!) is { } current && IsProtected(current)))
                    {
                        continue;
                    }
                    task.WriteTo(writer);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }
        }

        return buffer.ToArray();
    }

    // Build an allowlist projection. Local destinations, credentials, extension data and even a materialised
    // application's sources, database names and local instance identities must never reach the monitoring configuration.
    private static TaskDefinition SnapshotTask(TaskDefinition task)
    {
        if (!IsProtected(task))
        {
            return task;
        }
        string? marker = IsWorkspaceDatabaseTask(task) ? DatabaseMarker : IsSnapshotTask(task) ? HelperMarker : null;
        return new TaskDefinition
        {
            Id = task.Id,
            Revision = task.Revision,
            Application = task.Application is { } application ? new ApplicationReference(application.Kind, application.PlanId, application.Version)
            {
                Capture = application.Version == 2 ? application.Capture : null,
            } : null,
            ExtensionData = marker is null ? null
                : new() { [marker] = JsonSerializer.SerializeToElement(true, ConfigJsonContext.Default.Boolean) },
            UpdatedAt = task.UpdatedAt,
            UpdatedBy = task.UpdatedBy,
            Name = task.Name,
            Enabled = task.Enabled,
            BackupType = task.BackupType,
            Schedule = new ScheduleOptions
            {
                Type = task.Schedule.Type,
                Times = task.Schedule.Times,
                DaysOfWeek = task.Schedule.DaysOfWeek,
                DaysOfMonth = task.Schedule.DaysOfMonth,
                IntervalMinutes = task.Schedule.IntervalMinutes,
                CatchUp = task.Schedule.CatchUp,
            },
        };
    }

    /// <summary>
    /// <c>task.upsert</c> (A.4): creates or replaces a task with the accounts that came with it. The last edit wins: a
    /// task changed here meanwhile is returned as overwritten. Template deployments and imported tasks require an exact revision.
    /// </summary>
    /// <exception cref="ConfigException">The task or an account is not valid.</exception>
    public ServerTaskChange UpsertFromServer(JsonElement taskJson, int baseRevision, IReadOnlyList<ServerCredential> credentials,
        DateTimeOffset now, bool requireBaseRevision = false, JsonElement cloudBindings = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        // A.4 delivery metadata must never become task extension data or travel with an export.
        if (taskJson.ValueKind == JsonValueKind.Object && taskJson.TryGetProperty("cloud_bindings", out _))
        {
            throw new ConfigException(ServerTaskRevision.Conflict) { IsConflict = true };
        }
        TaskDefinition task;
        try
        {
            task = taskJson.Deserialize(ConfigJsonContext.Default.TaskDefinition) ?? throw new ConfigException(Messages.MonitorTaskNotObject);
        }
        catch (JsonException) when (cloudBindings.ValueKind != JsonValueKind.Undefined)
        {
            throw new ConfigException(ServerTaskRevision.Conflict) { IsConflict = true };
        }
        catch (JsonException ex)
        {
            throw new ConfigException(Messages.Format(Messages.MonitorTaskUnreadable, ex.Message), ex);
        }

        // The id must come from the server: a task without one would get a new id here and never match the site.
        if (taskJson.ValueKind != JsonValueKind.Object || !taskJson.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
            || !Guid.TryParse(task.Id, out _))
        {
            throw new ConfigException(Messages.Format(Messages.MonitorTaskBadId, task.Id));
        }

        lock (_lock)
        {
            // A local reconnect can reuse a credential ID without editing this task. Compare the A.6
            // labels while holding the same lock as SaveCloudAccount, before touching any credentials.
            if (cloudBindings.ValueKind != JsonValueKind.Undefined && (!requireBaseRevision || !MatchesCloudBindings(task, cloudBindings)))
            {
                throw new ConfigException(ServerTaskRevision.Conflict) { IsConflict = true };
            }
            Normalize(task);
            var existing = Find(task.Id);
            // The heartbeat used to deliver a template can race a local save. Check the same task
            // under the writer lock, before storing credentials or changing the configuration.
            if (requireBaseRevision && existing is null && baseRevision != 0)
            {
                throw new ConfigException(ServerTaskRevision.Conflict) { IsConflict = true };
            }
            if (existing is not null && (requireBaseRevision || existing.ImportStamp != 0))
            {
                new ServerTaskRevision(baseRevision).RequireMatch(existing);
            }
            if (_tasks.Tasks.Any(t => t.Application?.CredentialId is { } credentialId && UsesCredential(task, credentialId))
                || !KeepsSnapshotAccounts(task, existing))
            {
                throw new ConfigException(Messages.NotAllowed);
            }

            var stored = new List<StoredCredential>(_credentials.Credentials);
            foreach (var input in credentials)
            {
                if (!Guid.TryParse(input.Id, out _))
                {
                    throw new ConfigException(Messages.Format(Messages.MonitorTaskBadId, input.Id));
                }

                if (ProtectedCredential(input.Id))
                {
                    throw new ConfigException(Messages.NotAllowed);
                }

                if (!ServerCredentialKinds.Contains(input.Kind))
                {
                    throw new ConfigException(Messages.Format(Messages.MonitorCredentialKindRefused, input.Kind));
                }

                var credential = CopyCredential(new Credential { Id = input.Id, Kind = input.Kind, User = input.User, Domain = input.Domain });
                ValidateCredential(credential);
                int index = stored.FindIndex(c => string.Equals(c.Credential.Id, input.Id, StringComparison.OrdinalIgnoreCase));
                if (index >= 0 && stored[index].Credential.Kind == CredentialKinds.SshKey)
                {
                    throw new ConfigException(Messages.ConfigSshKeyOnlyMade);
                }

                if (index >= 0 && CredentialKinds.IsCloud(stored[index].Credential.Kind))
                {
                    // A connected cloud account is never replaced from outside (section 6.3, A.9).
                    throw new ConfigException(Messages.CloudAccountOnlyConnected);
                }

                if (requireBaseRevision && index >= 0)
                {
                    var current = stored[index].Credential;
                    if (current.Kind != credential.Kind || current.User != credential.User ||
                        (current.Domain ?? string.Empty) != (credential.Domain ?? string.Empty))
                    {
                        throw new ConfigException(ServerTaskRevision.Conflict) { IsConflict = true };
                    }
                }
                var protectedCredential = Protect(credential, input.Secret);
                if (index >= 0)
                {
                    protectedCredential.Credential.ExtensionData = stored[index].Credential.ExtensionData;
                    stored[index] = protectedCredential;
                }
                else
                {
                    stored.Add(protectedCredential);
                }
            }

            KeepLocalFields(task, existing);

            Validate(task, AccountKinds(stored));
            bool conflict = existing is not null && existing.Revision != baseRevision;
            task.ImportStamp = existing?.ImportStamp ?? 0;
            task.Revision = NextTaskRevision(Math.Max(existing?.Revision ?? 0, baseRevision));
            task.UpdatedAt = Truncate(now);
            task.UpdatedBy = ServerAuthor(task.UpdatedBy);

            var tasks = new List<TaskDefinition>(_tasks.Tasks);
            int position = existing is null ? -1 : tasks.IndexOf(existing);
            if (position >= 0)
            {
                tasks[position] = task;
            }
            else
            {
                tasks.Add(task);
            }

            // Accounts first: a task must never point to an account that is not stored.
            if (credentials.Count > 0)
            {
                WriteCredentials(stored, bump: false);
            }

            WriteTasks(tasks);
            return new ServerTaskChange(task.Clone(), existing?.Clone(), conflict ? existing!.Clone() : null);
        }
    }

    private bool MatchesCloudBindings(TaskDefinition task, JsonElement bindings)
    {
        if (bindings.ValueKind != JsonValueKind.Object || task.Destinations is not { Count: > 0 })
        {
            return false;
        }
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var destination in task.Destinations)
        {
            if (destination is null)
            {
                return false;
            }
            var id = destination.CredentialId;
            var stored = id is null ? null : FindCredential(id);
            if (!DestinationKinds.IsCloudDrive(destination.Kind))
            {
                if (CredentialKinds.IsCloud(stored?.Credential.Kind))
                {
                    return false;
                }
                continue;
            }
            if (id is not { Length: 36 } || !Guid.TryParseExact(id, "D", out var key) || key == Guid.Empty
                || stored?.SecretDpapi is not { Length: > 0 } || stored.Credential.Kind != DestinationKinds.CredentialKind(destination.Kind)
                || string.IsNullOrWhiteSpace(stored.Credential.User))
            {
                return false;
            }
            // Several destinations may use one account. Hash exactly the UTF-8 label sent in A.6.
            expected[id] = MonitorCrypto.Sha256Hex(Encoding.UTF8.GetBytes(stored.Credential.User));
        }
        if (expected.Count == 0)
        {
            return false;
        }
        foreach (var pair in bindings.EnumerateObject())
        {
            // Enumerating the wire object and removing each match also rejects duplicate and extra IDs.
            if (!expected.Remove(pair.Name, out var digest) || pair.Value.ValueKind != JsonValueKind.String || !pair.Value.ValueEquals(digest))
            {
                return false;
            }
        }
        return expected.Count == 0;
    }

    /// <summary><c>task.enable</c> and <c>task.disable</c> (A.4): a new revision with the other state.</summary>
    /// <returns>The change, or null when the task is already so.</returns>
    /// <exception cref="ConfigException">No such task, or the task cannot be enabled.</exception>
    public TaskChange? SetEnabled(string taskId, bool enabled, string updatedBy, DateTimeOffset now, ServerTaskRevision revision = default)
    {
        lock (_lock)
        {
            var existing = Find(taskId) ?? throw new ConfigException(Messages.ConfigTaskGone) { IsNotFound = true };
            if (IsProtected(existing))
            {
                throw ProtectedTaskError(existing);
            }
            revision.RequireMatch(existing);
            if (existing.Enabled == enabled)
            {
                return null;
            }

            var copy = existing.Clone();
            copy.Enabled = enabled;
            if (enabled)
            {
                Validate(copy);
            }

            copy.Revision = NextTaskRevision(existing.Revision);
            copy.UpdatedAt = Truncate(now);
            copy.UpdatedBy = updatedBy;
            var tasks = new List<TaskDefinition>(_tasks.Tasks);
            tasks[tasks.IndexOf(existing)] = copy;
            WriteTasks(tasks);
            return new TaskChange(copy.Clone(), existing.Clone());
        }
    }

    /// <summary>
    /// <c>settings.update</c> (A.4): only the fields sent change; the local ones (A.9) never do.
    /// </summary>
    /// <returns>The names of the settings changed.</returns>
    /// <exception cref="ConfigException">A value is not valid.</exception>
    public List<string> UpdateSettingsFromServer(JsonElement changes, long? baseRevision = null, bool linuxDesktop = false) =>
        UpdateSettings(changes, baseRevision, localService: false, linuxDesktop);

    /// <summary>Local administrator IPC. The patch can never change permissions or how the service connects.</summary>
    public List<string> UpdateServiceSettings(JsonElement changes) =>
        UpdateSettings(changes, null, localService: true, linuxDesktop: false);

    private List<string> UpdateSettings(JsonElement changes, long? baseRevision, bool localService, bool linuxDesktop)
    {
        if (changes.ValueKind != JsonValueKind.Object)
        {
            throw new ConfigException(Messages.MonitorSettingsNotObject);
        }

        lock (_lock)
        {
            if (!localService && !_settings.AllowRemoteEdit)
            {
                throw new ConfigException(Messages.MonitorRemoteEditOff);
            }

            if (baseRevision is { } revision)
            {
                CheckConfigRevision(revision);
            }

            var current = JsonNode.Parse(JsonSerializer.SerializeToUtf8Bytes(_settings, ConfigJsonContext.Default.AgentSettings))!.AsObject();
            var changed = new List<string>();
            foreach (var property in changes.EnumerateObject())
            {
                if (!CanChangeSetting(property.Name, localService, linuxDesktop))
                {
                    continue;
                }

                if (changed.Contains(property.Name))
                {
                    throw new ConfigException(Messages.MonitorSettingsNotObject);
                }

                current[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                changed.Add(property.Name);
            }

            if (changed.Count == 0)
            {
                return changed;
            }

            AgentSettings settings;
            try
            {
                settings = current.Deserialize(ConfigJsonContext.Default.AgentSettings) ?? throw new ConfigException(Messages.MonitorSettingsNotObject);
            }
            catch (JsonException ex)
            {
                throw new ConfigException(Messages.Format(Messages.MonitorSettingsUnreadable, ex.Message), ex);
            }

            if (changed.Contains("program_password_hash") && settings.ProgramPasswordHash is { } hash && !IsPasswordHash(hash))
            {
                throw new ConfigException(Messages.MonitorPasswordHashBad);
            }

            if (changed.Contains("log_retention_days") && settings.LogRetentionDays is < 1 or > 3650)
            {
                throw new ConfigException(Messages.Format(Messages.ConfigBadRetentionDays, 1, 3650));
            }

            if (changed.Contains("history_retention_days") && settings.HistoryRetentionDays is < 1 or > 3650)
            {
                throw new ConfigException(Messages.Format(Messages.ConfigBadHistoryDays, 1, 3650));
            }

            if (changed.Contains("default_log_level") && settings.DefaultLogLevel is not (LogLevels.Summary or LogLevels.Files))
            {
                throw new ConfigException(Messages.Format(Messages.MonitorSettingBad, "default_log_level", settings.DefaultLogLevel));
            }

            if (changed.Contains("process_priority") && settings.ProcessPriority is not ("low" or "normal"))
            {
                throw new ConfigException(Messages.Format(Messages.MonitorSettingBad, "process_priority", settings.ProcessPriority));
            }

            if (changed.Contains("language") && settings.Language is not ("auto" or "ru" or "en"))
            {
                throw new ConfigException(Messages.Format(Messages.MonitorSettingBad, "language", settings.Language));
            }

            if (changed.Contains("tray_mode") && !TrayModes.IsKnown(settings.TrayMode))
            {
                throw new ConfigException(Messages.Format(Messages.MonitorSettingBad, "tray_mode", settings.TrayMode));
            }

            if (changed.Contains("theme") && !Themes.IsKnown(settings.Theme))
            {
                throw new ConfigException(Messages.Format(Messages.MonitorSettingBad, "theme", settings.Theme));
            }

            // The local ones from the file, whatever the parsing did with them.
            settings.AllowRemoteEdit = _settings.AllowRemoteEdit;
            settings.ServerUrl = _settings.ServerUrl;
            settings.HeartbeatIntervalS = _settings.HeartbeatIntervalS;
            WriteJson(SettingsFileName, settings, ConfigJsonContext.Default.AgentSettings);
            _settings = settings;
            BumpRevision();
            return changed;
        }
    }

    // Saving a managed task reads its grant while holding this lock. Binding writers must
    // take the locks in the same order, and release both before publishing a snapshot.
    internal Lock.Scope EnterBindingChange() => _lock.EnterScope();

    /// <summary>Sets the address of the monitoring server (a local setting, A.9); null = no server.</summary>
    public void SetServerUrl(string? url)
    {
        lock (_lock)
        {
            var copy = CopySettings(_settings);
            copy.ServerUrl = url;
            WriteJson(SettingsFileName, copy, ConfigJsonContext.Default.AgentSettings);
            _settings = copy;
            BumpRevision();
        }
    }

    /// <summary>The form of the program password hash (A.2): <c>pbkdf2-sha256$&lt;iterations&gt;$&lt;salt&gt;$&lt;hash&gt;</c>.</summary>
    public static bool IsPasswordHash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] parts = text.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out int iterations) || iterations is < 10_000 or > 10_000_000)
        {
            return false;
        }

        try
        {
            return Convert.FromBase64String(parts[2]).Length >= 8 && Convert.FromBase64String(parts[3]).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// What only this computer knows stays as it is (A.9): the pinned keys of Linux servers and of the servers of
    /// destinations, whose profile the paths use. The key or certificate of a destination is confirmed by an
    /// administrator of this computer; one that comes from the site is never taken, or whoever changes tasks on the
    /// site could point a destination at a server of their own.
    /// </summary>
    private static void KeepLocalFields(TaskDefinition task, TaskDefinition? existing)
    {
        foreach (var destination in task.Destinations)
        {
            var old = existing?.Destinations.FirstOrDefault(d => string.Equals(d.Id, destination.Id, StringComparison.OrdinalIgnoreCase));
            bool sameServer = old is not null && !DestinationKinds.IsFileSystem(destination.Kind)
                && old.Kind == destination.Kind && old.Port == destination.Port
                && string.Equals(old.Host?.Trim(), destination.Host?.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(old.Endpoint?.Trim(), destination.Endpoint?.Trim(), StringComparison.OrdinalIgnoreCase);
            destination.ServerFingerprint = sameServer ? old!.ServerFingerprint : null;
        }

        task.ProfileSid = existing?.ProfileSid;
        foreach (var source in task.Sources.Where(s => s.Kind == SourceKinds.Ssh))
        {
            var old = existing?.Sources.FirstOrDefault(s => string.Equals(s.Id, source.Id, StringComparison.OrdinalIgnoreCase) && s.Kind == SourceKinds.Ssh);
            bool sameServer = old is not null && string.Equals(old.Host, source.Host, StringComparison.OrdinalIgnoreCase) && old.Port == source.Port;
            source.HostKeySha256 = sameServer ? old!.HostKeySha256 : null;
        }
    }

    private static string ServerAuthor(string? updatedBy) =>
        updatedBy is not null && updatedBy.StartsWith("server:", StringComparison.Ordinal) && updatedBy.Length is > 7 and <= 200
            ? updatedBy : "server:site";

    private void BumpRevision() => WriteTasks([.. _tasks.Tasks]);
}
