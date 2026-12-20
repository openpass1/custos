using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace Custos.Core.Monitor;

/// <summary>Local permission only. Never projected into the task configuration or heartbeat.</summary>
public sealed record WorkspaceGrant(string Nonce, string Url, string Fingerprint, bool Helper, List<WorkspaceAnchor> Roots, bool Revoked = false,
    // Preserve the serialized bytes (and thus the permission revision) of every existing grant.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Database = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkspaceApplicationGrant? Application = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Cloud = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkspaceSftpGrant? Sftp = null)
{
    // Missing edit permission or a lost signing key must not downgrade an enrolled machine to unrestricted A.4.
    public WorkspaceGrant Suspend() => this with
    {
        Roots = [], Helper = false, Database = false, Application = null, Cloud = false, Sftp = null, Revoked = false,
    };

    internal bool Equivalent(WorkspaceGrant other) => Revoked == other.Revoked && Helper == other.Helper && Database == other.Database
        && Fingerprint == other.Fingerprint && MonitorClient.HaveSameServerUrl(Url, other.Url)
        && Roots is not null && other.Roots is not null && Roots.SequenceEqual(other.Roots)
        && (Application is null ? other.Application is null : Application.Equivalent(other.Application))
        && Cloud == other.Cloud && (Sftp is null ? other.Sftp is null : Sftp.Equivalent(other.Sftp));
}

public sealed record WorkspaceAnchor(string Path, string Identity);

/// <summary>Source anchors are read-only and never enter the storage browser. Only local task
/// digests are retained, never copies of credentials or database connection parameters.</summary>
public sealed record WorkspaceApplicationGrant(List<WorkspaceAnchor> Roots, List<WorkspaceTemplate> Templates)
{
    internal bool Equivalent(WorkspaceApplicationGrant? other) => other is { Roots: not null, Templates: not null }
        && Roots is not null && Templates is not null && Roots.SequenceEqual(other.Roots) && Templates.SequenceEqual(other.Templates);
}

public sealed record WorkspaceTemplate(string Id, int Revision, string Digest);

/// <summary>Approved capabilities, bound to this installation, panel identity and local permission revision.</summary>
public sealed record WorkspaceCapabilities(int Version, string Revision, bool Browse, bool Check, bool Helper,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Database = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Application = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Cloud = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Sftp = false)
{
    public bool Allows(string kind) => Version == 1 && kind switch
    {
        CommandKinds.WorkspaceList => Browse,
        CommandKinds.WorkspaceCheck => Check,
        CommandKinds.WorkspaceHelper => Helper,
        CommandKinds.WorkspaceDatabase => Database,
        CommandKinds.WorkspaceApplication => Application,
        CommandKinds.WorkspaceCloud => Cloud,
        CommandKinds.WorkspaceSftp => Sftp,
        _ => false,
    };
}

public sealed record WorkspaceEntry(string Name, string Path);

/// <summary>Use the same UTF-8 bytes for the size check, durable replay and signed request.
/// Escape HTML-sensitive characters, but avoid expanding each Cyrillic letter to six ASCII bytes.</summary>
public static class WorkspaceJson
{
    public const int ReplyLimit = 48 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
    private static readonly MonitorJsonContext Context = new(new JsonSerializerOptions(MonitorJsonContext.Default.Options)
    {
        Encoder = Options.Encoder,
    });

    public static byte[] SerializeResult(CommandResultBody body) => JsonSerializer.SerializeToUtf8Bytes(body, Context.CommandResultBody);

    internal static int Size<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options).Length;
}

/// <summary>Strictly bounded replies. Directory listings and probes never include content or exception messages.</summary>
public sealed class WorkspaceResult
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Revision { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WorkspaceEntry>? Entries { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Truncated { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Volume { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FreeBytes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Helper { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Database { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Application { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Cloud { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Sftp { get; init; }
}
