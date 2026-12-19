#if !CUSTOS_LEGACY
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;
using Connection = Custos.Core.Agent.HelperRegistry.Connection;

namespace Custos.Core.Agent;

/// <summary>One instance per executor. Both transports use the same permission store. Only the
/// executor builds grants. The time-limited dialogs are deliberately lost on a service restart.</summary>
public sealed partial class HelperCoordinator
{
    private readonly Lock _dialogs = new();
    private readonly HelperRegistry _registry;
    private readonly ConfigStore _config;
    private readonly ISshConnector _ssh;
    private readonly Func<string, string, string?> _volume;
    private readonly Func<CancellationToken, bool> _health;
    private readonly TimeProvider _clock;
    private DateTimeOffset Now => _clock.GetUtcNow();

    public HelperCoordinator(string directory, ISecretProtector protector, ConfigStore config,
        ISshConnector ssh, Func<string, string, string?> volume)
        : this(directory, protector, config, ssh, volume, SnapshotParserHealth.Check, TimeProvider.System)
    {
    }

    internal HelperCoordinator(string directory, ISecretProtector protector, ConfigStore config,
        ISshConnector ssh, Func<string, string, string?> volume, Func<CancellationToken, bool> health, TimeProvider clock)
    {
        _registry = new(directory, protector);
        _config = config;
        _ssh = ssh;
        _volume = volume;
        _health = health;
        _clock = clock;
    }

    private sealed record Actor(string Operator, string? Workspace);
    private sealed record Challenge(Actor Actor, string Pin, DateTimeOffset Until);
    private sealed record Plan(Actor Actor, DateTimeOffset Until, TaskDefinition Task, int? Revision, long ConfigRevision,
        string? Volume, SnapshotSourceInfo Source);
    private readonly Dictionary<string, Challenge> _challenges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Plan> _plans = new(StringComparer.Ordinal);

    /// <summary>A panel operator selects one previously allowed local directory. A task document
    /// cannot cross that boundary. The local GUI separately supplies a full operator-edited task.</summary>
    public sealed record PanelSelection(string Name, string Destination, int Hour);

    public HelperResult Handle(HelperRequest request, string user, string principal, string? workspace,
        PanelSelection? selection, Action<TaskChange> saved, Func<TaskDefinition, bool> start,
        Func<bool> allowed, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(allowed);
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(start);
        var actor = new Actor(principal, workspace);
        TaskChange? change = null;
        HelperResult result;
        try
        {
            void Check()
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(principal) || !allowed())
                {
                    throw new ConfigException(Messages.NotAllowed);
                }
            }

            lock (_dialogs)
            {
                Check();
                ExpireDialogs();
                if (request.Scope is not null && request.Action != "prepare")
                {
                    return Error(Messages.NotAllowed);
                }
                switch (request.Action)
                {
                    case "list":
                        return new HelperResult
                        {
                            Ok = true,
                            Connections = _registry.List().Where(c => Visible(c, actor))
                                .Select(c => c.Describe()).OrderBy(c => c.Host, StringComparer.Ordinal).ToList(),
                        };
                    case "prepare":
                        return Prepare(request, actor);
                    case "inspect":
                        var inspection = InspectApplications(Find(request.ConnectionId, actor), token);
                        Check();
                        return inspection;
                    case "probe":
                        return Probe(Find(request.ConnectionId, actor), actor, token);
                    case "confirm":
                    case "check":
                        var pending = Find(request.ConnectionId, actor);
                        if (request.Action == "confirm")
                        {
                            if (pending.Source is not null || !_challenges.Remove(pending.Id, out var challenge)
                                || challenge.Actor != actor || request.HostKeySha256 != challenge.Pin)
                            {
                                throw new ConfigException(Messages.SnapshotHostKey);
                            }
                            pending = pending with { Pin = challenge.Pin };
                        }
                        var verified = Verify(pending, token);
                        Check();
                        _registry.Save(verified);
                        return new HelperResult { Ok = true, Connection = verified.Describe() };
                    case "revoke":
                        var current = Find(request.ConnectionId, actor);
                        _registry.Save(current with { Revoked = true });
                        _challenges.Remove(current.Id);
                        return new HelperResult { Ok = true };
                    case "plan":
                        return Preview(request, Find(request.ConnectionId, actor), actor, selection, Check, token);
                    case "save":
                        if (!_plans.TryGetValue(request.Confirmation, out var plan) || plan.Actor != actor)
                        {
                            throw new ConfigException(Messages.HelperPlanExpired);
                        }
                        _plans.Remove(request.Confirmation);
                        var connection = Find(plan.Task.Sources[0].SnapshotGrantId!, actor);
                        if (connection.Source != plan.Source)
                        {
                            throw new ConfigException(Messages.SnapshotChanged);
                        }
                        change = _config.SaveSnapshotTask(plan.Task, plan.Revision, plan.ConfigRevision, user, Now, stamped =>
                        {
                            Check();
                            var grant = Grant(stamped, connection);
                            if (plan.Until <= Now || Volume(stamped, connection) != plan.Volume)
                            {
                                throw new ConfigException(Messages.HelperPlanExpired);
                            }
                            _registry.Save(new HelperRegistry.Permit(stamped.Id, stamped.Revision, connection.Id, grant.ReviewScope, plan.Volume));
                        });
                        result = new HelperResult { Ok = true, Task = change.Saved };
                        break;
                    case "review":
                    case "approve":
                    case "run":
                        var task = _config.GetTask(request.TaskId) ?? throw new ConfigException(Messages.NotAllowed);
                        var bound = Find(task.Sources.Single().SnapshotGrantId!, actor);
                        var scope = Permission(task, bound).ReviewScope;
                        if (request.Action == "run" && workspace is not null)
                        {
                            Check();
                            return start(task) ? new HelperResult { Ok = true } : Error(Messages.HelperBusy);
                        }
                        return Review(request, actor, task.Id, scope);
                    default:
                        return Error(Messages.NotAllowed);
                }
            }
        }
        catch (SnapshotFailure ex)
        {
            return Error(ex.Message);
        }
        catch (SshHostKeyException)
        {
            return Error(Messages.SnapshotHostKey);
        }
        catch (SshFailedException)
        {
            return Error(Messages.SnapshotConnect);
        }
        catch (OperationCanceledException)
        {
            return Error(Messages.SnapshotTimeout);
        }
        catch (ConfigException ex)
        {
            return Error(ex.IsConflict ? Messages.HelperPlanExpired : ex.Message);
        }
        catch (InvalidDataException)
        {
            return Error(Messages.SnapshotInvalid);
        }
#pragma warning disable CA1031 // An exception from SSH, the filesystem or crypto is not a trusted diagnostic.
        catch (Exception)
#pragma warning restore CA1031
        {
            return Error(Messages.SnapshotRequired);
        }

        // Do not call back into the service while holding configuration or registry locks.
        saved(change);
        return result;
    }

    private static HelperResult Error(string message) => new() { Error = message };
    private static bool Visible(Connection connection, Actor actor) => actor.Workspace is null || actor.Workspace == connection.Workspace;

    private Connection Find(string id, Actor actor)
    {
        var connection = _registry.Get(id);
        return Visible(connection, actor) ? connection : throw new ConfigException(Messages.NotAllowed);
    }

    private void ExpireDialogs()
    {
        foreach (var id in _plans.Where(p => p.Value.Until <= Now).Select(p => p.Key).ToList())
        {
            _plans.Remove(id);
        }
        foreach (var id in _challenges.Where(p => p.Value.Until <= Now).Select(p => p.Key).ToList())
        {
            _challenges.Remove(id);
        }
    }

    private HelperResult Prepare(HelperRequest request, Actor actor)
    {
        if (request.Port is < 1 or > 65535 || request.Host is not { Length: > 0 and <= 253 }
            || !request.Host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':')
            || Uri.CheckHostName(request.Host) == UriHostNameType.Unknown)
        {
            return Error(Messages.ConfigSshHostRequired);
        }
        string id = Guid.NewGuid().ToString("N");
        SnapshotScope? scope = null;
        string Install(string publicKey) => SnapshotSetup.InstallBlock(id, publicKey, request.Root, request.SigningKeySha256,
            request.Release, request.Offline, request.ReserveMiB, request.TimeoutSeconds, scope);

        // Validate and freeze the operator's entire selection before making a persistent credential.
        string preview;
        try
        {
            if (request.Scope is { } selection)
            {
                selection.Validate(request.Root);
                scope = SnapshotScope.Decode(selection.Encode());
            }
            preview = Install(SshKeys.PublicKeyLine(new byte[SshKeys.SeedLength], ""));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            return Error(Messages.HelperParameters);
        }

        // Bound both the installation reply and future lists after JSON escaping. Reserve 2 KiB
        // for the envelope and the actual public key. Mount is a prefix of Root after verification.
        static int Cost(string host, string path, SnapshotScope? scope, bool confirmed = true) =>
            400 + host.Length + (confirmed ? 2 : 1) * WorkspaceJson.Size(path)
            + (scope is null ? 0 : 16 + WorkspaceJson.Size(scope));
        const int payloadLimit = WorkspaceJson.ReplyLimit - 2 * 1024;
        if (actor.Workspace is not null && (Encoding.UTF8.GetByteCount(preview) > 32768
            || Cost(request.Host, request.Root, scope, confirmed: false) + WorkspaceJson.Size(preview) > payloadLimit))
        {
            return Error(Messages.HelperParameters);
        }
        var active = _registry.List().ToList();
        if (active.Count >= 128 || actor.Workspace is not null && Cost(request.Host, request.Root, scope)
            + active.Where(c => Visible(c, actor)).Sum(c => Cost(c.Host, c.Root, c.Scope)) > payloadLimit)
        {
            return Error(Messages.HelperRegistryFull);
        }
        var key = _config.CreateSshKey(SnapshotSetup.LoginName(id) + "@" + request.Host, "custos2-" + id);
        var connection = new Connection(id, actor.Workspace, request.Host, request.Port, request.Root, key.Id, request.TimeoutSeconds)
        {
            Scope = scope,
        };
        string block = Install(key.PublicKey!);
        _registry.Save(connection);
        return new HelperResult { Ok = true, Connection = connection.Describe(), InstallBlock = block };
    }

    private HelperResult Probe(Connection connection, Actor actor, CancellationToken token)
    {
        if (connection.Source is not null)
        {
            return Error(Messages.SnapshotHostKey);
        }
        _challenges.Remove(connection.Id);
        try
        {
            using var timeout = Deadline(token);
            using var session = Connect(connection, null, timeout.Token);
        }
        catch (SshHostKeyException ex) when (ex.Expected is null && SshKeys.IsFingerprint(ex.Actual))
        {
            _challenges[connection.Id] = new Challenge(actor, ex.Actual, Now.AddMinutes(5));
            return new HelperResult { Ok = true, HostKeySha256 = ex.Actual };
        }
        return Error(Messages.SnapshotHostKey);
    }

    private static CancellationTokenSource Deadline(CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        return timeout;
    }

    private ISshSession Connect(Connection connection, string? pin, CancellationToken token)
    {
        byte[] seed = _config.GetSshKey(connection.Key);
        try
        {
            return _ssh.Connect(new SshTarget(connection.Host, connection.Port, SnapshotSetup.LoginName(connection.Id), seed, pin), token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    private byte[] ReadMetadata(Connection connection, string operation, int maximum, CancellationToken token)
    {
        if (!SshKeys.IsFingerprint(connection.Pin))
        {
            throw new ConfigException(Messages.SnapshotHostKey);
        }
        using var timeout = Deadline(token);
        using var session = Connect(connection, connection.Pin, timeout.Token);
        if (session.HostKeySha256 != connection.Pin)
        {
            throw new ConfigException(Messages.SnapshotHostKey);
        }
        using var command = session.Start(operation, timeout.Token);
        var data = new byte[maximum + 1];
        int length = command.Output.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
        if (length == data.Length)
        {
            throw new InvalidDataException();
        }
        SnapshotFailure.CheckExit(command.WaitForExit());
        timeout.Token.ThrowIfCancellationRequested();
        return data[..length];
    }

    private Connection Verify(Connection connection, CancellationToken token)
    {
        byte[] data = ReadMetadata(connection, SnapshotSetup.InfoCommand, SnapshotSetup.InfoLimitFor(connection.Scope), token);
        var source = SnapshotSetup.ParseInfo(data, connection.Id, connection.Root, connection.Scope);
        if (source.TimeoutSeconds != connection.Timeout || connection.Source is not null && connection.Source != source)
        {
            throw new ConfigException(Messages.SnapshotChanged);
        }
        return connection with { Source = source, Checked = Now };
    }
}
#endif
