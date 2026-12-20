using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Cloud;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Linux.Cli;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class WorkspaceCloudTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string Actor = new('a', 64);
    private static readonly string Revision = new('b', 64);
    private const string User = "backups@example.org";
    private const string Code = "test-code-on-screen";
    private const string AppSecret = "example-test-only";
    private readonly ConfigStore _config = new(TestPlace.NewFolder("cloud-config"), new XorProtector());
    private readonly TokenEndpoint _endpoint = new();
    private readonly WorkspaceCloud _service;
    private readonly List<object> _trace = [];
    private string _subject = "initial-account";
    private bool _revoked;
    private bool _cancelDuringLookup;
    private int _changes;

    public WorkspaceCloudTests()
    {
        _config.Load();
        _config.SaveCloudApps(new CloudAppsFile
        {
            Dropbox = new CloudApp { ClientId = "dropbox-fixture" },
            Yadisk = new CloudApp { ClientId = "disk-fixture", ClientSecret = AppSecret },
            Gdrive = new CloudApp { ClientId = "drive-fixture", ClientSecret = AppSecret },
        });
        _service = new WorkspaceCloud(_config, revision => revision == Revision && !_revoked,
            id => new CloudAccount(_config.GetCredential(id)!.User, new GrantTokens(new CloudGrant("read", null, DateTime.UtcNow))),
            (_, account, token) =>
            {
                Assert.True(account.Tokens.AccessToken(false, token) is "only-in-memory" or "read");
                if (_cancelDuringLookup)
                {
                    _revoked = true;
                }
                return (User, _subject);
            }, _ => _changes++, _endpoint);
    }

    public void Dispose() => _endpoint.Dispose();

    [Fact]
    public void Cloud_requires_its_own_local_permission_and_is_default_off_on_upgrade()
    {
        string line = "https://panel.test#code#fingerprint";
        string[] basic = [line, "--workspace-root", TestPlace.NewFolder("cloud-root")];
        Assert.True(Commands.TryConnectOptions([line], out _, out var plain));
        Assert.Null(plain.WorkspaceCloud);
        Assert.True(Commands.TryConnectOptions(basic, out _, out var folders));
        Assert.False(folders.WorkspaceCloud);
        Assert.False(Commands.TryConnectOptions([line, "--workspace-cloud"], out _, out _));
        Assert.False(Commands.TryConnectOptions([.. basic, "--workspace-cloud", "--workspace-cloud"], out _, out _));
        Assert.False(Commands.TryConnectOptions([line, "--workspace-cloud", "--workspace-off"], out _, out _));
        Assert.True(Commands.TryConnectOptions([.. basic, "--workspace-cloud"], out _, out var request));
        Assert.True(request.WorkspaceCloud);
        Assert.Null(WorkspaceFiles.CreateGrant("https://panel.test", "81DE3123C8BAC102", [], false, true, cloud: true));
        var grant = WorkspaceFiles.CreateGrant("https://panel.test", "81DE3123C8BAC102", request.WorkspaceRoots, false, true, cloud: true)!;
        Assert.True(grant.Cloud);
        Assert.False(grant.Suspend().Cloud);
        Assert.False(grant.Equivalent(grant with { Cloud = false }));
        var old = new WorkspaceCapabilities(1, Revision, true, true, true, true, true);
        Assert.False(old.Allows(CommandKinds.WorkspaceCloud));
        Assert.True((old with { Cloud = true }).Allows(CommandKinds.WorkspaceCloud));
        Assert.Contains(CommandKinds.WorkspaceCloud, CommandKinds.Edits);
        Assert.True(CommandKinds.IsWorkspace(CommandKinds.WorkspaceCloud));
    }

    [Theory]
    [InlineData(DestinationKinds.YaDisk)]
    [InlineData(DestinationKinds.Dropbox)]
    public async Task Login_is_bound_to_the_operator_key_and_provider_and_php_uses_the_same_pkce_url(string kind)
    {
        var before = Call(new { action = "list", operator_id = Actor });
        Assert.Empty(before.GetProperty("accounts").EnumerateArray());
        var (begin, envelope) = Begin(kind, "");
        Call(Finish(begin, envelope, kind, "", new string('f', 64)), "cloud_expired");
        Call(Finish(begin, envelope, DestinationKinds.GDrive, ""), "cloud_expired");
        Call(Finish(TaskDefinition.NewId(), envelope, kind, ""), "cloud_expired");
        Assert.Empty(_config.GetCredentials());
        var request = Finish(begin, envelope, kind, "");
        string id = Call(request).GetProperty("id").GetString()!;
        Assert.Equal(1, _changes);
        Assert.Equal("private-refresh", _config.GetPassword(id));
        Assert.Equal(CloudService.Of(kind).TokenUri, _endpoint.Address);
        Assert.Equal(kind == DestinationKinds.YaDisk, _endpoint.Form.Contains("client_secret=", StringComparison.Ordinal));
        Assert.Equal(kind == DestinationKinds.YaDisk, _endpoint.Form.Contains("redirect_uri=", StringComparison.Ordinal));
        Call(request, "cloud_expired");
        Assert.Equal(1, _endpoint.Count);
        var listing = Call(new { action = "list", operator_id = Actor });
        Assert.True(listing.GetProperty("accounts")[0].GetProperty("renewable").GetBoolean());
        var (second, fresh) = Begin(kind, id);
        Call(Finish(second, envelope, kind, id), "cloud_failed");
        Call(Finish(second, fresh, kind, id), "cloud_expired");
        Assert.Equal(1, _endpoint.Count);
        var (third, latest) = Begin(kind, id);
        _subject = "another-account-with-same-display-name";
        Call(Finish(third, latest, kind, id), "cloud_identity");
        Assert.Equal(1, _changes);
        Assert.Equal("private-refresh", _config.GetPassword(id));
        string snapshot = Encoding.UTF8.GetString(_config.BuildSnapshot(new LinkState()));
        Assert.DoesNotContain(_subject, snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain("private-refresh", snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain("cloud_identity", snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain(AppSecret, snapshot, StringComparison.Ordinal);
        await VerifyPanelAsync();
    }

    [Fact]
    public void Account_checks_bind_legacy_accounts_and_block_stale_or_used_account_changes()
    {
        var account = _config.SaveCloudAccount(null, DestinationKinds.Dropbox, User, "original", "dropbox-fixture");
        string id = account.Id;
        Assert.False(Call(new { action = "list", operator_id = Actor }).GetProperty("accounts")[0].GetProperty("renewable").GetBoolean());
        Call(Selection("begin", account.Kind, id), "cloud_identity");
        Call(Selection("check", account.Kind, id));
        _config.UpdateCloudToken(id, "rotated");
        var stale = Selection("remove", account.Kind, id);
        var (begin, envelope) = Begin(account.Kind, id);
        Call(Finish(begin, envelope, account.Kind, id));
        Assert.Equal("private-refresh", _config.GetPassword(id));
        Call(stale, "stale_revision");
        var task = _config.SaveTask(new TaskDefinition
        {
            Name = "Existing task",
            Sources = [new TaskSource { Path = "/srv/data" }],
            Destinations = [new TaskDestination { Kind = account.Kind, Path = "office", CredentialId = id }],
        }, null, "local:admin", DateTimeOffset.UtcNow).Saved;
        Call(Selection("remove", account.Kind, id), "cloud_busy");
        Call(Selection("begin", account.Kind, id), "cloud_identity");
        Call(Selection("check", account.Kind, id));
        Assert.Equal(id, _config.GetTask(task.Id)!.Destinations[0].CredentialId);
        Assert.NotNull(_config.DeleteTask(task.Id));
        Call(Selection("remove", account.Kind, id));
        Assert.Null(_config.GetCredential(id));
        Assert.Equal(2, _changes);
    }

    [Fact]
    public void Closed_schema_no_google_code_flow_and_no_persistence_after_denial_or_revocation()
    {
        var account = _config.SaveCloudAccount(null, DestinationKinds.GDrive, User, "original", "drive-fixture");
        Call(Selection("check", account.Kind, account.Id));
        Call(Selection("begin", account.Kind, ""), "cloud_app");
        Call(Selection("check", DestinationKinds.YaDisk, account.Id), "not_allowed");
        Call(new { action = "list", operator_id = Actor, redirect_uri = "https://other.invalid" }, "bad_request");
        Call(new { action = "finish", operator_id = Actor, code = Code }, "bad_request");
        var (first, envelope) = Begin(DestinationKinds.YaDisk, "");
        _endpoint.Fail = true;
        Call(Finish(first, envelope, DestinationKinds.YaDisk, ""), "cloud_failed");
        _endpoint.Fail = false;
        _cancelDuringLookup = true;
        var (second, other) = Begin(DestinationKinds.YaDisk, "");
        Call(Finish(second, other, DestinationKinds.YaDisk, ""), "cloud_expired");
        Assert.Single(_config.GetCredentials());
        Assert.Equal(0, _changes);
        Call(Selection("remove", account.Kind, account.Id), "not_allowed");
        Assert.Equal("original", _config.GetPassword(account.Id));
    }

    private object Selection(string action, string provider, string account) =>
        new { action, operator_id = Actor, provider, account, config_revision = _config.ConfigRevision };

    private static object Finish(string begin, string envelope, string provider, string account, string? who = null) =>
        new { action = "finish", operator_id = who ?? Actor, provider, account, begin_id = begin, envelope };

    private (string Id, string Envelope) Begin(string kind, string account)
    {
        string begin = TaskDefinition.NewId();
        var login = Call(Selection("begin", kind, account), operation: begin).GetProperty("login");
        _endpoint.Challenge = login.GetProperty("challenge").GetString()!;
        using var key = RSA.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(login.GetProperty("public_key").GetString()!), out _);
        return (begin, Convert.ToBase64String(key.Encrypt(Encoding.UTF8.GetBytes(Code), RSAEncryptionPadding.OaepSHA256)));
    }

    private JsonElement Call(object value, string? failure = null, string? operation = null)
    {
        JsonElement body = JsonSerializer.SerializeToElement(value);
        JsonElement reply = _service.Handle(body, operation ?? TaskDefinition.NewId(), Revision, DateTimeOffset.UtcNow.AddMinutes(4), Token);
        Assert.Equal(failure, reply.TryGetProperty("code", out var code) ? code.GetString() : null);
        Assert.Equal(failure is null, reply.GetProperty("ok").GetBoolean());
        foreach (string forbidden in new[] { "only-in-memory", "private-refresh", AppSecret, Code, "provider-diagnostic", "code_verifier" })
        {
            Assert.DoesNotContain(forbidden, reply.GetRawText(), StringComparison.Ordinal);
        }
        _trace.Add(new { payload = body, status = failure is null ? "done" : "failed", reply });
        return reply;
    }

    private sealed class TokenEndpoint : HttpMessageHandler
    {
        public int Count { get; private set; }
        public string Form { get; private set; } = "";
        public Uri? Address { get; private set; }
        public bool Fail { get; set; }
        public string Challenge { get; set; } = "";

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            Address = request.RequestUri;
            Form = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            Assert.Contains("code=" + Code, Form, StringComparison.Ordinal);
            string verifier = Form.Split("code_verifier=")[1].Split('&')[0];
            Assert.Equal(Challenge, CloudAuthorization.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
            return Fail
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"provider-diagnostic"}""") }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"only-in-memory","refresh_token":"private-refresh"}"""),
                };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }

    private async Task VerifyPanelAsync()
    {
        if (Environment.GetEnvironmentVariable("CUSTOS_PANEL_PROTOCOL") is not { Length: > 0 } protocol)
        {
            return;
        }
        var start = new ProcessStartInfo("php")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
            ArgumentList =
            {
                "-r",
                """
                require dirname($argv[1]) . '/WorkspaceCloud.php';
                require $argv[1];
                $cases = json_decode(stream_get_contents(STDIN), true, 64, JSON_THROW_ON_ERROR);
                foreach ($cases as $case) {
                    $input = $case['payload'];
                    $reply = $case['reply'];
                    $result = \Custos\Domain\WorkspaceCloud::result($input, $reply, $case['status'], 'rev');
                    if (($result['cloud'] ?? $result['code']) !== ($reply['code'] ?? $reply)) {
                        throw new Exception('Cloud wire mismatch');
                    }
                    if (isset($reply['login'])) {
                        echo \Custos\Domain\WorkspaceCloud::authorize($input['provider'], $reply['login']), PHP_EOL;
                    }
                }
                """,
                protocol,
            },
        };
        using var php = Process.Start(start)!;
        var error = php.StandardError.ReadToEndAsync(Token);
        var output = php.StandardOutput.ReadToEndAsync(Token);
        await php.StandardInput.WriteLineAsync(JsonSerializer.Serialize(_trace).AsMemory(), Token);
        php.StandardInput.Close();
        await php.WaitForExitAsync(Token);
        Assert.True(php.ExitCode == 0, await error);
        string[] urls = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, urls.Length);
        foreach (string url in urls)
        {
            var service = CloudService.Of(url.Contains("yandex", StringComparison.Ordinal) ? DestinationKinds.YaDisk : DestinationKinds.Dropbox);
            var expected = CloudAuthorization.Begin(service, _config.GetCloudApps().Of(service.Kind)!, null);
            var uri = new Uri(url);
            var fields = uri.Query[1..].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            Assert.Equal(expected.Url, url.Replace(fields["state"], expected.State, StringComparison.Ordinal)
                .Replace(fields["code_challenge"], expected.Challenge, StringComparison.Ordinal));
        }
    }
}
