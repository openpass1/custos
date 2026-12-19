using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Agent;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

/// <summary>Called under the workspace gate. A check of an unpinned destination only obtains the public host key.
/// A separate short-lived confirmation is bound to the exact operator, probe, endpoint and configuration.</summary>
internal sealed class WorkspaceSftp(ConfigStore config, WorkspaceJournal journal, Func<string, WorkspaceGrant?> permission,
    Func<TaskDestination, StoreAccount?, CancellationToken, (string Key, long? Free)> probe, TimeProvider clock)
{
    private sealed record Request(string Action, string Actor, string TaskId, string DestinationId, int TaskRevision,
        string? ProbeId = null, string? Fingerprint = null);

    private sealed record Pending(Request Request, string Revision, long ConfigRevision, DateTimeOffset Until);
    private Pending? _pending;

    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static JsonElement Reply(object value) => JsonSerializer.SerializeToElement(value, Options);
    private static JsonElement Failure(string code) => Reply(new { ok = false, code });

    private static bool Id(string? text) => Guid.TryParseExact(text, "D", out var id)
        && id != Guid.Empty && id.ToString("D") == text;

    private static Request? Parse(JsonElement body)
    {
        string? Text(string key) => body.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
        if (body.ValueKind != JsonValueKind.Object || Text("operator_id") is not { Length: 64 } actor
            || !actor.All(char.IsAsciiHexDigitLower))
        {
            return null;
        }
        // All keys are required for each shape. Counting includes duplicate keys.
        int count = body.EnumerateObject().Count();
        if (Text("action") == "list" && count == 2)
        {
            return new Request("list", actor, "", "", 0);
        }
        if (Text("task_id") is not { } task || !Id(task) || Text("destination_id") is not { } destination || !Id(destination)
            || !body.TryGetProperty("task_revision", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out int number) || number is < 1 or int.MaxValue)
        {
            return null;
        }
        return Text("action") switch
        {
            "check" when count == 5 => new Request("check", actor, task, destination, number),
            "confirm" when count == 7 && Id(Text("probe_id")) && SshKeys.IsFingerprint(Text("fingerprint")) =>
                new Request("confirm", actor, task, destination, number, Text("probe_id"), Text("fingerprint")),
            _ => null,
        };
    }

    // Let the same SSH.NET handler as a normal backup enforce the pin before authentication.
    // An empty pin is only used for discovery and cannot trigger a request with a saved secret.
    internal static (string Key, long? Free) Probe(TaskDestination destination, StoreAccount? account, CancellationToken token)
    {
        if (account is null)
        {
            var endpoint = new TaskDestination { Kind = DestinationKinds.Sftp, Host = destination.Host, Port = destination.Port };
            using var handshake = new SftpStore(endpoint, new StoreAccount("custos-key-check", "")) { Cancellation = token };
            try
            {
                handshake.FolderExists(handshake.Root);
            }
            catch (ServerTrustException ex) when (ex.Expected is null && SshKeys.IsFingerprint(ex.Seen))
            {
                return (ex.Seen, null);
            }
            throw new IOException();
        }
        using var store = new SftpStore(destination, account) { Cancellation = token };
        store.Probe();
        return (store.SeenFingerprint ?? throw new IOException(), store.GetSpace(store.Root).FreeBytes);
    }

    private static string Scope(string revision, WorkspaceSftpTarget target) =>
        WorkspaceFiles.Hash(string.Join('\0', revision, target.TaskId, target.DestinationId, target.Digest));

    private TaskDestination? Resolve(TaskDefinition task, WorkspaceSftpTarget target, string revision)
    {
        if (task.Id != target.TaskId || task.Revision is < 1 or int.MaxValue
            || task.Destinations.Where(d => d.Id == target.DestinationId).Take(2).ToArray() is not [var destination]
            || WorkspaceFiles.SftpTarget(config, task, destination) is not { } current || current.Digest != target.Digest)
        {
            return null;
        }
        string? pin = target.Pin ?? journal.SftpPin(Scope(revision, target), null);
        return current.Pin == pin ? destination : null;
    }

    internal JsonElement Handle(JsonElement body, string operationId, string revision, DateTimeOffset expires,
        Action<TaskChange> saved, CancellationToken token)
    {
        bool authenticated = false;
        try
        {
            if (!Id(operationId) || Parse(body) is not { } request)
            {
                return Failure("bad_request");
            }
            var remaining = expires - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromMinutes(5))
            {
                return Failure("expired");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(remaining);
            var deadline = timeout.Token;
            deadline.ThrowIfCancellationRequested();
            if (permission(revision) is not { Sftp: { } grant } allowed || !WorkspaceFiles.SftpScopeValid(allowed))
            {
                return Failure("not_allowed");
            }
            long version = config.ConfigRevision;
            bool Current() => !deadline.IsCancellationRequested && expires > clock.GetUtcNow()
                && permission(revision)?.Sftp is { } active && grant.Equivalent(active) && version == config.ConfigRevision;
            if (request.Action == "list")
            {
                var targets = new List<object>();
                foreach (var group in grant.Targets.GroupBy(t => t.TaskId, StringComparer.Ordinal))
                {
                    if (config.GetTask(group.Key) is { } task)
                    {
                        foreach (var item in group.Where(t => Resolve(task, t, revision) is not null))
                        {
                            targets.Add(new { task_id = task.Id, destination_id = item.DestinationId, task_revision = task.Revision });
                        }
                    }
                }
                return Current() ? Reply(new { ok = true, targets }) : Failure("stale_revision");
            }
            if (grant.Targets.Find(t => t.TaskId == request.TaskId && t.DestinationId == request.DestinationId) is not { } target
                || config.GetTask(request.TaskId) is not { } source || source.Revision != request.TaskRevision
                || Resolve(source, target, revision) is not { } destination || !Current())
            {
                return Failure("sftp_scope");
            }
            bool confirm = request.Action == "confirm";
            string? expected = destination.ServerFingerprint;
            if (confirm)
            {
                if (expected is not null || _pending is not { } pending || pending.Revision != revision
                    || pending.ConfigRevision != version || pending.Request != request)
                {
                    return Failure("stale_revision");
                }
                _pending = null;
                // A new command must not extend the lifetime of the original host-key challenge.
                if (expires > pending.Until)
                {
                    expires = pending.Until;
                    remaining = expires - clock.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                    {
                        return Failure("stale_revision");
                    }
                    timeout.CancelAfter(remaining);
                }
                expected = request.Fingerprint;
            }
            var (observed, _) = probe(destination, null, deadline);
            if (!SshKeys.IsFingerprint(observed) || !Current())
            {
                return Failure("stale_revision");
            }
            if (expected is null)
            {
                var next = request with { Action = "confirm", ProbeId = operationId, Fingerprint = observed };
                _pending = new Pending(next, revision, version, expires);
                return Reply(new { ok = true, state = "new", fingerprint = observed });
            }
            if (expected != observed)
            {
                return Failure("sftp_changed");
            }
            if (config.ReadSftpAccount(destination.CredentialId!, version) is not { } account || !Current())
            {
                return Failure("sftp_credentials");
            }
            authenticated = true;
            destination.ServerFingerprint = expected;
            var (key, free) = probe(destination, account, deadline);
            if (key != expected)
            {
                return Failure("sftp_changed");
            }
            if (!Current())
            {
                return Failure("stale_revision");
            }
            if (confirm)
            {
                // Reserve before saving. An interrupted save cannot later enable approval of another key.
                if (journal.SftpPin(Scope(revision, target), expected) != expected || !Current()
                    || config.ConfirmSftpKey(source.Id, destination.Id, source.Revision, version, expected, clock.GetUtcNow()) is not { } change)
                {
                    return Failure("stale_revision");
                }
                saved(change);
            }
            return Reply(new { ok = true, state = confirm ? "confirmed" : "checked", fingerprint = key, free_bytes = free is >= 0 ? free : null });
        }
        catch (OperationCanceledException)
        {
            return Failure("expired");
        }
        catch (ServerTrustException)
        {
            return Failure("sftp_changed");
        }
        catch (ConfigException)
        {
            return Failure("sftp_credentials");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Failure(authenticated ? "sftp_access" : "sftp_unreachable");
        }
    }
}
