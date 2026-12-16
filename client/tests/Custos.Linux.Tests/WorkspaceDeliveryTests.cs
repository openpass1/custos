using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Agent;
using Custos.Core.Monitor;
using Custos.Core.Storage;
using Custos.Core.Tests;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class WorkspaceDeliveryTests
{
    [Fact]
    public async Task Signed_redelivery_after_restart_uses_the_original_reply_and_rechecks_local_permission()
    {
        var token = TestContext.Current.CancellationToken;
        string folder = TestPlace.NewFolder("workspace-delivery");
        string root = Directory.CreateDirectory(Path.Combine(folder, "private-root")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "first"));
        string journal = Path.Combine(folder, "panel-operations.db");
        string revision = new('a', 64);
        var server = new FakeMonitorServer { Status = "approved" };
        using var client = new MonitorClient(server);
        var database = new AgentDatabase(Path.Combine(folder, "agent.db"));
        var config = new ConfigStore(folder, new XorProtector());
        config.Load();
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var permission = WorkspaceFiles.CreateGrant(FakeMonitorServer.Url,
            MonitorCrypto.NormalizeFingerprint(MonitorCrypto.Fingerprint(server.ServerKey)), [root], false, true)!;
        var host = new FakeMonitorHost
        {
            LinuxProfileLab = true, ApplicationChecks = [], Workspace = new WorkspaceCapabilities(1, revision, true, true, false),
        };
        int invocations = 0;
        bool revokeDuringOperation = false;
        host.AsyncExecute = async (command, cancellation) =>
        {
            if (!AgentService.TryWorkspaceRequest(command, out string stamp, out string path, out _))
            {
                return CommandOutcome.WorkspaceError("bad_request");
            }
            return await new WorkspaceJournal(journal).RunAsync(command, () =>
            {
                invocations++;
                var result = WorkspaceFiles.Execute(permission, stamp, command.Kind, path, cancellation);
                if (revokeDuringOperation)
                {
                    host.Workspace = null;
                }
                return Task.FromResult(result);
            });
        };

        // Each delivery reopens the persisted registration, relaunches ServerLink and recreates the operation journal.
        async Task<FakeMonitorServer.Request> Deliver(string operation, bool first)
        {
            var store = new LinkStore(folder, new XorProtector());
            store.Load();
            using var link = new ServerLink(store, database, host, client, time);
            if (first)
            {
                link.Connect(server.Code, newServer: true, permission);
                await link.StepAsync(token);
                Assert.Equal(server.AgentId, store.Get().AgentId);
                string snapshot = Encoding.UTF8.GetString(config.BuildSnapshot(store.Get()));
                Assert.DoesNotContain("private-root", snapshot, StringComparison.Ordinal);
                Assert.DoesNotContain(permission.Nonce, snapshot, StringComparison.Ordinal);
            }
            Assert.Equal(permission.Nonce, store.Get().Workspace!.Nonce);
            string path = $"agent/commands/{operation}/result";
            server.Requests.Clear();
            server.Command(CommandKinds.WorkspaceList, new JsonObject { ["revision"] = revision, ["path"] = root },
                time.Now.AddMinutes(4), operation);
            server.Reply = request => first && request.Path == path
                ? throw new HttpRequestException("lost after dispatch") : null;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var execution = link.RunAsync(stop.Token);
            try
            {
                await Waiting.Until(() => server.To(path).Any(), "signed workspace result");
            }
            finally
            {
                await stop.CancelAsync();
                await execution;
            }
            Assert.DoesNotContain(server.To("agent/heartbeat"), request => request.Body.Contains("private-root", StringComparison.Ordinal));
            Assert.Equal(0, database.CountReports());
            var result = Assert.Single(server.To(path));
            Assert.True(result.SignatureValid);
            return result;
        }

        string id = Guid.NewGuid().ToString();
        var initial = await Deliver(id, first: true);
        Assert.Contains("first", initial.Body, StringComparison.Ordinal);
        Directory.CreateDirectory(Path.Combine(root, "later"));
        var replay = await Deliver(id, first: false);
        Assert.Equal(initial.Body, replay.Body);
        Assert.Equal(1, invocations);

        host.Workspace = host.Workspace with { Revision = new string('b', 64) };
        var stale = await Deliver(id, first: false);
        Assert.Equal("stale_revision", stale.Json["workspace"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain("first", stale.Body, StringComparison.Ordinal);
        Assert.Equal(1, invocations);

        host.Workspace = host.Workspace with { Revision = revision };
        revokeDuringOperation = true;
        var revoked = await Deliver(Guid.NewGuid().ToString(), first: false);
        Assert.Equal("stale_revision", revoked.Json["workspace"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain("later", revoked.Body, StringComparison.Ordinal);
        Assert.Equal(2, invocations);
    }
}
