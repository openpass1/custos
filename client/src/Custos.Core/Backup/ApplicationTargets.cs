using Custos.Core.Model;

namespace Custos.Core.Backup;

/// <summary>Local delivery authority. Created from the operator's template before discovery, and
/// independently from the authenticated approval at execution. Never retain a mutable destination,
/// a profile, a task extension or a reference to a caller's list.</summary>
public sealed class ApplicationTargets
{
    private sealed record Entry(string Id, string Path, int Limit);
    private readonly Entry[] _entries;

    private ApplicationTargets(Entry[] entries) => _entries = entries;

    public static ApplicationTargets? FromLocal(IReadOnlyList<TaskDestination>? destinations)
    {
        if (destinations is not { Count: > 0 and <= 32 })
        {
            return null;
        }
        var entries = new Entry[destinations.Count];
        var ids = new HashSet<Guid>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Length; i++)
        {
            var d = destinations[i];
            if (!Plain(d) || !Guid.TryParseExact(d.Id, "D", out var id) || id == Guid.Empty || !ids.Add(id)
                || d.Path is not { Length: > 1 and <= 4096 } || d.Path[0] != '/' || d.Path.Contains("//", StringComparison.Ordinal)
                || d.Path.Any(char.IsControl) || d.Path.Split('/').Any(s => s is "." or "..") || PathVariables.HasVariables(d.Path))
            {
                return null;
            }
            string path = Path.TrimEndingDirectorySeparator(d.Path);
            if (!paths.Add(path))
            {
                return null;
            }
            entries[i] = new(d.Id, path, d.SpeedLimitKbps);
        }
        return new(entries);
    }

    private static bool Plain(TaskDestination? d) => d is
    {
        Kind: DestinationKinds.Local, Host: null, Port: null, UsbLabel: null, Endpoint: null, Bucket: null,
        Region: null, CredentialId: null, ServerFingerprint: null, DisconnectAfter: true, SpeedLimitKbps: >= 0,
        ObjectLockDays: 0, ObjectLockMode: null, WormDays: 0, WormLockHours: 0, PartMb: 0,
        ExtensionData: null or { Count: 0 },
    };

    // Only the pinned fields cross the boundary, even if a future version adds a destination option.
    public List<TaskDestination> Copy() =>
        [.. _entries.Select(e => new TaskDestination { Id = e.Id, Path = e.Path, SpeedLimitKbps = e.Limit })];

    public bool Matches(IReadOnlyList<TaskDestination>? destinations)
    {
        if (destinations is null || destinations.Count != _entries.Length)
        {
            return false;
        }
        for (int i = 0; i < _entries.Length; i++)
        {
            var entry = _entries[i];
            var d = destinations[i];
            if (!Plain(d) || d.Id != entry.Id || d.Path != entry.Path || d.SpeedLimitKbps != entry.Limit)
            {
                return false;
            }
        }
        return true;
    }
}
