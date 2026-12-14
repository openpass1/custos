using System.Text.Json.Serialization;

namespace Custos.Linux.Analysis;

// Linux-local IPC only. Never reuse these machine-local paths and socket names as a Monitor payload.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AnalysisRequest(string[] Paths)
{
    internal const string Method = "linux.analyze";
    internal const int MaxPaths = 16;

    internal bool IsValid() => Paths is { Length: <= MaxPaths } && Paths.All(path =>
        path is { Length: > 0 and <= 4096 } && path[0] == '/' && !path.Any(char.IsControl)
        && !path.Split('/').Any(piece => piece is "." or ".."));
}

internal sealed record AnalysisReport(DateTimeOffset ObservedAt, StorageInventory Storage, DatabaseInventory Databases)
{
    public int SchemaVersion { get; init; } = 1;
    public string Mode { get; init; } = "metadata";
    public bool SnapshotCreated { get; init; }
    public bool DatabaseConnectionAttempted { get; init; }
}

internal sealed record StorageInventory(string State, string Scope, PathFact[] Paths, VolumeFact[] Volumes);
internal sealed record PathFact(string Path, string State, string? Resolved, uint? MountId, string[] Links);
internal sealed record VolumeFact(uint MountId, string MountPoint, string Root, string FileSystem, string Device, string Identity,
    string? Volume, string Method, string Snapshot, string Reason, long? GroupFreeBytes = null, long? BudgetBytes = null);
internal sealed record DatabaseInventory(string State, DatabaseCandidate[] Candidates);
internal sealed record DatabaseCandidate(string Engine, int ProcessId, int[] TcpPorts, string[] UnixSockets, string Endpoints)
{
    public string? Role { get; init; }

    // A listener is not proof of database ownership or even of successful authentication.
    public string ApplicationBinding { get; init; } = "unknown";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AnalysisRequest))]
[JsonSerializable(typeof(AnalysisReport))]
internal sealed partial class AnalysisJson : JsonSerializerContext;
