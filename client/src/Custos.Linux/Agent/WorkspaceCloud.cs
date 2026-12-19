using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Cloud;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

/// <summary>Runs under the workspace gate. A login has its own PKCE verifier and short-lived encryption key.
/// Neither is in the journal. An agent restart therefore requires a new sign-in, even on a replayed begin.</summary>
internal sealed class WorkspaceCloud(ConfigStore config, Func<string, bool> allowed, Func<string, CloudAccount> account,
    Func<CloudService, CloudAccount, CancellationToken, (string User, string? Subject)> identify, Action<string> changed,
    HttpMessageHandler? tokenHandler = null)
{
    private sealed record Pending(string Id, string Revision, long ConfigRevision, string Account, CloudAuthorization Login,
        DateTimeOffset Expires, RSA Key);

    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    private static JsonElement Error(string code) => JsonSerializer.SerializeToElement(new { ok = false, code });
    private static JsonElement Ok() => JsonSerializer.SerializeToElement(new { ok = true });
    private static bool Id(string? value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool SafeText(string? value) => value is { Length: > 0 and <= 255 } && value.Trim() == value
        && !value.EnumerateRunes().Any(r => r == Rune.ReplacementChar
            || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format);
    private static string? Identity(string kind, string? subject) =>
        SafeText(subject) ? WorkspaceFiles.Hash(kind + "\0" + subject) : null;

    private static CloudApp? App(string kind, CloudAppsFile own)
    {
        var app = CloudApps.ForConnect(kind, own);
        if (app is null || CloudService.Of(kind).NeedsSecret && string.IsNullOrWhiteSpace(app.ClientSecret))
        {
            return null;
        }
        return kind == DestinationKinds.GDrive || app.ClientId is { Length: > 0 and <= 128 }
            && app.ClientId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? app : null;
    }

    private static bool Renewable(Credential credential, bool used, bool bound, CloudAppsFile own) =>
        !used && bound && CloudService.Of(credential.Kind).CodeOnScreen is not null
        && App(credential.Kind, own) is { } app && credential.ClientId == app.ClientId;

    private JsonElement List()
    {
        long revision = config.ConfigRevision;
        var own = config.GetCloudApps();
        var rows = config.PanelCloudAccounts(revision);
        if (rows.Count > 128)
        {
            return Error("cloud_many");
        }
        return JsonSerializer.SerializeToElement(new
        {
            ok = true, config_revision = revision,
            providers = new
            {
                gdrive = App(DestinationKinds.GDrive, own) is not null,
                yadisk = App(DestinationKinds.YaDisk, own) is not null,
                dropbox = App(DestinationKinds.Dropbox, own) is not null,
            },
            accounts = rows.Select(c => new
            {
                id = c.Account.Id, provider = c.Account.Kind, used = c.Used,
                renewable = Renewable(c.Account, c.Used, c.Bound, own),
            }),
        });
    }

    internal JsonElement Handle(JsonElement input, string operationId, string revision, DateTimeOffset expires, CancellationToken cancellation)
    {
        bool Active() => !cancellation.IsCancellationRequested && DateTimeOffset.UtcNow < expires && allowed(revision);
        if (!Id(operationId) || !Active())
        {
            return Error("not_allowed");
        }
        string? Read(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        bool Fields(params string[] keys) => input.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(keys.Append("action").Append("operator_id").Order(StringComparer.Ordinal));

        if (input.ValueKind != JsonValueKind.Object || Read("operator_id") is not { Length: 64 } actor
            || !actor.All(char.IsAsciiHexDigitLower) || Read("action") is not { } action)
        {
            return Error("bad_request");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            if (action == "list" && Fields())
            {
                return List();
            }
            if (Read("provider") is not { } kind || !DestinationKinds.IsCloudDrive(kind)
                || Read("account") is not { } id || !(Id(id) || id.Length == 0 && action is ("begin" or "finish")))
            {
                return Error("bad_request");
            }
            if (action == "finish" && Fields("provider", "account", "begin_id", "envelope")
                && Read("begin_id") is { } begin && Id(begin) && Read("envelope") is { Length: 512 } envelope)
            {
                return Finish(actor, revision, kind, id, begin, envelope, Active, limit.Token);
            }
            if (action is not ("begin" or "check" or "remove") || !Fields("provider", "account", "config_revision")
                || input.GetProperty("config_revision") is not { ValueKind: JsonValueKind.Number } version
                || !version.TryGetInt64(out long configRevision) || configRevision < 0)
            {
                return Error("bad_request");
            }
            var entries = config.PanelCloudAccounts(configRevision);
            var item = entries.Find(c => c.Account.Id == id && c.Account.Kind == kind);
            if (id.Length > 0 && item.Account is null)
            {
                return Error("not_allowed");
            }
            if (action == "check")
            {
                var selected = account(id);
                // Credential metadata and the local token were read separately. Never contact a provider
                // with an account reconfigured or replaced while resolving this selection.
                if (config.ConfigRevision != configRevision || !Active())
                {
                    return Error("stale_revision");
                }
                var (user, subject) = identify(CloudService.Of(kind), selected, limit.Token);
                if (!Active())
                {
                    return Error("stale_revision");
                }
                return SafeText(user) && Identity(kind, subject) is { } identity
                    && config.VerifyPanelCloudAccount(configRevision, id, kind, user, identity)
                    ? Ok() : Error("cloud_identity");
            }
            if (action == "remove")
            {
                if (item.Used || !Active() || !config.RemovePanelCloudAccount(configRevision, id, kind))
                {
                    return Error("cloud_busy");
                }
                OAuthTokens.Forget(id);
                changed(id);
                return Ok();
            }
            var own = config.GetCloudApps();
            if (CloudService.Of(kind).CodeOnScreen is null || App(kind, own) is not { } app)
            {
                return Error("cloud_app");
            }
            if (id.Length > 0 && !Renewable(item.Account!, item.Used, item.Bound, own))
            {
                return Error("cloud_identity");
            }
            return Begin(actor, operationId, revision, expires, configRevision, id, CloudAuthorization.Begin(CloudService.Of(kind), app, null));
        }
        catch (CloudAccessRevokedException)
        {
            return Error("cloud_revoked");
        }
        catch (ConfigException ex) when (ex.IsConflict)
        {
            return Error("stale_revision");
        }
        catch (Exception ex) when (ex is ConfigException or BackupException or StoreException or IOException or CryptographicException
            or FormatException or OperationCanceledException or JsonException or UnauthorizedAccessException)
        {
            // Provider error bodies, OAuth responses and exceptions are never operation results.
            return Error("cloud_failed");
        }
    }

    private JsonElement Begin(string actor, string operationId, string revision, DateTimeOffset expires, long configRevision,
        string id, CloudAuthorization login)
    {
        lock (_pending)
        {
            if (_pending.Remove(actor, out var previous))
            {
                previous.Key.Dispose();
            }
            if (_pending.Count >= 8)
            {
                return Error("cloud_busy");
            }
            var item = new Pending(operationId, revision, configRevision, id, login, expires, RSA.Create(3072));
            _pending.Add(actor, item);
            var result = JsonSerializer.SerializeToElement(new
            {
                ok = true, login = new
                {
                    client_id = login.App.ClientId, state = login.State, challenge = login.Challenge,
                    public_key = Convert.ToBase64String(item.Key.ExportSubjectPublicKeyInfo()),
                },
            });
            _ = ExpireAsync(actor, operationId, expires);
            return result;
        }
    }

    private async Task ExpireAsync(string actor, string operationId, DateTimeOffset expires)
    {
        var remaining = expires - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining).ConfigureAwait(false);
        }
        lock (_pending)
        {
            if (_pending.TryGetValue(actor, out var current) && current.Id == operationId)
            {
                _pending.Remove(actor);
                current.Key.Dispose();
            }
        }
    }

    private JsonElement Finish(string actor, string revision, string kind, string id, string begin, string envelope,
        Func<bool> active, CancellationToken token)
    {
        Pending item;
        lock (_pending)
        {
            if (!_pending.TryGetValue(actor, out var found) || found.Id != begin || found.Revision != revision
                || found.Account != id || found.Login.Service.Kind != kind)
            {
                return Error("cloud_expired");
            }
            item = found;
            _pending.Remove(actor);
        }
        string code;
        using (item.Key)
        {
            if (item.Expires <= DateTimeOffset.UtcNow || item.ConfigRevision != config.ConfigRevision || !active())
            {
                return Error("cloud_expired");
            }
            byte[] plain = item.Key.Decrypt(Convert.FromBase64String(envelope), RSAEncryptionPadding.OaepSHA256);
            code = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
        }
        if (code.Length is < 1 or > 256 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~'))
        {
            return Error("bad_request");
        }
        var grant = item.Login.Finish(code, tokenHandler, token);
        var (user, subject) = identify(item.Login.Service, new CloudAccount(kind, new GrantTokens(grant)), token);
        if (!active() || item.Expires <= DateTimeOffset.UtcNow)
        {
            return Error("cloud_expired");
        }
        if (!SafeText(user) || Identity(kind, subject) is not { } digest || string.IsNullOrWhiteSpace(grant.RefreshToken)
            || config.SavePanelCloudAccount(item.ConfigRevision, id.Length > 0 ? id : null, kind, user,
                digest, grant.RefreshToken, item.Login.App) is not { } saved)
        {
            return Error("cloud_identity");
        }
        OAuthTokens.Forget(saved.Id);
        changed(saved.Id);
        return JsonSerializer.SerializeToElement(new { ok = true, id = saved.Id });
    }
}
