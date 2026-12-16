#if !CUSTOS_LEGACY
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Ipc;
using Custos.Core.Remote;

namespace Custos.Core.Agent;

/// <summary>Separate machine-local decisions, never included in tasks, an export or a server snapshot.
/// A task UUID, credential id or a copy of the public record alone carries no authority.</summary>
internal sealed class HelperRegistry(string directory, ISecretProtector protector)
{
    internal sealed record Connection(string Id, string? Workspace, string Host, int Port, string Root, string Key,
        int Timeout, string Pin = "", SnapshotSourceInfo? Source = null, DateTimeOffset? Checked = null, bool Revoked = false)
    {
        // The operator's selection exists before the first SSH request. Never derive it from Source.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SnapshotScope? Scope { get; init; }

        internal HelperConnection Describe() => new()
        {
            Id = Id, Host = Host, Port = Port, User = SnapshotSetup.LoginName(Id), Root = Root, CredentialId = Key,
            Scope = Scope is { } scope ? scope with
            {
                Roots = [.. scope.Roots], Excludes = [.. scope.Excludes], Databases = [.. scope.Databases],
            } : null,
            HostKeySha256 = Pin, FileSystem = Source?.FileSystem ?? "", Mount = Source?.Mount ?? "",
            ManagedByPanel = Workspace is not null, Confirmed = !Revoked && Source is not null, CheckedUtc = Checked,
        };
    }

    internal sealed record Permit(string TaskId, int Revision, string ConnectionId, string Scope, string? Volume);
    private readonly string _folder = Path.Combine(directory, "helper-v2");

    internal IEnumerable<Connection> List()
    {
        if (!Directory.Exists(_folder))
        {
            yield break;
        }
        foreach (var file in Directory.EnumerateFiles(_folder, "*.connection"))
        {
            string id = Path.GetFileNameWithoutExtension(file);
            var connection = Read<Connection>(id, "connection");
            if (connection.Id == id && !connection.Revoked)
            {
                yield return connection;
            }
        }
    }

    internal Connection Get(string id)
    {
        var connection = Read<Connection>(id, "connection");
        return connection.Id == id && !connection.Revoked ? connection : throw new ConfigException(Messages.SnapshotRequired);
    }

    internal void Save(Connection connection) => Write(connection.Id, "connection", connection);

    // Keep the previous permission until the task write succeeds. A stale record cannot match
    // either a different task body (including timestamps) or a different key or revision.
    internal void Save(Permit permit) => Write(permit.Scope, "permission", permit);
    internal Permit GetPermit(string scope) => Read<Permit>(scope, "permission");

    private string Location(string id, string kind)
    {
        if (id is not { Length: 32 or 64 } || !id.All(char.IsAsciiHexDigit))
        {
            throw new ConfigException(Messages.NotAllowed);
        }
        return Path.Combine(_folder, id + "." + kind);
    }

    private T Read<T>(string id, string kind) where T : class
    {
        byte[] bytes = protector.Unprotect(File.ReadAllBytes(Location(id, kind)));
        try
        {
            return JsonSerializer.Deserialize<T>(bytes) ?? throw new ConfigException(Messages.SnapshotRequired);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void Write<T>(string id, string kind, T value)
    {
        string target = Location(id, kind);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_folder);
        }
        else
        {
            Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        string temporary = Path.Combine(_folder, Path.GetRandomFileName());
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(protector.Protect(bytes));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temporary);
        }
    }
}
#endif
