namespace Custos.Core.Backup;

/// <summary>Local restore instructions. File counts exclude directories and database exports. Conflicts can
/// affect any entry. Manifest verification does not imply the media has been read in full.</summary>
public sealed record RecoveryPlan(SetManifestHeader Header, IReadOnlyList<StoredSet> Chain, string? TargetFolder,
    string? DumpsFolder, RestoreExisting Existing, bool ManifestVerified, long FilesSelected, long FilesSkipped,
    long Conflicts, bool SourceIncomplete, IReadOnlyList<RecoveryExample> Examples, IReadOnlyList<RecoveryDump> Dumps,
    IReadOnlyList<string> Problems);

/// <summary>One ordinary file, its logical name in the holding set and its intended destination.</summary>
public sealed record RecoveryExample(string SetName, string Source, string Destination, bool Skipped);

/// <summary>A null name denotes server roles. A missing source or destination means no export can be published.
/// A null Complete means the manifest was written before the export completed. Only restore can check its ending.</summary>
public sealed record RecoveryDump(string Engine, string? Name, string? Source, string? Destination, bool Skipped,
    bool? Complete = true);
