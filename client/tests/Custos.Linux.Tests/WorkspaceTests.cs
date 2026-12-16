using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Linux.Cli;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class WorkspaceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string Revision = new('a', 64);
    private const string Url = "https://panel.test";
    private const string Fingerprint = "0123456789ABCDEF";
    private static WorkspaceGrant Grant(string root) =>
        Assert.IsType<WorkspaceGrant>(WorkspaceFiles.CreateGrant(Url, Fingerprint, [root], true, true));

    // Called with the live in-process agent by the database lab. The 6.4 request did not carry
    // workspace_database, so its replacement set cannot acknowledge losing that permission.
    internal static void VerifyLegacyReconnect(AgentService agent, string code, string root)
    {
        Assert.Equal("database", agent.GetSnapshot().Server.WorkspaceMode);
        const string oldBody = """{"workspace_roots":["/backup"],"workspace_helper":true}""";
        var old = JsonSerializer.Deserialize(oldBody, IpcJsonContext.Default.ServerConnectRequest)!;
        Assert.Null(old.WorkspaceDatabase);
        Assert.True(old.WorkspaceHelper);
        old.WorkspaceRoots = [root];
        var error = Assert.Throws<AgentRequestException>(() =>
            agent.ConnectServer(FakeMonitorServer.Url, code, "legacy-cli", old.WorkspaceRoots, old.WorkspaceHelper, old.WorkspaceDatabase));
        Assert.Equal(PipeProtocol.Errors.Invalid, error.Code);
        Assert.Equal("database", agent.GetSnapshot().Server.WorkspaceMode);
    }

    [Fact]
    public void Grant_is_explicit_and_needs_a_pinned_https_panel_and_trusted_local_roots()
    {
        const string line = "https://panel.test#code#fingerprint";
        string root = TestPlace.NewFolder("panel");
        Assert.True(Commands.TryConnectOptions([line], out var value, out var roots, out bool helper, out bool database));
        Assert.Equal(line, value);
        Assert.Null(roots);
        Assert.False(helper);
        Assert.False(database);
        Assert.False(Commands.TryConnectOptions([line, "--workspace-helper"], out _, out _, out _, out _));
        Assert.False(Commands.TryConnectOptions([line, "--workspace-root", root, "--workspace-off"], out _, out _, out _, out _));
        Assert.True(Commands.TryConnectOptions([line, "--workspace-root", root, "--workspace-helper"], out _, out roots, out helper, out database));
        Assert.Equal([root], roots);
        Assert.True(helper);
        Assert.False(database);
        Assert.True(Grant(root).Helper);
        Assert.Null(WorkspaceFiles.CreateGrant(Url, Fingerprint, roots, true, false));
        Assert.Null(WorkspaceFiles.CreateGrant(Url, null, roots, true, true));
        Assert.Null(WorkspaceFiles.CreateGrant("http://panel.test", Fingerprint, roots, true, true));
        Assert.Null(WorkspaceFiles.CreateGrant(Url, Fingerprint, [root, root], true, true));
        Assert.True(Commands.TryConnectOptions([line, "--workspace-off"], out _, out roots, out helper, out database));
        Assert.Empty(roots!);
        Assert.False(helper);
        Assert.False(database);
        Assert.True(WorkspaceFiles.CreateGrant(Url, Fingerprint, roots, false, false)!.Revoked);
        Assert.Null(WorkspaceFiles.CreateGrant(Url, null, roots, false, false));
        Assert.Null(WorkspaceFiles.CreateGrant(Url, null, roots, true, false));
    }

    [Fact]
    public void Database_is_a_separate_grant_and_cannot_be_combined_with_revocation()
    {
        const string line = "https://panel.test#code#fingerprint";
        const string option = "--workspace-database";
        string root = TestPlace.NewFolder("panel-db");
        Assert.False(Commands.TryConnectOptions([line, option], out _, out _, out _, out _));
        Assert.False(Commands.TryConnectOptions([line, option, "--workspace-off"], out _, out _, out _, out _));
        Assert.False(Commands.TryConnectOptions([line, option, "--workspace-root", root, option], out _, out _, out _, out _));
        Assert.True(Commands.TryConnectOptions([line, "--workspace-root", root, option], out _, out var roots, out bool helper, out bool database));
        Assert.False(helper);
        Assert.True(database);
        var grant = WorkspaceFiles.CreateGrant(Url, Fingerprint, roots, helper, editable: true, database: database);
        Assert.True(grant!.Database);
        Assert.False(grant.Helper);
        Assert.Null(WorkspaceFiles.CreateGrant(Url, Fingerprint, [], false, editable: true, database: true));
        Assert.Null(WorkspaceFiles.CreateGrant(Url, Fingerprint, roots, false, editable: false, database: true));
        Assert.True(Commands.TryConnectOptions([line, option, "--workspace-helper", "--workspace-root", root],
            out _, out roots, out helper, out database));
        Assert.True(helper);
        Assert.True(database);
        Assert.Equal([root], roots);
    }

    [Fact]
    public void Folders_must_match_their_pinned_root_and_a_probe_leaves_nothing_behind()
    {
        string root = TestPlace.NewFolder("panel");
        string child = Directory.CreateDirectory(Path.Combine(root, "копии")).FullName;
        string outside = TestPlace.NewFolder("outside");
        string link = Directory.CreateSymbolicLink(Path.Combine(root, "alias"), outside).FullName;
        File.WriteAllText(Path.Combine(root, "do-not-read"), "secret");
        var grant = Grant(root);
        CommandOutcome List(string path) => WorkspaceFiles.Execute(grant, Revision, CommandKinds.WorkspaceList, path, Token);
        CommandOutcome Check(string path) => WorkspaceFiles.Execute(grant, Revision, CommandKinds.WorkspaceCheck, path, Token);
        Assert.Equal(root, Assert.Single(List("").Workspace!.Entries!).Path);
        Assert.Equal(child, Assert.Single(List(root).Workspace!.Entries!).Path);
        foreach (string unsafePath in new[] { "", "/", "//", ".", "/etc", "/proc/self", "/var/lib/custos/db", "/sys",
            root + "/..", root + "//копии", root + "/.", root + "/../escape", root + "/bad\nname", root + "/extra/",
            root + "/bad\\name", root + "/not\u202eplain", root + "-sibling", link, outside, root + "/" + new string('я', 1024) })
        {
            Assert.Null(WorkspaceFiles.VolumeId(grant, unsafePath));
            Assert.NotEqual(CommandStatuses.Done, Check(unsafePath).Status);
        }
        Assert.Null(WorkspaceFiles.CreateGrant(Url, Fingerprint, [link], false, true));
        var probe = Check(child);
        Assert.Equal(CommandStatuses.Done, probe.Status);
        Assert.True(probe.Workspace!.FreeBytes >= 0);
        Assert.Equal(WorkspaceFiles.VolumeId(grant, child), probe.Workspace.Volume);
        Assert.Equal(64, probe.Workspace.Volume!.Length);
        Assert.Empty(Directory.GetFileSystemEntries(child));
        Assert.Empty(Directory.GetFileSystemEntries(outside));

        Directory.Move(root, root + ".old");
        Directory.CreateDirectory(root);
        Assert.Null(WorkspaceFiles.VolumeId(grant, root));
        Assert.Equal("unavailable", Check(root).Workspace!.Code);
        Assert.Null(List("").Workspace!.Entries);
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public void Listing_is_bounded_even_for_long_multibyte_names()
    {
        string root = TestPlace.NewFolder("panel");
        for (int i = 0; i < 110; i++)
        {
            Directory.CreateDirectory(Path.Combine(root, $"{i:D3}_{new string('п', 80)}"));
        }
        var result = WorkspaceFiles.Execute(Grant(root), Revision, CommandKinds.WorkspaceList, root, Token);
        Assert.True(result.Workspace!.Truncated);
        Assert.InRange(result.Workspace.Entries!.Count, 1, 100);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(result.Workspace, MonitorJsonContext.Default.WorkspaceResult).Length <= 32 * 1024);
    }

    [Fact]
    public void Nested_bind_and_a_disappearing_mount_are_not_substituted_by_same_device_directories()
    {
        Assert.SkipUnless(TestPlace.IsRoot, "Mounting needs root.");
        string root = TestPlace.NewFolder("panel-bind");
        string inside = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        string outside = TestPlace.NewFolder("panel-other");
        var grant = Grant(root);
        WorkspaceGrant own;
        Disks.Run("mount", "--bind", outside, inside);
        try
        {
            Assert.Null(WorkspaceFiles.VolumeId(grant, inside));
            Assert.Empty(WorkspaceFiles.Execute(grant, Revision, CommandKinds.WorkspaceList, root, Token).Workspace!.Entries!);
            own = Grant(inside);
            Assert.NotNull(WorkspaceFiles.VolumeId(own, inside));
        }
        finally
        {
            Disks.Run("umount", inside);
        }
        Assert.Null(WorkspaceFiles.VolumeId(own, inside));
        Assert.Equal("unavailable", WorkspaceFiles.Execute(own, Revision, CommandKinds.WorkspaceCheck, inside, Token).Workspace!.Code);
        Assert.Empty(Directory.GetFileSystemEntries(inside));
    }

    private static MonitorCommand Command() => new()
    {
        Kind = CommandKinds.WorkspaceList,
        Id = Guid.NewGuid().ToString("D"),
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(4),
        Payload = JsonElement.Parse($$"""{"revision":"{{Revision}}","path":""}"""),
    };

    [Fact]
    public void Workspace_requests_have_a_closed_schema_and_cannot_inject_another_destination()
    {
        var cmd = Command();
        Assert.True(AgentService.TryWorkspaceRequest(cmd, out string revision, out string path, out _));
        Assert.Equal(Revision, revision);
        Assert.Equal("", path);
        foreach (string payload in new[] {
            $$"""{"revision":"{{Revision}}","path":"/backup","destinations":[]}""",
            $$"""{"revision":"{{Revision}}","path":"/backup","path":"/elsewhere"}""",
            $$"""{"revision":"{{Revision}}","path":1}""",
            """{"revision":"A","path":""}""",
        })
        {
            cmd.Payload = JsonElement.Parse(payload);
            Assert.False(AgentService.TryWorkspaceRequest(cmd, out _, out _, out _));
        }
        cmd.Kind = CommandKinds.WorkspaceHelper;
        cmd.Payload = JsonElement.Parse($$$"""{"revision":"{{{Revision}}}","helper":{"action":"list"}}""");
        Assert.False(AgentService.TryWorkspaceRequest(cmd, out _, out _, out _));
        cmd.Payload = JsonElement.Parse($$$"""{"revision":"{{{Revision}}}","helper":{"action":"list","operator_id":"{{{Revision}}}"}}""");
        Assert.True(AgentService.TryWorkspaceRequest(cmd, out _, out _, out _));
    }

    [Fact]
    public async Task Database_operations_keep_the_actor_and_scope_when_replaying_a_reply()
    {
        var cmd = Command();
        cmd.Kind = CommandKinds.WorkspaceDatabase;
        string actor = new('b', 64);
        foreach (string payload in new[] {
            $$$"""{"revision":"{{{Revision}}}","database":{"action":"discover"}}""",
            $$$"""{"revision":"{{{Revision}}}","database":{"operator_id":"{{{actor}}}","operator_id":"{{{actor}}}"}}""",
            $$$"""{"revision":"{{{Revision}}}","database":{"operator_id":"{{{actor.ToUpperInvariant()}}}"}}""",
            $$$"""{"revision":"{{{Revision}}}","helper":{"operator_id":"{{{actor}}}"}}""",
            $$$"""{"revision":"{{{Revision}}}","database":{"operator_id":"{{{actor}}}"},"destinations":[]}""",
        })
        {
            cmd.Payload = JsonElement.Parse(payload);
            Assert.False(AgentService.TryWorkspaceRequest(cmd, out _, out _, out _));
        }

        static JsonElement Discover(string id) =>
            JsonElement.Parse($$$"""{"revision":"{{{Revision}}}","database":{"action":"discover","operator_id":"{{{id}}}"}}""");
        cmd.Payload = Discover(actor);
        Assert.True(AgentService.TryWorkspaceRequest(cmd, out string revision, out string path, out var operation));
        Assert.Equal(Revision, revision);
        Assert.Equal("", path);
        Assert.Equal("discover", operation.GetProperty("action").GetString());
        Assert.Equal(actor, operation.GetProperty("operator_id").GetString());
        string file = Path.Combine(TestPlace.NewFolder("panel-db-log"), "operations.db");
        int calls = 0;
        Task<CommandOutcome> First()
        {
            calls++;
            return Task.FromResult(CommandOutcome.Done() with
            {
                Workspace = new WorkspaceResult { Revision = Revision, Database = JsonElement.Parse("""{"ok":true,"instances":[]}""") },
            });
        }
        Assert.Equal(CommandStatuses.Done, (await new WorkspaceJournal(file).RunAsync(cmd, First)).Status);
        var replay = await new WorkspaceJournal(file).RunAsync(cmd, First);
        Assert.True(replay.Workspace!.Database!.Value.GetProperty("ok").GetBoolean());
        Assert.Null(replay.Workspace.Helper);
        cmd.Payload = Discover(new string('c', 64));
        Assert.Equal("conflict", (await new WorkspaceJournal(file).RunAsync(cmd, First)).Workspace!.Code);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_journal_symlink_or_writable_storage_cannot_authorize_an_operation()
    {
        string directory = TestPlace.NewFolder("panel-unsafe");
        string file = Path.Combine(directory, "operations.db");
        string unrelated = Path.Combine(directory, "outside.txt");
        await File.WriteAllTextAsync(unrelated, "outside", Token);
        File.CreateSymbolicLink(file, unrelated);
        var journal = new WorkspaceJournal(file);
        Assert.Equal("unavailable", (await journal.RunAsync(Command(), () => throw new IOException())).Workspace!.Code);
        Assert.Equal("outside", await File.ReadAllTextAsync(unrelated, Token));
        File.Delete(file);
        File.SetUnixFileMode(directory, File.GetUnixFileMode(directory) | UnixFileMode.GroupWrite);
        Assert.Equal("unavailable", (await journal.RunAsync(Command(), () => throw new IOException())).Workspace!.Code);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Reopen_replays_a_lost_reply_but_never_repeats_a_mutation_after_a_crash()
    {
        string file = Path.Combine(TestPlace.NewFolder("panel-log"), "operations.db");
        var command = Command();
        int calls = 0;
        Task<CommandOutcome> First()
        {
            calls++;
            return Task.FromResult(CommandOutcome.Done() with
            {
                Workspace = new WorkspaceResult { Revision = Revision, Entries = [new WorkspaceEntry("a", "/a")], Truncated = false },
            });
        }
        var initial = await new WorkspaceJournal(file).RunAsync(command, First);
        Assert.Equal(CommandStatuses.Done, initial.Status);
        var replay = await new WorkspaceJournal(file).RunAsync(command, First);
        Assert.Equal(CommandStatuses.Done, replay.Status);
        Assert.Equal("/a", Assert.Single(replay.Workspace!.Entries!).Path);
        command.Kind = CommandKinds.WorkspaceCheck;
        Assert.Equal("conflict", (await new WorkspaceJournal(file).RunAsync(command, First)).Workspace!.Code);
        command = Command();
        await Assert.ThrowsAsync<IOException>(() => new WorkspaceJournal(file).RunAsync(command, () => throw new IOException()));
        Assert.Equal("unknown", (await new WorkspaceJournal(file).RunAsync(command, First)).Workspace!.Code);
        command.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        Assert.Equal("expired", (await new WorkspaceJournal(file).RunAsync(command, First)).Workspace!.Code);
        Assert.Equal(1, calls);
    }
}

[Collection(ServiceGroup.Name)]
public sealed class WorkspaceConnectionTests(ServiceFixture service)
{
    [Fact]
    public async Task The_installed_connection_endpoint_enforces_administrator_and_transport_checks()
    {
        var before = (await service.SnapshotAsync()).Server;
        Assert.True(before.WorkspaceDatabaseSupported);
        var request = new ServerConnectRequest
        {
            ServerUrl = "http://panel.invalid",
            Code = "K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#0123-4567-89AB-CDEF",
            WorkspaceRoots = [TestPlace.NewFolder("panel-grant")],
            WorkspaceHelper = true,
            WorkspaceDatabase = true,
        };
        var error = await Assert.ThrowsAsync<ServiceRequestException>(() =>
            service.RequestAsync(PipeProtocol.Methods.ServerConnect, request, IpcJsonContext.Default.ServerConnectRequest,
                IpcJsonContext.Default.OkResult));
        Assert.Equal(service.Hello.IsAdmin ? PipeProtocol.Errors.Invalid : PipeProtocol.Errors.Forbidden, error.Code);
        var after = (await service.SnapshotAsync()).Server;
        Assert.Equal(before.ServerUrl, after.ServerUrl);
        Assert.Equal(before.WorkspaceMode, after.WorkspaceMode);
    }
}
