using System.Text.Json.Serialization;

namespace Custos.Linux.Analysis;

// Shared by the Linux service and the local window. The window can only ask for
// metadata. In particular it never sends a task, a database probe or a discovery request.
internal sealed record StorageQuery(string[] Paths)
{
    internal const string Method = "linux.analyze";
    internal const int MaxPaths = 16;

    internal static bool ValidPath(string path) => path is { Length: > 0 and <= 4096 } && path[0] == '/' && !path.Any(char.IsControl)
        && !path.Split('/').Any(piece => piece is "." or "..");
}

// Read just the storage section of the existing AnalysisReport. Database discovery
// results (including sockets and process IDs) never enter the view model.
internal sealed record StorageObservation(int SchemaVersion, string Mode, DateTimeOffset ObservedAt, StorageInventory Storage,
    bool SnapshotCreated, bool DatabaseConnectionAttempted);

internal sealed record StorageInventory(string State, string Scope, PathFact[] Paths, VolumeFact[] Volumes);
internal sealed record PathFact(string Path, string State, string? Resolved, uint? MountId, string[] Links);
internal sealed record VolumeFact(uint MountId, string MountPoint, string Root, string FileSystem, string Device, string Identity,
    string? Volume, string Method, string Snapshot, string Reason, long? GroupFreeBytes = null, long? BudgetBytes = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(StorageQuery))]
[JsonSerializable(typeof(StorageObservation))]
internal sealed partial class StorageJson : JsonSerializerContext;
