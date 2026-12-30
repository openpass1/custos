using System.IO.Pipes;
using Custos.Core;
using Custos.Core.Cloud;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Tests;
using Custos.Service.Platform;
using static Custos.Linux.Tests.CliProcess;

namespace Custos.Linux.Tests;

/// <summary>A fresh local agent and an in-memory panel. No account or token exchange at an OAuth provider.</summary>
public sealed class ConnectionCliTests
{
    [Fact]
    public Task Panel_and_cloud_commands_unlock_only_their_connection_and_keep_secrets_separate() =>
        WorkspaceAccessIpcTests.WithAgentAsync(Environment.GetEnvironmentVariable("CUSTOS_CONNECTION_CLI_LAB"), ExerciseAsync);

    [Theory]
    [InlineData("https://other.invalid", 1)]
    [InlineData("https://CUSTOS.EXAMPLE.LAN:443/", 0)]
    public async Task Connect_only_reports_success_for_the_requested_panel(string observedUrl, int expectedExit)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_CONNECTION_CLI_LAB") is "1" or "user",
            "Requires its own Linux service socket.");
        Assert.False(TestPlace.Installed);
        Assert.Equal(TestPlace.Socket, PipeProtocol.UnixSocketPath);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var json = IpcJsonContext.Default;
        await using var pipe = new NamedPipeServerStream(TestPlace.Socket, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var channel = new PipeChannel(pipe, PipeProtocol.MaxRequestBytes);
        var cli = RunAsync(expectedExit, ["connect", FakeMonitorServer.Url + "#" + FakeMonitorServer.RegistrationKey], cancellationToken: token);
        await pipe.WaitForConnectionAsync(token);
        async Task<PipeMessage> Receive(string method)
        {
            var message = await channel.ReceiveAsync(token);
            Assert.NotNull(message);
            Assert.Equal(method, message.Method);
            return message;
        }

        var hello = await Receive(PipeProtocol.Methods.Hello);
        await channel.SendAsync(PipeMessage.Success(hello.Id!.Value, new HelloResult
        {
            Protocol = PipeProtocol.Version, ServiceVersion = CustosInfo.Version, State = PipeProtocol.ServiceStates.Running,
            StartedAt = DateTimeOffset.UtcNow, IsAdmin = true,
        }, json.HelloResult), token);
        var snapshot = new AgentSnapshot { Server = { ConditionalBindingSupported = true, WorkspaceChangeStamp = "before" } };
        var before = await Receive(PipeProtocol.Methods.Snapshot);
        await channel.SendAsync(PipeMessage.Success(before.Id!.Value, snapshot, json.AgentSnapshot), token);
        var connect = await Receive(PipeProtocol.Methods.ServerConnect);
        Assert.Equal("before", connect.GetData(json.ServerConnectRequest).ExpectedBindingStamp);
        await channel.SendAsync(PipeMessage.Success(connect.Id!.Value, OkResult.Instance, json.OkResult), token);

        // A second administrator can switch panels after the write but before the first status poll.
        var after = await Receive(PipeProtocol.Methods.Snapshot);
        snapshot.Server.ServerUrl = observedUrl;
        snapshot.Server.State = ServerLinkStates.Approved;
        snapshot.Server.WorkspaceChangeStamp = "after";
        await channel.SendAsync(PipeMessage.Success(after.Id!.Value, snapshot, json.AgentSnapshot), token);
        string output = await cli;
        if (expectedExit != 0)
        {
            Assert.Contains(LinuxStrings.CliPanelChanged, output, StringComparison.Ordinal);
            Assert.DoesNotContain(observedUrl, output, StringComparison.Ordinal);
        }
    }

    private static async Task ExerciseAsync(ServiceClient client, FakeMonitorServer panel, bool admin, CancellationToken token)
    {
        var json = IpcJsonContext.Default;
        Task<AgentSnapshot> Snapshot() => client.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance,
            json.EmptyRequest, json.AgentSnapshot, token);
        Task<CloudAppsResult> Apps() => client.RequestAsync(PipeProtocol.Methods.CloudAppsGet, EmptyRequest.Instance,
            json.EmptyRequest, json.CloudAppsResult, token);
        Task<OkResult> ChangePassword(string password) => client.RequestAsync(PipeProtocol.Methods.PasswordSet,
            new PasswordRequest { Password = password }, json.PasswordRequest, json.OkResult, token);
        async Task<int> Count(string message)
        {
            var log = await client.RequestAsync(PipeProtocol.Methods.LogRecent, EmptyRequest.Instance, json.EmptyRequest, json.LogResult, token);
            return log.Lines.Count(line => line.Text == message);
        }

        string password = Guid.NewGuid().ToString("N");
        string next = Guid.NewGuid().ToString("N");
        string secret = Guid.NewGuid().ToString("N");
        string original = Guid.NewGuid().ToString("N");
        string appId = Guid.NewGuid().ToString("N");
        string line = FakeMonitorServer.Url + "#" + panel.Code;
        string[] connect = ["connect", line, "--workspace-root", TestPlace.NewFolder("cli-grant"), "--workspace-cloud"];
        string[] disconnect = ["disconnect"];
        string[] login = ["cloud", "login", "dropbox"];
        string[] app = ["cloud", "app", "dropbox"];
        string[] list = ["cloud", "list"];
        const string denied = "?error=access_denied";
        async Task<string> Run(int expected, string[] args, string? input = null, params Reply[] replies)
        {
            string output = await RunAsync(expected, args, input, replies, token);
            foreach (string value in new[] { password, next, secret, original, denied, panel.Code })
            {
                Assert.False(output.Contains(value, StringComparison.Ordinal), "CLI exposed private input.");
            }
            foreach (string prompt in new[] { LinuxStrings.CliUpdatePasswordPrompt, LinuxStrings.CliCloudCode })
            {
                Assert.Equal(replies.Count(reply => reply.Prompt == prompt), output.Split(prompt, StringSplitOptions.None).Length - 1);
            }
            return output;
        }

        if (admin)
        {
            // With no program password, automation may still supply the two application fields.
            await Run(0, ["cloud", "app", "yadisk"], "first-app\n" + original + "\n");
            Assert.True((await Apps()).Own.Yadisk?.ClientSecret == original);
            Assert.True((await ChangePassword(password)).Ok);
        }
        Assert.True((await Snapshot()).Settings.AllowAllUsersEdit);
        var before = (await Snapshot()).Server;
        foreach (string[] args in new[] { connect, disconnect, app, login, new[] { "cloud", "login", "gdrive" } })
        {
            string output = await Run(1, args, password + "\n" + secret + "\n");
            Assert.Contains(admin ? LinuxStrings.CliUpdatePasswordNeedsTerminal : LinuxStrings.CliForbidden, output, StringComparison.Ordinal);
            Assert.DoesNotContain(LinuxStrings.CliCloudClientId, output, StringComparison.Ordinal);
            Assert.DoesNotContain(LinuxStrings.CliCloudOpenBrowser, output, StringComparison.Ordinal);
        }
        Assert.Equal(before.WorkspaceChangeStamp, (await Snapshot()).Server.WorkspaceChangeStamp);
        Assert.Empty(panel.Requests);
        if (!admin)
        {
            Assert.Contains(LinuxStrings.CliForbidden, await Run(1, list), StringComparison.Ordinal);
            return;
        }

        Assert.Contains(LinuxStrings.CliCloudNoAccounts, await Run(0, list), StringComparison.Ordinal);
        Assert.Null((await Apps()).Own.Dropbox);
        string prompt = LinuxStrings.CliUpdatePasswordPrompt;
        var unlock = new Reply(prompt, password + "\r");
        Assert.Contains(Messages.PasswordWrong, await Run(1, connect, replies: [new(prompt, next + "\r")]), StringComparison.Ordinal);
        Assert.Empty(panel.Requests);
        await Run(0, connect, replies: [unlock]);
        Assert.True((await Snapshot()).Server.WorkspaceCloudGranted);
        Assert.Single(panel.To("agent/register"));
        string connected = Messages.Format(Messages.MonitorConnectedBy, FakeMonitorServer.Url, Environment.UserName);
        Assert.Equal(1, await Count(connected));
        await Run(0, ["connect", line], replies: [unlock]);
        Assert.True((await Snapshot()).Server.WorkspaceCloudGranted);
        Assert.Equal(2, await Count(connected));

        // A second administrator replaces the grant while this terminal is waiting. Never overwrite that change.
        async Task ReplaceGrant()
        {
            var request = new ServerConnectRequest
            {
                ServerUrl = FakeMonitorServer.Url, Code = panel.Code, WorkspaceRoots = [TestPlace.NewFolder("other")],
                WorkspaceDatabase = false, WorkspaceCloud = false, WorkspaceSftpTasks = [], WorkspaceApplications = [], ApplicationRoots = [],
                ExpectedWorkspaceChangeStamp = (await Snapshot()).Server.WorkspaceChangeStamp,
            };
            Assert.True((await client.RequestAsync(PipeProtocol.Methods.ServerConnect, request, json.ServerConnectRequest, json.OkResult, token)).Ok);
        }
        string conflict = await Run(1, connect, replies: [new(prompt, password + "\r", ReplaceGrant)]);
        Assert.Contains(LinuxStrings.WorkspaceChanged, conflict, StringComparison.Ordinal);
        Assert.False((await Snapshot()).Server.WorkspaceCloudGranted);
        Assert.Equal(3, await Count(connected));

        foreach (string[] args in new[] { new[] { "connect", line }, disconnect })
        {
            string stale = await Run(1, args, replies: [new(prompt, password + "\r", ReplaceGrant)]);
            Assert.Contains(LinuxStrings.CliPanelChanged, stale, StringComparison.Ordinal);
        }
        Assert.Equal(5, await Count(connected));
        Assert.Contains(LinuxStrings.CliDisconnectHelp, await Run(0, ["disconnect", "--help"]), StringComparison.Ordinal);
        await Run(1, ["disconnect", "--password-stdin"], password + "\n");
        await Run(130, disconnect, replies: [new(prompt, "\u0003")]);
        Assert.Equal(panel.AgentId, (await Snapshot()).Server.AgentId);
        await Run(0, disconnect, replies: [unlock]);
        Assert.Equal(ServerLinkStates.Off, (await Snapshot()).Server.State);
        Assert.Equal(1, await Count(Messages.Format(Messages.MonitorResetBy, Environment.UserName)));

        await Run(1, app, replies: [new(prompt, "\r")]);
        Assert.Null((await Apps()).Own.Dropbox);
        var updated = new Reply(prompt, next + "\r");
        await Run(0, app, replies: [unlock, new(LinuxStrings.CliCloudClientId, appId + "\r"),
            new(LinuxStrings.CliCloudClientSecretOptional, secret + "\r", () => ChangePassword(next)), updated]);
        var apps = (await Apps()).Own;
        Assert.True(apps.Dropbox?.ClientId == appId && apps.Dropbox.ClientSecret == secret
            && apps.Yadisk?.ClientId == "first-app" && apps.Yadisk.ClientSecret == original);
        Assert.Equal(2, await Count(Messages.Format(Messages.CloudAppsSaved, Environment.UserName)));

        // The provider refusal is parsed locally. Only finish may be retried after the password changes.
        string result = await Run(1, login, replies: [updated,
            new(LinuxStrings.CliCloudCode, denied + "\r", () => ChangePassword(password)), unlock]);
        Assert.Contains(Messages.Format(Messages.CloudSignInRefused, CloudService.Dropbox.Name), result, StringComparison.Ordinal);
        Assert.Equal(2, result.Split(LinuxStrings.CliCloudOpenBrowser, StringSplitOptions.None).Length);
        Assert.Empty((await Snapshot()).Credentials);
    }
}
