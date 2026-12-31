using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Backup;

public sealed partial class BackupEngine
{
    // SSH runs have no local file stamps. Keep an ordered receipt per successful full set in the
    // same transaction as LastRunId. A reserved, non-absolute key never contains a server filename.
    private const string SnapshotPrefix = TaskBackupState.SnapshotNamespace + "v2/";
    private const string OlderPrefix = TaskBackupState.SnapshotNamespace + "seen/";
    private const int HexLength = 64;
    internal const int MaxSnapshotReceipts = 4096;
    internal const int MaxRotationSelections = 128;

    private sealed record SnapshotReceipt(string Run, string Scope, string Tree, string Payload, string Tar)
    {
        internal string Key => SnapshotPrefix + Run + Scope + Tree + Payload + Tar;
    }

    private static string RunHash(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private (List<SnapshotReceipt> Recent, HashSet<string> Older) SnapshotHistory(string taskId, TaskBackupState state)
    {
        var saved = _store.LoadFileState(taskId, baseFull: false);
        var history = new List<SnapshotReceipt>(saved.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var older = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, stamp) in saved.OrderBy(pair => pair.Value.Size))
        {
            if (stamp == default && key.StartsWith(OlderPrefix, StringComparison.Ordinal)
                && key.Length == OlderPrefix.Length + HexLength && key[OlderPrefix.Length..].All(Uri.IsHexDigit))
            {
                older.Add(key[OlderPrefix.Length..]);
                continue;
            }
            if (history.Count >= MaxSnapshotReceipts || stamp.Size != history.Count + 1 || stamp.ModifiedTicks != 0
                || !key.StartsWith(SnapshotPrefix, StringComparison.Ordinal) || key.Length != SnapshotPrefix.Length + 5 * HexLength)
            {
                throw new BackupException(Messages.SnapshotHistory);
            }
            string value = key[SnapshotPrefix.Length..];
            var receipt = new SnapshotReceipt(value[..64], value[64..128], value[128..192], value[192..256], value[256..]);
            if (!ids.Add(receipt.Run) || value.Any(c => !Uri.IsHexDigit(c)))
            {
                throw new BackupException(Messages.SnapshotHistory);
            }
            history.Add(receipt);
        }

        // No silent first run after losing the database or upgrading from an unpinned pilot set.
        if (state.LastRunId is null ? saved.Count != 0 : history.Count == 0 || history[^1].Run != RunHash(state.LastRunId))
        {
            throw new BackupException(Messages.SnapshotHistory);
        }
        return (history, older);
    }

    // Only the commit of a successfully verified set can advance the receiver's history.
    private void RecordSnapshotHistory(RunContext run, List<KeyValuePair<string, FileStamp>> files)
    {
        if (!run.Verified || files.Count != 0 || run.LastState.Count == 0 ||
            _store.GetBackupState(run.Task.Id).LastRunId != run.State.LastRunId)
        {
            throw new BackupException(Messages.SnapshotHistory);
        }
        files.AddRange(run.LastState);
    }

    private void CheckSnapshotChanges(RunContext run)
    {
        var remote = run.Remote!;
        var (history, older) = SnapshotHistory(run.Task.Id, run.State);
        string id = RunHash(run.Request.RunId);
        if (history.Any(h => h.Run == id) || run.ActiveTargets.SelectMany(t => t.Sets).Any(set =>
            history.Count == 0 || string.Equals(run.Request.RunId, set.Header.RunId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BackupException(Messages.SnapshotHistory);
        }

        var current = new Dictionary<string, SnapshotItem>(remote.Stored.Count, StringComparer.Ordinal);
        foreach (var (key, stored) in remote.Stored)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            var member = stored.Member;
            current.Add(key, new SnapshotItem(TypeLetter(member.Type), member.IsFile ? member.Size : 0, stored.Sha256,
                member.Link.Length > 0 ? RemotePath.Key(member.Link) : null, member.Mode, member.Uid, member.Gid, member.User, member.Group));
        }
        var (tree, payload) = FingerprintSnapshot(current, run.Cancellation);
        // Keep the existing file-only rollback signal independent of routine SQLite writes.
        // Bind both sets of bytes to the same approval, even with no ordinary files.
        string? sqlite = null;
        if (remote.Exports?.Sqlite == true)
        {
            sqlite = AddSqliteImages(current, ManifestDatabases(run));
            tree = RunHash(tree + sqlite);
        }
        if (remote.SnapshotTarSha256 is not { Length: HexLength } tarHash)
        {
            throw new BackupException(Messages.SnapshotUnconfirmed);
        }
        var receipt = new SnapshotReceipt(id, run.Request.Snapshot!.ReviewScope, tree, payload, tarHash);
        var approval = run.Request.SnapshotApproval;
        if (remote.PreviousSnapshot is { } previous && history.Count > 0)
        {
            if (previous.Header.SnapshotTarSha256 != history[^1].Tar)
            {
                throw new BackupException(Messages.SnapshotHistory);
            }
            var before = ReadSnapshotTree(previous.Files, history[^1], run.Cancellation, previous.Sqlite);
            bool rollback = payload != history[^1].Payload && (older.Contains(payload) || history.Any(r => r.Payload == payload));
            if (sqlite is not null && older.Contains(sqlite))
            {
                rollback |= before.Any(pair => pair.Value.Kind == 'b' && current.GetValueOrDefault(pair.Key) != pair.Value);
            }
            // Exclude the attempted run's identity and wall clock. Reordering the tar must not
            // change what was approved, but even a one-byte edit anywhere must invalidate it.
            string binding = history[^1].Key + receipt.Scope + tree;
            var review = ReviewSnapshot(before, current, rollback, binding);
            if (approval is null ? review is not null : !approval.Consume(binding) || review is null)
            {
                run.Result.SnapshotReview = review;
                throw new BackupException(approval is null ? Messages.SnapshotReviewRequired : Messages.SnapshotReviewChanged);
            }
        }
        else if (history.Count != 0 || remote.PreviousSnapshot is not null || approval is not null)
        {
            throw new BackupException(Messages.SnapshotHistory);
        }

        // Old sets are ineligible for automatic trimming. Keep one fingerprint per distinct
        // earlier payload so that even a rollback past this window still requires fresh consent.
        if (history.Count == MaxSnapshotReceipts)
        {
            older.Add(history[0].Payload);
            history.RemoveAt(0);
        }
        if (sqlite is not null)
        {
            older.Add(sqlite);
        }
        history.Add(receipt);
        run.LastState = new Dictionary<string, FileStamp>(history.Count + older.Count, StringComparer.Ordinal);
        foreach (string value in older)
        {
            run.LastState.Add(OlderPrefix + value, default);
        }
        for (int i = 0; i < history.Count; i++)
        {
            run.LastState.Add(history[i].Key, new FileStamp(i + 1, 0));
        }
    }

    // A real path key starts with '/' or NUL. The synthetic keys are stable, disjoint
    // and safe to show in a review without revealing database names.
    private static string AddSqliteImages(Dictionary<string, SnapshotItem> entries, List<ManifestDatabase> images)
    {
        if (images.Count is < 1 or > 64)
        {
            throw new BackupException(Messages.SnapshotHistory);
        }
        var digest = new StringBuilder("sqlite-v2/");
        for (int i = 0; i < images.Count; i++)
        {
            if (images[i] is not { Engine: DbEngines.Sqlite, Ok: true, Bytes: > 0, Sha256: { Length: HexLength } hash } db
                || !hash.All(Uri.IsHexDigit) || !entries.TryAdd(FormattableString.Invariant($"SQLite #{i + 1}"),
                    new SnapshotItem('b', db.Bytes.Value, hash, null, "", 0, 0, "", "")))
            {
                throw new BackupException(Messages.SnapshotHistory);
            }
            digest.Append(hash);
        }
        return RunHash(digest.ToString());
    }

    private static Dictionary<string, SnapshotItem> ReadSnapshotTree(List<ManifestFile> files, SnapshotReceipt receipt,
        CancellationToken token, List<ManifestDatabase>? sqlite = null)
    {
        if (files.Count is < 1 or > SnapshotReceiver.Inventory.MaxMembers)
        {
            throw new BackupException(Messages.SnapshotHistory);
        }
        var entries = new Dictionary<string, SnapshotItem>(files.Count, StringComparer.Ordinal);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (!file.InSet || file.Size < 0 || file.Posix is not { Type: "f" or "d" or "l" } posix
                || (posix.Type == "f" ? file.Sha256 is not { Length: HexLength } : file.Sha256 is not null || file.Size != 0)
                || !entries.TryAdd(RemotePath.Key(file), new SnapshotItem(posix.Type[0], file.Size, file.Sha256,
                    posix.Link, posix.Mode, posix.Uid, posix.Gid, posix.User, posix.Group)))
            {
                throw new BackupException(Messages.SnapshotHistory);
            }
        }
        var (tree, payload) = FingerprintSnapshot(entries, token);
        if (sqlite is not null)
        {
            tree = RunHash(tree + AddSqliteImages(entries, sqlite));
        }
        if (tree != receipt.Tree || payload != receipt.Payload)
        {
            throw new BackupException(Messages.SnapshotHistory);
        }
        return entries;
    }

    // Two digests: the precise tree for approval, and contents alone for detecting an older
    // generation replayed with different permissions. The archive's order, mtime and ctime are irrelevant.
    private static (string Tree, string Payload) FingerprintSnapshot(Dictionary<string, SnapshotItem> entries, CancellationToken token)
    {
        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var attributes = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (key, item) in entries.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            // RemotePath.Key uses an impossible NUL prefix followed by base64 for non-UTF8 paths.
            // Prefix every variable-width field to avoid concatenation and separator ambiguities.
            TextField(content, key);
            Number(content, item.Kind);
            Number(content, item.Size);
            TextField(content, item.Content ?? "");
            TextField(content, item.LinkKey ?? "");
            TextField(attributes, item.Mode);
            Number(attributes, item.Uid);
            Number(attributes, item.Gid);
            TextField(attributes, item.User);
            TextField(attributes, item.Group);
        }
        byte[] payload = content.GetHashAndReset();
        attributes.AppendData(payload);
        return (Convert.ToHexString(attributes.GetHashAndReset()), Convert.ToHexString(payload));

        static void Number(IncrementalHash hash, long value)
        {
            Span<byte> bytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            hash.AppendData(bytes);
        }

        static void TextField(IncrementalHash hash, string value)
        {
            int count = Encoding.UTF8.GetByteCount(value);
            Number(hash, count);
            if (count > 0)
            {
                Span<byte> bytes = count <= 256 ? stackalloc byte[count] : new byte[count];
                Encoding.UTF8.GetBytes(value, bytes);
                hash.AppendData(bytes);
            }
        }
    }

    private static SnapshotReview? ReviewSnapshot(Dictionary<string, SnapshotItem> before,
        Dictionary<string, SnapshotItem> current, bool rollback, string binding)
    {
        var changes = new List<SnapshotDifference>();
        int affected = 0, removed = 0, original = 0;
        bool unsafeReplacement = false;
        long previousBytes = 0, currentBytes = 0;
        foreach (var (key, prior) in before)
        {
            previousBytes += prior.Size;
            // Busy databases can all change every run. Only filesystem entries
            // participate in the mass edit threshold, while volume loss includes both.
            original += prior.Kind is 'd' or 'b' ? 0 : 1;
            current.TryGetValue(key, out var item);
            if (item == prior)
            {
                continue;
            }
            changes.Add(new SnapshotDifference(key, prior, item));
            if (prior.Kind is not ('d' or 'b'))
            {
                affected++;
                removed += item is null ? 1 : 0;
            }
            unsafeReplacement |= item is not null && (prior.Kind != item.Kind || prior.LinkKey != item.LinkKey);
        }
        foreach (var (key, item) in current)
        {
            currentBytes += item.Size;
            if (!before.ContainsKey(key))
            {
                // A rename counts as a removal and an addition. New names never dilute the old denominator.
                changes.Add(new SnapshotDifference(key, null, item));
            }
        }

        bool massChange = (affected >= 3 && affected * 4 >= original) || affected >= 1_000;
        bool identitiesLost = original > 0 && removed == original;
        bool volumeLost = previousBytes - currentBytes >= 64L * 1024 * 1024 && currentBytes <= previousBytes / 2;
        if (!massChange && !identitiesLost && !volumeLost && !unsafeReplacement && !rollback)
        {
            return null;
        }
        changes.Sort((a, b) => string.CompareOrdinal(a.PathKey, b.PathKey));
        return new SnapshotReview(binding, changes, rollback, previousBytes, currentBytes);
    }
}
