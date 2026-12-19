using System.Text.Json;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private WorkspaceSftp? _workspaceSftp;

    private Task<JsonElement> HandleWorkspaceSftpAsync(JsonElement operation, string operationId, string revision,
        DateTimeOffset expiresAt, CancellationToken token) => Task.Run(() =>
    {
        _workspaceSftp ??= new WorkspaceSftp(_config, _workspaceJournal, key =>
        {
            var grant = WorkspacePermission();
            return DescribeWorkspace(grant) is { Sftp: true } current && current.Revision == key ? grant : null;
        }, WorkspaceSftp.Probe, TimeProvider.System);
        return _workspaceSftp.Handle(operation, operationId, revision, expiresAt, change => OnTaskSaved(change, ServerUser), token);
    }, token);
}
