using System.Diagnostics;
using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Service.Agent;

namespace Custos.Linux.Tests;

public sealed class WorkspaceHelperTests
{
    private static readonly string Operator = new('a', 64);
    private static readonly string Pin = new('e', 64);
    private const string Root = "/srv/пример сайта";
    private const string Destination = "/backup/копии";
    private const string Host = "linux.example.org";
    private const string Id = "1234567890abcdef0123456789abcdef";
    private const string TaskId = "e80e3192-6992-45ab-8c29-30434f5534aa";

    [Fact]
    public void Only_the_exact_plan_and_save_parameters_are_accepted()
    {
        string json = $$$"""{"operator_id":"{{{Operator}}}","action":"plan","connection_id":"{{{Id}}}","name":"Files","hour":-1,"destination":"/backup"}""";
        Assert.True(AgentService.TryReadHelper(JsonElement.Parse(json), out var request, out var actor, out var plan));
        Assert.Equal(Operator, actor);
        Assert.Null(request.Task);
        Assert.Equal(Id, request.ConnectionId);
        Assert.Equal("/backup", plan!.Destination);
        Assert.Equal(-1, plan.Hour);

        string save = $$$"""{"action":"save","operator_id":"{{{Operator}}}","confirmation":"{{{Id}}}"}""";
        Assert.True(AgentService.TryReadHelper(JsonElement.Parse(save), out _, out _, out _));
        foreach (string input in new[] { json, save })
        {
            foreach (string field in new[] { "host", "command", "user", "task", "credential_id", "operator_id",
                "action", "destination", "destinations", "retention", "events", "policy", "arguments" })
            {
                string altered = input[..^1] + ",\"" + field + "\":\"other\"}";
                Assert.False(AgentService.TryReadHelper(JsonElement.Parse(altered), out _, out _, out _));
            }
        }
        Assert.False(AgentService.TryReadHelper(JsonElement.Parse(save.Replace(Operator, "admin", StringComparison.Ordinal)), out _, out _, out _));
    }

    [Fact]
    public async Task Panel_validates_agent_responses_including_the_actual_embedded_installer()
    {
        var connection = new HelperConnection
        {
            Host = Host, Id = Id, Root = Root, Port = 2222, User = "internal-user", CredentialId = "internal-reference",
        };
        var task = new TaskDefinition { Id = TaskId, Name = "Files", Destinations = [new TaskDestination { Path = Destination }] };
        var result = new HelperResult { Ok = true, Task = task, Connection = connection, Confirmation = Id };
        var cases = new List<object>();
        void Add(object input)
        {
            var body = JsonSerializer.SerializeToElement(input);
            Assert.True(AgentService.TryReadHelper(body, out var request, out _, out var selection));
            var reply = AgentService.HelperReply(request.Action, result, selection);
            Assert.DoesNotContain("internal-", reply.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("credential_id", reply.GetRawText(), StringComparison.Ordinal);
            cases.Add(new
            {
                payload = new { revision = Pin, helper = body },
                status = result.Ok ? "done" : "failed",
                workspace = new { revision = Pin, helper = reply },
            });
        }

        string key = SshKeys.PublicKeyLine(new byte[SshKeys.SeedLength], "custos2-" + Id);
        foreach (bool offline in new[] { true, false })
        {
            result.InstallBlock = SnapshotSetup.InstallBlock(Id, key, Root, Pin, "2.0.0", offline);
            Add(new { action = "prepare", operator_id = Operator, host = Host, port = 2222, root = Root,
                signing_key_sha256 = Pin, release = "2.0.0", offline, reserve_mi_b = 1024, timeout_seconds = 1800 });
        }
        result.HostKeySha256 = SshKeys.Fingerprint([1, 2, 3]);
        Add(new { action = "probe", operator_id = Operator, connection_id = Id });
        connection.Confirmed = true;
        connection.HostKeySha256 = result.HostKeySha256;
        connection.CheckedUtc = DateTimeOffset.UtcNow;
        connection.FileSystem = "ext4";
        connection.Mount = "/";
        result.Connections = [connection];
        Add(new { action = "confirm", operator_id = Operator, connection_id = Id, host_key_sha256 = result.HostKeySha256 });
        Add(new { action = "list", operator_id = Operator });
        Add(new { action = "check", operator_id = Operator, connection_id = Id });
        Add(new { action = "plan", operator_id = Operator, connection_id = Id, name = task.Name, destination = Destination, hour = 2 });
        Add(new { action = "save", operator_id = Operator, confirmation = Id });
        Add(new { action = "run", operator_id = Operator, task_id = TaskId });
        result.Review = new HelperReview { Changed = 5, Examples = ["Δ Изменённый файл"] };
        Add(new { action = "review", operator_id = Operator, task_id = TaskId });
        Add(new { action = "approve", operator_id = Operator, task_id = TaskId, confirmation = Id });
        Add(new { action = "revoke", operator_id = Operator, connection_id = Id });
        result.Ok = false;
        result.Error = "Срок подтверждения истёк.";
        Add(new { action = "save", operator_id = Operator, confirmation = Id });

        // Only the cross-project job depends on the panel sources and PHP.
        if (Environment.GetEnvironmentVariable("CUSTOS_PANEL_PROTOCOL") is not { Length: > 0 } protocol)
        {
            return;
        }
        var start = new ProcessStartInfo("php")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true,
            ArgumentList =
            {
                "-r",
                """
                require dirname($argv[1]) . '/WorkspaceDatabase.php';
                require $argv[1];
                $cases = json_decode(stream_get_contents(STDIN), true, 64, JSON_THROW_ON_ERROR);
                foreach ($cases as $case) {
                    $r = \Custos\Domain\WorkspaceProtocol::result('workspace.helper', $case['payload'], $case['status'], $case['workspace']);
                    if ($case['status'] === 'done' ? $r !== $case['workspace'] : empty($r['error'])) {
                        throw new Exception($case['payload']['helper']['action']);
                    }
                }
                """,
                protocol,
            },
        };
        using var php = Process.Start(start)!;
        var token = TestContext.Current.CancellationToken;
        var error = php.StandardError.ReadToEndAsync(token);
        await php.StandardInput.WriteLineAsync(JsonSerializer.Serialize(cases).AsMemory(), token);
        php.StandardInput.Close();
        await php.WaitForExitAsync(token);
        Assert.True(php.ExitCode == 0, await error);
    }
}

[Collection(ServiceGroup.Name)]
public sealed class WorkspaceHelperServiceTests(ServiceFixture service)
{
    [Fact]
    public async Task Only_a_local_admin_can_prepare_an_install_block_and_the_new_key_never_enters_Bash()
    {
        var json = IpcJsonContext.Default;
        Task<HelperResult> Send(HelperRequest body) => service.RequestAsync(PipeProtocol.Methods.HelperWorkspace, body,
            json.HelperRequest, json.HelperResult);
        var prepare = new HelperRequest
        {
            Action = "prepare", Host = "linux.invalid", Root = "/srv/team", Offline = true,
            SigningKeySha256 = new string('b', 64),
        };
        if (!service.Hello.IsAdmin)
        {
            var denied = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(prepare));
            Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            return;
        }
        var before = await service.SnapshotAsync();
        var result = await Send(prepare);
        Assert.True(result.Ok, result.Error);
        var record = Assert.IsType<HelperConnection>(result.Connection);
        Assert.Contains(record.Id, result.InstallBlock, StringComparison.Ordinal);
        Assert.False(record.Confirmed);
        var list = new HelperRequest { Action = "list" };
        Assert.Contains((await Send(list)).Connections, c => c.Id == record.Id);
        var source = record.ToSource();
        source.SnapshotGrantId = null;
        var bash = await service.RequestAsync(PipeProtocol.Methods.RemoteTest, new RemoteTestRequest { Source = source },
            json.RemoteTestRequest, json.RemoteTestResult);
        Assert.False(bash.Ok);
        Assert.False(bash.HostKeyUnconfirmed);
        Assert.Equal(Custos.Core.Messages.SnapshotRequired, bash.Error);
        Assert.True((await Send(new HelperRequest { Action = "revoke", ConnectionId = record.Id })).Ok);
        Assert.DoesNotContain((await Send(list)).Connections, c => c.Id == record.Id);
        var after = await service.SnapshotAsync();
        Assert.Equal(before.Tasks.Select(t => (t.Id, t.Revision)), after.Tasks.Select(t => (t.Id, t.Revision)));
    }
}
