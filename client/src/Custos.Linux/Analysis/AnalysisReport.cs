using System.Text.Json.Serialization;

namespace Custos.Linux.Analysis;

// Linux-local IPC only. Never reuse these machine-local paths and socket names as a Monitor payload.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AnalysisRequest(string[] Paths)
{
    internal const string Method = "linux.analyze";
    internal const int MaxPaths = 16;

    // Active inspection takes only a saved reference. Never trust a client-supplied host, executable or login.
    public string? TaskId { get; init; }
    public int? Revision { get; init; }
    public bool CheckDatabases { get; init; }
    public string? SqliteFile { get; init; }

    internal bool IsValid() => Paths is { Length: <= MaxPaths } && Paths.All(ValidPath)
        && (TaskId is null ? Revision is null && !CheckDatabases
            : Guid.TryParseExact(TaskId, "D", out _) && Revision >= 0 && SqliteFile is null)
        && (SqliteFile is null || Paths.Length < MaxPaths && ValidPath(SqliteFile));

    private static bool ValidPath(string path) => path is { Length: > 0 and <= 4096 } && path[0] == '/' && !path.Any(char.IsControl)
        && !path.Split('/').Any(piece => piece is "." or "..");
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
internal sealed record DatabaseInventory(string State, DatabaseCandidate[] Candidates)
{
    // Do not infer a link between an observed PID and a selected source from a port number.
    public int? TaskRevision { get; init; }
    public DatabaseSource[]? Sources { get; init; }
}

internal sealed record DatabaseCandidate(string Engine, int ProcessId, int[] TcpPorts, string[] UnixSockets, string Endpoints)
{
    public string? Role { get; init; }
    public string NetworkScope { get; init; } = "unknown";
    public string MountScope { get; init; } = "unknown";
    public string? ContainerRuntime { get; init; }
    public DatabaseReadiness? Readiness { get; init; }

    // A listener is not proof of database ownership or even of successful authentication.
    public string ApplicationBinding { get; init; } = "unknown";
}

internal sealed record DatabaseSource(int Number, string Engine, DatabaseReadiness Readiness);

internal sealed record DatabaseTools(string State, string Required, string? Directory);

internal sealed record DatabaseReadiness(DatabaseTools Tools)
{
    public string Configuration { get; init; } = "not_checked";
    public string Connection { get; init; } = "not_checked";
    public string Selection { get; init; } = "not_checked";
    public string? ServerVersion { get; init; }
    public int? SelectedCount { get; init; }
    public string Staging { get; init; } = "not_required";
    public long? FreeBytes { get; init; }
    public string ExportPermission { get; init; } = "not_checked";
    public string Restore { get; init; } = "not_checked";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AnalysisRequest))]
[JsonSerializable(typeof(AnalysisReport))]
internal sealed partial class AnalysisJson : JsonSerializerContext;
