namespace Custos.Core.Ipc;

/// <summary>Only local administrators may retrieve evidence from the original service's run history.</summary>
public sealed record RecoveryExportRequest(string TaskId, string RunId, string DestinationId);

public sealed record RecoveryExportResult(byte[] Receipt);

/// <summary>Receipt is optional for instructions. Checked recovery always requires an independent receipt.</summary>
public sealed record RecoveryRequest(RestoreStartRequest Restore, byte[]? Receipt);

public sealed record RecoveryPreviewResult(string Text);
