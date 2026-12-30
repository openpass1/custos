using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Archives;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Core.Text;

namespace Custos.Core.Backup;

/// <summary>What to do with a file that already exists where a restored file goes (section 6.11).</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<RestoreExisting>))]
public enum RestoreExisting
{
    /// <summary>Leave it alone.</summary>
    Skip,

    /// <summary>Replace it.</summary>
    Overwrite,

    /// <summary>Replace it only if it is older than the copy.</summary>
    OverwriteOlder,
}

/// <summary>One restore to perform.</summary>
public sealed class RestoreRequest
{
    /// <summary>The sets found in the destination; the chain of <see cref="Set"/> is taken from them.</summary>
    public required IReadOnlyList<StoredSet> Sets { get; init; }

    /// <summary>The set whose date to restore.</summary>
    public required StoredSet Set { get; init; }

    /// <summary>Verify this local Linux application set and both SQL dumps before writing to an empty target.</summary>
    public string? ManifestSha256 { get; init; }

    /// <summary>A separately retained receipt for an ordinary, complete restore chain.</summary>
    public RecoveryBundle? Receipt { get; init; }

    /// <summary>Where to put the files: null = where they came from; a folder = below it using the original relative names.</summary>
    public string? TargetFolder { get; init; }

    public RestoreExisting Existing { get; init; } = RestoreExisting.Skip;

    /// <summary>Require the source paths in the manifest to be relative and normalize them before reading.</summary>
    public bool ConfinedSource { get; init; }

    /// <summary>Where the folder «db» with the database dumps and their README.txt goes (section 6.2); null =
    /// <see cref="TargetFolder"/>. With both null the dumps are not restored.</summary>
    public string? DumpsFolder { get; init; }

    /// <summary>Reads the sets: the destination they lie in (a folder, a share with its logon, a server) and the
    /// password of the archives.</summary>
    public required ArchiveAccess Access { get; init; }

    /// <summary>The logon to write the restored files with.</summary>
    public INetworkSession WriteSession { get; init; } = ProcessSession.Instance;
}

/// <summary>What a restore did.</summary>
public sealed class RestoreResult
{
    /// <summary>One of <see cref="Model.RunStatuses"/>.</summary>
    public string Status { get; set; } = Model.RunStatuses.Success;

    public long FilesRestored { get; set; }

    public long FilesSkipped { get; set; }

    public long FilesFailed { get; set; }

    /// <summary>The backup reports missing data or recovery found a missing or damaged file version or dump.</summary>
    public bool SourceIncomplete { get; set; }

    /// <summary>Problems encountered during restore, including missing or incomplete source data.</summary>
    public long Warnings { get; set; }

    public long Bytes { get; set; }

    /// <summary>The first error, in words.</summary>
    public string? ErrorMessage { get; set; }
}

/// <summary>A restore in progress.</summary>
public sealed class RestoreProgress
{
    public long FilesDone { get; set; }

    public long FilesTotal { get; set; }

    public long BytesDone { get; set; }

    public long BytesTotal { get; set; }

    public string? CurrentFile { get; set; }

    public double Percent => BytesTotal > 0 ? Math.Min(100, BytesDone * 100.0 / BytesTotal)
        : FilesTotal > 0 ? Math.Min(100, FilesDone * 100.0 / FilesTotal) : 0;

    public RestoreProgress Copy() => (RestoreProgress)MemberwiseClone();
}

/// <summary>
/// Restores the state of a date (section 6.11): the files the chosen set lists, each from the newest set of its chain
/// that holds it (the full set, then the incremental or differential sets). Files deleted before that date are not
/// restored. Every file is checked against the SHA-256 of its manifest while it is written, and appears under its
/// name only when complete.
/// </summary>
public sealed partial class RestoreEngine(IRunLog log, Action<RestoreProgress>? onProgress = null)
{
    private const int BufferSize = 1024 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private readonly IRunLog _log = log ?? throw new ArgumentNullException(nameof(log));
    private RestoreProgress _progress = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<Planned, (string Path, bool Complete)> _publishedDumps = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _reservedDumps = new(StringComparer.OrdinalIgnoreCase);
    private TimeSpan _lastProgress = TimeSpan.MinValue;

    /// <summary>Runs the restore. Problems with single files end up in the result; a set that cannot be read at all
    /// throws.</summary>
    /// <exception cref="InvalidDataException">A set of the chain is missing or has no readable manifest.</exception>
    /// <exception cref="ArchiveException">An archive cannot be opened (for example the password does not fit).</exception>
    public RestoreResult Run(RestoreRequest request, CancellationToken cancellationToken)
    {
        var layout = PrepareRestore(request, preview: false, cancellationToken);
        request = layout.Request;
        var result = layout.Result;
        if (IsRemote(request.Set.Header))
        {
            return RunRemote(request, layout.Chain, result, cancellationToken);
        }

        if (request.Receipt is not null)
        {
            RequireRecoveryTarget(request);
        }
        return WriteRestore(layout, cancellationToken);
    }

    private sealed record RestoreLayout(RestoreRequest Request, List<StoredSet> Chain, RestoreResult Result)
    {
        public Dictionary<StoredSet, List<Planned>> Work { get; } = [];
        public List<(string Root, string Path)> Directories { get; } = [];
        public List<Planned> Dumps { get; set; } = [];
        public long FilesSelected { get; set; }
        public bool LegacyChain { get; set; }
        public bool OriginalNetworkPath { get; set; }
    }

    private RestoreLayout PrepareRestore(RestoreRequest request, bool preview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if ((preview || request.Receipt is not null) && request.ManifestSha256 is not null)
        {
            throw new InvalidDataException(Messages.RecoveryUnverified);
        }
        if (request.Existing is not (RestoreExisting.Skip or RestoreExisting.Overwrite or RestoreExisting.OverwriteOlder))
        {
            throw new InvalidDataException(Messages.RestoreInvalidPolicy);
        }
        _progress = new RestoreProgress();
        _lastProgress = TimeSpan.MinValue;
        _publishedDumps.Clear();
        _reservedDumps.Clear();
        foreach (string? root in new[] { request.TargetFolder, request.DumpsFolder })
        {
            if (NeedsMountedPath(root))
            {
                throw new InvalidDataException(Messages.Format(Messages.RestoreNeedsMountedPath, root));
            }
        }

        List<ManifestFile>? verifiedFiles = null;
        if (request.ManifestSha256 is { } digest)
        {
            if (request.Access.Store is not LocalStore || request.Access.Password is not null
                || request.DumpsFolder is not null || request.Existing != RestoreExisting.Skip || request.TargetFolder is not { } target)
            {
                throw new InvalidDataException(Messages.RestoreReceiptTarget);
            }

            RequireEmptyTarget(target);
            var verified = ApplicationSetCheck.ReadForRestore(request.Set, digest, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            RequireEmptyTarget(target);
            var full = request.Set with { Header = verified.Header };
            verifiedFiles = verified.Files;
            request = new RestoreRequest
            {
                Set = full,
                Sets = [full],
                ManifestSha256 = digest,
                TargetFolder = target,
                ConfinedSource = true,
                Access = request.Access,
                WriteSession = request.WriteSession,
            };
        }

        var result = new RestoreResult();
        if (!ReferenceEquals(request.Access.Store, Destinations.LocalStore.Default))
        {
            // Stopping the restore also stops a download that is under way.
            request.Access.Store.Cancellation = cancellationToken;
        }

        var chain = SetCatalog.RestoreChain(request.Sets, request.Set);
        List<RecoverySet>? verifiedSets = null;
        if (request.Receipt is { } receipt)
        {
            RequireRecoveryTarget(request);
            RequireUniqueRuns(request, chain);
            verifiedSets = RecoveryCheck.Read(chain, request.Access, receipt, cancellationToken);
            chain = verifiedSets.ConvertAll(item => item.Set);
            request = new RestoreRequest
            {
                Set = chain[^1],
                Sets = chain,
                Receipt = receipt,
                TargetFolder = request.TargetFolder,
                ConfinedSource = true,
                Access = request.Access,
                WriteSession = request.WriteSession,
            };
        }
        if ((preview || request.Receipt is not null) && chain.Exists(set => set.Header.Application is not null
            || set.Header.SourceKind is not null || set.Header.Remote is not null))
        {
            throw new InvalidDataException(Messages.RecoveryUnverified);
        }
        var layout = new RestoreLayout(request, chain, result);
        if (IsRemote(request.Set.Header) && request.Set.Header.BackupType == Model.BackupTypes.Incremental
            && request.Set.Header.PreviousRunId is null)
        {
            result.Warnings++;
            _log.Write(RunLogLevel.Warning, Messages.RestoreLegacyChain);
        }
        if (!preview)
        {
            _log.Write(RunLogLevel.Info, Messages.Format(Messages.RestoreStarted, request.Set.Header.SetName,
                request.TargetFolder ?? Messages.RestoreToOriginal, string.Join(", ", chain.Select(s => s.Header.SetName))));
        }
        if (IsRemote(request.Set.Header))
        {
            return layout;
        }

        var header = request.Set.Header;
        var work = layout.Work;
        bool mapped = header.IsMappedPaths;
        bool confined = request.Receipt is not null;
        var destinations = mapped || confined ? new RestorePaths(request.WriteSession, cancellationToken) : null;
        var entries = ResolveFiles(request, chain, verifiedFiles, cancellationToken, verifiedSets);
        if (!header.InPlace && header.BackupType == Model.BackupTypes.Incremental && header.PreviousRunId is null
            && entries.Values.Any(item => item.Unconfirmed))
        {
            result.Warnings++;
            layout.LegacyChain = true;
            if (!preview)
            {
                _log.Write(RunLogLevel.Warning, Messages.RestoreLegacyChain);
            }
        }
        foreach (var (path, file, holder, earlier, mismatch, _) in entries.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A blocked destination must not hide a missing version already identified in the chain.
            result.SourceIncomplete |= holder is null || earlier;
            if (!file.IsDirectory)
            {
                layout.FilesSelected++;
            }
            string? root = null;
            bool unsafeSource = request.ConfinedSource &&
                !(header.HasUnixPaths ? SetManifest.IsSafeMappedPath(path, unix: true) : SafeSourcePath(path));
            string? destination = unsafeSource ? null
                : Destination(header, path, request.TargetFolder, out root);
            if (preview && request.TargetFolder is null && root is not null && NetworkName(root))
            {
                // A manifest alone cannot authorize an automatic logon to the original share.
                layout.OriginalNetworkPath = true;
                result.FilesFailed++;
                continue;
            }
            if (destination is null)
            {
                bool incompatible = request.TargetFolder is not null && header.HasUnixPaths && OperatingSystem.IsWindows();
                string message = NeedsMountedPath(root) ? Messages.Format(Messages.RestoreNeedsMountedPath, root)
                    : incompatible ? Messages.Format(Messages.RestorePathLimit, path, Messages.Format(Messages.PathNameInvalidOnTarget, path))
                    : Messages.Format(Messages.RestoreNoPlace, path);
                Failed(result, message, preview);
                continue;
            }

            if (destinations is not null && root is not null &&
                destinations.Add(root, destination, file.IsDirectory) is { } problem)
            {
                Failed(result, Messages.Format(Messages.RestorePathLimit, destination, problem), preview);
                continue;
            }

            if (holder is null)
            {
                Failed(result, Messages.Format(mismatch ? Messages.RestoreWrongVersion : Messages.RestoreNotInChain, path), preview);
                continue;
            }

            if (earlier)
            {
                IncompleteSource(result, Messages.Format(Messages.RestoreEarlierVersion, path), preview);
            }

            if (file.IsDirectory)
            {
                layout.Directories.Add((root!, destination));
                continue;
            }

            if (!work.TryGetValue(holder, out var list))
            {
                work[holder] = list = [];
            }

            list.Add(new Planned(file, destination) { CheckedRoot = mapped || confined ? root : null, Earlier = earlier });
        }

        var dumps = layout.Dumps = PlanDumps(request, result, preview);
        if (dumps.Count > 0)
        {
            // The folder selected for dumps can also contain an operator's own restored documents.
            string dumpRoot = Path.GetFullPath(Path.Combine(request.DumpsFolder ?? request.TargetFolder!, DbTools.SetFolder))
                + Path.DirectorySeparatorChar;
            foreach (var item in work.Values.SelectMany(list => list))
            {
                string path = Path.GetFullPath(item.Destination);
                if (!path.StartsWith(dumpRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!_reservedDumps.Add(path) && dumps.Any(dump =>
                    string.Equals(path, Path.GetFullPath(dump.Destination), StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidDataException(Messages.Format(Messages.RestorePathConflict, path));
                }
            }
            foreach (var dump in dumps)
            {
                if (destinations?.Add(request.DumpsFolder ?? request.TargetFolder!, dump.Destination, directory: false) is { } problem)
                {
                    throw new InvalidDataException(Messages.Format(Messages.RestorePathLimit, dump.Destination, problem));
                }
            }

            if (confined)
            {
                var readme = Path.Combine(request.TargetFolder!, DbTools.SetFolder, "README.txt");
                if (destinations!.Add(request.TargetFolder!, readme, directory: false) is not null)
                {
                    throw new InvalidDataException(Messages.RecoveryTarget);
                }
            }
            work[request.Set] = [.. work.GetValueOrDefault(request.Set) ?? [], .. dumps];
        }

        if (confined && (result.FilesFailed != 0 || result.Warnings != 0 || result.SourceIncomplete))
        {
            throw new InvalidDataException(Messages.RecoveryUnverified);
        }
        return layout;
    }

    private RestoreResult WriteRestore(RestoreLayout layout, CancellationToken cancellationToken)
    {
        var request = layout.Request;
        var result = layout.Result;
        var work = layout.Work;
        var dumps = layout.Dumps;
        foreach (var (root, directory) in layout.Directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                request.WriteSession.Run(() =>
                {
                    CheckRecoveryPath(request, directory);
                    SetManifest.CheckLocalPath(root, directory);
                    Directory.CreateDirectory(directory);
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Failed(result, RestoreWriteError(directory, ex, mapped: true));
            }
        }

        _progress.FilesTotal = work.Values.Sum(l => l.Count);
        _progress.BytesTotal = work.Values.Sum(l => l.Sum(p => p.File.Size));
        Report(force: true);
        foreach (var (set, list) in work)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var todo = list.Where(p => Wanted(request, p, result)).ToList();
            if (set.Storage == SetStorage.Archive)
            {
                RestoreFromArchive(request, set, todo, result, cancellationToken);
            }
            else
            {
                foreach (var planned in todo)
                {
                    RestoreFromFolder(request, set, planned, result, cancellationToken);
                }
            }
        }

        _progress.CurrentFile = null;
        Report(force: true);
        if (dumps.Count > 0 && (request.Receipt is null || result.FilesFailed == 0
            && result.FilesSkipped == 0 && result.FilesRestored == _progress.FilesTotal))
        {
            FinishDumps(request, dumps, result);
        }

        if (request.ManifestSha256 is not null && result.FilesSkipped > 0)
        {
            Failed(result, Messages.RestoreReceiptTarget);
        }
        if (request.Receipt is not null && (result.FilesSkipped != 0 || result.FilesRestored != _progress.FilesTotal
            || result.SourceIncomplete || result.Warnings != 0))
        {
            result.SourceIncomplete = true;
            if (result.FilesFailed == 0)
            {
                Failed(result, Messages.RecoveryUnverified);
            }
        }
        return FinishRestore(request.Set.Header, result);
    }

    private RestoreResult FinishRestore(SetManifestHeader header, RestoreResult result)
    {
        // If a server could not even list its databases, an error header can be the only evidence
        // of a failed export. Keep the recovered files and avoid counting a reported dump twice.
        if (!result.SourceIncomplete && SetCatalog.IsIncomplete(header))
        {
            IncompleteSource(result, Messages.RestoreSetIncomplete);
        }
        result.Status = result.FilesFailed > 0 ? RunStatuses.Error : result.Warnings > 0 ? RunStatuses.Warning : RunStatuses.Success;
        if (result.FilesSkipped > 0)
        {
            _log.Write(RunLogLevel.Info, Messages.RestoreSkippedCheck);
        }
        _log.Write(result.FilesFailed > 0 ? RunLogLevel.Error : RunLogLevel.Info, Messages.Format(Messages.RestoreFinished,
            result.FilesRestored, Sizes.Format(result.Bytes), result.FilesSkipped, result.FilesFailed));
        return result;
    }

    private static void RequireEmptyTarget(string target)
    {
        try
        {
            ApplicationFiles.RequireDirectory(target);
            if (!Directory.EnumerateFileSystemEntries(target).Any())
            {
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(Messages.RestoreReceiptTarget, ex);
        }
        throw new InvalidDataException(Messages.RestoreReceiptTarget);
    }

    private readonly record struct RestoreEntry(string Path, ManifestFile File, StoredSet? Holder, bool Earlier = false, bool Mismatch = false, bool Unconfirmed = false);

    // Older writers could list an inherited alias without a corresponding payload in
    // the chain. Resolve it by the same rules as restore, excluding older fallbacks.
    internal static HashSet<string> InheritableNames(List<StoredSet> chain, ArchiveAccess access, CancellationToken cancellationToken)
    {
        var request = new RestoreRequest { Set = chain[^1], Sets = chain, Access = access };
        var entries = ResolveFiles(request, chain, null, cancellationToken);
        return entries.Values.Where(e => !e.File.IsDirectory && e.Holder is not null && !e.Earlier)
            .Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
    }

    // Every incremental manifest lists the whole source. Keep just the selected date and one earlier manifest
    // at a time: an x86 client can otherwise exhaust its address space reading a long chain of small increments.
    private static Dictionary<string, RestoreEntry> ResolveFiles(RestoreRequest request, List<StoredSet> chain,
        List<ManifestFile>? verifiedFiles, CancellationToken cancellationToken, List<RecoverySet>? verifiedSets = null)
    {
        var header = request.Set.Header;
        var comparer = header.HasUnixPaths ? StringComparer.Ordinal
            : header.IsMappedPaths ? StringComparer.OrdinalIgnoreCase : PathNames.Comparer;
        var selected = new Dictionary<string, RestoreEntry>(comparer);
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var set = chain[i];
            var files = verifiedSets?[i].Files ?? verifiedFiles ?? SetCatalog.ReadManifest(set, request.Access).Files;
            HashSet<string>? seen = null;
            if (i == chain.Count - 1)
            {
                selected.EnsureCapacity(files.Count);
            }
            else
            {
                seen = new HashSet<string>(files.Count, comparer);
            }
            HashSet<string>? archiveMembers = null;
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = EntryKey(set.Header, file.Path);
                bool unique = seen is null ? selected.TryAdd(key, new(file.Path, file, null)) : seen.Add(key);
                if (!unique)
                {
                    throw new InvalidDataException(Messages.Format(Messages.RestorePathConflict, file.Path));
                }

                if (!file.InSet || !selected.TryGetValue(key, out var item) || item.Holder is not null || item.File.IsDirectory != file.IsDirectory)
                {
                    continue;
                }

                // A 7z manifest may be written before the files. If a promised file was never packed, keep
                // looking in the older sets. The stored spelling and hash always come from the set that holds it.
                if (set.Storage == SetStorage.Archive && file.Sha256 is null)
                {
                    if (archiveMembers is null)
                    {
                        using var reader = request.Access.Open(set);
                        archiveMembers = reader.Entries.Where(e => !e.IsFolder).Select(e => EntryKey(set.Header, e.Path)).ToHashSet(comparer);
                    }
                    if (!archiveMembers.Contains(key))
                    {
                        if (i == chain.Count - 1)
                        {
                            // A source vanished after the selected archive had already emitted its manifest.
                            selected[key] = item with { Earlier = true };
                        }
                        continue;
                    }
                }

                // The holder's checksum alone says nothing about whether it is the requested version.
                // This is particularly important for old manifests without a predecessor id.
                if (!item.Earlier && !file.IsDirectory && (item.File.ModifiedUtc != file.ModifiedUtc ||
                    item.File.Size != file.Size || item.File.Sha256 is not null && file.Sha256 is not null &&
                    !string.Equals(item.File.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)))
                {
                    selected[key] = item with { Mismatch = true };
                    continue;
                }

                bool inherited = i != chain.Count - 1 && !file.IsDirectory && !item.Earlier;
                var verified = inherited && item.File.Sha256 is not null ? file with { Sha256 = item.File.Sha256 } : file;
                selected[key] = new(item.Path, verified, set, item.Earlier, Unconfirmed: inherited && item.File.Sha256 is null);
            }
        }

        return selected;
    }

    /// <summary>
    /// Where a file of the set goes: below <paramref name="targetFolder"/> as it lies in the set, or back to its source
    /// (the source whose folder in the set the path starts with). Null if no source fits or the path is not safe.
    /// </summary>
    public static string? Destination(SetManifestHeader header, string storedPath, string? targetFolder) =>
        Destination(header, storedPath, targetFolder, out _);

    private static string? Destination(SetManifestHeader header, string storedPath, string? targetFolder, out string? root)
    {
        root = targetFolder;
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(storedPath);
        bool unix = header.HasUnixPaths;
        if (unix && !SetManifest.IsSafeMappedPath(storedPath, unix: true))
        {
            return null;
        }

        string path = EntryKey(header, storedPath);
        if (!unix && !ArchivePaths.IsSafeRelative(path))
        {
            return null;
        }

        // A backslash in a Unix component is data. Interpreting it on Windows could redirect the restore.
        if (unix && OperatingSystem.IsWindows() && !path.Split('/').All(FilePathLimits.IsWindowsCompatibleName))
        {
            return null;
        }

        if (targetFolder is not null)
        {
            return Path.Combine(targetFolder, path.Replace('/', Path.DirectorySeparatorChar));
        }

        var comparison = unix ? StringComparison.Ordinal
            : header.IsMappedPaths ? StringComparison.OrdinalIgnoreCase : PathNames.Comparison;
        foreach (var source in header.Sources.OrderByDescending(s => s.Target.Length))
        {
            string target = EntryKey(header, source.Target);
            if (target.Length > 0 && !string.Equals(path, target, comparison) && !path.StartsWith(target + "/", comparison))
            {
                continue;
            }

            root = source.Path;
            if (NeedsMountedPath(root) || header.IsMappedPaths && !Path.IsPathFullyQualified(root))
            {
                // A Unix process cannot reinterpret a UNC source as a path on its own system disk.
                return null;
            }

            if (target.Length == 0)
            {
                return Path.Combine(source.Path, path.Replace('/', Path.DirectorySeparatorChar));
            }

            if (string.Equals(path, target, comparison))
            {
                root = Path.GetDirectoryName(source.Path) ?? source.Path;
                return source.Path;
            }

            return Path.Combine(source.Path, path[(target.Length + 1)..].Replace('/', Path.DirectorySeparatorChar));
        }

        return null;
    }

    private static bool NeedsMountedPath(string? path) =>
        !OperatingSystem.IsWindows() && path is not null && BackupEngine.IsNetworkPath(path);

    private static bool KeepExisting(RestoreExisting mode, string path, DateTime sourceTime) =>
        mode == RestoreExisting.Skip || mode == RestoreExisting.OverwriteOlder
            && ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || File.GetLastWriteTimeUtc(path) >= sourceTime);

    // Recheck the final name just before the move. Planning can precede a long download
    // and an incomplete dump can have a different destination from the planned one.
    private static bool PublishTemporary(RestoreExisting mode, string temporary, string destination, DateTime sourceTime)
    {
        bool exists = File.Exists(destination);
        if (exists && KeepExisting(mode, destination, sourceTime))
        {
            return false;
        }
        File.SetLastWriteTimeUtc(temporary, DateTime.SpecifyKind(sourceTime, DateTimeKind.Utc));
        if (exists && OperatingSystem.IsWindows() && (File.GetAttributes(destination) & FileAttributes.ReparsePoint) == 0)
        {
            File.SetAttributes(destination, FileAttributes.Normal);
        }
        File.Move(temporary, destination, overwrite: exists && mode != RestoreExisting.Skip);
        return true;
    }

    private static bool ShouldSkip(RestoreRequest request, Planned planned) =>
        File.Exists(planned.Destination)
        && KeepExisting(planned.Earlier ? RestoreExisting.Skip : request.Existing, planned.Destination, planned.File.ModifiedUtc);

    private bool Wanted(RestoreRequest request, Planned planned, RestoreResult result)
    {
        bool skip;
        try
        {
            skip = request.WriteSession.Run(() => ShouldSkip(request, planned));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A transient metadata failure never authorizes replacement. Recheck at publication.
            return true;
        }

        if (!skip)
        {
            return true;
        }

        result.FilesSkipped++;
        _progress.FilesDone++;
        _progress.BytesDone += planned.File.Size;
        _log.Write(RunLogLevel.Detail, Messages.Format(Messages.RestoreSkipped, planned.Destination));
        return false;
    }

    private void RestoreFromFolder(RestoreRequest request, StoredSet set, Planned planned, RestoreResult result, CancellationToken cancellationToken)
    {
        _progress.CurrentFile = planned.Destination;
        Report(force: false);
        Output? output = null;
        bool readingBackup = true;
        try
        {
            var store = request.Access.Store;
            string path = planned.File.PhysicalPath ?? planned.File.Path;
            if (!set.Header.HasUnixPaths && (planned.File.PhysicalPath is not null || request.ConfinedSource))
            {
                if (!SafeSourcePath(path))
                {
                    Failed(result, Messages.Format(Messages.RestoreNoPlace, path));
                    return;
                }

                path = ArchivePaths.ToZip(path);
            }

            string location = set.Header.HasUnixPaths ? store.CombineUnixPath(set.Location, path) : store.Combine(set.Location, path);
            if ((set.Header.IsMappedPaths || request.Receipt is not null) && store is LocalStore local)
            {
                local.Session.Run(() => SetManifest.CheckLocalPath(set.Location, location));
            }

            using var input = request.ManifestSha256 is not null ? ApplicationFiles.Open(location)
                : request.Receipt is not null && OperatingSystem.IsLinux() && store is LocalStore disk
                    ? disk.Session.Run(() => ApplicationFiles.Open(location)) : store.OpenRead(location);
            readingBackup = false;
            if (planned.CheckedRoot is { } root)
            {
                request.WriteSession.Run(() => SetManifest.CheckLocalPath(root, planned.Destination));
            }

            output = Output.Create(request.WriteSession, planned, request);
            var buffer = new byte[BufferSize];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(buffer.AsSpan(0, read));
                _progress.BytesDone += read;
                Report(force: false);
            }

            Complete(request, planned, output, result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            output?.Abandon(request.WriteSession);
            result.SourceIncomplete |= readingBackup && ex is (FileNotFoundException or DirectoryNotFoundException);
            Failed(result, RestoreWriteError(planned.Destination, ex, !readingBackup && planned.CheckedRoot is not null));
        }
        catch
        {
            output?.Abandon(request.WriteSession);
            throw;
        }

        _progress.FilesDone++;
    }

    private static string RestoreWriteError(string destination, Exception error, bool mapped) =>
        mapped && (error is PathTooLongException || (error.HResult & 0xFFFF) is 123 or 206)
            ? Messages.Format(Messages.RestorePathLimit, destination, error.Message)
            : Messages.Format(Messages.RestoreFileFailed, destination, error.Message);

    private void RestoreFromArchive(RestoreRequest request, StoredSet set, List<Planned> todo, RestoreResult result, CancellationToken cancellationToken)
    {
        if (todo.Count == 0)
        {
            return;
        }

        using var reader = request.Access.Open(set);
        if (request.Receipt is not null)
        {
            // Validate this reader's member table even if the archive was replaced since planning.
            // Never reopen the manifest to resolve a name or to select a different digest.
            _ = RecoveryCheck.ArchiveManifest(reader, RecoveryCheck.MaxManifestBytes, cancellationToken, out _);
        }
        var byPath = reader.Entries.Where(e => !e.IsFolder)
            .GroupBy(e => Key(e.Path), PathNames.Comparer)
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.First() : null, PathNames.Comparer);
        var wanted = new Dictionary<int, Planned>();
        foreach (var planned in todo)
        {
            string path = request.Receipt is not null ? planned.File.PhysicalPath ?? planned.File.Path : planned.File.Path;
            if (byPath.TryGetValue(Key(path), out var entry))
            {
                if (entry is null)
                {
                    _progress.FilesDone++;
                    result.SourceIncomplete = true;
                    Failed(result, Messages.Format(Messages.CopyPathCollision, planned.File.Path));
                    continue;
                }
                if (request.Receipt is not null && (entry.Size != planned.File.Size || !SafeSourcePath(entry.Path)
                    || wanted.ContainsKey(entry.Index)))
                {
                    throw new InvalidDataException(Messages.RecoveryUnverified);
                }
                wanted[entry.Index] = planned;
            }
            else if (planned.Database is { } database)
            {
                // A 7z archive lists its dumps before packing them: one that failed at its start is not there.
                _progress.FilesDone++;
                MissingDump(result, database, Messages.VerifyFileMissing);
            }
            else
            {
                _progress.FilesDone++;
                result.SourceIncomplete = true;
                Failed(result, Messages.Format(Messages.RestoreFileFailed, planned.Destination, Messages.VerifyFileMissing));
            }
        }

        var open = new Dictionary<int, Output>();
        try
        {
            reader.Extract(
                wanted.Keys,
                entry =>
                {
                    var planned = wanted[entry.Index];
                    _progress.CurrentFile = planned.Destination;
                    Report(force: false);
                    try
                    {
                        var output = Output.Create(request.WriteSession, planned, request);
                        output.Written = count =>
                        {
                            _progress.BytesDone += count;
                            Report(force: false);
                        };
                        open[entry.Index] = output;
                        return output;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Failed(result, Messages.Format(Messages.RestoreFileFailed, planned.Destination, ex.Message));
                        return null;
                    }
                },
                (entry, outcome) =>
                {
                    var planned = wanted[entry.Index];
                    _progress.FilesDone++;
                    result.SourceIncomplete |= outcome is ExtractOutcome.Damaged or ExtractOutcome.Truncated;
                    if (!open.Remove(entry.Index, out var output))
                    {
                        return;
                    }

                    if (outcome != ExtractOutcome.Ok)
                    {
                        output.Abandon(request.WriteSession);
                        Failed(result, Messages.Format(Messages.RestoreFileFailed, planned.Destination, BackupEngine.OutcomeText(outcome)));
                        return;
                    }

                    try
                    {
                        Complete(request, planned, output, result);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        output.Abandon(request.WriteSession);
                        Failed(result, Messages.Format(Messages.RestoreFileFailed, planned.Destination, ex.Message));
                    }
                },
                cancellationToken);
        }
        finally
        {
            foreach (var output in open.Values)
            {
                output.Abandon(request.WriteSession);
            }
        }
    }

    /// <summary>Checks the SHA-256, then gives the file its name and its time.</summary>
    private void Complete(RestoreRequest request, Planned planned, Output output, RestoreResult result)
    {
        using var done = output;
        string hash = output.Finish();
        // An early 7z manifest has no digest for this item. A valid archive CRC only proves
        // the bytes that made it into the archive. Check their length before replacing anything.
        bool wrongSize = output.Length != planned.File.Size && (request.Receipt is not null
            || request.Set.Storage == SetStorage.Archive && planned.Database is null && planned.File.Sha256 is null);
        if (wrongSize || planned.File.Sha256 is { } expected && !string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase))
        {
            result.SourceIncomplete = true;
            output.Abandon(request.WriteSession);
            Failed(result, Messages.Format(Messages.RestoreFileFailed, planned.Destination, Messages.VerifyContentDiffers));
            return;
        }

        // Check the temporary file, before any old .sql is replaced. A truncated
        // dump must never appear under a normal name, even if its warning name exists.
        bool complete = planned.Database is not { } database || database.Ok != false && string.IsNullOrEmpty(database.Error)
            && (DbEngines.IsBinary(database.Engine) || request.WriteSession.Run(() => DumpCheck.HasEndLine(database.Engine, ReadTail(output.Temp))));
        if (request.Receipt is not null && !complete)
        {
            output.Abandon(request.WriteSession);
            result.SourceIncomplete = true;
            Failed(result, Messages.RecoveryUnverified);
            return;
        }
        PublishRestoredFile(request, planned, output, result, complete);
    }

    private bool PublishRestoredFile(RestoreRequest request, Planned planned, Output output, RestoreResult result, bool complete = true)
    {
        string destination = complete ? planned.Destination : IncompletePath(planned.Destination);
        bool published = request.WriteSession.Run(() =>
        {
            CheckRecoveryPath(request, destination);
            CheckRecoveryPath(request, output.Temp);
            if (planned.Database?.Engine == DbEngines.Sqlite && HasSqliteSidecar(planned.Destination))
            {
                throw new IOException(Messages.SnapshotSqliteSidecar);
            }
            return PublishTemporary(planned.Earlier ? RestoreExisting.Skip : request.Existing, output.Temp, destination, planned.File.ModifiedUtc);
        });
        if (!published)
        {
            output.Abandon(request.WriteSession);
            result.FilesSkipped++;
            _log.Write(RunLogLevel.Info, Messages.Format(Messages.RestoreSkipped, destination));
            if (!complete)
            {
                IncompleteSource(result, Messages.Format(Messages.RestoreDumpMissing, DumpName(planned.Database!),
                    planned.Database!.Error ?? Messages.DumpNoEndLine));
            }
            return false;
        }
        if (planned.Database is not null)
        {
            _publishedDumps.Add(planned, (destination, complete));
        }
        if (!complete)
        {
            IncompleteSource(result, Messages.Format(Messages.RestoreDumpIncomplete, destination));
        }
        result.FilesRestored++;
        result.Bytes += output.Length;
        _log.Write(RunLogLevel.Detail, Messages.Format(Messages.RestoreFileDone, destination, Sizes.Format(output.Length)));
        return true;
    }

    private void IncompleteSource(RestoreResult result, string message, bool preview = false)
    {
        result.SourceIncomplete = true;
        result.Warnings++;
        if (!preview)
        {
            _log.Write(RunLogLevel.Warning, message);
        }
    }

    private void MissingDump(RestoreResult result, ManifestDatabase database, string reason, bool preview = false)
    {
        string message = Messages.Format(Messages.RestoreDumpMissing, DumpName(database), reason);
        if (DbEngines.IsBinary(database.Engine))
        {
            result.SourceIncomplete = true;
            Failed(result, message, preview);
        }
        else
        {
            IncompleteSource(result, message, preview);
        }
    }

    private void Failed(RestoreResult result, string message, bool preview = false)
    {
        result.FilesFailed++;
        result.ErrorMessage ??= message;
        if (!preview)
        {
            _log.Write(RunLogLevel.Warning, message);
        }
    }

    private void Report(bool force)
    {
        if (onProgress is null)
        {
            return;
        }

        var now = _clock.Elapsed;
        if (!force && now - _lastProgress < ProgressInterval)
        {
            return;
        }

        _lastProgress = now;
        onProgress(_progress.Copy());
    }

    /// <summary>A path of a manifest or archive, the same whatever separators it was written with.</summary>
    private static string Key(string path) => ArchivePaths.ToWindows(path);

    private static string EntryKey(SetManifestHeader header, string path) => header.HasUnixPaths ? path : ArchivePaths.ToZip(path);

    /// <summary>A "\"-separated path for this system.</summary>
    private static string Local(string windowsPath) => windowsPath.Replace('\\', Path.DirectorySeparatorChar);

    private static bool SafeSourcePath(string path) => path.Length != 0 && path[0] is not ('/' or '\\')
        && ArchivePaths.IsSafeRelative(path);

    /// <summary>The dumps of the chosen set (each set has whole dumps, so only that set matters), into
    /// <c>&lt;folder&gt;\db\…</c>.</summary>
    private List<Planned> PlanDumps(RestoreRequest request, RestoreResult result, bool preview = false)
    {
        var databases = request.Set.Header.Databases;
        if (databases.Count == 0)
        {
            return [];
        }

        string? folder = request.DumpsFolder ?? request.TargetFolder;
        if (folder is null && databases.Exists(d => !string.IsNullOrEmpty(d.File)))
        {
            if (!preview)
            {
                _log.Write(RunLogLevel.Warning, Messages.RestoreDumpsNoFolder);
            }
            result.Warnings++;
        }

        var planned = new List<Planned>();
        foreach (var database in databases)
        {
            if (folder is not null && !string.IsNullOrEmpty(database.File) && (!SafeSourcePath(database.File)
                || !ArchivePaths.ToZip(database.File).StartsWith(DbTools.SetFolder + "/", StringComparison.Ordinal)))
            {
                throw new InvalidDataException(Messages.Format(Messages.RestoreDumpMissing, DumpName(database), Messages.DbOutputInvalid));
            }

            // Report missing dumps even when there will be no dump files (and no README).
            bool binary = DbEngines.IsBinary(database.Engine);
            if (string.IsNullOrEmpty(database.File) || (binary && !database.HasBinaryContent))
            {
                MissingDump(result, database, database.Error ?? (binary ? Messages.DbOutputInvalid : Messages.DumpNotTaken), preview);
                continue;
            }
            if (folder is null)
            {
                continue;
            }

            var file = new ManifestFile(database.File, database.Bytes ?? 0, request.Set.Header.StartedAt.UtcDateTime, InSet: true, database.Sha256);
            string destination = Path.Combine(folder, Local(Key(database.File)));
            if (!_reservedDumps.Add(Path.GetFullPath(destination)))
            {
                throw new InvalidDataException(Messages.Format(Messages.RestorePathConflict, destination));
            }
            planned.Add(new Planned(file, destination) { Database = database, CheckedRoot = request.ManifestSha256 is null && request.Receipt is null ? null : folder });
        }

        return planned;
    }

    // A real database can be named "shop.incomplete". Never give a failed shop
    // export that database's final path, regardless of archive extraction order.
    private string IncompletePath(string destination)
    {
        string path = Path.ChangeExtension(destination, ".incomplete.sql");
        for (int i = 2; !_reservedDumps.Add(Path.GetFullPath(path)); i++)
        {
            path = Path.ChangeExtension(destination, FormattableString.Invariant($".incomplete-{i}.sql"));
        }
        return path;
    }

    /// <summary>Write db\README.txt for dumps published by this restore only.</summary>
    private void FinishDumps(RestoreRequest request, List<Planned> dumps, RestoreResult result)
    {
        var lines = PublishedDumps(dumps);
        string folder = request.DumpsFolder ?? request.TargetFolder!;
        string readme = Path.Combine(folder, DbTools.SetFolder, "README.txt");
        if (_reservedDumps.Contains(Path.GetFullPath(readme)))
        {
            result.Warnings++;
            _log.Write(RunLogLevel.Warning, Messages.Format(Messages.RestoreSkipped, readme));
            return;
        }
        bool written = WriteInstructions(request, readme, DumpReadme.Build(request.Set.Header, folder, lines), result.SourceIncomplete, bom: true);
        if (!written && request.Receipt is not null)
        {
            Failed(result, Messages.RecoveryTarget);
        }
    }

    private bool WriteInstructions(RestoreRequest request, string readme, string text, bool sourceIncomplete, bool bom, bool preserve = false)
    {
        // The guide may be handed to another person without the restore log. Include failures
        // discovered only while extracting an archive as well as those known at listing time.
        if (sourceIncomplete || SetCatalog.IsIncomplete(request.Set.Header))
        {
            text = Messages.RestoreSetIncomplete + (IsRemote(request.Set.Header) ? "\n\n" : Environment.NewLine + Environment.NewLine) + text;
        }
        try
        {
            bool written = request.WriteSession.Run(() =>
            {
                CheckRecoveryPath(request, readme);
                Directory.CreateDirectory(Path.GetDirectoryName(readme)!);
                if (request.ManifestSha256 is not null || SnapshotReplay.IsSnapshot(request.Set.Header.Remote))
                {
                    SetManifest.CheckLocalPath(request.TargetFolder!, readme);
                }
                using var file = TemporaryCopyFile.Open(readme, BackupEngine.TempSuffix, FileAccess.Write, BufferSize);
                string path = file.Name;
                bool published = false;
                try
                {
                    using (var writer = new StreamWriter(file, new UTF8Encoding(bom)))
                    {
                        writer.Write(text);
                    }
                    CheckRecoveryPath(request, readme);
                    CheckRecoveryPath(request, path);
                    published = PublishTemporary(preserve ? RestoreExisting.Skip : request.Existing,
                        path, readme, request.Set.Header.StartedAt.UtcDateTime);
                    return published;
                }
                finally
                {
                    if (!published)
                    {
                        File.Delete(path);
                    }
                }
            });
            string message = !written ? Messages.RestoreSkipped : IsRemote(request.Set.Header) ? Messages.RestoreRemoteReadme : Messages.RestoreDumpsReadme;
            _log.Write(RunLogLevel.Info, Messages.Format(message, readme));
            return written;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write(RunLogLevel.Warning, Messages.Format(Messages.RestoreFileFailed, readme, ex.Message));
            return false;
        }
    }

    /// <summary>Never put skipped or failed files in the recovery commands for this set.</summary>
    private List<(ManifestDatabase Database, string Path, bool Complete)> PublishedDumps(List<Planned> dumps)
    {
        var lines = new List<(ManifestDatabase Database, string Path, bool Complete)>();
        foreach (var planned in dumps)
        {
            if (_publishedDumps.TryGetValue(planned, out var output))
            {
                lines.Add((planned.Database!, output.Path, output.Complete));
            }
        }

        return lines;
    }

    private static string DumpName(ManifestDatabase database) => database.Name ?? DbTools.UsersFileStem;

    private static byte[] ReadTail(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long start = Math.Max(0, stream.Length - DumpCheck.TailBytes);
        stream.Seek(start, SeekOrigin.Begin);
        var tail = new byte[stream.Length - start];
        stream.ReadExactly(tail);
        return tail;
    }

    private sealed record Planned(ManifestFile File, string Destination)
    {
        /// <summary>An older fallback is useful in an empty location, but was not the selected version.</summary>
        public bool Earlier { get; init; }

        /// <summary>Set for the dump of a database.</summary>
        public ManifestDatabase? Database { get; init; }

        /// <summary>Root of the mapped file's restore tree.</summary>
        public string? CheckedRoot { get; init; }
    }

    /// <summary>A restored file being written under a temporary name, hashed on the way.</summary>
    private sealed class Output : Stream
    {
        private readonly FileStream _stream;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly long _limit;
        private long _length;

        private Output(FileStream stream, string temp, long limit)
        {
            _stream = stream;
            Temp = temp;
            _limit = limit;
        }

        public string Temp { get; }

        public Action<int>? Written { get; set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _length;

        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public static Output Create(INetworkSession session, Planned planned, RestoreRequest? request = null)
        {
            var stream = session.Run(() =>
            {
                CheckRecoveryPath(request, planned.Destination);
                Directory.CreateDirectory(Path.GetDirectoryName(planned.Destination)!);
                CheckRecoveryPath(request, planned.Destination);
                return TemporaryCopyFile.Open(planned.Destination, BackupEngine.TempSuffix, FileAccess.Write, BufferSize);
            });
            return new Output(stream, stream.Name, request?.Receipt is null ? long.MaxValue : planned.File.Size);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > _limit - _length)
            {
                throw new IOException(Messages.VerifyContentDiffers);
            }
            _stream.Write(buffer);
            _hash.AppendData(buffer);
            _length += buffer.Length;
            Written?.Invoke(buffer.Length);
        }

        /// <summary>Closes the file and gives the SHA-256 of what was written.</summary>
        public string Finish()
        {
            _stream.Dispose();
            return SetManifest.ToHex(_hash.GetHashAndReset());
        }

        /// <summary>Closes and deletes the temporary file.</summary>
        public void Abandon(INetworkSession session)
        {
            try
            {
                Dispose();
                session.Run(() => File.Delete(Temp));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The temporary name never looks like a restored file.
            }
        }

        public override void Flush() => _stream.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stream.Dispose();
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
