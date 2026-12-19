namespace Custos.Core.Monitor;

/// <summary>Local enrollment only. The digest includes the protected account and the exact saved endpoint.</summary>
public sealed record WorkspaceSftpTarget(string TaskId, string DestinationId, string Digest, string? Pin);

public sealed record WorkspaceSftpGrant(List<WorkspaceSftpTarget> Targets)
{
    public bool Equivalent(WorkspaceSftpGrant? other) =>
        Targets is not null && other?.Targets is not null && Targets.SequenceEqual(other.Targets);
}
