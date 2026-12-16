#if !CUSTOS_LEGACY
using System.Globalization;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Agent;

public sealed partial class HelperCoordinator
{
    // Do not retain potentially millions of path names while waiting for an operator. The engine
    // itself verifies the exact old and new trees, not a sample or a client-supplied digest.
    private sealed record Held(string Scope, SnapshotReview.Approval Decision, HelperReview Summary,
        Actor? Owner = null, string? Ticket = null, DateTimeOffset Until = default, DateTimeOffset? Approved = null);
    private readonly Lock _reviewLock = new();
    private readonly Dictionary<string, Held> _pending = new(StringComparer.Ordinal);

    internal void Record(string taskId, string scope, SnapshotReview? review, bool success)
    {
        if (review is null && !success)
        {
            return;
        }
        lock (_reviewLock)
        {
            _pending.Remove(taskId);
            if (review is null)
            {
                return;
            }
            var summary = new HelperReview
            {
                PreviousBytes = review.PreviousBytes, CurrentBytes = review.CurrentBytes, Rollback = review.Rollback,
            };
            foreach (var difference in review.Differences)
            {
                if (difference.Before is null)
                {
                    summary.Added++;
                }
                else if (difference.After is null)
                {
                    summary.Removed++;
                }
                else
                {
                    summary.Changed++;
                }
                if (summary.Examples.Count < 12)
                {
                    var prefix = (difference.Before, difference.After) switch
                    {
                        (null, _) => "+ ",
                        (_, null) => "− ",
                        ({ } old, { } next) when old.Kind != next.Kind => $"{old.Kind} → {next.Kind} ",
                        ({ } old, { } next) when old.LinkKey != next.LinkKey => "↗ ",
                        _ => "Δ ",
                    };
                    string path = difference.PathKey;
                    if (path.StartsWith('\0'))
                    {
                        path = "base64 " + path[1..];
                    }
                    var text = new string(path.Take(160).Select(c => char.IsControl(c) || char.IsSurrogate(c)
                        || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                            or UnicodeCategory.ParagraphSeparator ? '�' : c).ToArray());
                    summary.Examples.Add(prefix + text + (path.Length > 160 ? "…" : ""));
                }
            }
            if (_pending.Count >= 128)
            {
                _pending.Remove(_pending.Keys.First());
            }
            _pending[taskId] = new Held(scope, review.Approve(), summary);
        }
    }

    private HelperResult Review(HelperRequest request, Actor actor, string id, string scope)
    {
        lock (_reviewLock)
        {
            if (!_pending.TryGetValue(id, out var item) || item.Scope != scope)
            {
                return Error(Messages.HelperNoReview);
            }
            if (request.Action == "review")
            {
                string ticket = Guid.NewGuid().ToString("N");
                _pending[id] = item with { Ticket = ticket, Owner = actor, Until = Now.AddMinutes(5), Approved = null };
                return new HelperResult { Ok = true, Confirmation = ticket, Review = item.Summary };
            }
            if (request.Action != "approve" || item.Owner != actor || item.Ticket is null
                || item.Ticket != request.Confirmation || item.Until <= Now || item.Approved is not null)
            {
                return Error(Messages.SnapshotReviewChanged);
            }
            _pending[id] = item with { Approved = Now, Ticket = null, Until = Now.AddMinutes(5) };
            return new HelperResult { Ok = true };
        }
    }

    internal SnapshotReview.Approval? TakeApproval(string id, string scope, QueuedRun entry)
    {
        lock (_reviewLock)
        {
            if (!_pending.TryGetValue(id, out var item) || item.Scope != scope || item.Approved is not { } decision
                || decision > entry.QueuedAt || item.Until <= Now || item.Owner is not { } owner
                || entry.HelperOperator != owner.Operator || entry.Trigger != (owner.Workspace is null ? RunTriggers.Manual : RunTriggers.Remote))
            {
                return null;
            }
            _pending.Remove(id);
            return item.Decision;
        }
    }
}
#endif
