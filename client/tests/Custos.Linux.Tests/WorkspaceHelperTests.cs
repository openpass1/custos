using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;
using Custos.Core.Tests;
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
    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static SnapshotScope Selection => new([Root, "/srv/mail"], [Root + "/cache/*.tmp", "/srv/mail/log/?.log"],
        "postgresql", 5433, ["Склад 1С", "files.2"]);

    private const string SqliteFile = Root + "/данные проекта/private-source.sqlite";
    private static SnapshotScope SqliteSelection => new([Root, "/srv/mail"], [Root + "/cache/*", "/srv/mail/old/?"],
        "sqlite", 0, [SqliteFile, "/srv/mail/архив/Копия 1.sqlite"]);

    [Fact]
    public void SQLite_history_keeps_actionable_reasons_and_destination_status_without_echoing_file_errors()
    {
        string unsafeError = Messages.SnapshotSqliteFailed + " " + SqliteFile;
        var result = new BackupResult
        {
            BackupType = BackupTypes.Full, Status = RunStatuses.Error, Errors = 1, ErrorMessage = unsafeError,
        };
        // A failure before the first database was opened still belongs to the SQLite grant.
        HelperCoordinator.ProtectSqliteResult(null, result);
        HelperCoordinator.ProtectSqliteResult(Selection, result);
        Assert.Equal(unsafeError, result.ErrorMessage);
        HelperCoordinator.ProtectSqliteResult(SqliteSelection, result);
        Assert.Equal(Messages.HelperCheckLog, result.ErrorMessage);
        result.ErrorMessage = RunReports.SafeSqliteReason(unsafeError, outOfSpace: true);
        HelperCoordinator.ProtectSqliteResult(SqliteSelection, result);
        Assert.Equal(Messages.HelperDestinationFull, result.ErrorMessage);

        result.ErrorMessage = Messages.SnapshotSqliteFailed;
        result.OutOfSpace = true;
        result.Databases.Add(new DatabaseResult { Engine = DbEngines.Sqlite, Name = "#1", Error = unsafeError });
        result.Databases.Add(new DatabaseResult { Engine = DbEngines.Sqlite, Name = "#2", Error = Messages.DumpNotTaken });
        result.Destinations.Add(new DestinationResult
        {
            DestinationId = Id, SetName = "SQLite copy", Status = RunStatuses.Error, Error = SqliteFile,
        });
        HelperCoordinator.ProtectSqliteResult(SqliteSelection, result);
        var history = new HistoryResult
        {
            Runs = [new RunRecord
            {
                RunId = TaskDefinition.NewId(), TaskId = TaskId, TaskName = "SQLite", StartedAt = DateTimeOffset.UtcNow,
                Trigger = RunTriggers.Remote, BackupType = result.BackupType, Errors = result.Errors, Status = result.Status,
                ErrorMessage = result.ErrorMessage, Databases = result.Databases, Destinations = result.Destinations,
            }],
        };
        string json = JsonSerializer.Serialize(history, IpcJsonContext.Default.HistoryResult);
        Assert.DoesNotContain("private-source.sqlite", json, StringComparison.Ordinal);
        var run = Assert.Single(JsonSerializer.Deserialize(json, IpcJsonContext.Default.HistoryResult)!.Runs);
        Assert.Equal(RunStatuses.Error, run.Status);
        Assert.Equal(1, run.Errors);
        Assert.Equal(Messages.SnapshotSqliteFailed, run.ErrorMessage);
        Assert.Equal(Messages.HelperCheckLog, run.Databases[0].Error);
        Assert.Equal(Messages.DumpNotTaken, run.Databases[1].Error);
        var destination = Assert.Single(run.Destinations);
        Assert.Equal(Id, destination.DestinationId);
        Assert.Equal("SQLite copy", destination.SetName);
        Assert.Equal(Messages.HelperCheckLog, destination.Error);
    }

    private static SnapshotScope[] InvalidSqliteSelections()
    {
        var files = SqliteSelection;
        return
        [
            files with { Port = 5432 },
            files with { Databases = [] },
            files with { Databases = [SqliteFile, "other_database"] },
            files with { Databases = [Root] },
            files with { Databases = [Root + "-other/db.sqlite"] },
            files with { Databases = [Root + "/../out.db"] },
            files with { Databases = [Root + "/*.db"] },
            files with { Databases = [SqliteFile, SqliteFile] },
            files with { Databases = [SqliteFile + "/child.db", SqliteFile] },
            files with { Databases = [SqliteFile, SqliteFile + "-wal/child.db"] },
            files with { Roots = [Root, "/srv/mail", SnapshotScope.SqliteWork + "/private"] },
            files with { Roots = [Root, "/srv/mail", "/var/tmp"], Databases = [SnapshotScope.SqliteWork + "/db.sqlite"] },
            files with { Databases = [SqliteFile + "-WAL"] },
            files with { Databases = [SqliteFile + "-shm"] },
            files with { Databases = [SqliteFile + "-Journal"] },
            files with { Excludes = [SqliteFile] },
            files with { Excludes = [Root + "/данные*"] },
            files with { Excludes = [Root + "/*/private-?ource.sqlite"] },
        ];
    }

    // Same near-limit selection as the PHP installer test. Escaping all non-ASCII characters
    // would exceed 48 KiB even though this is a valid source selection of less than 8 KiB.
    private static SnapshotScope LargeSelection()
    {
        string suffix = string.Concat(Enumerable.Repeat("/" + new string('я', 89), 4));
        string[] roots = [.. Enumerable.Range(1, 10).Select(i => $"/srv/{i}{suffix}")];
        return new(roots, [roots[1] + "/cache"], "postgresql", 5432, ["1С Склад", "1С Документы"]);
    }

    private static JsonElement Prepare(SnapshotScope? scope, bool offline, string root = Root) =>
        JsonSerializer.SerializeToElement(new
        {
            action = "prepare", operator_id = Operator, host = Host, port = 2222, root, scope,
            signing_key_sha256 = Pin, release = "2.0.0", offline, reserve_mi_b = 1024, timeout_seconds = 1800,
        }, Wire);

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
                "action", "destination", "destinations", "retention", "events", "policy", "arguments", "scope" })
            {
                string altered = input[..^1] + ",\"" + field + "\":\"other\"}";
                Assert.False(AgentService.TryReadHelper(JsonElement.Parse(altered), out _, out _, out _));
            }
        }
        Assert.False(AgentService.TryReadHelper(JsonElement.Parse(save.Replace(Operator, "admin", StringComparison.Ordinal)), out _, out _, out _));
    }

    [Fact]
    public void The_agent_rejects_an_ambiguous_or_expanded_selection_as_a_whole()
    {
        var plain = Prepare(null, false);
        Assert.False(plain.TryGetProperty("scope", out _));
        Assert.True(AgentService.TryReadHelper(plain, out var old, out _, out _));
        Assert.Null(old.Scope);
        string prefix = plain.GetRawText()[..^1] + ",\"scope\":";
        string scope = JsonSerializer.Serialize(Selection, Wire);
        JsonElement Body(string value) => JsonElement.Parse(prefix + value + "}");
        Assert.True(AgentService.TryReadHelper(Body(scope), out var request, out _, out _));
        Assert.True(Selection.SameAs(request.Scope));
        foreach (string value in new[]
        {
            "null", "[]", "{}", scope + ",\"scope\":" + scope,
            scope.Replace("\"port\":5433", "\"port\":5433,\"port\":5433", StringComparison.Ordinal),
            scope.Replace("\"port\":5433", "\"port\":\"5433\"", StringComparison.Ordinal),
            scope.Replace("\"excludes\":", "\"Excludes\":", StringComparison.Ordinal),
            scope.Replace("\"engine\":\"postgresql\",", "", StringComparison.Ordinal),
        })
        {
            Assert.False(AgentService.TryReadHelper(Body(value), out _, out _, out _));
        }
        foreach (string key in new[] { "destination", "destinations", "command", "user", "password", "sql", "database_ids", "host", "policy" })
        {
            string extra = ",\"" + key + "\":\"other\"";
            Assert.False(AgentService.TryReadHelper(Body(scope[..^1] + extra + "}"), out _, out _, out _));
            Assert.False(AgentService.TryReadHelper(Body(scope + extra), out _, out _, out _));
        }
        foreach (var invalid in new[]
        {
            Selection with { Roots = ["/srv/mail", Root] },
            Selection with { Roots = [Root, Root + "/nested"] },
            Selection with { Excludes = ["/other/*"] },
            Selection with { Excludes = [Root + "/**/secret"] },
            Selection with { Engine = "mysql", Port = 5433 },
            Selection with { Databases = ["postgres"] },
            Selection with { Databases = ["host=elsewhere"] },
            Selection with { Databases = ["base", "base"] },
            Selection with { Databases = [null!] },
            new SnapshotScope([Root], [], "", 0, []),
        })
        {
            Assert.False(AgentService.TryReadHelper(Prepare(invalid, false), out _, out _, out _));
        }
    }

    [Fact]
    public void SQLite_files_must_belong_to_the_selected_tree_and_survive_all_user_masks()
    {
        Assert.True(AgentService.TryReadHelper(Prepare(SqliteSelection, false), out var request, out _, out var plan));
        Assert.True(SqliteSelection.SameAs(request.Scope));
        Assert.Null(plan);
        foreach (var invalid in InvalidSqliteSelections())
        {
            Assert.False(AgentService.TryReadHelper(Prepare(invalid, false), out _, out _, out _));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_agent_can_prepare_and_replay_a_Cyrillic_scope_without_a_second_credential(bool sqlite)
    {
        string folder = TestPlace.NewFolder("helper-scope");
        string file = Path.Combine(folder, "operations.db");
        var protector = new XorProtector();
        var store = new ConfigStore(folder, protector);
        store.Load();
        var coordinator = new HelperCoordinator(folder, protector, store, SshNetConnector.Instance, (_, _) => null);
        var scope = sqlite ? SqliteSelection : LargeSelection();
        var helper = Prepare(scope, false, scope.Roots[0]);
        var command = new MonitorCommand
        {
            Kind = CommandKinds.WorkspaceHelper, Id = Guid.NewGuid().ToString("D"),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(4),
            Payload = JsonSerializer.SerializeToElement(new { revision = Pin, helper }),
        };
        Task<CommandOutcome> First()
        {
            Assert.True(AgentService.TryReadHelper(helper, out var request, out var actor, out var selection));
            var result = coordinator.Handle(request, "panel", actor, Pin, selection,
                _ => throw new InvalidOperationException(), _ => false, () => true, TestContext.Current.CancellationToken);
            Assert.True(result.Ok, result.Error);
            Assert.Contains(scope.Encode(), result.InstallBlock, StringComparison.Ordinal);
            return Task.FromResult(CommandOutcome.Done() with
            {
                Workspace = new WorkspaceResult { Revision = Pin, Helper = AgentService.HelperReply(request.Action, result, selection) },
            });
        }
        static byte[] Reply(CommandOutcome outcome) =>
            WorkspaceJson.SerializeResult(new CommandResultBody { Status = outcome.Status, Workspace = outcome.Workspace });
        var initial = await new WorkspaceJournal(file).RunAsync(command, First);
        Assert.Equal(CommandStatuses.Done, initial.Status);
        var replay = await new WorkspaceJournal(file).RunAsync(command, () => throw new InvalidOperationException());
        var bytes = Reply(replay);
        Assert.Equal(Reply(initial), bytes);
        Assert.True(bytes.Length <= 48 * 1024);
        Assert.Contains(scope.Databases[^1], Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.Single(store.GetCredentials());
    }

    // The local suite also runs without PHP. In the shared protocol job start with the actual PHP
    // textarea parser and pass the resulting command through the same envelope as a heartbeat.
    private static async Task<JsonElement[]> PrepareRequests(string? protocol, SnapshotScope?[] selections)
    {
        if (string.IsNullOrEmpty(protocol))
        {
            return [.. selections.Select((scope, i) => Prepare(scope, i % 2 == 0, scope?.Roots[0] ?? Root))];
        }
        var forms = selections.Select((scope, i) => new
        {
            revision = Pin, host = Host, port = "2222", root = string.Join("\r\n", scope?.Roots ?? [Root]) + "\r\n",
            excludes = string.Join("\r\n", scope?.Excludes ?? []), database_engine = scope?.Engine ?? "",
            database_port = scope is { Port: > 0 } ? scope.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) : "",
            databases = string.Join("\r\n", scope?.Databases ?? []),
            signing_key_sha256 = Pin.ToUpperInvariant(), release = "2.0.0", offline = i % 2 == 0 ? "1" : "0",
            reserve_mi_b = "1024", timeout_seconds = "1800",
        });
        var invalid = InvalidSqliteSelections().Select(scope => JsonSerializer.SerializeToElement(scope, Wire));
        var text = await Php(protocol, new { forms, actor = Operator, invalid },
            """
            foreach ($cases['invalid'] as $scope) {
                try {
                    \Custos\Domain\WorkspaceHelperScope::encode($scope, $scope['roots'][0]);
                } catch (\DomainException) {
                    continue;
                }
                throw new Exception('Accepted an invalid SQLite source');
            }
            $commands = [];
            foreach ($cases['forms'] as $form) {
                if ($form['database_engine'] === 'sqlite' && $form['offline'] === '1') {
                    unset($form['database_port']); // A disabled input is omitted by the browser.
                }
                $payload = \Custos\Domain\WorkspaceProtocol::request('prepare', $form, null);
                $payload['helper']['operator_id'] = $cases['actor'];
                $commands[] = $payload;
            }
            echo json_encode($commands, JSON_THROW_ON_ERROR | JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES);
            """);
        var inputs = new List<JsonElement>();
        foreach (var payload in JsonElement.Parse(text).EnumerateArray())
        {
            var command = new MonitorCommand { Kind = CommandKinds.WorkspaceHelper, Id = Guid.NewGuid().ToString("D"), Payload = payload };
            Assert.True(AgentService.TryWorkspaceRequest(command, out string revision, out string path, out var helper));
            Assert.Equal(Pin, revision);
            Assert.Empty(path);
            inputs.Add(helper);
        }
        Assert.Equal(selections.Length, inputs.Count);
        return [.. inputs];
    }

    [Fact]
    public async Task Panel_validates_agent_responses_including_the_actual_embedded_installer()
    {
        string? protocol = Environment.GetEnvironmentVariable("CUSTOS_PANEL_PROTOCOL");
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
            Assert.True(AgentService.TryReadHelper(body, out var request, out var actor, out var selection));
            Assert.Equal(Operator, actor);
            var reply = AgentService.HelperReply(request.Action, result, selection);
            Assert.DoesNotContain("internal-", reply.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("credential_id", reply.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("database_ids", reply.GetRawText(), StringComparison.Ordinal);
            if (connection.Scope?.Engine == "sqlite")
            {
                if (result.Ok && request.Action is "prepare" or "check" or "confirm" or "plan" or "list")
                {
                    var item = request.Action == "list" ? reply.GetProperty("connections")[0] : reply.GetProperty("connection");
                    var scope = item.GetProperty("scope").Deserialize<SnapshotScope>(Wire);
                    Assert.True(connection.Scope.SameAs(scope));
                }
                else
                {
                    Assert.DoesNotContain("private-source.sqlite", reply.GetRawText(), StringComparison.Ordinal);
                    Assert.False(reply.TryGetProperty("connection", out _));
                    Assert.False(reply.TryGetProperty("scope", out _));
                }
            }
            var envelope = new CommandResultBody
            {
                Status = result.Ok ? "done" : "failed",
                Workspace = new WorkspaceResult { Revision = Pin, Helper = reply },
            };
            byte[] bytes = WorkspaceJson.SerializeResult(envelope);
            Assert.True(bytes.Length <= 48 * 1024, $"Reply size: {bytes.Length} bytes.");
            var workspace = JsonElement.Parse(bytes).GetProperty("workspace");
            cases.Add(new { payload = new { revision = Pin, helper = body }, status = envelope.Status, workspace });
        }

        string key = SshKeys.PublicKeyLine(new byte[SshKeys.SeedLength], "custos2-" + Id);
        string tail = string.Join('/', Enumerable.Repeat(new string('s', 236), 4));
        SnapshotScope?[] selections =
        [
            null, null, new([Root], [Root + "/cache/*.tmp"], "", 0, []),
            new([Root, .. Enumerable.Range(0, 8).Select(i => $"/srv/r{i}/{tail}")], [], "", 0, []),
            LargeSelection(),
            new([Root, "/srv/mail"], [], "mysql", 3306, ["Учёт 1С"]),
            new([Root], [], "mariadb", 3306, ["Учёт 1С"]),
            Selection,
            new([Root], [], "sqlite", 0, [SqliteFile]),
            SqliteSelection,
        ];
        var commands = await PrepareRequests(protocol, selections);
        for (int i = 0; i < commands.Length; i++)
        {
            Assert.True(AgentService.TryReadHelper(commands[i], out var request, out _, out _));
            Assert.Equal(selections[i]?.Roots[0] ?? Root, request.Root);
            Assert.Equal(i % 2 == 0, request.Offline);
            Assert.Equal(Pin, request.SigningKeySha256);
            Assert.True(selections[i] is { } scope ? scope.SameAs(request.Scope) : request.Scope is null);
            connection.Root = request.Root;
            connection.Scope = request.Scope;
            result.InstallBlock = SnapshotSetup.InstallBlock(Id, key, request.Root, request.SigningKeySha256,
                request.Release, request.Offline, request.ReserveMiB, request.TimeoutSeconds, request.Scope);
            Add(commands[i]);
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
        if (string.IsNullOrEmpty(protocol))
        {
            return;
        }
        await Php(protocol, cases,
            """
            foreach ($cases as $case) {
                $input = $case['payload']['helper'];
                $verify = fn(array $reply) => \Custos\Domain\WorkspaceProtocol::result('workspace.helper', $case['payload'], $case['status'], $reply);
                $r = $verify($case['workspace']);
                if ($case['status'] === 'done' ? $r !== $case['workspace'] : empty($r['error'])) {
                    throw new Exception($input['action']);
                }
                if ($input['action'] !== 'prepare' || !isset($input['scope'])) {
                    continue;
                }
                $reject = static function (array $reply) use ($verify): void {
                    try {
                        $verify($reply);
                    } catch (\Custos\Domain\InvalidInput) {
                        return;
                    }
                    throw new Exception('Accepted a modified or downgraded selection');
                };
                $encoded = \Custos\Domain\WorkspaceHelperScope::encode($input['scope'], $input['root']);
                $old = $case['workspace'];
                $old['helper']['install_block'] = str_replace($encoded, base64_encode($input['root']), $old['helper']['install_block']);
                $reject($old);
                unset($old['helper']['connection']['scope']);
                $reject($old); // Even a well-formed old single-folder response must not drop requested sources.
                $changed = $case['workspace'];
                $changed['helper']['connection']['scope']['destination'] = '/other';
                $reject($changed);
                if ($input['scope']['engine'] === 'sqlite') {
                    $changed = $case['workspace'];
                    $changed['helper']['connection']['scope']['databases'][0] = $input['root'] . '/different.sqlite';
                    $reject($changed);
                }
            }
            """);
    }

    private static async Task<string> Php(string protocol, object cases, string script)
    {
        var start = new ProcessStartInfo("php")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
            ArgumentList =
            {
                "-r",
                """
                require dirname($argv[1]) . '/InvalidInput.php';
                require dirname($argv[1]) . '/WorkspaceApplication.php';
                require dirname($argv[1]) . '/WorkspaceCloud.php';
                require dirname($argv[1]) . '/WorkspaceSftp.php';
                require dirname($argv[1]) . '/WorkspaceDatabase.php';
                require dirname($argv[1]) . '/WorkspaceHelperScope.php';
                require $argv[1];
                $cases = json_decode(stream_get_contents(STDIN), true, 64, JSON_THROW_ON_ERROR);
                """ + script,
                protocol,
            },
        };
        using var php = Process.Start(start)!;
        var token = TestContext.Current.CancellationToken;
        var error = php.StandardError.ReadToEndAsync(token);
        var output = php.StandardOutput.ReadToEndAsync(token);
        await php.StandardInput.WriteLineAsync(JsonSerializer.Serialize(cases).AsMemory(), token);
        php.StandardInput.Close();
        await php.WaitForExitAsync(token);
        Assert.True(php.ExitCode == 0, await error);
        return await output;
    }
}

[Collection(ServiceGroup.Name)]
public sealed class WorkspaceHelperServiceTests(ServiceFixture service)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_a_local_admin_can_prepare_an_install_block_and_the_new_key_never_enters_Bash(bool sqlite)
    {
        var json = IpcJsonContext.Default;
        Task<HelperResult> Send(HelperRequest body) => service.RequestAsync(PipeProtocol.Methods.HelperWorkspace, body,
            json.HelperRequest, json.HelperResult);
        var prepare = new HelperRequest
        {
            Action = "prepare", Host = "linux.invalid", Root = "/srv/team", Offline = true,
            SigningKeySha256 = new string('b', 64),
        };
        const string file = "/srv/team/db/local-private.sqlite";
        if (sqlite)
        {
            prepare.Scope = new SnapshotScope([prepare.Root], [], DbEngines.Sqlite, 0, [file]);
        }
        if (!service.Hello.IsAdmin)
        {
            var denied = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(prepare));
            Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            return;
        }
        var before = await service.SnapshotAsync();
        if (sqlite)
        {
            var scope = prepare.Scope!;
            prepare.Scope = scope with { Databases = [file + "-wal"] };
            var invalid = await Send(prepare);
            Assert.False(invalid.Ok);
            Assert.Null(invalid.Connection);
            Assert.Empty(invalid.InstallBlock);
            Assert.DoesNotContain("local-private.sqlite", invalid.Error, StringComparison.Ordinal);
            prepare.Scope = scope;
        }
        var result = await Send(prepare);
        Assert.True(result.Ok, result.Error);
        var record = Assert.IsType<HelperConnection>(result.Connection);
        Assert.Contains(record.Id, result.InstallBlock, StringComparison.Ordinal);
        Assert.False(record.Confirmed);
        var list = new HelperRequest { Action = "list" };
        var stored = Assert.Single((await Send(list)).Connections, c => c.Id == record.Id);
        if (sqlite)
        {
            Assert.Equal(file, Assert.Single(record.Scope!.Databases));
            Assert.Equal(file, Assert.Single(stored.Scope!.Databases));
            Assert.Equal(DbEngines.Sqlite, stored.Scope.Engine);
            Assert.Equal(0, stored.Scope.Port);
            Assert.DoesNotContain("local-private.sqlite", JsonSerializer.Serialize(await service.SnapshotAsync(), json.AgentSnapshot),
                StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(stored.Scope);
        }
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
