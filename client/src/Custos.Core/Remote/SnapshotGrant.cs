using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Json;
using Custos.Core.Model;

namespace Custos.Core.Remote;

/// <summary>A decision made on the receiver before the first SSH call. No private key or mutable
/// reference to a task, source, profile, SSH response or destination survives in this object.</summary>
internal sealed class SnapshotGrant
{
    private readonly byte[] _taskHash;
    private readonly string _publicKey;
    private readonly byte[] _pin;

    private SnapshotGrant(TaskDefinition task, byte[] seed, string mount, string root, ReadOnlySpan<byte> policyHash,
        long byteLimit, TimeSpan timeout, string method)
    {
        _taskHash = Fingerprint(task);
        _publicKey = SshKeys.PublicKeyLine(seed, string.Empty);
        _pin = SnapshotWire.BoundHash(task.Sources[0].SnapshotGrantId!, policyHash);
        Mount = mount;
        RelativeRoot = root;
        ByteLimit = byteLimit;
        Timeout = timeout;
        Method = method;

        // A decision applies only to this receiver, task and set of source permissions.
        // Length-prefixed strings cannot collide even if path components contain separators.
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(_taskHash);
        writer.Write(_publicKey);
        writer.Write(_pin);
        writer.Write(mount);
        writer.Write(root);
        writer.Write(byteLimit);
        writer.Write(timeout.Ticks);
        writer.Write(method);
        ReviewScope = Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }

    internal string Mount { get; }
    internal string ReviewScope { get; }
    internal string Method { get; }
    internal string RelativeRoot { get; }
    internal long ByteLimit { get; }
    internal TimeSpan Timeout { get; }
    internal ReadOnlySpan<byte> Pin => _pin;

    // The full approved configuration includes task id, source id, grant id, host, user, port, both
    // credential and host key references, ordered destinations, encryption and retention settings.
    private static byte[] Fingerprint(TaskDefinition task) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(task, ConfigJsonContext.Default.TaskDefinition));

    internal static SnapshotGrant Approve(TaskDefinition task, byte[] seed, string mount, string relativeRoot,
        ReadOnlySpan<byte> policyHash, long byteLimit, TimeSpan timeout, string method = "lvm")
    {
        ArgumentNullException.ThrowIfNull(task);
        if (CustosEdition.IsLegacy || seed is not { Length: SshKeys.SeedLength } || policyHash.Length != 32
            || method is not ("lvm" or "btrfs" or "zfs") || byteLimit <= 0 || timeout < TimeSpan.FromSeconds(1) || timeout > TimeSpan.FromHours(2)
            || string.IsNullOrEmpty(mount) || !mount.StartsWith('/') || mount != "/" && !Canonical(mount[1..])
            || !Canonical(relativeRoot) || mount.Length + relativeRoot.Length >= 4096
            || task.Application is not null || task.BackupType != BackupTypes.Full || task.DbServers.Count != 0
            || task.Sources is not [{ Kind: SourceKinds.Ssh, SnapshotGrantId: { Length: 32 } id, Helper: null, Databases: null } source]
            || !Guid.TryParseExact(id, "N", out var grantId) || grantId == Guid.Empty
            || string.IsNullOrWhiteSpace(source.CredentialId) || string.IsNullOrWhiteSpace(source.Host)
            || source.Port is < 1 or > 65535 || !SshKeys.IsFingerprint(source.HostKeySha256)
            || source.SpeedLimitKbps is not (null or 0) || source.Path.Length != 0
            || task.Events.Pre.Count != 0 || task.Events.Post.Count != 0
            || task.Archive.Format is not (ArchiveFormats.Zip or ArchiveFormats.None)
            || task.Destinations.Count == 0 || task.Destinations.Any(d => PathVariables.HasVariables(d.Path)))
        {
            throw new BackupException(Messages.SnapshotRequired);
        }

        return new SnapshotGrant(task, seed, mount, relativeRoot, policyHash, byteLimit, timeout, method);
    }

    private static bool Canonical(string? value) => value is { Length: > 0 and <= 4096 }
        && !value.Any(char.IsControl) && value.Split('/').All(p => p is not ("" or "." or ".."));

    internal TaskDefinition Verify(TaskDefinition task)
    {
        var copy = task.Clone();
        if (!CryptographicOperations.FixedTimeEquals(Fingerprint(copy), _taskHash))
        {
            throw new BackupException(Messages.SnapshotRequired);
        }
        return copy;
    }

    internal void CheckKey(byte[] seed)
    {
        if (seed is not { Length: SshKeys.SeedLength } || SshKeys.PublicKeyLine(seed, string.Empty) != _publicKey)
        {
            throw new BackupException(Messages.SnapshotRequired);
        }
    }
}
