using System.Text.Json;
using Custos.Core.Cloud;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Core.Transfer;

/// <summary>Something the person should know about a task before importing it, as a code and an argument; the interface
/// puts it in words.</summary>
public sealed record ImportRemark(string Code, string? Argument = null);

/// <summary>Codes of <see cref="ImportRemark"/>.</summary>
public static class ImportRemarkCodes
{
    /// <summary>A task with the same id is on this computer and is replaced. Argument: its name here.</summary>
    public const string Replaces = "replaces";

    /// <summary>The password of an account is not in the file: it is asked for. Argument: the account.</summary>
    public const string PasswordMissing = "password_missing";

    /// <summary>The archive password is not in the file: it is asked for; old archives cannot be opened without it.</summary>
    public const string ArchivePasswordMissing = "archive_password_missing";

    /// <summary>The SSH key is not in the file: the task comes switched off until a new key is made. Argument: the account.</summary>
    public const string SshKeyMissing = "ssh_key_missing";

    /// <summary>The token of a cloud account is not in the file: the task comes switched off until the account is connected
    /// again. Argument: "service: account".</summary>
    public const string CloudMissing = "cloud_missing";

    /// <summary>The file has passwords and keys, but they are not opened with the export password yet: what the task
    /// needs may well be there. Given instead of the four remarks above.</summary>
    public const string SecretsLocked = "secrets_locked";
}

/// <summary>A task of the file as the import window shows it.</summary>
public sealed class ImportItem
{
    public required TaskDefinition Task { get; init; }

    /// <summary>The task with the same id on this computer, which the import replaces; null for a new one.</summary>
    public TaskDefinition? Here { get; init; }

    public required List<ImportRemark> Remarks { get; init; }

    /// <summary>On an id match the account on this computer wins, even when its login differs.</summary>
    public List<(Credential Incoming, Credential Local)> LocalAccounts { get; init; } = [];

    public bool IncompatibleAccount => LocalAccounts.Any(p => p.Incoming.Kind != p.Local.Kind);
}

/// <summary>An account whose password the person is asked for: it is neither on this computer nor in the file.</summary>
public sealed class ImportAccount
{
    public required Credential Credential { get; init; }

    public required List<string> TaskNames { get; init; }

    /// <summary>An account stored here under another id with the same kind, user and domain: its password can be used
    /// instead of typing one.</summary>
    public Credential? Similar { get; init; }
}

/// <summary>The request to send, and the tasks it switches off because something they need is still missing.</summary>
public sealed record ImportBuild(TasksImportRequest Request, List<string> SwitchedOff)
{
    public int SpareCount { get; init; }
}

/// <summary>
/// Plans the import of a file of exported tasks onto this computer (section 9a): what each task needs, which passwords
/// to ask for, and the request for the service. Tasks and accounts keep their ids, so the sets the tasks made before are
/// found by «Restore» and kept by retention. A task whose account still lacks its secret is imported switched off.
/// </summary>
public sealed class TaskImport
{
    private readonly Dictionary<string, Credential> _fileAccounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Credential> _here = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<Credential> _credentialsHere;
    private readonly long? _configRevision;

    /// <param name="secrets">The opened secrets of the file; null when it has none or they were not opened.</param>
    /// <param name="tasksHere">The tasks on this computer.</param>
    /// <param name="credentialsHere">The accounts on this computer (without secrets).</param>
    /// <param name="configRevision">The same snapshot as tasksHere and credentialsHere.</param>
    public TaskImport(ExportFile file, ExportSecrets? secrets, IReadOnlyList<TaskDefinition> tasksHere,
        IReadOnlyList<Credential> credentialsHere, long? configRevision = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(tasksHere);
        File = file;
        Secrets = secrets;
        _configRevision = configRevision;
        _credentialsHere = credentialsHere ?? throw new ArgumentNullException(nameof(credentialsHere));
        foreach (var credential in file.Credentials)
        {
            _fileAccounts.TryAdd(credential.Id, credential);
        }

        foreach (var credential in credentialsHere)
        {
            _here.TryAdd(credential.Id, credential);
        }

        // Accounts that wait for a task: exported with «all accounts». One this computer has already (by id, or the same
        // kind, user and domain) is not offered again.
        var used = TaskExport.UsedCredentialIds(file.Tasks);
        SpareAccounts = [.. file.Credentials.Where(c => TaskExport.IsListed(c.Kind) && !used.Contains(c.Id) && !_here.ContainsKey(c.Id)
            && !credentialsHere.Any(h => h.Kind == c.Kind
                && string.Equals(h.User, c.User, StringComparison.OrdinalIgnoreCase)
                && string.Equals(h.Domain ?? string.Empty, c.Domain ?? string.Empty, StringComparison.OrdinalIgnoreCase)))];

        Items = [.. file.Tasks.Select(task =>
        {
            var here = tasksHere.FirstOrDefault(t => SameId(t.Id, task.Id));
            var remarks = new List<ImportRemark>();
            if (here is not null)
            {
                remarks.Add(new ImportRemark(ImportRemarkCodes.Replaces, here.Name));
            }

            var usedAccounts = TaskExport.UsedCredentialIds([task]);
            var localAccounts = new List<(Credential Incoming, Credential Local)>();
            foreach (string id in usedAccounts)
            {
                if (_fileAccounts.TryGetValue(id, out var incoming) && _here.TryGetValue(id, out var local)
                    && !SameRecipient(incoming, local))
                {
                    localAccounts.Add((incoming, local));
                }
            }

            var lacking = usedAccounts.Where(Lacks).ToList();
            // Opening the file can only help accounts that match. A conflicting login needs its own password.
            if (SecretsLocked && lacking.RemoveAll(id => CanUseFileSecret(_fileAccounts[id])) > 0)
            {
                remarks.Add(new ImportRemark(ImportRemarkCodes.SecretsLocked));
            }
            remarks.AddRange(lacking.Select(id => Missing(_here.GetValueOrDefault(id) ?? _fileAccounts[id])));

            return new ImportItem { Task = task, Here = here, Remarks = remarks, LocalAccounts = localAccounts };
        })];
    }

    public ExportFile File { get; }

    public ExportSecrets? Secrets { get; }

    /// <summary>The file has passwords and keys, and they are not opened.</summary>
    public bool SecretsLocked => File.Secrets is not null && Secrets is null;

    /// <summary>The tasks of the file, in its order.</summary>
    public IReadOnlyList<ImportItem> Items { get; }

    /// <summary>Accounts of the file that none of its tasks uses and that this computer does not have.</summary>
    public IReadOnlyList<Credential> SpareAccounts { get; }

    /// <summary>
    /// The accounts of the chosen tasks whose password the person types: they had one where they were exported, it is
    /// not in the file (or the file was not opened), and they are not stored here with one. SSH keys and cloud accounts
    /// are never typed: they are made again on this computer.
    /// </summary>
    public List<ImportAccount> AccountsToAsk(IEnumerable<ImportItem> chosen)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        var tasks = chosen.Select(i => i.Task).ToList();
        var result = new List<ImportAccount>();
        foreach (var incoming in File.Credentials.Where(c => Lacks(c.Id) && !CredentialKinds.IsMadeHere(c.Kind)))
        {
            // Show the actual recipient of a typed password. The service keeps the local login by id.
            var account = _here.GetValueOrDefault(incoming.Id) ?? incoming;
            if (account.Kind != incoming.Kind)
            {
                continue;
            }
            var users = tasks.Where(t => TaskExport.UsedCredentialIds([t]).Contains(account.Id)).Select(t => t.Name).ToList();
            if (users.Count == 0)
            {
                continue;
            }

            // An archive password belongs to its task: one of another task with a similar name is not the same password.
            var similar = account.Kind == CredentialKinds.ArchivePassword || !SameRecipient(account, incoming) ? null
                : _credentialsHere.FirstOrDefault(c => c.HasSecret
                && c.Kind == account.Kind
                && !SameId(c.Id, account.Id)
                && string.Equals(c.User, account.User, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Domain ?? string.Empty, account.Domain ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            result.Add(new ImportAccount { Credential = account, TaskNames = users, Similar = similar });
        }

        return result;
    }

    /// <summary>The request for the chosen tasks.</summary>
    /// <param name="typed">Account id → the password typed for it (empty = none).</param>
    /// <param name="useStored">Account id of the file → id of a similar account here whose password is used instead.</param>
    /// <param name="spare">Also <see cref="SpareAccounts"/>, with their secrets from the file when it is opened.</param>
    /// <param name="keepEnabled">Only explicit consent may retain an active schedule from the file.</param>
    public ImportBuild Build(IEnumerable<ImportItem> chosen, IReadOnlyDictionary<string, string> typed, IReadOnlyDictionary<string, string> useStored,
        bool spare = false, bool keepEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        ArgumentNullException.ThrowIfNull(typed);
        ArgumentNullException.ThrowIfNull(useStored);
        var tasks = chosen.Select(i => i.Task.Clone()).ToList();
        var request = new TasksImportRequest { KeepIds = true, ExpectedConfigRevision = _configRevision, Tasks = tasks };
        var lacking = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in TaskExport.UsedCredentialIds(tasks))
        {
            // Inspect the selected file IDs before remapping. A similar local account may share its
            // ID with an unrelated account used only by an unselected task.
            if (!_fileAccounts.TryGetValue(id, out var account) || useStored.ContainsKey(id))
            {
                continue;
            }

            var stored = _here.GetValueOrDefault(id);
            if (stored is not null && stored.Kind != account.Kind)
            {
                throw new ExportException(Messages.TransferAccountKind);
            }
            if (stored?.HasSecret == true)
            {
                // Stored here already with its secret: kept as it is.
                continue;
            }

            // A typed password belongs to the login shown by AccountsToAsk. Send that exact identity
            // so the service can verify it under its write lock, even if a client supplied no revision.
            var recipient = stored ?? account;
            string? secret = FileSecret(account);
            if (secret is null && !CredentialKinds.IsMadeHere(recipient.Kind)
                && typed.TryGetValue(recipient.Id, out string? text) && text.Length > 0)
            {
                secret = text;
            }
            if (stored is null || secret is not null)
            {
                request.Credentials.Add(new CredentialInput { Credential = Copy(recipient), Password = secret });
            }

            if (secret is null && Lacks(id))
            {
                lacking.Add(id);
            }
        }

        foreach (var task in tasks)
        {
            Remap(task, useStored);
        }

        if (spare)
        {
            foreach (var account in SpareAccounts)
            {
                string? secret = Secrets?.Credentials.GetValueOrDefault(account.Id) is { Length: > 0 } inFile ? inFile : null;
                request.Credentials.Add(new CredentialInput { Credential = Copy(account), Password = secret });
            }
        }

        // Do not install an application secret for an unselected account or one whose local token wins.
        request.CloudApps = TaskExport.AppsFor(request.Credentials.Where(c => c.Password is { Length: > 0 }).Select(c => c.Credential),
            Secrets?.CloudApps);
        var switchedOff = new List<string>();
        foreach (var task in tasks.Where(t => TaskExport.UsedCredentialIds([t]).Overlaps(lacking)))
        {
            if (task.Enabled)
            {
                task.Enabled = false;
                switchedOff.Add(task.Name);
            }
        }

        if (!keepEnabled)
        {
            foreach (var task in tasks)
            {
                task.Enabled = false;
            }
        }

        return new ImportBuild(request, switchedOff) { SpareCount = spare ? SpareAccounts.Count : 0 };
    }

    // IDs identify task references. They are insufficient to decide who can receive a secret.
    // Logins may be case-sensitive, and cloud tokens and SSH keys have their own bindings.
    internal static bool SameRecipient(Credential incoming, Credential local) =>
        incoming.Kind == local.Kind && incoming.User == local.User
        && (incoming.Domain ?? string.Empty) == (local.Domain ?? string.Empty)
        && (!CredentialKinds.IsCloud(incoming.Kind) || incoming.ClientId == local.ClientId)
        && (incoming.Kind != CredentialKinds.SshKey || incoming.PublicKey == local.PublicKey);

    private bool CanUseFileSecret(Credential account) =>
        !_here.TryGetValue(account.Id, out var local) || SameRecipient(account, local);

    private string? FileSecret(Credential account) =>
        CanUseFileSecret(account) && Secrets?.Credentials.GetValueOrDefault(account.Id) is { Length: > 0 } secret ? secret : null;

    private bool Lacks(string id) =>
        _fileAccounts.TryGetValue(id, out var account)
        && (account.HasSecret || Secrets?.Credentials.GetValueOrDefault(id) is { Length: > 0 })
        && !(_here.TryGetValue(id, out var stored) && stored.HasSecret)
        && FileSecret(account) is null;

    private static ImportRemark Missing(Credential account) => account.Kind switch
    {
        CredentialKinds.SshKey => new ImportRemark(ImportRemarkCodes.SshKeyMissing, account.DisplayName),
        CredentialKinds.ArchivePassword => new ImportRemark(ImportRemarkCodes.ArchivePasswordMissing),
        _ when CredentialKinds.IsCloud(account.Kind) => new ImportRemark(ImportRemarkCodes.CloudMissing, CloudService.NameOf(account.Kind) + ": " + account.DisplayName),
        _ => new ImportRemark(ImportRemarkCodes.PasswordMissing, account.DisplayName),
    };

    private static void Remap(TaskDefinition task, IReadOnlyDictionary<string, string> useStored)
    {
        string? Map(string? id) => id is not null && useStored.TryGetValue(id, out string? other) ? other : id;
        foreach (var source in task.Sources)
        {
            source.CredentialId = Map(source.CredentialId);
        }

        foreach (var destination in task.Destinations)
        {
            destination.CredentialId = Map(destination.CredentialId);
        }

        foreach (var server in task.DbServers)
        {
            server.CredentialId = Map(server.CredentialId);
        }

        task.Archive.PasswordCredentialId = Map(task.Archive.PasswordCredentialId);
    }

    private static Credential Copy(Credential credential) => new()
    {
        Id = credential.Id,
        Kind = credential.Kind,
        User = credential.User,
        Domain = credential.Domain,
        PublicKey = credential.PublicKey,
        ClientId = credential.ClientId,
        ExtensionData = credential.ExtensionData is null ? null : new Dictionary<string, JsonElement>(credential.ExtensionData),
    };

    private static bool SameId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
