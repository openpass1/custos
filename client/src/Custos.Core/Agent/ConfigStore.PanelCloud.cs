using Custos.Core.Cloud;
using Custos.Core.Model;

namespace Custos.Core.Agent;

public sealed partial class ConfigStore
{
    /// <summary>Local account details for the agent. Never list protected credentials or return their identifiers.</summary>
    public List<(Credential Account, bool Used, bool Bound)> PanelCloudAccounts(long revision)
    {
        lock (_lock)
        {
            CheckConfigRevision(revision);
            return [.. _credentials.Credentials
                .Where(c => CredentialKinds.IsCloud(c.Credential.Kind) && !ProtectedCredential(c.Credential.Id))
                .Select(c => (CopyCredential(c.Credential), _tasks.Tasks.Any(t => UsesCredential(t, c.Credential.Id)),
                    c.CloudIdentity is { Length: 64 }))];
        }
    }

    /// <summary>Bind an older account to the immutable provider ID after a successful read with its existing token.</summary>
    public bool VerifyPanelCloudAccount(long revision, string id, string kind, string user, string identity)
    {
        lock (_lock)
        {
            CheckConfigRevision(revision);
            if (FindCredential(id) is not { } entry || ProtectedCredential(id)
                || string.IsNullOrWhiteSpace(identity) || entry.Credential.Kind != kind || !CredentialKinds.IsCloud(kind) || entry.Credential.User != user)
            {
                return false;
            }
            if (entry.CloudIdentity is not null)
            {
                return entry.CloudIdentity == identity;
            }

            var list = new List<StoredCredential>(_credentials.Credentials);
            list[list.IndexOf(entry)] = new StoredCredential
            {
                Credential = entry.Credential, SecretDpapi = entry.SecretDpapi, CloudIdentity = identity,
            };
            WriteCredentials(list, bump: false);
            return true;
        }
    }

    /// <summary>Recheck the application and exact provider identity under the same lock as the write.</summary>
    public Credential? SavePanelCloudAccount(long revision, string? id, string kind, string user, string identity, string refreshToken, CloudApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        lock (_lock)
        {
            CheckConfigRevision(revision);
            if (kind is not (DestinationKinds.Dropbox or DestinationKinds.YaDisk) || string.IsNullOrWhiteSpace(identity)
                || CloudApps.ForConnect(kind, GetCloudApps()) is not { } current
                || current.ClientId != app.ClientId || current.ClientSecret != app.ClientSecret)
            {
                return null;
            }
            if (id is not null && (FindCredential(id) is not { } entry || ProtectedCredential(id)
                || entry.Credential.Kind != kind || entry.Credential.ClientId != app.ClientId
                || entry.Credential.User != user || entry.CloudIdentity != identity
                || _tasks.Tasks.Any(t => UsesCredential(t, id))))
            {
                return null;
            }
            return SaveCloudAccount(id, kind, user, refreshToken, app.ClientId, identity);
        }
    }

    public bool RemovePanelCloudAccount(long revision, string id, string kind)
    {
        lock (_lock)
        {
            CheckConfigRevision(revision);
            return CredentialKinds.IsCloud(kind) && FindCredential(id)?.Credential.Kind == kind
                && !ProtectedCredential(id) && DeleteCredential(id);
        }
    }
}
