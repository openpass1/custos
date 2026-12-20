using System.Diagnostics;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class WorkspaceDatabaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string Revision = new('a', 64);
    private static readonly string Actor = new('b', 64);
    private static readonly string Other = new('c', 64);
    private static readonly string Instance = new('d', 64);
    private const string Company = "Учёт филиала";
    private const string Neighbour = "archives";
    private const string Warehouse = "Склад";
    private const string TaskName = "Ежедневная копия 1С";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 16, 11, 12, 13, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class Catalog : IWorkspaceDatabaseCatalog
    {
        public string Oid { get; set; } = "1093";
        public bool RecreateDuringTrial { get; set; }
        public string? Failure { get; set; }
        public string[]? Exported { get; private set; }
        public bool Offline { get; set; }
        private static readonly WorkspaceDatabaseInstance Server = new(Instance, DbEngines.PostgreSql, 5433, "17.1", true);

        public IReadOnlyList<WorkspaceDatabaseInstance> Discover(CancellationToken token) => [Server];

        public WorkspaceDatabaseInspection Inspect(string instanceId, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Offline || instanceId != Instance)
            {
                throw new WorkspaceDatabaseException("unavailable");
            }
            return new WorkspaceDatabaseInspection(Server, new TaskDatabaseServer { BinDir = "/usr/lib/postgresql/17/bin" },
                [Company, Neighbour, Warehouse])
            {
                Identities = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [Company] = Oid, [Neighbour] = "1094", [Warehouse] = "1095",
                },
            };
        }

        public void Trial(TaskDatabaseServer server, CancellationToken token)
        {
            if (Failure is not null)
            {
                throw new WorkspaceDatabaseException(Failure);
            }
            Assert.False(server.AllDatabases);
            Assert.Null(server.CredentialId);
            Assert.Equal(Instance, server.WorkspaceInstanceId);
            Exported = [.. server.Include];
            if (RecreateDuringTrial)
            {
                Oid = "2001";
            }
        }
    }

    private readonly Clock _time = new();
    private readonly Catalog _catalog = new();
    private readonly string _config = TestPlace.NewFolder("database-config");
    private readonly string _local = TestPlace.NewFolder("authorized");
    private readonly WorkspaceGrant _grant;
    private readonly string[] _folders;
    private readonly List<object> _trace = [];
    private bool _revoked;
    private readonly ConfigStore _store;
    private readonly WorkspaceDatabases _service;
    private int _runs;

    public WorkspaceDatabaseTests()
    {
        _folders = [Directory.CreateDirectory(Path.Combine(_local, "основная")).FullName, Directory.CreateDirectory(Path.Combine(_local, "second")).FullName];
        _grant = WorkspaceFiles.CreateGrant("https://panel.test", "81DE3123C8BAC102", [_local], helper: false, editable: true, database: true)!;
        _store = new ConfigStore(_config, new XorProtector());
        _store.Load();
        _service = Open(_store);
    }

    private WorkspaceDatabases Open(ConfigStore store) => new(store, _catalog,
        new WorkspaceDatabaseVault(_config, new KeyFileProtector()), revision => revision == Revision && !_revoked ? _grant : null, _time);

    private JsonElement Call(object value, string? code = null, WorkspaceDatabases? service = null)
    {
        JsonElement body = JsonSerializer.SerializeToElement(value);
        JsonElement reply = (service ?? _service).Handle(body, Revision, _time.Now.AddMinutes(4), "server", _ => { },
            _ => { _runs++; return true; }, _ => true, Token);
        Assert.Equal(code is null, reply.GetProperty("ok").GetBoolean());
        if (code is not null)
        {
            Assert.Equal(code, reply.GetProperty("code").GetString());
        }
        Assert.DoesNotContain(_config, reply.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("bin_dir", reply.GetRawText(), StringComparison.Ordinal);
        _trace.Add(new
        {
            payload = new { revision = Revision, database = body },
            status = code is null ? "done" : "failed",
            workspace = new { revision = Revision, database = reply },
        });
        return reply;
    }

    private string[] Selected()
    {
        var inspection = Call(new { action = "inspect", operator_id = Actor, instance_id = Instance });
        var rows = inspection.GetProperty("databases");
        return [rows[2].GetProperty("id").GetString()!, rows[0].GetProperty("id").GetString()!];
    }

    private object Plan(string[] ids, string[]? paths = null, int hour = 22, string name = TaskName) =>
        new { action = "plan", operator_id = Actor, instance_id = Instance, ids, name, destinations = paths ?? _folders, hour, format = "zip" };

    private static object Save(JsonElement plan, string? actor = null) =>
        new { action = "save", operator_id = actor ?? Actor, confirmation = plan.GetProperty("confirmation").GetString() };

    [Fact]
    public async Task From_an_empty_machine_to_a_bound_job_without_granting_database_names_as_input()
    {
        Assert.Empty(_store.GetTasks());
        Call(new { action = "discover", operator_id = Actor });
        var ids = Selected();
        _catalog.Failure = "access_denied";
        var trial = new { action = "trial", operator_id = Actor, instance_id = Instance, ids };
        Call(trial, "access_denied");
        _catalog.Failure = null;
        Call(trial);
        Assert.Equal([Warehouse, Company], _catalog.Exported!);
        Assert.All(_folders, dir => Assert.Empty(Directory.GetFileSystemEntries(dir)));
        var manual = Call(Plan(ids, hour: -1));
        Assert.False(manual.TryGetProperty("next_utc", out _));
        var plan = Call(Plan(ids));
        Assert.Equal(_time.Now.Date.AddHours(22), plan.GetProperty("next_utc").GetDateTime());
        Assert.Equal(2, plan.GetProperty("free_bytes").GetArrayLength());
        Assert.Empty(_store.GetTasks());
        Call(Save(plan, Other), "expired");
        var save = Save(plan);
        var saved = Call(save);
        var task = Assert.Single(_store.GetTasks());
        Assert.Equal(task.Id, saved.GetProperty("task_id").GetString());
        var db = Assert.Single(task.DbServers);
        Assert.Equal([Warehouse, Company], db.Include);
        Assert.DoesNotContain(Neighbour, db.Include);
        Assert.Equal(_folders, task.Destinations.Select(d => d.Path));
        Assert.Equal(1, task.Verify.EveryRuns);
        Assert.Equal(RetentionModes.None, task.Retention.Mode);
        Call(save, "expired");
        var run = new { action = "run", operator_id = Actor, task_id = task.Id };
        Call(run);
        Call(new { action = "stop", operator_id = Actor, task_id = task.Id });
        Assert.Equal(1, _runs);
        _service.AuthorizeRun(task, Token);
        await VerifyPanelAsync();
    }

    [Fact]
    public void The_plan_cannot_be_saved_under_another_config_or_after_its_lease()
    {
        var ids = Selected();
        var first = Call(Plan(ids));
        var other = Call(Plan(ids, name: "Другая копия"));
        var unsaved = Save(first);
        Call(unsaved, "expired", Open(_store));
        Assert.Empty(_store.GetTasks());
        Call(Save(other));
        Call(unsaved, "conflict");
        Call(unsaved, "expired");
        var stale = Save(Call(Plan(ids)));
        _time.Now = _time.Now.AddMinutes(5);
        Call(stale, "expired");
        Assert.Single(_store.GetTasks());
    }

    [Fact]
    public void Trial_is_inconclusive_if_the_selected_database_was_replaced()
    {
        var ids = Selected();
        _catalog.RecreateDuringTrial = true;
        Call(new { action = "trial", operator_id = Actor, instance_id = Instance, ids }, "missing_database");
        Assert.Empty(_store.GetTasks());
    }

    [Fact]
    public void A_recreated_database_requires_a_new_selection_and_restore_does_not_need_the_live_database()
    {
        var ids = Selected();
        var plan = Call(Plan(ids));
        _catalog.Oid = "2001";
        Call(Save(plan), "missing_database");
        Call(Plan(ids), "missing_database");
        Call(Save(Call(Plan(Selected()))));
        var store = new ConfigStore(_config, new XorProtector());
        store.Load();
        var task = Assert.Single(store.GetTasks());
        var reopened = Open(store);
        reopened.AuthorizeRun(task, Token);
        _catalog.Oid = "2002";
        var failure = Assert.Throws<BackupException>(() => reopened.AuthorizeRun(task, Token));
        Assert.Equal(Messages.WorkspaceDbSource, failure.Message);
        _catalog.Offline = true;
        Assert.True(reopened.OwnsTask(task, Revision));
        Assert.False(reopened.OwnsTask(task, Other));
        Assert.True(reopened.CanRestore(task, Revision, _folders[0]));
        Assert.False(reopened.CanRestore(task, Other, _folders[0]));
        _revoked = true;
        Assert.False(reopened.OwnsTask(task, Revision));
        Assert.False(reopened.CanRestore(task, Revision, _folders[0]));
        Assert.Throws<BackupException>(() => reopened.AuthorizeRun(task, Token));
        Call(new { action = "run", operator_id = Actor, task_id = task.Id }, "stale_revision");
        Assert.Equal(0, _runs);
    }

    [Fact]
    public void All_destinations_and_their_order_remain_bound_even_when_another_folder_is_allowed()
    {
        var ids = Selected();
        Call(Plan(ids, [_config]), "unsafe_path");
        Call(Plan(ids, [_folders[0], _folders[0]]), "bad_request");
        var old = Call(Plan(ids));
        void Swap()
        {
            Directory.Move(_folders[1], _folders[1] + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_folders[1]);
        }
        Swap();
        Call(Save(old), "volume_changed");
        Assert.Empty(_store.GetTasks());
        Call(Save(Call(Plan(ids))));
        var task = Assert.Single(_store.GetTasks());
        var altered = task.Clone();
        altered.Destinations.Reverse();
        Assert.Throws<BackupException>(() => _service.AuthorizeRun(altered, Token));
        altered = task.Clone();
        altered.DbServers[0].Include.Add(Neighbour);
        Assert.Throws<BackupException>(() => _service.AuthorizeRun(altered, Token));
        Swap();
        Assert.True(_service.CanRestore(task, Revision, _folders[0]));
        Assert.False(_service.CanRestore(task, Revision, _folders[1]));
        Assert.False(_service.CanRestore(task, Revision, _local));
        Assert.False(_service.OwnsTask(altered, Revision));
        Call(new { action = "run", operator_id = Actor, task_id = task.Id }, "volume_changed");
        Assert.Equal(Messages.WorkspaceDbStorage, Assert.Throws<BackupException>(() => _service.AuthorizeRun(task, Token)).Message);
        Assert.Equal(0, _runs);
    }

    [Fact]
    public void Requests_accept_identifiers_only_and_confirmation_never_accepts_any_settings()
    {
        var ids = Selected();
        Call(Plan([ids[0], ids[0]]), "bad_request");
        Call(Plan([Company]), "bad_request");
        Call(Plan([Other]), "missing_database");
        Call(Plan([]), "bad_request");
        Call(Plan(ids, hour: 24), "bad_request");
        var save = Save(Call(Plan(ids)));
        foreach (object operation in new[] { Plan(ids), save })
        {
            string body = JsonSerializer.Serialize(operation);
            foreach (string field in new[] { "host", "sql", "socket", "bin_dir", "task", "credential", "operator_id",
                "action", "destinations", "name", "ids", "retention", "arguments" })
            {
                var altered = JsonElement.Parse(body[..^1] + ",\"" + field + "\":\"changed\"}");
                Call(altered, "bad_request");
            }
        }
        Assert.Empty(_store.GetTasks());
        Call(save);
        var task = Assert.Single(_store.GetTasks());
        _service.Forget(task);
        Assert.Throws<BackupException>(() => _service.AuthorizeRun(task, Token));
    }

    private async Task VerifyPanelAsync()
    {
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
                require dirname($argv[1]) . '/WorkspaceApplication.php';
                require dirname($argv[1]) . '/WorkspaceCloud.php';
                require dirname($argv[1]) . '/WorkspaceSftp.php';
                require dirname($argv[1]) . '/WorkspaceDatabase.php';
                require $argv[1];
                $cases = json_decode(stream_get_contents(STDIN), true, 64, JSON_THROW_ON_ERROR);
                foreach ($cases as $case) {
                    $r = \Custos\Domain\WorkspaceProtocol::result('workspace.database', $case['payload'], $case['status'], $case['workspace']);
                    if ($case['status'] === 'done' ? $r !== $case['workspace'] : $r['code'] !== $case['workspace']['database']['code']) {
                        throw new Exception($case['payload']['database']['action']);
                    }
                }
                """,
                protocol,
            },
        };
        using var php = Process.Start(start)!;
        var error = php.StandardError.ReadToEndAsync(Token);
        await php.StandardInput.WriteLineAsync(JsonSerializer.Serialize(_trace).AsMemory(), Token);
        php.StandardInput.Close();
        await php.WaitForExitAsync(Token);
        Assert.True(php.ExitCode == 0, await error);
    }
}
