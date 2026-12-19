using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Agent;

public sealed partial class ConfigStore
{
    // Validate the same authority as a save, without opening protected material during discovery.
    public string? SftpAccountStamp(TaskDefinition task, string id)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_lock)
        {
            return MatchesAuthority(task, TaskAuthority.Ordinary) && !ProtectedCredential(id)
                && FindCredential(id) is { SecretDpapi.Length: > 0, Credential: { Kind: CredentialKinds.Sftp, User.Length: > 0 } }
                ? ApplicationAccountStamp(id) : null;
        }
    }

    // The configuration revision covers account edits as well as task changes. Never look up
    // a replacement account after the agent has checked an approved destination digest.
    public StoreAccount? ReadSftpAccount(string id, long expectedRevision)
    {
        lock (_lock)
        {
            if (_tasks.ConfigRevision != expectedRevision || ProtectedCredential(id)
                || FindCredential(id)?.Credential is not { Kind: CredentialKinds.Sftp, User.Length: > 0 } account
                || GetPassword(id) is not { Length: > 0 } secret)
            {
                return null;
            }
            return new StoreAccount(account.User, secret);
        }
    }

    /// <summary>Set only a previously absent SFTP pin. No task, server address or account comes from the panel.</summary>
    public TaskChange? ConfirmSftpKey(string taskId, string destinationId, int taskRevision, long expectedRevision,
        string fingerprint, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_settings.AllowRemoteEdit || _tasks.ConfigRevision != expectedRevision || !SshKeys.IsFingerprint(fingerprint)
                || Find(taskId)?.Clone() is not { } task || task.Id != taskId || task.Revision != taskRevision
                || !MatchesAuthority(task, TaskAuthority.Ordinary)
                || task.Destinations.Where(d => d.Id == destinationId).Take(2).ToArray() is not
                    [{ Kind: DestinationKinds.Sftp, ServerFingerprint: null, CredentialId: { } id } destination]
                || ProtectedCredential(id) || FindCredential(id)?.Credential.Kind != CredentialKinds.Sftp)
            {
                return null;
            }
            destination.ServerFingerprint = fingerprint;
            return SaveTask(task, taskRevision, "server:sftp", now);
        }
    }
}
