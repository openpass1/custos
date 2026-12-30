namespace Custos.Core.Backup;

/// <summary>Digest of the manifest actually written to one destination, retained independently of the media.</summary>
public sealed record RecoveryReceipt(string TaskId, string RunId, string DestinationId, string SetName,
    string Storage, string ManifestSha256, string? PreviousRunId);

/// <summary>From the full set to the selected point. The caller must obtain this file from a trusted source.</summary>
public sealed record RecoveryBundle(int Schema, List<RecoveryReceipt> Sets);

/// <summary>Use the header and file records read from the same verified bytes throughout recovery.</summary>
public sealed record RecoverySet(StoredSet Set, List<ManifestFile> Files);
