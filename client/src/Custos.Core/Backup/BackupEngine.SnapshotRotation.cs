#if !CUSTOS_LEGACY
using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Backup;

public sealed partial class BackupEngine
{
    internal sealed record SnapshotRotationCandidate(string RunId, string TreeSha256);

    // Keep the original selection API for count-based callers. A saved Helper task always uses
    // None. The local operator supplies the count separately without changing the signed task.
    internal IReadOnlyList<SnapshotRotationCandidate> PlanSnapshotRotation(TaskDefinition task, SnapshotGrant grant,
        IReadOnlyCollection<string> selected, IReadOnlyCollection<string> preserved, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (selected.Count is 0 or > MaxRotationSelections || task.Retention.Mode != RetentionModes.Count)
        {
            return [];
        }
        var plan = ReviewRotation(task, grant, Math.Max(2, task.Retention.KeepFull), out _, token);
        var chosen = selected.Except(preserved, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        return plan?.Files.Where(f => f.Eligible && chosen.Contains(f.RunId))
            .Select(f => new SnapshotRotationCandidate(f.RunId, f.Tree)).ToArray() ?? [];
    }

    // Only the service holds this evidence. Comparison uses the whole archive, the file ID, the
    // complete receipt history, and local commit order, never timestamps supplied by the source.
    internal sealed record RotationEvidence(string Path, string Identity, string Digest, string RunId, string Tree, bool Eligible);
    internal sealed record RotationPlan(int Keep, string Scope, TaskBackupState State, string History, RotationEvidence[] Files);

    internal RotationPlan? ReviewRotation(TaskDefinition task, SnapshotGrant grant, int keep, out HelperRotation review,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        task = grant.Verify(task);
        grant.CheckKey(_platform.GetSshKey(task.Sources[0].CredentialId!));
        review = new HelperRotation { KeepFull = keep };
        if (keep is < 2 or > MaxRotationSelections || !SupportsRotation(task, grant))
        {
            review.Reason = Messages.RotationUnsupported;
            return null;
        }
        try
        {
            using var scan = new RotationScan();
            var plan = ScanRotation(task, grant, keep, scan, review, token);
            if (plan is null)
            {
                return null;
            }
            if (!scan.Pinned)
            {
                review.Reason = Messages.RotationPlatform;
            }
            else if (!plan.Files.Any(f => f.Eligible))
            {
                review.Reason = Messages.RotationEmpty;
            }
            else
            {
                review.CanRemove = true;
            }
            return plan;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArchiveException
            or BackupException or System.Text.Json.JsonException or FormatException or ArgumentException or NotSupportedException)
        {
            BlockRotation(review);
            return null;
        }
    }

    private static void BlockRotation(HelperRotation review)
    {
        foreach (var item in review.Items.Where(i => i.Candidate))
        {
            item.Candidate = false;
            item.Reason = Messages.RotationUncertain;
        }
        review.CanRemove = false;
        review.Reason = Messages.RotationUncertain;
    }

    private static bool SupportsRotation(TaskDefinition task, SnapshotGrant grant) =>
        task.Retention.Mode is RetentionModes.None or RetentionModes.Count && grant.DatabaseIds.Length == 0
        && task.Destinations is [{ Kind: DestinationKinds.Local, PartMb: 0, CredentialId: null, ProtectsFiles: false } destination]
        && Path.IsPathFullyQualified(destination.Path) && !IsNetworkPath(destination.Path)
        && !destination.Path.StartsWith(@"\\", StringComparison.Ordinal)
        && task.Archive is { Format: ArchiveFormats.Zip, Encrypt: false, EncryptNames: false, SplitMb: 0, PasswordCredentialId: null };

    private sealed class RotationScan : IDisposable
    {
        internal readonly Dictionary<string, SnapshotRotationFile> Handles = new(StringComparer.Ordinal);
        internal bool Pinned { get; set; }
        internal string? Selected { get; init; }

        public void Dispose()
        {
            foreach (var file in Handles.Values)
            {
                file.Dispose();
            }
        }
    }

    private static string[] RotationPaths(string root) => Directory.EnumerateFileSystemEntries(root)
        .Where(IsRotationEntry)
        .Take(MaxRotationSelections + 1).Order(StringComparer.Ordinal).ToArray();

    // Include incomplete volume chains and a mirror's own manifest in both directory checks.
    // Even a single orphaned part means the folder is not dedicated to standalone ZIP files.
    private static bool IsRotationEntry(string path)
    {
        string name = Path.GetFileName(path);
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return name.EndsWith(".zip", comparison) || name.EndsWith(".7z", comparison)
            || name.Contains(".zip.", comparison) || name.Contains(".7z.", comparison)
            || name.Equals(SetManifest.FileName, comparison) || name.EndsWith(SetCatalog.PartialSuffix, comparison)
            || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || Directory.Exists(path) && File.Exists(Path.Combine(path, SetManifest.FileName));
    }

    private (List<SnapshotReceipt> Receipts, string History) RotationHistory(string id, TaskBackupState state)
    {
        var (recent, older) = SnapshotHistory(id, state);
        return (recent, RunHash(string.Concat(recent.Select(r => r.Key)) + string.Concat(older.Order(StringComparer.Ordinal))));
    }

    private RotationPlan? ScanRotation(TaskDefinition task, SnapshotGrant grant, int keep, RotationScan scan,
        HelperRotation review, CancellationToken token)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(task.Destinations[0].Path));
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
        {
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException();
            }
        }
        scan.Pinned = SnapshotRotationFile.Supported(root);
        if (!scan.Pinned && scan.Selected is not null)
        {
            throw new InvalidDataException();
        }
        var paths = RotationPaths(root);
        if (paths.Length > MaxRotationSelections)
        {
            review.Reason = Messages.RotationLimit;
            return null;
        }
        var state = _store.GetBackupState(task.Id);
        var (history, digest) = RotationHistory(task.Id, state);
        var positions = history.Select((receipt, index) => (receipt.Run, index))
            .ToDictionary(x => x.Run, x => x.index, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<RotationEvidence>();
        bool uncertain = false;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                uncertain = true;
                continue;
            }

            SnapshotRotationFile? file = null;
            if (scan.Pinned)
            {
                file = SnapshotRotationFile.Open(root, path, path == scan.Selected);
                scan.Handles.Add(path, file);
            }
            using var preview = file is null ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            FileStream stream = file?.Stream ?? preview!;
            using var reader = ZipReader.Open(stream, null, leaveOpen: true);
            if (reader.Entries is not [{ Path: RemoteTarName } tar, { Path: SetManifest.FileName } manifest]
                || reader.Entries.Any(e => e.HadLeadingSeparator || e.IsFolder || e.Encrypted || e.Size < 0)
                || manifest.Size > 256 * 1024 * 1024 || tar.Size > grant.ByteLimit)
            {
                throw new InvalidDataException();
            }
            using var data = SetCatalog.ExtractManifest(reader, token) ?? throw new InvalidDataException();
            var header = SetManifest.ReadHeader(data);
            string key = RunHash(header.RunId);
            if (header.TaskId != task.Id || !positions.TryGetValue(key, out int index) || history[index].Scope != grant.ReviewScope)
            {
                // A foreign set, an uncommitted publication or a superseded grant cannot contribute
                // to the count. Never send text from an unverified manifest to the operator.
                review.Items.Add(new HelperRotationItem { Reason = Messages.RotationOther });
                uncertain = true;
                continue;
            }
            if (!seen.Add(key))
            {
                review.Items.Add(new HelperRotationItem { RunId = header.RunId, Reason = Messages.RotationDuplicate });
                uncertain = true;
                continue;
            }

            var receipt = history[index];
            data.Position = 0;
            VerifyRotationSet(task, grant, path, receipt, header, SetManifest.ReadFiles(data), reader, tar, token);
            bool readOnly = (File.GetAttributes(stream.SafeFileHandle) & FileAttributes.ReadOnly) != 0;
            bool eligible = !readOnly && index < history.Count - keep;
            review.Items.Add(new HelperRotationItem
            {
                RunId = header.RunId, StartedAt = header.StartedAt, Bytes = stream.Length, Candidate = eligible,
                Reason = readOnly ? Messages.RotationProtected : index >= history.Count - 2 ? Messages.RotationLatest
                    : eligible ? Messages.RotationEligible : Messages.RotationRetained,
            });
            stream.Position = 0;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, read);
            }
            string hash = Convert.ToHexString(sha.GetHashAndReset());
            files.Add(new RotationEvidence(path, file?.Identity ?? "", hash, header.RunId, receipt.Tree, eligible));
        }
        // Previously removed versions stay in the rollback history. Only the required suffix
        // must still exist, uniquely and intact. Missing older receipts never lower this floor.
        if (uncertain || history.TakeLast(keep).Any(r => !seen.Contains(r.Run))
            || state != _store.GetBackupState(task.Id) || digest != RotationHistory(task.Id, state).History
            || !RotationPaths(root).SequenceEqual(paths, StringComparer.Ordinal))
        {
            BlockRotation(review);
            return null;
        }
        return new RotationPlan(keep, grant.ReviewScope, state, digest, [.. files]);
    }

    private static void VerifyRotationSet(TaskDefinition task, SnapshotGrant grant, string path, SnapshotReceipt receipt,
        SetManifestHeader header, List<ManifestFile> files, ZipReader reader, ArchiveEntry tar, CancellationToken token)
    {
        var source = task.Sources[0];
        if (header.FormatVersion != SetManifestHeader.NativePathsVersion || header.SetName + ".zip" != Path.GetFileName(path)
            || header.BackupType != BackupTypes.Full || header.ParentFullRunId is not null || header.PreviousRunId is not null
            || header.StartedAt == default || header.Status != RunStatuses.Success || header.InPlace
            || header.Application is not null || header.Databases.Count > 0
            || SetCatalog.IsIncomplete(header) || header.Remote is not { } remote || remote.SnapshotMount != grant.Mount
            || remote.SnapshotMethod != grant.Method || remote.SnapshotTarSha256 != receipt.Tar
            || remote.Host != source.Host || remote.Port != source.Port || remote.User != source.User
            || remote.HostKeySha256 != source.HostKeySha256 || remote.ConfigSha256 != SetManifest.ToHex(grant.Pin)
            || !SameSnapshotSelection(remote, grant))
        {
            throw new InvalidDataException();
        }
        ReadSnapshotTree(files, receipt, token);
        var snapshot = SnapshotReplay.ForStored(header, header, files) ?? throw new InvalidDataException();
        var expected = files.Where(f => f.Sha256 is not null).ToDictionary(RemotePath.Key, f => f.Sha256!, StringComparer.Ordinal);
        using var check = new TarCheckStream(expected, snapshot, token);
        var outcome = ExtractOutcome.Damaged;
        reader.Extract([tar.Index], _ => check, (_, value) => outcome = value, token);
        if (outcome != ExtractOutcome.Ok || check.Finish() is not null)
        {
            throw new InvalidDataException();
        }
    }

    // commit runs under the service's queue, configuration and grant guards. No path-based
    // deletion, no fallback on failure, and at most one irreversible action per confirmation.
    internal void RemoveRotation(TaskDefinition task, SnapshotGrant grant, RotationPlan plan, string runId,
        Action<Action> commit, Action checkSession, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        task = grant.Verify(task);
        grant.CheckKey(_platform.GetSshKey(task.Sources[0].CredentialId!));
        var selected = plan.Files.SingleOrDefault(f => f.RunId == runId && f.Eligible);
        if (selected is null || plan.Scope != grant.ReviewScope || !SupportsRotation(task, grant)
            || task.Retention.Mode != RetentionModes.None || plan.Keep is < 2 or > MaxRotationSelections)
        {
            throw new InvalidDataException();
        }
        using var scan = new RotationScan { Selected = selected.Path };
        var current = ScanRotation(task, grant, plan.Keep, scan, new HelperRotation(), token);
        if (current is null || !scan.Pinned || plan.State != current.State || plan.History != current.History
            || !current.Files.SequenceEqual(plan.Files))
        {
            throw new InvalidDataException();
        }
        commit(() =>
        {
            foreach (var file in scan.Handles.Values)
            {
                file.VerifyUnchanged();
            }
            if (plan.State != _store.GetBackupState(task.Id) || plan.History != RotationHistory(task.Id, plan.State).History
                || !RotationPaths(Path.TrimEndingDirectorySeparator(Path.GetFullPath(task.Destinations[0].Path))).SequenceEqual(plan.Files.Select(f => f.Path), StringComparer.Ordinal))
            {
                throw new InvalidDataException();
            }
            checkSession();
            token.ThrowIfCancellationRequested();
            scan.Handles[selected.Path].Remove();
        });
    }
}
#endif
