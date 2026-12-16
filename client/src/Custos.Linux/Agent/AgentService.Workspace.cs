using System.Text;
using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Monitor;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private readonly SemaphoreSlim _workspaceGate = new(1, 1);
    private readonly WorkspaceJournal _workspaceJournal = new(Path.Combine(DataFolders.Database, "panel-operations.db"));

    private WorkspaceGrant? WorkspacePermission()
    {
        var settings = _config.GetSettings();
        if (!settings.AllowRemoteEdit || _linkStore?.Get() is not
            {
                Status: ServerLinkStates.Approved, AgentId: not null, ServerPublicKey: { } key,
                Workspace: { Nonce.Length: 32, Url.Length: > 0, Roots.Count: <= 8 } grant,
            } || !Guid.TryParseExact(grant.Nonce, "N", out _) || !MonitorClient.HaveSameServerUrl(settings.ServerUrl, grant.Url)
            || grant.Roots.Exists(a => a is null || !WorkspaceFiles.ValidPath(a.Path) || a.Identity is not { Length: 64 }
                || !a.Identity.All(char.IsAsciiHexDigitLower))
            || !grant.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || MonitorCrypto.Fingerprint(key) is not { } fingerprint
            || MonitorCrypto.NormalizeFingerprint(fingerprint) != grant.Fingerprint)
        {
            return null;
        }
        return grant;
    }

    private WorkspaceCapabilities? DescribeWorkspace() => DescribeWorkspace(WorkspacePermission());

    private WorkspaceCapabilities? DescribeWorkspace(WorkspaceGrant? grant)
    {
        if (grant is not { Revoked: false, Roots.Count: > 0 } || _link?.RestoreBinding is not { } binding)
        {
            return null;
        }

        string encoded = JsonSerializer.Serialize(grant, MonitorJsonContext.Default.WorkspaceGrant);
        return new WorkspaceCapabilities(1, WorkspaceFiles.Hash(binding + "\0" + encoded), true, true, grant.Helper, grant.Database);
    }

    private bool IsWorkspaceHelperAllowed(string revision) =>
        DescribeWorkspace() is { Helper: true } current && current.Revision == revision;

    private bool IsWorkspaceDatabaseAllowed(string revision) =>
        DescribeWorkspace() is { Database: true } current && current.Revision == revision;

    private string? WorkspaceVolumeId(string path) => WorkspacePermission() is { Revoked: false, Helper: true } grant
        ? WorkspaceFiles.VolumeId(grant, path) : null;

    internal static bool TryWorkspaceRequest(MonitorCommand command, out string revision, out string path, out JsonElement operation)
    {
        revision = path = string.Empty;
        operation = default;
        var payload = command.Payload;
        if (payload.ValueKind != JsonValueKind.Object || !Guid.TryParseExact(command.Id, "D", out var id)
            || id.ToString("D") != command.Id || !CommandKinds.IsWorkspace(command.Kind)
            || Encoding.UTF8.GetByteCount(payload.GetRawText()) > 48 * 1024
            || payload.EnumerateObject().Count() != 2
            || !payload.TryGetProperty("revision", out var version) || version.ValueKind != JsonValueKind.String
            || version.GetString() is not { Length: 64 } hash || !hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            return false;
        }
        revision = hash;
        if (command.Kind is CommandKinds.WorkspaceHelper or CommandKinds.WorkspaceDatabase)
        {
            string key = command.Kind == CommandKinds.WorkspaceDatabase ? "database" : "helper";
            return payload.TryGetProperty(key, out operation) && operation.ValueKind == JsonValueKind.Object
                && operation.EnumerateObject().Count(p => p.NameEquals("operator_id")) == 1
                && operation.TryGetProperty("operator_id", out var actor) && actor.ValueKind == JsonValueKind.String
                && actor.GetString() is { Length: 64 } operatorId && operatorId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
        }
        if (!payload.TryGetProperty("path", out var folder) || folder.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        path = folder.GetString()!;
        return true;
    }

    private async Task<CommandOutcome?> ExecuteWorkspaceAsync(MonitorCommand command, CancellationToken token)
    {
        if (!TryWorkspaceRequest(command, out string revision, out string path, out var operation))
        {
            return CommandOutcome.WorkspaceError("bad_request");
        }
        await _workspaceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (command.ExpiresAt is not { } expires || expires <= DateTimeOffset.UtcNow || expires > DateTimeOffset.UtcNow.AddMinutes(5))
            {
                return CommandOutcome.WorkspaceError("expired");
            }
            if (!CanUseApplicationBinding(command.ApplicationBinding) || command.OfferedWorkspace?.Allows(command.Kind) != true
                || WorkspacePermission() is not { } grant)
            {
                return CommandOutcome.WorkspaceError("not_allowed");
            }
            if (command.OfferedWorkspace.Revision != revision || command.OfferedWorkspace != DescribeWorkspace())
            {
                return CommandOutcome.WorkspaceError("stale_revision");
            }

            return await _workspaceJournal.RunAsync(command, async () =>
            {
                token.ThrowIfCancellationRequested();
                if (expires <= DateTimeOffset.UtcNow || !CanUseApplicationBinding(command.ApplicationBinding)
                    || command.OfferedWorkspace != DescribeWorkspace())
                {
                    return CommandOutcome.WorkspaceError("stale_revision");
                }
                if (command.Kind is not (CommandKinds.WorkspaceHelper or CommandKinds.WorkspaceDatabase))
                {
                    return WorkspaceFiles.Execute(grant, revision, command.Kind, path, token);
                }

                bool database = command.Kind == CommandKinds.WorkspaceDatabase;
                var data = database
                    ? await HandleWorkspaceDatabaseAsync(operation, command.Id, revision, expires, token).ConfigureAwait(false)
                    : await HandleWorkspaceHelperAsync(operation, command.Id, revision, expires, token).ConfigureAwait(false);
                var result = database ? new WorkspaceResult { Revision = revision, Database = data }
                    : new WorkspaceResult { Revision = revision, Helper = data };
                bool ok = data.GetProperty("ok").GetBoolean();
                return new CommandOutcome(ok ? CommandStatuses.Done : CommandStatuses.Failed, null) { Workspace = result };
            }).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // An interrupted operation is indeterminate. Never forward a local exception.
        catch (Exception)
#pragma warning restore CA1031
        {
            return CommandOutcome.WorkspaceError("unknown", CommandStatuses.Failed);
        }
        finally
        {
            _workspaceGate.Release();
        }
    }
}
