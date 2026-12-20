using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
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

    internal static void VerifyLegacyApplicationReconnect(AgentService agent, string code, string root)
    {
        var before = agent.GetSnapshot().Server;
        Assert.True(before.WorkspaceApplicationGranted);
        foreach (string legacy in new[]
        {
            """{"workspace_roots":["/backup"],"workspace_helper":true}""",
            """{"workspace_roots":["/backup"],"workspace_database":false}""",
        })
        {
            var old = JsonSerializer.Deserialize(legacy, IpcJsonContext.Default.ServerConnectRequest)!;
            Assert.Null(old.WorkspaceApplications);
            Assert.Null(old.ApplicationRoots);
            var error = Assert.Throws<AgentRequestException>(() =>
                agent.ConnectServer(FakeMonitorServer.Url, code, "legacy-cli", [root], old.WorkspaceHelper, old.WorkspaceDatabase,
                    old.WorkspaceApplications, old.ApplicationRoots));
            Assert.Equal(PipeProtocol.Errors.Invalid, error.Code);
            Assert.Equal(LinuxStrings.CliWorkspaceNotApplied, error.Message);
            Assert.True(agent.GetSnapshot().Server.WorkspaceApplicationGranted);
            Assert.Equal(before.WorkspaceMode, agent.GetSnapshot().Server.WorkspaceMode);
        }
    }

    [Fact]
    public void Grant_is_explicit_and_needs_a_pinned_https_panel_and_trusted_local_roots()
    {
        const string line = "https://panel.test#code#fingerprint";
        string root = TestPlace.NewFolder("panel");
        Assert.True(Commands.TryConnectOptions([line], out var value, out var request));
        Assert.Equal(line, value);
        Assert.Null(request.WorkspaceRoots);
        Assert.Null(request.WorkspaceHelper);
        Assert.Null(request.WorkspaceDatabase);
        Assert.Null(request.WorkspaceApplications);
        Assert.Null(request.ApplicationRoots);
        Assert.False(Commands.TryConnectOptions([line, "--workspace-helper"], out _, out _));
        Assert.False(Commands.TryConnectOptions([line, "--workspace-root", root, "--workspace-off"], out _, out _));
        Assert.True(Commands.TryConnectOptions([line, "--workspace-root", root, "--workspace-helper"], out _, out request));
        var roots = request.WorkspaceRoots;
        Assert.Equal([root], roots);
        Assert.True(request.WorkspaceHelper);
        Assert.False(request.WorkspaceDatabase);
        Assert.Empty(request.WorkspaceApplications!);
        Assert.Empty(request.ApplicationRoots!);
        Assert.True(Grant(root).Helper);
        Assert.Null(WorkspaceFiles.CreateGrant(Url, Fingerprint, roots, true, false));
        Assert.Null(WorkspaceFiles.CreateGrant(Url, null, roots, true, true));
        Assert.Null(WorkspaceFiles.CreateGrant("http://panel.test", Fingerprint, roots, true, true));
        Assert.Null(WorkspaceFiles.CreateGrant(Url, Fingerprint, [root, root], true, true));
        Assert.True(Commands.TryConnectOptions([line, "--workspace-off"], out _, out request));
        roots = request.WorkspaceRoots;
        Assert.Empty(roots!);
        Assert.Null(request.WorkspaceHelper);
        Assert.False(request.WorkspaceDatabase);
        Assert.Empty(request.WorkspaceApplications!);
        Assert.Empty(request.ApplicationRoots!);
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
        Assert.False(Commands.TryConnectOptions([line, option], out _, out _));
        Assert.False(Commands.TryConnectOptions([line, option, "--workspace-off"], out _, out _));
        Assert.False(Commands.TryConnectOptions([line, option, "--workspace-root", root, option], out _, out _));
        Assert.True(Commands.TryConnectOptions([line, "--workspace-root", root, option], out _, out var request));
        Assert.Null(request.WorkspaceHelper);
        Assert.True(request.WorkspaceDatabase);
        var grant = WorkspaceFiles.CreateGrant(Url, Fingerprint, request.WorkspaceRoots, request.WorkspaceHelper == true,
            editable: true, database: request.WorkspaceDatabase == true);
        Assert.True(grant!.Database);
        Assert.False(grant.Helper);
        Assert.Null(WorkspaceFiles.CreateGrant(Url, Fingerprint, [], false, editable: true, database: true));
        Assert.Null(WorkspaceFiles.CreateGrant(Url, Fingerprint, request.WorkspaceRoots, false, editable: false, database: true));
        Assert.True(Commands.TryConnectOptions([line, option, "--workspace-helper", "--workspace-root", root], out _, out request));
        Assert.True(request.WorkspaceHelper);
        Assert.True(request.WorkspaceDatabase);
        Assert.Equal([root], request.WorkspaceRoots);
    }

    [Fact]
    public void Application_options_require_both_lists_and_explicit_storage_but_no_other_workspaces()
    {
        const string line = "https://panel.test#code#fingerprint";
        const string app = "--workspace-application";
        const string source = "--application-root";
        string id = TaskDefinition.NewId();
        string second = TaskDefinition.NewId();
        string[] basic = [line, "--workspace-root", "/backup"];
        string[] selected = [.. basic, app, id, source, "/var/www"];
        static bool Parses(params string[] values) => Commands.TryConnectOptions(values, out _, out _);

        Assert.False(Parses(line, app, id, source, "/var/www"));
        Assert.False(Parses(line, "--workspace-off", app, id, source, "/var/www"));
        Assert.False(Parses([.. basic, app, id]));
        Assert.False(Parses([.. basic, source, "/var/www"]));
        Assert.True(Parses([.. basic, app, "Сайт компании", source, "/var/www"]));
        foreach (string invalid in new[] { "", " ", "name ", "a\nb", "--workspace-helper", new string('я', 81),
            Guid.NewGuid().ToString("N"), "aaaaaaaa-bbbb-cccc-dddd-not-an-id" })
        {
            Assert.False(Parses([.. basic, app, invalid, source, "/var/www"]));
        }
        Assert.False(Parses([.. basic, app, Guid.Empty.ToString("D"), source, "/var/www"]));
        Assert.False(Parses([.. selected, app, id.ToUpperInvariant()]));
        Assert.False(Parses([.. selected, source, "/var/www"]));
        Assert.False(Parses([.. selected, .. Enumerable.Range(1, 8).SelectMany(n => new[] { source, "/web" + n })]));
        Assert.False(Parses([.. selected, .. Enumerable.Range(1, 8).SelectMany(_ => new[] { app, TaskDefinition.NewId() })]));
        foreach (string invalid in new[] { "relative", "/", "/etc", "/etc/dovecot/config", "/etc/passwd", "/var/www/..", "/var/lib/custos" })
        {
            Assert.False(Parses([.. basic, app, id, source, invalid]));
        }
        Assert.True(Commands.TryConnectOptions([.. selected, source, "/etc/dovecot", app, second], out _, out var request));
        Assert.Null(request.WorkspaceHelper);
        Assert.False(request.WorkspaceDatabase);
        Assert.Equal(["/backup"], request.WorkspaceRoots);
        Assert.Equal([id, second], request.WorkspaceApplications);
        Assert.Equal(["/var/www", "/etc/dovecot"], request.ApplicationRoots);
        Assert.False(WorkspaceFiles.ValidPath("/etc/dovecot"));
        Assert.True(Parses([.. selected, "--workspace-helper", "--workspace-database"]));
    }

    [Fact]
    public void Template_names_are_resolved_locally_once_and_never_used_as_fallback_for_an_id()
    {
        string storage = TestPlace.NewFolder("storage");
        string source = TestPlace.NewFolder("web");
        var config = new ConfigStore(TestPlace.NewFolder("app-names"), new XorProtector());
        config.Load();
        TaskDefinition Create(string name) => config.SaveTask(new TaskDefinition
        {
            Name = name,
            DbServers = [new() { Engine = DbEngines.MariaDb, BinDir = "/usr/bin" }],
            Destinations = [new() { Path = storage }],
        }, null, "admin", DateTimeOffset.UtcNow).Saved;
        WorkspaceGrant? Approve(params string[] selectors) =>
            WorkspaceFiles.GrantApplications(Grant(storage), [.. selectors], [source], config);
        const string exact = "Сайт компании";
        var web = Create(exact);
        var mail = Create("Почта");
        Assert.Null(Approve("сайт компании"));
        Assert.Null(Approve("Сайт*"));
        Assert.Null(Approve(exact, web.Id));
        var grant = Assert.IsType<WorkspaceGrant>(Approve(mail.Name, exact));
        Assert.True(WorkspaceFiles.ApplicationsValid(grant, config));
        var byId = Approve(web.Id.ToUpperInvariant(), mail.Id)!;
        Assert.Equal(byId.Application!.Templates, grant.Application!.Templates);
        Assert.Contains(grant.Application.Templates, t => t.Id == web.Id);
        Assert.Contains(grant.Application.Templates, t => t.Id == mail.Id);

        Create(exact);
        Assert.Null(Approve(exact));
        Assert.True(WorkspaceFiles.ApplicationsValid(grant, config));
        Assert.NotNull(Approve(web.Id));
        var deceptive = Create(TaskDefinition.NewId());
        Assert.Null(Approve(deceptive.Name));
        Assert.NotNull(Approve(deceptive.Id));
    }

    [Fact]
    public void Application_sources_are_pinned_separately_and_never_grant_browse_or_write()
    {
        string storage = TestPlace.NewFolder("storage");
        string destination = Directory.CreateDirectory(Path.Combine(storage, "sets")).FullName;
        string source = TestPlace.NewFolder("web");
        string site = Directory.CreateDirectory(Path.Combine(source, "site")).FullName;
        string outside = TestPlace.NewFolder("other");
        string link = Directory.CreateSymbolicLink(Path.Combine(source, "alias"), outside).FullName;
        var config = new ConfigStore(TestPlace.NewFolder("apps"), new XorProtector());
        config.Load();
        var task = config.SaveTask(new TaskDefinition
        {
            Name = "Web",
            DbServers = [new() { Engine = DbEngines.MariaDb, BinDir = "/usr/bin" }],
            Destinations = [new() { Path = destination }],
        }, null, "admin", DateTimeOffset.UtcNow).Saved;
        var baseGrant = Grant(storage);
        WorkspaceGrant? Extend(List<string>? ids, List<string>? roots) => WorkspaceFiles.GrantApplications(baseGrant, ids, roots, config);
        Assert.Null(Extend(null, null)!.Application);
        Assert.Null(Extend([], [])!.Application);
        Assert.Null(Extend([], null));
        Assert.Null(Extend(null, [source]));
        Assert.Null(Extend([task.Id], []));
        Assert.Null(Extend([task.Id, task.Id], [source]));
        Assert.Null(Extend([TaskDefinition.NewId()], [source]));
        Assert.Null(Extend([task.Id], [site, source]));
        Assert.Null(Extend([task.Id], [source, link]));
        Assert.Null(Extend([task.Id], [link]));
        Assert.Null(Extend([task.Id], [storage]));
        Assert.Null(Extend([task.Id], [destination]));
        Assert.Null(WorkspaceFiles.GrantApplications(Grant(outside), [task.Id], [source], config));
        Assert.Null(WorkspaceFiles.GrantApplications(baseGrant.Suspend(), [task.Id], [source], config));
        var grant = Assert.IsType<WorkspaceGrant>(Extend([task.Id], [source]));
        Assert.True(WorkspaceFiles.ApplicationsValid(grant, config));
        Assert.False(grant.Database);
        Assert.Equal(task.Id, Assert.Single(grant.Application!.Templates).Id);
        Assert.NotNull(WorkspaceFiles.ApplicationVolumeId(grant, source));
        Assert.NotNull(WorkspaceFiles.ApplicationVolumeId(grant, site));
        Assert.Null(WorkspaceFiles.ApplicationVolumeId(grant, link));
        Assert.Null(WorkspaceFiles.ApplicationVolumeId(grant, outside));
        Assert.Null(WorkspaceFiles.ApplicationVolumeId(grant, storage));
        Assert.Null(WorkspaceFiles.ApplicationVolumeId(grant.Suspend(), source));
        Assert.NotNull(WorkspaceFiles.VolumeId(grant, destination));
        Assert.Null(WorkspaceFiles.VolumeId(grant, site));
        Assert.Equal("unsafe_path", WorkspaceFiles.Execute(grant, Revision, CommandKinds.WorkspaceCheck, source, Token).Workspace!.Code);
        Assert.Equal(storage, Assert.Single(WorkspaceFiles.Execute(grant, Revision, CommandKinds.WorkspaceList, "", Token).Workspace!.Entries!).Path);

        File.WriteAllText(Path.Combine(destination, "set"), "set");
        File.WriteAllText(Path.Combine(source, "index"), "index");
        Assert.True(WorkspaceFiles.ApplicationsValid(grant, config));
        Directory.Move(source, source + ".old");
        Directory.CreateDirectory(source);
        Assert.Null(WorkspaceFiles.ApplicationVolumeId(grant, source));
        Assert.False(WorkspaceFiles.ApplicationsValid(grant, config));
        grant = Assert.IsType<WorkspaceGrant>(Extend([task.Id], [source]));
        Directory.Move(destination, destination + ".old");
        Directory.CreateDirectory(destination);
        Assert.False(WorkspaceFiles.ApplicationsValid(grant, config));
    }

    [Fact]
    public void Application_permission_is_for_the_exact_saved_task_and_account_even_after_reloading()
    {
        string storage = TestPlace.NewFolder("storage");
        string source = TestPlace.NewFolder("web");
        string folder = TestPlace.NewFolder("app-config");
        var config = new ConfigStore(folder, new XorProtector());
        config.Load();
        var account = config.SaveCredential(new Credential { User = "copier", Kind = CredentialKinds.Db }, "private");
        var task = config.SaveTask(new TaskDefinition
        {
            Name = "Web",
            DbServers = [new() { Engine = DbEngines.MariaDb, BinDir = "/usr/bin", CredentialId = account.Id, AllDatabases = false, Include = ["shop"] }],
            Destinations = [new() { Path = storage }],
        }, null, "admin", DateTimeOffset.UtcNow).Saved;
        WorkspaceGrant Approve() => Assert.IsType<WorkspaceGrant>(WorkspaceFiles.GrantApplications(Grant(storage), [task.Id], [source], config));
        var grant = Approve();
        string local = JsonSerializer.Serialize(grant, MonitorJsonContext.Default.WorkspaceGrant);
        Assert.DoesNotContain("copier", local, StringComparison.Ordinal);
        Assert.DoesNotContain("private", local, StringComparison.Ordinal);
        Assert.DoesNotContain("shop", local, StringComparison.Ordinal);
        config = new ConfigStore(folder, new XorProtector());
        config.Load();
        Assert.True(WorkspaceFiles.ApplicationsValid(grant, config));
        config.SaveCredential(account, "rotated");
        Assert.False(WorkspaceFiles.ApplicationsValid(grant, config));
        grant = Approve();
        task.DbServers[0].Include = ["other"];
        config.SaveTask(task, task.Revision, "admin", DateTimeOffset.UtcNow);
        Assert.False(WorkspaceFiles.ApplicationsValid(grant, config));
        Assert.True(WorkspaceFiles.ApplicationsValid(Approve(), config));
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

    [Theory]
    [InlineData(CommandKinds.WorkspaceDatabase, "database", "helper")]
    [InlineData(CommandKinds.WorkspaceApplication, "application", "database")]
    public async Task Operations_keep_the_actor_and_scope_when_replaying_a_reply(string kind, string scope, string wrong)
    {
        var cmd = Command();
        cmd.Kind = kind;
        string actor = new('b', 64);
        foreach (string payload in new[] {
            $$$"""{"revision":"{{{Revision}}}","{{{scope}}}":{"action":"discover"}}""",
            $$$"""{"revision":"{{{Revision}}}","{{{scope}}}":{"operator_id":"{{{actor}}}","operator_id":"{{{actor}}}"}}""",
            $$$"""{"revision":"{{{Revision}}}","{{{scope}}}":{"operator_id":"{{{actor.ToUpperInvariant()}}}"}}""",
            $$$"""{"revision":"{{{Revision}}}","{{{wrong}}}":{"operator_id":"{{{actor}}}"}}""",
            $$$"""{"revision":"{{{Revision}}}","{{{scope}}}":{"operator_id":"{{{actor}}}"},"destinations":[]}""",
        })
        {
            cmd.Payload = JsonElement.Parse(payload);
            Assert.False(AgentService.TryWorkspaceRequest(cmd, out _, out _, out _));
        }

        JsonElement Discover(string id) =>
            JsonElement.Parse($$$"""{"revision":"{{{Revision}}}","{{{scope}}}":{"action":"discover","operator_id":"{{{id}}}"}}""");
        cmd.Payload = Discover(actor);
        Assert.True(AgentService.TryWorkspaceRequest(cmd, out string revision, out string path, out var operation));
        Assert.Equal(Revision, revision);
        Assert.Equal("", path);
        Assert.Equal("discover", operation.GetProperty("action").GetString());
        Assert.Equal(actor, operation.GetProperty("operator_id").GetString());
        string file = Path.Combine(TestPlace.NewFolder("panel-operation-log"), "operations.db");
        int calls = 0;
        Task<CommandOutcome> First()
        {
            calls++;
            return Task.FromResult(CommandOutcome.Done() with
            {
                Workspace = kind == CommandKinds.WorkspaceDatabase
                    ? new WorkspaceResult { Revision = Revision, Database = JsonElement.Parse("""{"ok":true,"instances":[]}""") }
                    : new WorkspaceResult { Revision = Revision, Application = JsonElement.Parse("""{"ok":true,"discovery":{"sites":[]}}""") },
            });
        }
        Assert.Equal(CommandStatuses.Done, (await new WorkspaceJournal(file).RunAsync(cmd, First)).Status);
        var replay = await new WorkspaceJournal(file).RunAsync(cmd, First);
        Assert.NotNull(replay.Workspace);
        Assert.True((replay.Workspace.Database ?? replay.Workspace.Application)!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(kind == CommandKinds.WorkspaceDatabase, replay.Workspace.Database.HasValue);
        Assert.Equal(kind == CommandKinds.WorkspaceApplication, replay.Workspace.Application.HasValue);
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
        Assert.True(before.WorkspaceApplicationSupported);
        var request = new ServerConnectRequest
        {
            ServerUrl = "http://panel.invalid",
            Code = "K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#0123-4567-89AB-CDEF",
            WorkspaceRoots = [TestPlace.NewFolder("panel-grant")],
            WorkspaceHelper = true,
            WorkspaceDatabase = true,
            WorkspaceApplications = [TaskDefinition.NewId()],
            ApplicationRoots = [TestPlace.NewFolder("panel-app")],
        };
        var error = await Assert.ThrowsAsync<ServiceRequestException>(() =>
            service.RequestAsync(PipeProtocol.Methods.ServerConnect, request, IpcJsonContext.Default.ServerConnectRequest,
                IpcJsonContext.Default.OkResult));
        Assert.Equal(service.Hello.IsAdmin ? PipeProtocol.Errors.Invalid : PipeProtocol.Errors.Forbidden, error.Code);
        var after = (await service.SnapshotAsync()).Server;
        Assert.Equal(before.ServerUrl, after.ServerUrl);
        Assert.Equal(before.WorkspaceMode, after.WorkspaceMode);
        Assert.Equal(before.WorkspaceApplicationGranted, after.WorkspaceApplicationGranted);
    }
}
