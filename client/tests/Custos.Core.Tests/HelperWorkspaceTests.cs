using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;

namespace Custos.Core.Tests;

public sealed partial class HelperWorkspaceTests : IDisposable
{
    private readonly TempFolder _temp = new(physicalRoot: true);
    private readonly ConfigStore _store;
    private readonly Endpoint _endpoint = new();
    private readonly Clock _time = new();
    private readonly MemoryFileStateStore _files = new();
    private readonly TestPlatform _platform = new();
    private readonly TestLog _log = new();
    private HelperCoordinator _coordinator;
    private string? _volume = "A";
    private bool _healthy = true;
    private string? _workspace = "machine";
    private bool _allowed = true;
    private string _actor = "admin";
    private int _saves;
    private int _runs;
    private int _attempts;
    private string Destination => _temp.Combine("copy");
    private HelperCoordinator.PanelSelection Selection => new("Сайт", Destination, 2);

    public HelperWorkspaceTests()
    {
        _store = new ConfigStore(_temp.Path, new XorProtector());
        _store.Load();
        _coordinator = Open();
    }

    private HelperCoordinator Open() => new(_temp.Path, new XorProtector(), _store, _endpoint,
        (revision, path) => revision == "machine" && path == Destination && _allowed ? _volume : null, _ => _healthy, _time);

    public void Dispose()
    {
        _endpoint.Peer.Dispose();
        _temp.Dispose();
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Current = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class Endpoint : ISshConnector
    {
        internal SnapshotSessionTests.Peer Peer { get; } = new();
        public ISshSession Connect(SshTarget target, CancellationToken cancellationToken)
        {
            if (target.HostKeySha256 != Peer.HostKeySha256)
            {
                throw new SshHostKeyException("text from peer", target.HostKeySha256, Peer.HostKeySha256);
            }
            return Peer;
        }
    }

    private HelperResult Call(HelperRequest request, HelperCoordinator.PanelSelection? selection = null) =>
        _coordinator.Handle(request, _actor, _actor, _workspace, selection, _ => _saves++,
            _ => { _runs++; return true; }, () => _allowed, TestContext.Current.CancellationToken);

    private static HelperRequest NewConnection() => new()
    {
        Action = "prepare", Host = "server.example.org", Root = "/srv/site", SigningKeySha256 = new string('B', 64),
    };

    private HelperConnection Prepare()
    {
        var result = Call(NewConnection());
        Assert.True(result.Ok, result.Error);
        var c = Assert.IsType<HelperConnection>(result.Connection);
        Assert.False(c.Confirmed);
        Assert.Contains(c.Id, result.InstallBlock, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(_store.GetSshKey(c.CredentialId)), result.InstallBlock, StringComparison.Ordinal);
        _endpoint.Peer.Bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Protocol = 2, GrantId = c.Id, c.Root, Mount = "/srv", FileSystem = "ext4",
            PolicySha256 = Convert.ToHexString(SnapshotSessionTests.TestPolicy), TimeoutSeconds = 1800, Extents = 256,
        });
        return c;
    }

    private HelperConnection Connected()
    {
        var c = Prepare();
        var probe = Call(new HelperRequest { Action = "probe", ConnectionId = c.Id });
        Assert.True(probe.Ok, probe.Error);
        Assert.Equal(_endpoint.Peer.HostKeySha256, probe.HostKeySha256);
        Assert.Empty(_endpoint.Peer.Commands);
        var result = Call(new HelperRequest { Action = "confirm", ConnectionId = c.Id, HostKeySha256 = probe.HostKeySha256 });
        Assert.True(result.Ok, result.Error);
        Assert.Equal([SnapshotSetup.InfoCommand], _endpoint.Peer.Commands);
        return Assert.IsType<HelperConnection>(result.Connection);
    }

    private TaskDefinition Saved()
    {
        var connection = Connected();
        var plan = Call(new HelperRequest { Action = "plan", ConnectionId = connection.Id }, Selection);
        Assert.True(plan.Ok, plan.Error);
        var saved = Call(new HelperRequest { Action = "save", Confirmation = plan.Confirmation });
        Assert.True(saved.Ok, saved.Error);
        Assert.Equal(1, _saves);
        return Assert.IsType<TaskDefinition>(saved.Task);
    }

    private QueuedRun Entry(TaskDefinition task) => new()
    {
        TaskId = task.Id, Trigger = RunTriggers.Remote, HelperOperator = _actor, QueuedAt = _time.Current,
        HelperPermission = (task.Revision, task.Sources.Single().SnapshotGrantId!),
    };

    [Fact]
    public void WordPress_inspection_is_bound_to_the_confirmed_permission_and_cannot_change_a_plan()
    {
        var c = Prepare();
        var inspect = new HelperRequest { Action = "inspect", ConnectionId = c.Id };
        Assert.False(Call(inspect).Ok);
        Assert.Empty(_endpoint.Peer.Commands);
        Assert.True(Call(new HelperRequest { Action = "probe", ConnectionId = c.Id }).Ok);
        Assert.True(Call(new HelperRequest { Action = "confirm", ConnectionId = c.Id, HostKeySha256 = _endpoint.Peer.HostKeySha256 }).Ok);
        byte[] metadata = _endpoint.Peer.Bytes;
        var plan = Call(new HelperRequest { Action = "plan", ConnectionId = c.Id }, Selection);
        Assert.True(plan.Ok, plan.Error);
        var pin = SnapshotWire.BoundHash(c.Id, SnapshotSessionTests.TestPolicy);
        byte[] bytes = SnapshotApplications.Encode(pin, null, [new("database")]);
        _endpoint.Peer.Commands.Clear();
        _workspace = "another machine";
        Assert.False(Call(inspect).Ok);
        Assert.Empty(_endpoint.Peer.Commands);
        _workspace = "machine";
        _endpoint.Peer.Bytes = bytes;
        var result = Call(inspect);
        Assert.True(result.Ok, result.Error);
        Assert.Equal([SnapshotApplications.Command], _endpoint.Peer.Commands);
        Assert.Equal(new HelperApplication("database"), Assert.Single(result.Applications!));
        Assert.Null(result.Task);
        Assert.Empty(result.Confirmation);
        Assert.Empty(result.InstallBlock);
        Assert.Equal(c.Root, result.Connection!.Root);
        Assert.Equal(0, _saves);
        Assert.Equal(0, _runs);

        foreach (byte[] malformed in new byte[][]
        {
            [.. bytes, 0], bytes[..^1], [.. bytes[..^1], 1], [.. bytes[..^3], 255, 0, 0],
            SnapshotApplications.Encode(new byte[32], null, [new("database")]),
            SnapshotApplications.Encode(pin, null, [new("matched", 0)]),
            SnapshotApplications.Encode(pin, null, [new("excluded")]),
            Encoding.UTF8.GetBytes("""{"destination":"/elsewhere"}"""),
        })
        {
            _endpoint.Peer.Bytes = malformed;
            var bad = Call(inspect);
            Assert.False(bad.Ok);
            Assert.Null(bad.Applications);
        }
        _endpoint.Peer.Bytes = bytes;
        _endpoint.Peer.Exit = new SshExit(64, "private-value");
        Assert.Equal(Messages.SnapshotInspectionRefused, Call(inspect).Error);
        _endpoint.Peer.Exit = new SshExit(79, "private-value");
        Assert.Equal(Messages.SnapshotInspectionDatabase, Call(inspect).Error);
        _endpoint.Peer.Exit = new SshExit(80, "private-value");
        var refused = Call(inspect);
        Assert.False(refused.Ok);
        Assert.DoesNotContain("private-value", refused.Error, StringComparison.Ordinal);
        _endpoint.Peer.Exit = new SshExit(0, "");
        _endpoint.Peer.OnStart = _ => _allowed = false;
        Assert.False(Call(inspect).Ok);
        _allowed = true;
        _endpoint.Peer.OnStart = null;
        _endpoint.Peer.Bytes = metadata;
        var saved = Call(new HelperRequest { Action = "save", Confirmation = plan.Confirmation });
        Assert.True(saved.Ok, saved.Error);
        Assert.Equal(Destination, Assert.Single(saved.Task!.Destinations).Path);
        Assert.Equal(c.Id, Assert.Single(saved.Task.Sources).SnapshotGrantId);
        Assert.True(Call(new HelperRequest { Action = "revoke", ConnectionId = c.Id }).Ok);
        Assert.False(Call(inspect).Ok);
    }

    [Fact]
    public void The_remote_host_cannot_declare_a_database_or_a_root_outside_the_local_lists()
    {
        byte[] pin = new byte[32];
        var scope = new SnapshotScope(["/site", "/docs"], ["/docs/cache"], "mysql", 3306, ["db"]);
        byte[] Encode(HelperApplication site, HelperApplication docs) => SnapshotApplications.Encode(pin, scope, [site, docs]);
        HelperApplication[] Decode(byte[] bytes) => SnapshotApplications.Decode(bytes, pin, scope);
        var valid = Encode(new("matched", 0), new("excluded"));
        Assert.Equal("matched", Decode(valid)[0].State);
        Assert.Throws<InvalidDataException>(() => Decode(Encode(new("matched", 1), new("excluded"))));
        Assert.Throws<InvalidDataException>(() => Decode(Encode(new("database", 0), new("excluded"))));
        Assert.Throws<InvalidDataException>(() => Decode(Encode(new("database"), new("matched", 0))));
        Assert.Throws<InvalidDataException>(() => SnapshotApplications.Decode(valid, pin, scope with { Engine = "postgresql" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_operator_selection_and_first_verified_policy_are_pinned_across_restart_and_approval(bool sqlite)
    {
        var scope = new SnapshotScope(["/srv/site", "/srv/mail"], ["/srv/site/cache/*", "/srv/mail/tmp"],
            "postgresql", 5433, ["Бухгалтерия 1С", "files"]);
        if (sqlite)
        {
            scope = scope with
            {
                Engine = "sqlite", Port = 0,
                Databases = ["/srv/site/data/private-billing.sqlite", "/srv/mail/Архив почты/Копия 1.sqlite"],
            };
        }
        string[] ids = [new string('a', 64), new string('b', 64)];
        var request = NewConnection();
        request.Scope = SnapshotScope.Decode(scope.Encode());
        var sent = JsonSerializer.SerializeToUtf8Bytes(request, IpcJsonContext.Default.HelperRequest);
        var prepared = Call(JsonSerializer.Deserialize(sent, IpcJsonContext.Default.HelperRequest)!);
        Assert.True(prepared.Ok, prepared.Error);
        var connection = prepared.Connection!;
        Assert.True(scope.SameAs(connection.Scope));
        Assert.Contains(scope.Encode(), prepared.InstallBlock, StringComparison.Ordinal);
        connection.Scope!.Roots[1] = "/anywhere";
        _coordinator = Open();
        var listed = Assert.Single(Call(new HelperRequest { Action = "list" }).Connections);
        Assert.True(scope.SameAs(listed.Scope));

        byte[] Metadata(SnapshotScope selected, string[] databases, string? policy = null) =>
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                Protocol = 3, GrantId = connection.Id, connection.Root, Mount = "/srv", FileSystem = "ext4",
                PolicySha256 = policy ?? Convert.ToHexString(SnapshotSessionTests.TestPolicy), TimeoutSeconds = 1800,
                Extents = 256, Scope = selected, DatabaseIds = databases,
            });
        var probe = new HelperRequest { Action = "probe", ConnectionId = connection.Id };
        var confirm = new HelperRequest { Action = "confirm", ConnectionId = connection.Id, HostKeySha256 = _endpoint.Peer.HostKeySha256 };
        Assert.True(Call(probe).Ok);
        _endpoint.Peer.Bytes = Metadata(scope with { Excludes = [] }, ids);
        Assert.False(Call(confirm).Ok);
        Assert.False(Assert.Single(Call(new HelperRequest { Action = "list" }).Connections).Confirmed);
        // An older helper could return a valid identity for just the first folder.
        Assert.True(Call(probe).Ok);
        _endpoint.Peer.Bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Protocol = 2, GrantId = connection.Id, connection.Root, Mount = "/srv", FileSystem = "ext4",
            PolicySha256 = Convert.ToHexString(SnapshotSessionTests.TestPolicy), TimeoutSeconds = 1800, Extents = 256,
        });
        Assert.False(Call(confirm).Ok);
        Assert.False(Assert.Single(Call(new HelperRequest { Action = "list" }).Connections).Confirmed);
        Assert.True(Call(probe).Ok);
        _endpoint.Peer.Bytes = Metadata(scope, ids);
        var connected = Call(confirm);
        Assert.True(connected.Ok, connected.Error);
        Assert.True(scope.SameAs(connected.Connection!.Scope));
        int commands = _endpoint.Peer.Commands.Count;
        var inspected = Call(new HelperRequest { Action = "inspect", ConnectionId = connection.Id });
        Assert.True(inspected.Ok, inspected.Error);
        Assert.All(inspected.Applications!, row => Assert.Equal("excluded", row.State));
        Assert.Equal(commands, _endpoint.Peer.Commands.Count);
        Assert.True(scope.SameAs(inspected.Connection!.Scope));
        inspected.Connection.Scope!.Databases[0] = "/another/path";
        Assert.True(scope.SameAs(Assert.Single(Call(new HelperRequest { Action = "list" }).Connections).Scope));
        string response = JsonSerializer.Serialize(connected, IpcJsonContext.Default.HelperResult);
        Assert.DoesNotContain(ids[0], response, StringComparison.Ordinal);
        _coordinator = Open();
        var check = new HelperRequest { Action = "check", ConnectionId = connection.Id };
        Assert.True(Call(check).Ok);
        _endpoint.Peer.Bytes = Metadata(scope, [ids[1], ids[0]]);
        Assert.Equal(Messages.SnapshotChanged, Call(check).Error);
        _endpoint.Peer.Bytes = Metadata(scope, ids, new string('E', 64));
        Assert.Equal(Messages.SnapshotChanged, Call(check).Error);
        _endpoint.Peer.Bytes = Metadata(scope with { Databases = [scope.Databases[1], scope.Databases[0]] }, ids);
        var reordered = Call(check);
        Assert.False(reordered.Ok);
        Assert.DoesNotContain(scope.Databases[0], reordered.Error, StringComparison.Ordinal);
        _endpoint.Peer.Bytes = Metadata(scope, ids);
        var plan = new HelperRequest { Action = "plan", ConnectionId = connection.Id, Scope = scope };
        Assert.False(Call(plan, Selection).Ok);
        plan.Scope = null;
        var registry = new HelperRegistry(_temp.Path, new XorProtector());
        var outdated = Call(plan, Selection);
        Assert.True(outdated.Ok, outdated.Error);
        var original = registry.Get(connection.Id);
        var changed = original with { Source = original.Source! with { DatabaseIds = [ids[1], ids[0]] } };
        registry.Save(changed);
        Assert.Equal(Messages.SnapshotChanged, Call(new HelperRequest { Action = "save", Confirmation = outdated.Confirmation }).Error);
        Assert.Empty(_store.GetTasks());
        registry.Save(original);
        var review = Call(plan, Selection);
        Assert.True(review.Ok, review.Error);
        Assert.True(scope.SameAs(review.Connection!.Scope));
        review.Connection.Scope!.Databases[0] = "other";
        var saved = Call(new HelperRequest { Action = "save", Confirmation = review.Confirmation });
        Assert.True(saved.Ok, saved.Error);
        var task = Assert.IsType<TaskDefinition>(saved.Task);
        Assert.Equal(Destination, Assert.Single(task.Destinations).Path);
        Assert.Empty(task.DbServers);
        _store.Load();
        _coordinator = Open();
        var grant = Assert.IsType<SnapshotGrant>(_coordinator.Authorize(task, Entry(task)));
        Assert.True(scope.SameAs(grant.Scope));
        Assert.Equal(ids, grant.DatabaseIds);
        Assert.Equal(["site", "mail"], grant.RelativeRoots);
        Assert.Equal(["site/cache/*", "mail/tmp"], grant.RelativeExcludes);

        if (sqlite)
        {
            Assert.Equal(["site/data/private-billing.sqlite", "mail/Архив почты/Копия 1.sqlite"], grant.Scope!.RelativeSqliteFiles("/srv"));
            Assert.DoesNotContain("private-billing.sqlite", JsonSerializer.Serialize(saved, IpcJsonContext.Default.HelperResult), StringComparison.Ordinal);
            Assert.DoesNotContain(scope.Encode(), JsonSerializer.Serialize(saved, IpcJsonContext.Default.HelperResult), StringComparison.Ordinal);
            var document = JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition);
            var publicConfig = JsonElement.Parse(_store.BuildSnapshot(new LinkState { Overwritten = [document] }));
            Assert.DoesNotContain("private-billing.sqlite", publicConfig.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(connection.CredentialId, publicConfig.GetRawText(), StringComparison.Ordinal);
            Assert.Empty(publicConfig.GetProperty("overwritten").EnumerateArray());
            var visible = Assert.Single(publicConfig.GetProperty("tasks").EnumerateArray());
            Assert.True(visible.GetProperty("workspace_helper").GetBoolean());
            Assert.Empty(visible.GetProperty("sources").EnumerateArray());
            Assert.Empty(visible.GetProperty("destinations").EnumerateArray());
            var edited = task.Clone();
            edited.Destinations[0].Path += "-other";
            Assert.Throws<ConfigException>(() => _store.SaveTask(edited, task.Revision, _actor, _time.Current));
            Assert.Throws<ConfigException>(() => _store.UpsertFromServer(document, task.Revision, [], _time.Current));
            Assert.Null(_coordinator.Authorize(edited, Entry(task)));
            _workspace = "another-panel";
            Assert.Empty(Call(new HelperRequest { Action = "list" }).Connections);
            Assert.False(Call(new HelperRequest { Action = "run", TaskId = task.Id }).Ok);
            _workspace = "machine";

            var redirected = scope with { Databases = ["/srv/site/data/other.sqlite", scope.Databases[1]] };
            registry.Save(original with { Scope = redirected, Source = original.Source! with { Scope = redirected } });
            Assert.Null(_coordinator.Authorize(task, Entry(task)));
        }
        registry.Save(changed);
        Assert.Null(_coordinator.Authorize(task, Entry(task)));
    }

    [Theory]
    [InlineData(RunStatuses.Success)]
    [InlineData(RunStatuses.Error)]
    public void Public_SQLite_finish_reports_keep_the_reason_without_database_names_or_file_paths(string status)
    {
        const string file = "/srv/private-backup/Счета/main.sqlite";
        var record = new RunRecord
        {
            RunId = TaskDefinition.NewId(), TaskId = TaskDefinition.NewId(), TaskName = "SQLite",
            StartedAt = _time.Current, Trigger = RunTriggers.Remote, BackupType = BackupTypes.Full,
            Status = status, Errors = status == RunStatuses.Error ? 1 : 0,
            ErrorMessage = status == RunStatuses.Error ? Messages.SnapshotSqliteFailed : null,
            Databases = [new DatabaseResult { Engine = "sqlite", Name = file, Error = file, Bytes = 4096 }],
            Destinations = [new DestinationResult { DestinationId = file, SetName = file, Status = status, Error = file }],
            Verify = new RunVerify { FailedSets = [file] },
        };
        var result = new BackupResult { BackupType = BackupTypes.Full };
        var report = RunReports.FinishHelper(record, result);
        Assert.Equal(status, report.Status);
        Assert.Equal(record.ErrorMessage, report.ErrorMessage);
        Assert.Null(report.Databases);
        Assert.Empty(report.Destinations);
        Assert.Null(report.LogTail);
        Assert.Null(report.LogGzB64);
        Assert.DoesNotContain("private-backup", JsonSerializer.Serialize(report, MonitorJsonContext.Default.RunFinishBody), StringComparison.Ordinal);
        if (status == RunStatuses.Error)
        {
            record.ErrorMessage += " " + file;
            Assert.Equal(Messages.HelperCheckLog, RunReports.FinishHelper(record, result).ErrorMessage);
            foreach (string reason in new[] { Messages.SnapshotSqliteUnavailable, Messages.SnapshotSqliteNoSpace, Messages.HelperDestinationFull })
            {
                record.ErrorMessage = reason;
                Assert.Equal(reason, RunReports.FinishHelper(record, result).ErrorMessage);
            }
        }
    }

    [Fact]
    public void Invalid_or_oversized_panel_selections_cannot_leave_orphan_credentials()
    {
        var request = NewConnection();
        request.Scope = new([request.Root, "/other"], ["/unexpected/tmp"], "", 0, []);
        Assert.False(Call(request).Ok);
        request.Scope = new([request.Root], [], DbEngines.Sqlite, 0, [request.Root + "/private.sqlite-wal"]);
        var wire = JsonSerializer.SerializeToUtf8Bytes(request, IpcJsonContext.Default.HelperRequest);
        var denied = Call(JsonSerializer.Deserialize(wire, IpcJsonContext.Default.HelperRequest)!);
        Assert.False(denied.Ok);
        Assert.Equal(Messages.HelperParameters, denied.Error);
        Assert.Empty(denied.InstallBlock);
        Assert.Null(denied.Connection);
        string segment = new('\'', 243);
        string[] roots = [request.Root, .. Enumerable.Range(0, 8).Select(i => $"/srv/r{i}/{segment}/{segment}/{segment}/{segment}")];
        request.Scope = new(roots, [], "", 0, []);
        request.Scope.Validate(request.Root);
        Assert.False(Call(request).Ok);
        Assert.Empty(_store.GetCredentials());
        Assert.Empty(Call(new HelperRequest { Action = "list" }).Connections);
        Assert.Empty(_endpoint.Peer.Commands);
    }

    [Fact]
    public void No_command_before_explicit_operator_confirmation_and_no_automatic_host_key_replacement()
    {
        var c = Prepare();
        var confirm = new HelperRequest { Action = "confirm", ConnectionId = c.Id, HostKeySha256 = _endpoint.Peer.HostKeySha256 };
        Assert.False(Call(confirm).Ok);
        var probe = new HelperRequest { Action = "probe", ConnectionId = c.Id };
        Assert.True(Call(probe).Ok);
        _actor = "someone else";
        Assert.False(Call(confirm).Ok);
        _actor = "admin";
        Assert.True(Call(probe).Ok);
        _time.Current = _time.Current.AddMinutes(6);
        Assert.False(Call(confirm).Ok);
        Assert.True(Call(probe).Ok);
        _endpoint.Peer.HostKeySha256 = SshKeys.Fingerprint([4, 5, 6]);
        Assert.Equal(Messages.SnapshotHostKey, Call(confirm).Error);
        Assert.Empty(_endpoint.Peer.Commands);
        Assert.False(Assert.Single(Call(new HelperRequest { Action = "list" }).Connections).Confirmed);
    }

    [Fact]
    public void Excess_data_unknown_fields_and_unsolicited_ssh_text_are_never_actions_or_diagnostics()
    {
        var c = Connected();
        var check = new HelperRequest { Action = "check", ConnectionId = c.Id };
        byte[] original = _endpoint.Peer.Bytes;
        _endpoint.Peer.Bytes = new byte[SnapshotSetup.InfoLimit + 1];
        Assert.Equal(Messages.SnapshotInvalid, Call(check).Error);
        _endpoint.Peer.Bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(original)[..^1] + ",\"Destination\":\"/tmp\"}");
        Assert.False(Call(check).Ok);
        _endpoint.Peer.Bytes = [];
        _endpoint.Peer.Exit = new SshExit(68, "untrusted diagnostic");
        Assert.Equal(Messages.SnapshotNoSpace, Call(check).Error);
        Assert.Empty(_store.GetTasks());
        Assert.All(_endpoint.Peer.Commands, value => Assert.Equal(SnapshotSetup.InfoCommand, value));
    }

    [Fact]
    public void Panel_cannot_supply_a_task_or_claim_another_machine_or_local_only_permission()
    {
        _workspace = null;
        var local = Connected();
        var plan = new HelperRequest { Action = "plan", ConnectionId = local.Id };
        _workspace = "machine";
        Assert.Empty(Call(new HelperRequest { Action = "list" }).Connections);
        Assert.False(Call(plan, Selection).Ok);
        Assert.False(Call(new HelperRequest { Action = "revoke", ConnectionId = local.Id }).Ok);
        _workspace = null;
        plan.Task = new TaskDefinition
        {
            Name = "Email", BackupType = BackupTypes.Full, Sources = [local.ToSource()],
            Destinations = [new TaskDestination { Path = Destination }, new TaskDestination { Path = _temp.Combine("other") }],
            Verify = new() { EveryRuns = 1 }, Filters = new() { SkipSystem = false, SkipTemp = false, Exclude = [] },
            Retention = new() { Mode = RetentionModes.None },
        };
        var preview = Call(plan);
        Assert.True(preview.Ok, preview.Error);
        plan.Task.Destinations.Clear();
        preview.Task!.Destinations.Reverse();
        var save = new HelperRequest { Action = "save", Confirmation = preview.Confirmation };
        _workspace = "machine";
        Assert.False(Call(save).Ok);
        _workspace = null;
        var saved = Call(save);
        Assert.True(saved.Ok, saved.Error);
        Assert.False(Call(save).Ok);
        var task = Assert.IsType<TaskDefinition>(saved.Task);
        Assert.Equal(Destination, task.Destinations[0].Path);
        Assert.Equal(2, task.Destinations.Count);
        Assert.Null(_coordinator.Authorize(task, Entry(task)));
        var manual = Entry(task);
        manual.Trigger = RunTriggers.Manual;
        Assert.NotNull(_coordinator.Authorize(task, manual));
        _workspace = "machine";
        Assert.False(Call(new HelperRequest { Action = "run", TaskId = task.Id }).Ok);
    }

    [Fact]
    public void Stale_plan_privilege_loss_and_mount_change_cannot_authorize_another_destination()
    {
        var c = Connected();
        var plan = new HelperRequest { Action = "plan", ConnectionId = c.Id, Task = new TaskDefinition() };
        Assert.False(Call(plan, Selection).Ok);
        plan.Task = null;
        Assert.False(Call(plan, Selection with { Destination = _temp.Combine("forbidden") }).Ok);
        _healthy = false;
        Assert.Equal(Messages.SnapshotIsolation, Call(plan, Selection).Error);
        _healthy = true;
        HelperRequest Preview() => new() { Action = "save", Confirmation = Call(plan, Selection).Confirmation };
        var ticket = Preview();
        _time.Current = _time.Current.AddMinutes(6);
        Assert.False(Call(ticket).Ok);
        ticket = Preview();
        _volume = "B";
        Assert.False(Call(ticket).Ok);
        ticket = Preview();
        _allowed = false;
        Assert.False(Call(ticket).Ok);
        _allowed = true;
        _actor = "another";
        Assert.False(Call(ticket).Ok);
        _actor = "admin";
        _coordinator = Open();
        Assert.False(Call(ticket).Ok);
        Assert.Empty(_store.GetTasks());
        Assert.Equal(0, _saves);
    }

    [Fact]
    public void Persisted_permission_requires_the_exact_task_source_target_mount_and_live_grant()
    {
        var saved = Saved();
        var entry = Entry(saved);
        _store.Load();
        _coordinator = Open();
        var task = Assert.Single(_store.GetTasks());
        Assert.Equal("02:00", Assert.Single(task.Schedule.Times));
        Assert.NotNull(_coordinator.Authorize(task, entry));
        var run = new HelperRequest { Action = "run", TaskId = task.Id };
        Assert.True(Call(run).Ok);
        _workspace = "other machine";
        Assert.False(Call(run).Ok);
        _workspace = "machine";
        var changed = task.Clone();
        changed.Destinations[0].Path += "-other";
        Assert.Null(_coordinator.Authorize(changed, entry));
        changed = task.Clone();
        changed.Sources[0].Host = "another.example.org";
        Assert.Null(_coordinator.Authorize(changed, entry));
        _volume = "different";
        Assert.Null(_coordinator.Authorize(task, entry));
        Assert.False(Call(run).Ok);
        _volume = "A";
        Assert.True(Call(new HelperRequest { Action = "revoke", ConnectionId = saved.Sources.Single().SnapshotGrantId! }).Ok);
        _coordinator = Open();
        Assert.False(Call(run).Ok);
        Assert.Null(_coordinator.Authorize(task, entry));
        Assert.Empty(Call(new HelperRequest { Action = "list" }).Connections);
        Assert.Equal(1, _runs);
    }

    private BackupResult Copy(TaskDefinition task, string contents)
    {
        var source = task.Sources.Single();
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "site/") { ModificationTime = DateTimeOffset.UnixEpoch });
            foreach (string name in new[] { "a", "b", "c", "d" })
            {
                using var data = new MemoryStream(Encoding.UTF8.GetBytes(contents));
                writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "site/" + name)
                {
                    DataStream = data, ModificationTime = DateTimeOffset.UnixEpoch,
                });
            }
        }
        _endpoint.Peer.Bytes = SnapshotSessionTests.FrameTar(source.SnapshotGrantId!, tar.ToArray());
        _platform.SshOverride = _endpoint;
        _platform.SshKeySeeds[source.CredentialId!] = _store.GetSshKey(source.CredentialId!);
        using var gate = new PauseGate();
        return _coordinator.Run(new BackupEngine(_platform, _files, _log), new BackupRequest
        {
            Task = task, RunId = TaskDefinition.NewId(), Trigger = RunTriggers.Remote, StartedAt = _time.Current.AddDays(_attempts++),
        }, Entry(task), gate, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Actual_zip_publication_and_review_are_separate_one_use_decisions()
    {
        var task = Saved();
        var first = Copy(task, "before");
        Assert.True(first.Status == RunStatuses.Success, first.ErrorMessage);
        Assert.Equal(Messages.SnapshotReviewRequired, Copy(task, "after").ErrorMessage);
        Assert.Single(Directory.EnumerateFiles(Destination));
        var request = new HelperRequest { Action = "review", TaskId = task.Id };
        var review = Call(request);
        Assert.True(review.Ok, review.Error);
        Assert.Equal(4, review.Review!.Changed);
        var approve = new HelperRequest { Action = "approve", TaskId = task.Id, Confirmation = review.Confirmation };
        _actor = "other";
        Assert.False(Call(approve).Ok);
        _actor = "admin";
        Assert.True(Call(approve).Ok);
        Assert.False(Call(approve).Ok);
        Assert.Equal(RunStatuses.Success, Copy(task, "after").Status);
        Assert.Equal(2, Directory.EnumerateFiles(Destination).Count());
        Assert.False(Call(request).Ok);
        Assert.Equal(Messages.SnapshotReviewRequired, Copy(task, "before").ErrorMessage);
        _coordinator = Open();
        Assert.False(Call(request).Ok);
        Assert.Equal(Messages.SnapshotReviewRequired, Copy(task, "before").ErrorMessage);
    }

    [Fact]
    public void A_volume_change_during_transfer_prevents_publication()
    {
        var task = Saved();
        _endpoint.Peer.OnStart = _ => _volume = null;
        var result = Copy(task, "before");
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Destination));
        Assert.Null(_files.GetBackupState(task.Id).LastRunId);
    }
}
