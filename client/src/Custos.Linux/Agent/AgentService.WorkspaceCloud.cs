using System.Text.Json;
using Custos.Core.Model;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private WorkspaceCloud? _cloudWorkspace;

    private Task<JsonElement> HandleWorkspaceCloudAsync(JsonElement operation, string operationId, string revision,
        DateTimeOffset expiresAt, CancellationToken token) => Task.Run(() =>
    {
        var cloud = _cloudWorkspace ??= new WorkspaceCloud(_config,
            expected => DescribeWorkspace() is { Cloud: true } caps && caps.Revision == expected,
            id => Platform.GetCloudAccount(id),
            (service, account, cancellation) =>
            {
                using var store = OpenCloud(new TaskDestination { Kind = service.Kind }, account);
                store.Cancellation = cancellation;
                return (store.AccountName(), store.AccountSubject);
            },
            id =>
            {
                RecheckCredentials([id]);
                NoteConfigChange();
                PublishSnapshot();
            });
        return cloud.Handle(operation, operationId, revision, expiresAt, token);
    }, token);
}
