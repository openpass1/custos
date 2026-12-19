using System.Diagnostics;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Linux.Cli;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class WorkspaceSftpTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string Revision = new('a', 64);
    private static readonly string Actor = new('b', 64);
    private static readonly string Key = "SHA256:" + new string('A', 43);
    private static readonly string Other = "SHA256:" + new string('B', 43);
    private const string Secret = "local-account-secret-not-in-replies";

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _time = new();
    private readonly ConfigStore _config = new(TestPlace.NewFolder("sftp-config"), new XorProtector());
    private readonly string _file = Path.Combine(TestPlace.NewFolder("sftp-data"), "journal.db");
    private readonly TaskDefinition _task;
    private readonly TaskDestination _destination;
    private readonly WorkspaceGrant _grant;
    private readonly WorkspaceSftp _service;
    private readonly List<object> _trace = [];
    private string _seen = Key;
    private int _contacts;
    private int _signIns;
    private int _saves;
    private bool _revoked;
    private bool _denyAccess;
    private Action? _duringHandshake;

    public WorkspaceSftpTests()
    {
        _config.Load();
        _task = Create(_config, "store.example.test", 2200, "archive-user", Secret, "/backup");
        _destination = Assert.Single(_task.Destinations);
        _grant = WorkspaceFiles.GrantSftp(Roots(), [_task.Name], _config)!;
        _service = Open();
    }

    internal static WorkspaceGrant Roots() => new(Guid.NewGuid().ToString("N"), "https://panel.test",
        "8123578198CDFABA", false, [new WorkspaceAnchor("/backup", new string('e', 64))]);

    internal static TaskDefinition Create(ConfigStore config, string host, int port, string user, string secret, string path)
    {
        var account = config.SaveCredential(new Credential { User = user, Kind = CredentialKinds.Sftp }, secret);
        return config.SaveTask(new TaskDefinition
        {
            Name = "Копия сайта", Enabled = false,
            Sources = [new() { Path = "/site" }],
            Destinations = [new() { Host = host, Port = port, Kind = DestinationKinds.Sftp, Path = path, CredentialId = account.Id }],
        }, null, "local:admin", DateTimeOffset.UtcNow).Saved;
    }

    private WorkspaceSftp Open() => new(_config, new WorkspaceJournal(_file),
        key => key == Revision && !_revoked ? _grant : null, (destination, account, token) =>
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(_destination.Host, destination.Host);
            Assert.Equal(_destination.Port, destination.Port);
            Assert.Equal(_destination.Path, destination.Path);
            _contacts++;
            if (account is not null)
            {
                _signIns++;
                Assert.Equal(Key, destination.ServerFingerprint);
                Assert.Equal(Secret, account.Secret);
                Assert.Equal("archive-user", account.User);
                if (_denyAccess)
                {
                    throw new IOException("untrusted SFTP diagnostic " + Secret);
                }
                return (_seen, 1024);
            }
            _duringHandshake?.Invoke();
            return (_seen, null);
        }, _time);

    private JsonElement Call(object value, string? code = null, string? id = null, WorkspaceSftp? service = null)
    {
        var body = JsonSerializer.SerializeToElement(value);
        var reply = (service ?? _service).Handle(body, id ?? TaskDefinition.NewId(), Revision, _time.Now.AddMinutes(4),
            _ => _saves++, Token);
        Assert.Equal(code is null, reply.GetProperty("ok").GetBoolean());
        if (code is not null)
        {
            Assert.Equal(code, reply.GetProperty("code").GetString());
        }
        foreach (string secret in new[] { Secret, Actor, _destination.Host!, _destination.CredentialId!, _destination.Path, "archive-user" })
        {
            Assert.DoesNotContain(secret, reply.GetRawText(), StringComparison.Ordinal);
        }
        _trace.Add(new
        {
            payload = new { revision = Revision, sftp = body },
            status = code is null ? "done" : "failed",
            workspace = new { revision = Revision, sftp = reply },
        });
        return reply;
    }

    private object Check(int? version = null) => new
    {
        action = "check", operator_id = Actor, task_id = _task.Id,
        task_revision = version ?? _task.Revision, destination_id = _destination.Id,
    };

    private object Confirm(string parent, string? actor = null, string? key = null) => new
    {
        action = "confirm", operator_id = actor ?? Actor, task_id = _task.Id, task_revision = _task.Revision,
        destination_id = _destination.Id, probe_id = parent, fingerprint = key ?? Key,
    };

    [Fact]
    public async Task FirstPinRequiresFreshProbeAndChecksSavedAccount()
    {
        var available = Call(new { action = "list", operator_id = Actor });
        Assert.Equal(_destination.Id, Assert.Single(available.GetProperty("targets").EnumerateArray()).GetProperty("destination_id").GetString());
        string id = TaskDefinition.NewId();
        Call(Confirm(id), "stale_revision");
        Assert.Equal(0, _contacts);
        var pending = Call(Check(), id: id);
        Assert.Equal("new", pending.GetProperty("state").GetString());
        Assert.Equal(Key, pending.GetProperty("fingerprint").GetString());
        Call(Confirm(id, new string('c', 64)), "stale_revision");
        Call(Confirm(id, key: Other), "stale_revision");
        Call(Confirm(id), "stale_revision", service: Open());
        Assert.Equal(0, _signIns);
        Assert.Null(_config.GetTask(_task.Id)!.Destinations[0].ServerFingerprint);
        var saved = Call(Confirm(id));
        Assert.Equal("confirmed", saved.GetProperty("state").GetString());
        Assert.Equal(1024, saved.GetProperty("free_bytes").GetInt64());
        var task = _config.GetTask(_task.Id)!;
        Assert.Equal(Key, task.Destinations[0].ServerFingerprint);
        Assert.False(task.Enabled);
        Assert.Equal(_task.Revision + 1, task.Revision);
        Assert.Equal(1, _saves);
        Call(Confirm(id), "sftp_scope");
        Assert.Equal("checked", Call(Check(task.Revision), service: Open()).GetProperty("state").GetString());
        Assert.Equal(2, _signIns);
        Assert.Equal(1, _saves);
        _seen = Other;
        Call(Check(task.Revision), "sftp_changed");
        Assert.Equal(2, _signIns);
        Assert.Equal(Key, _config.GetTask(_task.Id)!.Destinations[0].ServerFingerprint);
        // A cleared pin under the original local grant cannot prompt a second approval.
        task.Destinations[0].ServerFingerprint = null;
        var erased = _config.SaveTask(task, task.Revision, "local:admin", _time.Now);
        Call(Check(erased.Saved.Revision), "sftp_scope", service: Open());
        await VerifyPanelAsync();
    }

    [Fact]
    public void ExpiredChangedAndFailedChecksCannotSaveOrForwardDiagnostics()
    {
        string id = TaskDefinition.NewId();
        Call(Check(), id: id);
        _time.Now = _time.Now.AddMinutes(5);
        Call(Confirm(id), "stale_revision");
        id = TaskDefinition.NewId();
        Call(Check(), id: id);
        _time.Now = _time.Now.AddMinutes(3);
        _duringHandshake = () => _time.Now = _time.Now.AddMinutes(2);
        Call(Confirm(id), "stale_revision");
        _duringHandshake = null;
        Assert.Equal(0, _signIns);
        id = TaskDefinition.NewId();
        Call(Check(), id: id);
        _seen = Other;
        Call(Confirm(id), "sftp_changed");
        Assert.Equal(0, _signIns);
        _seen = Key;
        Call(Confirm(id), "stale_revision");
        id = TaskDefinition.NewId();
        Call(Check(), id: id);
        _denyAccess = true;
        Call(Confirm(id), "sftp_access");
        Assert.Equal(1, _signIns);
        Assert.Equal(0, _saves);
        Assert.Null(_config.GetTask(_task.Id)!.Destinations[0].ServerFingerprint);
    }

    [Fact]
    public void ScopeIsLocalAndBindsAddressPathAndProtectedAccount()
    {
        const string line = "https://panel.test#code#fingerprint";
        const string flag = "--workspace-sftp";
        Assert.True(Commands.TryConnectOptions([line], out _, out var legacy));
        Assert.Null(legacy.WorkspaceSftpTasks);
        Assert.False(Commands.TryConnectOptions([line, flag, _task.Id], out _, out _));
        Assert.False(Commands.TryConnectOptions([line, "--workspace-root", "/backup", flag, _task.Id, flag, _task.Id], out _, out _));
        Assert.True(Commands.TryConnectOptions([line, "--workspace-root", "/backup", flag, _task.Name], out _, out var request));
        Assert.Equal([_task.Name], request.WorkspaceSftpTasks);
        Assert.Null(WorkspaceFiles.GrantSftp(_grant, [], _config)!.Sftp);
        Assert.Null(WorkspaceFiles.GrantSftp(_grant, [_task.Name, _task.Id], _config));
        Assert.Null(WorkspaceFiles.GrantSftp(_grant, ["missing"], _config));
        Assert.False(new WorkspaceCapabilities(1, Revision, true, true, true).Allows(CommandKinds.WorkspaceSftp));
        Assert.True(new WorkspaceCapabilities(1, Revision, true, true, false, Sftp: true).Allows(CommandKinds.WorkspaceSftp));
        string local = JsonSerializer.Serialize(_grant, MonitorJsonContext.Default.WorkspaceGrant);
        Assert.DoesNotContain(Secret, local, StringComparison.Ordinal);
        Assert.DoesNotContain(_destination.Host!, local, StringComparison.Ordinal);
        Assert.True(_grant.Sftp!.Equivalent(JsonSerializer.Deserialize(local, MonitorJsonContext.Default.WorkspaceGrant)!.Sftp));
        foreach (string field in new[] { "host", "path", "credential_id", "secret", "fingerprint", "task_id", "operator_id" })
        {
            string text = JsonSerializer.Serialize(Check());
            Call(JsonElement.Parse(text[..^1] + ",\"" + field + "\":\"invalid\"}"), "bad_request");
        }
        Call(Check(99), "sftp_scope");
        var changed = _task.Clone();
        changed.Destinations[0].Host = "another.example";
        int next = _config.SaveTask(changed, _task.Revision, "local", _time.Now).Saved.Revision;
        Call(Check(next), "sftp_scope");
        changed.Destinations[0].Host = _destination.Host;
        changed.Destinations[0].Path += "/elsewhere";
        next = _config.SaveTask(changed, next, "local", _time.Now).Saved.Revision;
        Call(Check(next), "sftp_scope");
        next = _config.SaveTask(_task, next, "local", _time.Now).Saved.Revision;
        _config.SaveCredential(_config.GetCredential(_destination.CredentialId!)!, "replacement");
        Call(Check(next), "sftp_scope");
        Assert.Equal(0, _contacts);
    }

    [Fact]
    public void RefuseProtectedJobsTraversalAndAccountsWithoutSecrets()
    {
        var task = _task.Clone();
        task.ExtensionData = new() { ["workspace_helper"] = JsonSerializer.SerializeToElement(true) };
        Assert.Null(WorkspaceFiles.SftpTarget(_config, task, task.Destinations[0]));
        task.ExtensionData = null;
        task.Sources[0].SnapshotGrantId = TaskDefinition.NewId();
        Assert.Null(WorkspaceFiles.SftpTarget(_config, task, task.Destinations[0]));
        task.Sources[0].SnapshotGrantId = null;
        foreach (string path in new[] { "../other", "/backup/.. ", "/backup/./next", "backup\\..\\next" })
        {
            task.Destinations[0].Path = path;
            Assert.Null(WorkspaceFiles.SftpTarget(_config, task, task.Destinations[0]));
        }
        _config.SaveCredential(_config.GetCredential(_destination.CredentialId!)!, "");
        Assert.Null(WorkspaceFiles.GrantSftp(Roots(), [_task.Id], _config));
        Call(Check(), "sftp_scope");
        Assert.Equal(0, _contacts);
    }

    [Fact]
    public void RevocationMidHandshakePreventsLoginAndSaving()
    {
        string id = TaskDefinition.NewId();
        Call(Check(), id: id);
        _duringHandshake = () => _revoked = true;
        Call(Confirm(id), "stale_revision");
        Call(Check(), "not_allowed");
        Assert.Equal(0, _signIns);
        Assert.Equal(0, _saves);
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
                foreach (['WorkspaceApplication', 'WorkspaceCloud', 'WorkspaceSftp', 'WorkspaceDatabase', 'WorkspaceProtocol'] as $name) {
                    require dirname($argv[1]) . "/$name.php";
                }
                foreach (json_decode(stream_get_contents(STDIN), true, 64, JSON_THROW_ON_ERROR) as $case) {
                    $r = \Custos\Domain\WorkspaceProtocol::result('workspace.sftp', $case['payload'], $case['status'], $case['workspace']);
                    if ($case['status'] === 'done' ? $r !== $case['workspace'] : $r['code'] !== $case['workspace']['sftp']['code']) {
                        throw new Exception($case['payload']['sftp']['action']);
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
