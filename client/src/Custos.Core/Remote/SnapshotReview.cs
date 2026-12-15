namespace Custos.Core.Remote;

/// <summary>Keys use RemotePath.Key, preserving byte-distinct Linux names and link targets.
/// Content comes from the receiver's SHA-256, never from timestamps or a hash supplied by the peer.</summary>
internal sealed record SnapshotItem(char Kind, long Size, string? Content, string? LinkKey, string Mode,
    long Uid, long Gid, string User, string Group);

internal sealed record SnapshotDifference(string PathKey, SnapshotItem? Before, SnapshotItem? After);

/// <summary>One rejected transfer. A later run must reproduce the very same old and new trees
/// under the same authority. The opaque approval is neither a task option nor a retention grant.</summary>
internal sealed class SnapshotReview
{
    private readonly string _binding;
    private int _issued;

    internal SnapshotReview(string binding, List<SnapshotDifference> differences, bool rollback, long previousBytes, long currentBytes)
    {
        _binding = binding;
        Differences = differences.AsReadOnly();
        Rollback = rollback;
        PreviousBytes = previousBytes;
        CurrentBytes = currentBytes;
    }

    internal IReadOnlyList<SnapshotDifference> Differences { get; }
    internal bool Rollback { get; }
    internal long PreviousBytes { get; }
    internal long CurrentBytes { get; }

    internal Approval Approve() => new(this);

    internal sealed class Approval
    {
        private string? _binding;

        internal Approval(SnapshotReview review)
        {
            if (Interlocked.Exchange(ref review._issued, 1) != 0)
            {
                throw new InvalidOperationException(Messages.SnapshotReviewChanged);
            }
            _binding = review._binding;
        }

        // Even a mismatched retry spends the decision. No lease based on a server or caller clock.
        internal bool Consume(string binding) => Interlocked.Exchange(ref _binding, null) == binding;
    }
}
