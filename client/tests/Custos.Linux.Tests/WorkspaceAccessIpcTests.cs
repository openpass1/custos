using System.Text.Json;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Storage;
using Custos.Core.Tests;
using Custos.Service;
using Custos.Service.Agent;
using Custos.Service.Ipc;
using Custos.Service.Platform;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

/// <summary>One isolated process per local identity. Only the signed HTTPS panel runs in memory.</summary>
public sealed class WorkspaceAccessIpcTests
{
    private sealed class InterruptibleProtector : ISecretProtector
    {
        private readonly XorProtector _inner = new();
        public Action? OnProtect { get; set; }
        public byte[] Protect(byte[] data)
        {
            OnProtect?.Invoke();
            return _inner.Protect(data);
        }
        public byte[] Unprotect(byte[] data) => _inner.Unprotect(data);
    }

    [Fact]
    public void Changes_during_enrollment_do_not_overwrite_a_suspension_or_reuse_a_preset_name()
    {
        string folder = TestPlace.NewFolder("pending-permissions");
        var protector = new InterruptibleProtector();
        var config = new ConfigStore(folder, protector);
        config.Load();
        config.SaveSettings(new AgentSettings { AllowRemoteEdit = true });
        var store = new LinkStore(folder, protector);
        Assert.True(store.Load());
        using var panel = new FakeMonitorServer();
        using var client = new MonitorClient(panel);
        var database = new AgentDatabase(Path.Combine(folder, "agent.db"));
        using var link = new ServerLink(store, database, new FakeMonitorHost(), client);
        var grant = new WorkspaceGrant("nonce", FakeMonitorServer.Url, "0123456789ABCDEF", false, [new("/srv/archive", new string('a', 64))]);
        link.Connect(config, FakeMonitorServer.Url, panel.Code, grant);
        store.Update(state => state.AgentId = panel.AgentId);
        string Stamp() => Assert.IsType<string>(link.Describe(config.ConfigRevision).WorkspaceChangeStamp);
        string before = Stamp();
        protector.OnProtect = link.WorkspacePresetsChanged;
        Assert.False(link.TryConnect(config, FakeMonitorServer.Url, "replacement", grant, before));
        Assert.NotEqual(before, Stamp());
        Assert.Equal(panel.Code, store.GetCode());
        before = Stamp();
        protector.OnProtect = () => store.Update(state =>
        {
            state.AgentId = null;
            state.Workspace = state.Workspace!.Suspend();
        });
        Assert.False(link.TryConnect(config, FakeMonitorServer.Url, "replacement", grant, before));
        Assert.Null(store.Get().AgentId);
        Assert.Empty(store.Get().Workspace!.Roots);
        Assert.Equal(panel.Code, store.GetCode());
    }

    [Theory]
    [InlineData(FakeMonitorServer.Url)]
    [InlineData("https://new.example")]
    public void Recheck_the_binding_after_protecting_the_code_before_changing_either_file_or_the_outbox(string url)
    {
        string folder = TestPlace.NewFolder("pending-switch");
        var protector = new InterruptibleProtector();
        var config = new ConfigStore(folder, protector);
        config.Load();
        config.SaveSettings(new AgentSettings { AllowRemoteEdit = true });
        var store = new LinkStore(folder, protector);
        Assert.True(store.Load());
        using var panel = new FakeMonitorServer();
        using var client = new MonitorClient(panel);
        var database = new AgentDatabase(Path.Combine(folder, "agent.db"));
        var host = new FakeMonitorHost();
        using var link = new ServerLink(store, database, host, client);
        link.Connect(config, FakeMonitorServer.Url, panel.Code);
        link.Enqueue(RunReports.StartPath, "{}"u8.ToArray());
        string Stamp() => Assert.IsType<string>(link.Describe(config.ConfigRevision).BindingStamp);
        string before = Stamp();
        string agentId = Guid.NewGuid().ToString();
        protector.OnProtect = () => store.Update(state => state.AgentId = agentId);
        Assert.False(link.TryConnect(config, url, "replacement", null, null, before));
        string registered = Stamp();
        Assert.NotEqual(before, registered);
        Assert.False(link.TryReset(config, before));
        Assert.Equal(registered, Stamp());
        config.Load();
        Assert.True(store.Load(expectBinding: true));
        Assert.Equal(FakeMonitorServer.Url, config.GetSettings().ServerUrl);
        Assert.Equal(agentId, store.Get().AgentId);
        Assert.Equal(panel.Code, store.GetCode());
        Assert.Equal(1, database.CountReports());
        protector.OnProtect = null;
        Assert.True(link.TryConnect(config, url, "replacement", null, null, registered));
        host.ServerUrl = url;
        Assert.Equal(url, config.GetSettings().ServerUrl);
        Assert.Equal("replacement", store.GetCode());
        Assert.Equal(url == FakeMonitorServer.Url ? 1 : 0, database.CountReports());
        Assert.False(link.TryReset(config, registered));
        Assert.True(link.TryReset(config, Stamp()));
        Assert.Null(config.GetSettings().ServerUrl);
        Assert.Null(store.GetCode());
        Assert.Equal(0, database.CountReports());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FakeMonitorServer.Url)]
    [InlineData("https://new.example")]
    public async Task A_binding_change_waiting_for_a_task_save_leaves_the_link_readable(string? url)
    {
        string folder = TestPlace.NewFolder("binding-lock-order");
        var protector = new InterruptibleProtector();
        var config = new ConfigStore(folder, protector);
        config.Load();
        config.SaveSettings(new AgentSettings { AllowRemoteEdit = true });
        var store = new LinkStore(folder, protector);
        Assert.True(store.Load());
        using var panel = new FakeMonitorServer();
        using var client = new MonitorClient(panel);
        var database = new AgentDatabase(Path.Combine(folder, "agent.db"));
        using var link = new ServerLink(store, database, new FakeMonitorHost(), client);
        link.Connect(config, FakeMonitorServer.Url, panel.Code);
        string stamp = Assert.IsType<string>(link.Describe(config.ConfigRevision).BindingStamp);

        var token = TestContext.Current.CancellationToken;
        var limit = TimeSpan.FromSeconds(10);
        using var ready = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        Thread? writer = null;
        void BeforeBinding()
        {
            ready.Set();
            Assert.True(resume.Wait(limit, token));
            Volatile.Write(ref writer, Thread.CurrentThread);
        }

        // Connect must get past its initial settings read before the task save takes the lock.
        protector.OnProtect = BeforeBinding;
        // Use dedicated threads so a busy test worker pool cannot stall the reader behind the writer.
        var change = Task.Factory.StartNew(() =>
        {
            if (url is not null)
            {
                return link.TryConnect(config, url, "replacement", null, null, stamp);
            }
            BeforeBinding();
            return link.TryReset(config, stamp);
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(ready.Wait(limit, token));
        Task<string?> read;
        bool readable;
        using (config.EnterBindingChange())
        {
            resume.Set();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref writer) is { } thread
                && (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, limit));
            // Helper and database saves read the link while holding the configuration lock.
            // A separate reader lets us release that lock even if the order regresses.
            read = Task.Factory.StartNew(store.GetCode, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            readable = SpinWait.SpinUntil(() => read.IsCompleted, limit);
            config.SaveSettings(config.GetSettings());
        }
        Assert.False(await change.WaitAsync(limit, token));
        Assert.True(readable);
        Assert.Equal(panel.Code, await read.WaitAsync(limit, token));
    }

    [Fact]
    public Task Only_a_local_administrator_can_replace_or_revoke_the_grant_seen_in_the_dialog() =>
        WithAgentAsync(Environment.GetEnvironmentVariable("CUSTOS_WORKSPACE_ACCESS_LAB"), ExerciseAsync);

    internal static async Task WithAgentAsync(string? role,
        Func<ServiceClient, FakeMonitorServer, bool, CancellationToken, Task> exercise, string? serviceVersion = null)
    {
        Assert.SkipUnless(role is "1" or "user", "Requires its own Linux service and socket.");
        Assert.False(TestPlace.Installed);
        Assert.Equal(TestPlace.Socket, PipeProtocol.UnixSocketPath);
        Assert.Equal(Path.Combine(TestPlace.Data, "config"), DataFolders.Config);
        Assert.False(Directory.Exists(DataFolders.Config));
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        config.SaveSettings(new AgentSettings { CheckUpdates = false, AllowAllUsersEdit = true, AllowRemoteEdit = true });
        if (role == "user")
        {
            // An ordinary peer must be refused before the service considers a program password.
            config.SetProgramPasswordHash(ProgramPassword.Hash(Guid.NewGuid().ToString("N")));
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var token = limit.Token;
        using var panel = new FakeMonitorServer { Status = "approved" };
        using var monitor = new MonitorClient(panel);
        var info = new ServiceInfo(RunMode.Console) { Version = serviceVersion ?? CustosInfo.Version };
        var events = new AgentEvents();
        using var agent = new AgentService(info, events, NullLogger<AgentService>.Instance) { TestMonitorClient = monitor };
        using var pipe = new PipeServer(info, agent, events, NullLogger<PipeServer>.Instance);
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(token);
            await pipe.StartAsync(token);
            await using var client = await ServiceClient.ConnectAsync(null, TimeSpan.FromSeconds(15), token);
            var hello = await client.RequestAsync(PipeProtocol.Methods.Hello,
                new HelloRequest { Protocol = PipeProtocol.Version, ClientVersion = CustosInfo.Version },
                IpcJsonContext.Default.HelloRequest, IpcJsonContext.Default.HelloResult, token);
            Assert.Equal(role == "1", hello.IsAdmin);
            Assert.Equal(info.Version, hello.ServiceVersion);
            await exercise(client, panel, hello.IsAdmin, token);
            if (hello.IsAdmin)
            {
                var pending = agent.GetSnapshot().Settings;
                var restricted = agent.GetSnapshot().Settings;
                restricted.AllowAllUsersEdit = false;
                agent.SaveSettings(restricted, "admin", isAdmin: true);
                var refusal = Assert.Throws<AgentRequestException>(() => agent.SaveSettings(pending, "user", isAdmin: false));
                Assert.Equal(PipeProtocol.Errors.Forbidden, refusal.Code);
                Assert.False(agent.AllUsersMayEdit);
            }
        }
        finally
        {
            await pipe.StopAsync(CancellationToken.None);
            await agent.StopAsync(CancellationToken.None);
        }
    }

    private static async Task ExerciseAsync(ServiceClient client, FakeMonitorServer panel, bool admin, CancellationToken token)
    {
        var json = IpcJsonContext.Default;
        Task<AgentSnapshot> Snapshot() => client.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance,
            json.EmptyRequest, json.AgentSnapshot, token);
        Task<OkResult> Send(ServerConnectRequest request) => client.RequestAsync(PipeProtocol.Methods.ServerConnect,
            request, json.ServerConnectRequest, json.OkResult, token);
        ServerConnectRequest Plain() => new() { ServerUrl = FakeMonitorServer.Url, Code = panel.Code };
        async Task<ServerConnectRequest> Change(params string[] roots)
        {
            var request = Plain();
            request.ExpectedWorkspaceChangeStamp = (await Snapshot()).Server.WorkspaceChangeStamp;
            Assert.False(string.IsNullOrEmpty(request.ExpectedWorkspaceChangeStamp));
            request.WorkspaceRoots = [.. roots];
            request.WorkspaceDatabase = request.WorkspaceCloud = false;
            request.WorkspaceApplications = [];
            request.ApplicationRoots = [];
            request.WorkspaceSftpTasks = [];
            return request;
        }
        async Task<ServerLinkInfo> Apply(ServerConnectRequest request, string mode)
        {
            int previous = panel.To("agent/heartbeat").Count();
            var result = await Send(request);
            Assert.True(result.Ok, result.Message);
            await Waiting.Until(() => panel.To("agent/heartbeat").Count() > previous, "new signed workspace heartbeat");
            var snapshot = await ServiceFixture.WaitAsync(Snapshot, state => state.Server.State == ServerLinkStates.Approved);
            Assert.Equal(mode, snapshot.Server.WorkspaceMode);
            Assert.Equal(panel.AgentId, snapshot.Server.AgentId);
            return snapshot.Server;
        }
        async Task Reject(ServerConnectRequest request, string code)
        {
            var before = (await Snapshot()).Server;
            var saved = Binding();
            var error = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(request));
            Assert.Equal(code, error.Code);
            var after = (await Snapshot()).Server;
            Assert.Equal(before.ServerUrl, after.ServerUrl);
            Assert.Equal(before.AgentId, after.AgentId);
            Assert.Equal(before.WorkspaceChangeStamp, after.WorkspaceChangeStamp);
            var current = Binding();
            Assert.Equal(saved?.RegistrationCodeDpapi, current?.RegistrationCodeDpapi);
            Assert.Equal(saved?.Workspace?.Nonce, current?.Workspace?.Nonce);
        }
        async Task SetRemoteEdit(bool allow, string mode = "suspended")
        {
            var settings = (await Snapshot()).Settings;
            settings.AllowRemoteEdit = allow;
            Assert.True((await client.RequestAsync(PipeProtocol.Methods.SettingsSave, new SettingsSaveRequest { Settings = settings },
                json.SettingsSaveRequest, json.OkResult, token)).Ok);
            var snapshot = await Snapshot();
            Assert.Equal(allow, snapshot.Settings.AllowRemoteEdit);
            Assert.Equal(mode, snapshot.Server.WorkspaceMode);
        }
        WorkspaceGrant CheckRelease(bool announced)
        {
            var local = Binding()!.Workspace!;
            Assert.True(local.Revoked);
            Assert.Empty(local.Roots);
            var last = panel.To("agent/heartbeat").Last();
            Assert.True(last.SignatureValid);
            Assert.False(last.Json.AsObject().ContainsKey("workspace"));
            if (announced)
            {
                Assert.True(last.Json["workspace_revoked"]!.GetValue<bool>());
            }
            else
            {
                Assert.False(last.Json.AsObject().ContainsKey("workspace_revoked"));
            }
            return local;
        }

        string first = TestPlace.NewFolder("first");
        string second = TestPlace.NewFolder("second");
        var initial = await Snapshot();
        Assert.True(initial.Settings.AllowAllUsersEdit);
        Assert.Null(initial.Server.WorkspaceMode);
        if (!admin)
        {
            await Reject(await Change(first), PipeProtocol.Errors.Forbidden);
            await Reject(await Change(), PipeProtocol.Errors.Forbidden);
            Assert.Empty(panel.Requests);
            return;
        }

        var missingRoots = Plain();
        missingRoots.ExpectedWorkspaceChangeStamp = initial.Server.WorkspaceChangeStamp;
        await Reject(missingRoots, PipeProtocol.Errors.Invalid);
        await Reject(await Change(), PipeProtocol.Errors.Invalid);
        var partial = await Change(first);
        partial.WorkspaceSftpTasks = null;
        await Reject(partial, PipeProtocol.Errors.Invalid);
        await Apply(await Change(first), "folders");
        Assert.Equal(first, Assert.Single(Binding()!.Workspace!.Roots).Path);
        // Let the first inventory finish before saving an SFTP destination. No network probe is part of this test.
        await Waiting.Until(() => panel.To(ServerLink.InventoryPath).Any(), "initial inventory");

        // Another local client changes only the roots. A stale dialog sees the same summary in both cases.
        var staleChange = await Change(first);
        var staleOff = await Change();
        var other = await Change(second);
        other.ExpectedWorkspaceChangeStamp = null; // Older CLI.
        var replaced = await Apply(other, "folders");
        Assert.NotEqual(staleOff.ExpectedWorkspaceChangeStamp, replaced.WorkspaceChangeStamp);
        await Reject(staleChange, PipeProtocol.Errors.Conflict);
        await Reject(staleOff, PipeProtocol.Errors.Conflict);
        // No password prompt or second snapshot. Deliver a delayed command directly to the service.
        var reconnect = Plain();
        reconnect.ExpectedBindingStamp = staleChange.ExpectedWorkspaceChangeStamp;
        await Reject(reconnect, PipeProtocol.Errors.Conflict);
        reconnect.ServerUrl = "https://other.invalid";
        await Reject(reconnect, PipeProtocol.Errors.Conflict);
        var reset = new ServerResetRequest { ExpectedBindingStamp = staleChange.ExpectedWorkspaceChangeStamp };
        var conflict = await Assert.ThrowsAsync<ServiceRequestException>(() => client.RequestAsync(PipeProtocol.Methods.ServerReset,
            reset, json.ServerResetRequest, json.OkResult, token));
        Assert.Equal(PipeProtocol.Errors.Conflict, conflict.Code);
        Assert.Equal(replaced.WorkspaceChangeStamp, (await Snapshot()).Server.BindingStamp);
        Assert.Equal(second, Assert.Single(Binding()!.Workspace!.Roots).Path);

        var differentPanel = await Change(first);
        differentPanel.ServerUrl = "https://other.invalid";
        await Reject(differentPanel, PipeProtocol.Errors.Invalid);
        var wrongKey = await Change(first);
        wrongKey.Code = panel.Code[..^1] + (panel.Code[^1] == '0' ? '1' : '0');
        await Reject(wrongKey, PipeProtocol.Errors.Invalid);
        await Reject(await Change(first, first), PipeProtocol.Errors.Invalid);

        var all = await Change(first);
        await AddScopesAsync(client, all, first, token);
        // Even with the same grant, the local templates and accounts have changed since the dialog opened.
        await Reject(all, PipeProtocol.Errors.Conflict);
        all.ExpectedWorkspaceChangeStamp = (await Snapshot()).Server.WorkspaceChangeStamp;
        var granted = await Apply(all, "helper+database");
        Assert.True(granted.WorkspaceApplicationGranted && granted.WorkspaceSftpGranted && granted.WorkspaceCloudGranted);
        var savedGrant = Binding()!.Workspace!;
        Assert.Equal(first, Assert.Single(savedGrant.Roots).Path);
        Assert.Equal(Assert.Single(all.ApplicationRoots!), Assert.Single(savedGrant.Application!.Roots).Path);
        Assert.Equal(Assert.Single(all.WorkspaceSftpTasks!), Assert.Single(savedGrant.Sftp!.Targets).TaskId);
        var summary = JsonSerializer.Serialize(granted, json.ServerLinkInfo);
        Assert.DoesNotContain(first, summary, StringComparison.Ordinal);
        Assert.DoesNotContain(savedGrant.Nonce, summary, StringComparison.Ordinal);
        var beat = panel.To("agent/heartbeat").Last();
        Assert.True(beat.SignatureValid);
        Assert.DoesNotContain(first, beat.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(savedGrant.Nonce, beat.Body, StringComparison.Ordinal);
        var advertised = JsonSerializer.Deserialize(beat.Body, MonitorJsonContext.Default.HeartbeatBody)!.Workspace!;
        Assert.True(advertised.Helper && advertised.Database && advertised.Application && advertised.Sftp && advertised.Cloud);
        await Apply(Plain(), "helper+database");
        Assert.Equal(savedGrant.Nonce, Binding()!.Workspace!.Nonce);
        var unknown = await Change(second);
        unknown.WorkspaceSftpTasks = [TaskDefinition.NewId()];
        await Reject(unknown, PipeProtocol.Errors.Invalid);

        var password = new PasswordRequest { Password = Guid.NewGuid().ToString("N") };
        await client.RequestAsync(PipeProtocol.Methods.PasswordSet, password, json.PasswordRequest, json.OkResult, token);
        await client.RequestAsync(PipeProtocol.Methods.PasswordLock, EmptyRequest.Instance, json.EmptyRequest, json.OkResult, token);
        await Reject(await Change(), PipeProtocol.Errors.PasswordRequired);
        await client.RequestAsync(PipeProtocol.Methods.PasswordUnlock, password, json.PasswordRequest, json.OkResult, token);
        var folders = await Apply(await Change(second), "folders");
        Assert.False(folders.WorkspaceApplicationGranted || folders.WorkspaceSftpGranted || folders.WorkspaceCloudGranted);

        var active = await Change(first);
        await SetRemoteEdit(false);
        await Reject(await Change(first), PipeProtocol.Errors.Invalid);
        await SetRemoteEdit(true);
        await Reject(active, PipeProtocol.Errors.Conflict);
        await Apply(Plain(), "suspended");
        Assert.Null(panel.To("agent/heartbeat").Last().Json["workspace"]);

        // A release takes effect locally even while remote editing suppresses the announcement.
        await Apply(await Change(first), "folders");
        await SetRemoteEdit(false);
        await Apply(await Change(), "off");
        var withheld = CheckRelease(announced: false);
        await SetRemoteEdit(true, "off");
        await Apply(Plain(), "off"); // Trigger the next heartbeat without supplying new permissions.
        Assert.Equal(withheld.Nonce, CheckRelease(announced: true).Nonce);

        await Apply(await Change(first), "folders");
        var revoked = await Apply(await Change(), "off");
        Assert.False(revoked.WorkspaceApplicationGranted || revoked.WorkspaceSftpGranted || revoked.WorkspaceCloudGranted);
        CheckRelease(announced: true);
        Assert.Single(panel.To("agent/register"));
        // Preserve the wire format used by pre-2.0.1 interfaces.
        Assert.True((await client.RequestAsync(PipeProtocol.Methods.ServerReset, EmptyRequest.Instance,
            json.EmptyRequest, json.OkResult, token)).Ok);
        Assert.Null((await Snapshot()).Server.ServerUrl);
    }

    private static LinkState? Binding()
    {
        string file = Path.Combine(DataFolders.Config, LinkStore.FileName);
        return File.Exists(file) ? JsonSerializer.Deserialize(File.ReadAllBytes(file), MonitorJsonContext.Default.LinkState) : null;
    }

    private static async Task AddScopesAsync(ServiceClient client, ServerConnectRequest request, string storage, CancellationToken token)
    {
        var json = IpcJsonContext.Default;
        async Task<string> Save(TaskDefinition task) => (await client.RequestAsync(PipeProtocol.Methods.TaskSave,
            new TaskSaveRequest { Task = task }, json.TaskSaveRequest, json.TaskSaveResult, token)).Task.Id;
        var account = await client.RequestAsync(PipeProtocol.Methods.CredentialSave,
            new CredentialInput { Credential = new Credential { Kind = CredentialKinds.Sftp, User = "lab" }, Password = "fixture" },
            json.CredentialInput, json.CredentialSaveResult, token);
        var sftp = await Save(new TaskDefinition
        {
            Name = "SFTP", Enabled = false, Sources = [new() { Path = storage }],
            Destinations = [new() { Kind = DestinationKinds.Sftp, Host = "127.0.0.1", Path = "/backup", CredentialId = account.Credential.Id }],
        });
        var template = await Save(new TaskDefinition
        {
            Name = "Web", Enabled = false, DbServers = [new() { Engine = DbEngines.MariaDb, BinDir = "/usr/bin" }],
            Destinations = [new() { Path = storage }],
        });
        request.WorkspaceHelper = request.WorkspaceDatabase = request.WorkspaceCloud = true;
        request.WorkspaceApplications = [template];
        request.ApplicationRoots = [TestPlace.NewFolder("web")];
        request.WorkspaceSftpTasks = [sftp];
    }
}
