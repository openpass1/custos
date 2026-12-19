using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Ipc;
using Custos.Core.Monitor;
using Custos.Core.Tests;

namespace Custos.Linux.Tests;

/// <summary>A signed in-process panel for the offline database and application restore labs.</summary>
internal sealed class WorkspaceLabPanel
{
    private readonly FakeMonitorServer _server;
    private readonly CancellationToken _token;
    private readonly ConcurrentQueue<MonitorCommand> _commands = new();
    private readonly TaskCompletionSource<string> _grant = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _revision = "";

    internal WorkspaceLabPanel(FakeMonitorServer server, string capability, CancellationToken token)
    {
        _server = server;
        _token = token;
        server.Reply = request =>
        {
            if (request.Path != "agent/heartbeat" || !request.SignatureValid)
            {
                return null;
            }
            var answer = new HeartbeatAnswer { Status = "approved", ServerTime = DateTimeOffset.UtcNow, HeartbeatIntervalS = 10 };
            if (request.Json["workspace"] is JsonObject workspace && workspace[capability]?.GetValue<bool>() == true)
            {
                _grant.TrySetResult(workspace["revision"]!.GetValue<string>());
            }
            // Deliberately allow an old client to submit an operation after local revocation.
            if (_commands.TryDequeue(out var command))
            {
                answer.Commands.Add(command);
            }
            return new FakeMonitorServer.Answer(200, JsonSerializer.Serialize(answer, MonitorJsonContext.Default.HeartbeatAnswer));
        };
    }

    internal async Task WaitForGrantAsync() => _revision = await _grant.Task.WaitAsync(TimeSpan.FromSeconds(30), _token);

    internal async Task<JsonNode> DatabaseAsync(object request)
    {
        var database = JsonSerializer.SerializeToNode(request)!.AsObject();
        database["operator_id"] = new string('a', 64);
        var body = await SendAsync(CommandKinds.WorkspaceDatabase, new { revision = _revision, database });
        Assert.Equal(_revision, body["workspace"]!["revision"]!.GetValue<string>());
        var result = body["workspace"]!["database"]!;
        Assert.True(result["ok"]!.GetValue<bool>());
        return result;
    }

    private Task<JsonNode> SendApplicationAsync(ApplicationWizardRequest request, string status)
    {
        var application = JsonSerializer.SerializeToNode(request with { OperatorId = new string('a', 64) },
            ApplicationWizardJson.Default.ApplicationWizardRequest);
        return SendAsync(CommandKinds.WorkspaceApplication, new { revision = _revision, application }, status);
    }

    internal async Task<ApplicationWizardResult> ApplicationAsync(ApplicationWizardRequest request, string? error = null)
    {
        var body = await SendApplicationAsync(request, error is null ? CommandStatuses.Done : CommandStatuses.Failed);
        Assert.Equal(_revision, body["workspace"]!["revision"]!.GetValue<string>());
        var result = body["workspace"]!["application"]!.Deserialize(ApplicationWizardJson.Default.ApplicationWizardResult)!;
        Assert.Equal(error, result.Code);
        Assert.Equal(error is null, result.Ok);
        return result;
    }

    internal async Task VerifyRevokedAsync(ApplicationWizardRequest request, string reason = "not_allowed")
    {
        var body = await SendApplicationAsync(request, CommandStatuses.Rejected);
        Assert.Equal(reason, body["workspace"]!["code"]!.GetValue<string>());
        Assert.Null(body["workspace"]!["application"]);
    }

    internal async Task<JsonNode> RestoreAsync(string kind, object request) => (await SendAsync(kind, request))["restore"]!;

    internal async Task<JsonNode> SftpAsync(object request, string? operationId = null, string? error = null)
    {
        var sftp = JsonSerializer.SerializeToNode(request)!.AsObject();
        sftp["operator_id"] = new string('a', 64);
        var body = await SendAsync(CommandKinds.WorkspaceSftp, new { revision = _revision, sftp },
            error is null ? CommandStatuses.Done : CommandStatuses.Failed, operationId);
        Assert.Equal(_revision, body["workspace"]!["revision"]!.GetValue<string>());
        var result = body["workspace"]!["sftp"]!;
        Assert.Equal(error, result["code"]?.GetValue<string>());
        Assert.Equal(error is null, result["ok"]!.GetValue<bool>());
        return result;
    }

    private async Task<JsonNode> SendAsync(string kind, object payload, string status = CommandStatuses.Done, string? operationId = null)
    {
        string id = operationId ?? Guid.NewGuid().ToString("D");
        _commands.Enqueue(new MonitorCommand
        {
            Id = id, Kind = kind, WorkspaceRevision = _revision, Payload = JsonSerializer.SerializeToElement(payload),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(3),
        });
        string path = $"agent/commands/{id}/result";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        while (!_server.To(path).Any())
        {
            await Task.Delay(100, timeout.Token);
        }
        var reply = Assert.Single(_server.To(path));
        Assert.True(reply.SignatureValid);
        Assert.Equal(status, reply.Json["status"]!.GetValue<string>());
        return reply.Json;
    }
}
