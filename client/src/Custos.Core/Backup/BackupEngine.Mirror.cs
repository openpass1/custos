using System.Globalization;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Backup;

/// <summary>
/// Mirror (section 6.1): the destination folder is kept the same as the sources. A file is copied when the mirror
/// lacks it or holds another version (size, time more than 2 seconds apart as on FAT, or different contents). Files deleted in the
/// sources are deleted from the mirror; a safe mirror moves them, and the versions it replaces, to
/// <c>_custos_deleted\yyyy-MM-dd HH-mm\</c> and keeps them for <see cref="RetentionOptions.SafeMirrorDays"/> days.
/// </summary>
/// <remarks>
/// Only files the mirror's own manifest lists are ever deleted: whatever else lies in the folder stays. Nothing is
/// deleted when a source or one of its folders could not be read, because then its files only look deleted.
/// A server that does not keep the time of the original (FTP, SFTP, WebDAV, S3) shows the time of the upload; there
/// the time is taken from the mirror's manifest while the file still has the size the manifest knows.
/// </remarks>
public sealed partial class BackupEngine
{
    /// <summary>The folder of a safe mirror for replaced and deleted files.</summary>
    public const string MirrorBinName = "_custos_deleted";

    private const string BinTimeFormat = "yyyy-MM-dd HH-mm";
    private static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>Every run makes a set folder of its own (a mirror never does). Always so for a Linux server: its sets
    /// are a tar each.</summary>
    private static bool SeparateSets(TaskDefinition task) => (task.Layout.SeparateFolders || IsRemote(task)) && task.BackupType != BackupTypes.Mirror;

    private static bool IsSafeMirror(RunContext run) =>
        run.BackupType == BackupTypes.Mirror && run.Task.MirrorMode == MirrorModes.Safe;

    private static bool SameFile(MirrorEntry held, long size, DateTime modifiedUtc) =>
        held.Size == size && (held.ModifiedUtc - modifiedUtc).Duration() <= TimeTolerance;

    // Reuse a digest only for the matching destination and committed run. This avoids downloading the
    // entire mirror on every pass. A pre-existing file, e.g. from Cobian, has no such proof.
    private bool MatchesHeld(RunContext run, Target target, string stored, ScannedFile file, string sha256, byte[] buffer)
    {
        string physical = target.Physical(stored);
        if (target.Store.KeepsTimes && !run.State.SharedWritePending && !target.SharedNeedsFull
            && target.SharedManifest is { } last && last.RunId == run.State.LastRunId
            && run.LastState.TryGetValue(file.OriginalPath, out var stamp) && stamp.Sha256 is not null
            && target.Previous.TryGetValue(stored, out var previous) && previous.Sha256 == stamp.Sha256
            && (previous.PhysicalPath ?? stored) == physical && SameFile(target.Existing[physical], previous.Size, previous.ModifiedUtc))
        {
            return previous.Sha256 == sha256;
        }

        try
        {
            string path = target.CombineNative(target.Root, physical);
            if (target.Store is LocalStore local && !local.Session.Run(() =>
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && _platform.IsRegularSourceFile(path)))
            {
                return false;
            }
            using var input = target.Store.OpenRead(path);
            return CompareDigest(run, input, buffer) == sha256;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable destination cannot be assumed identical. Let the usual replacement policy decide.
            return false;
        }
    }

    /// <summary>A mirror inside a source (or a source inside the mirror) would copy into itself.</summary>
    /// <exception cref="BackupException">They overlap.</exception>
    private static void CheckMirrorRoot(IBackupPlatform platform, TaskDefinition task, string root)
    {
        string mirror = NormalizeLocalPath(root);
        string? resolved = IsNetworkPath(root) ? null : ResolveMirrorPath(platform, mirror);
        foreach (var source in task.Sources.Where(s => Path.IsPathFullyQualified(s.Path)))
        {
            if (Overlap(mirror, NormalizeLocalPath(source.Path))
                || (resolved is not null && !IsNetworkPath(source.Path) && Overlap(resolved, ResolveMirrorPath(platform, source.Path))))
            {
                throw new BackupException(Messages.Format(Messages.MirrorOverlapsSource, root, source.Path));
            }
        }

        static bool Overlap(string left, string right) => IsSameOrBelow(left, right) || IsSameOrBelow(right, left);
    }

    // A new mirror may be below a symlink into the source. Resolve the existing part of either path
    // before comparing them. UNC access belongs to the credentialed session and is compared lexically.
    private static string ResolveMirrorPath(IBackupPlatform platform, string path)
    {
        path = CanonicalLocalPath(platform, path);
        if (OperatingSystem.IsWindows())
        {
            string root = Path.GetPathRoot(path)!;
            string current = root;
            foreach (string part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (!IsNetworkPath(current) && (Directory.Exists(current) || File.Exists(current))
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    FileSystemInfo? target = Directory.Exists(current)
                        ? Directory.ResolveLinkTarget(current, returnFinalTarget: true)
                        : File.ResolveLinkTarget(current, returnFinalTarget: true);
                    current = target?.FullName ?? current;
                }
            }
            return NormalizeLocalPath(current);
        }

        string parent = path;
        while (!Directory.Exists(parent) && !File.Exists(parent) && Path.GetDirectoryName(parent) is { Length: > 0 } next)
        {
            parent = next;
        }
        string resolved = UnixFileVolume.RealPath(parent);
        return parent == path ? resolved : NormalizeLocalPath(Path.Combine(resolved, Path.GetRelativePath(parent, path)));
    }

    private static bool IsSameOrBelow(string path, string folder) =>
        string.Equals(path, folder, PathNames.Comparison)
        || path.StartsWith(folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar, PathNames.Comparison);

    /// <summary>A path of the destination as the manifest has it: below the mirror, with the separators of this system.</summary>
    private static string MirrorPath(DestinationStore store, string root, string path)
    {
        string relative = store.Relative(root, path);
        return Path.DirectorySeparatorChar == '/' ? relative : relative.Replace('/', Path.DirectorySeparatorChar);
    }

    /// <summary>What the mirror holds: the files in the folder and the manifest of the last run.</summary>
    private static void ReadMirror(RunContext run, Target target)
    {
        var store = target.Store;
        string manifest = store.Combine(target.Root, SetManifest.FileName);
        if (SetCatalog.TryReadHeader(store, manifest) is { } header
            && header.BackupType == BackupTypes.Mirror
            && string.Equals(header.TaskId, run.Task.Id, StringComparison.OrdinalIgnoreCase))
        {
            target.SharedManifest = header;
            try
            {
                using var stream = store.OpenRead(manifest);
                foreach (var file in SetManifest.ReadFiles(stream).Where(f => f.InSet))
                {
                    target.Previous[file.Path] = file;
                }
            }
            catch (InvalidDataException)
            {
                // A damaged manifest: nothing is deleted this time, the next run writes a good one.
                target.Previous.Clear();
            }
        }

        string bin = store.Combine(target.Root, MirrorBinName);
        foreach (var entry in store.ListFiles(target.Root, folder => string.Equals(folder, bin, StringComparison.OrdinalIgnoreCase)))
        {
            string relative = MirrorPath(store, target.Root, entry.Path);
            if (string.Equals(relative, SetManifest.FileName, StringComparison.OrdinalIgnoreCase)
                || relative.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var modified = entry.ModifiedUtc;
            if (!store.KeepsTimes && target.Previous.TryGetValue(relative, out var known) && known.Size == entry.Size)
            {
                // The server shows when the file was uploaded, not the time of the original.
                modified = known.ModifiedUtc;
            }

            target.Existing[relative] = new MirrorEntry(entry.Size, modified);
        }
    }

    /// <summary>A mirror has to preserve names. Check the planned paths before opening the first output,
    /// including the bin locations of previous versions that the safe mirror will move.</summary>
    private void CheckMirrorPaths(RunContext run)
    {
        if (run.BackupType != BackupTypes.Mirror)
        {
            return;
        }

        foreach (var target in run.ActiveTargets)
        {
            try
            {
                if (target.Store is not LocalStore local || _platform.GetFilePathLimits(local, run.Cancellation) is not { } limits)
                {
                    continue;
                }

                target.PathLimits = limits;
                if (run.SourceErrors != 0 || run.UnreadableFolders != 0 || run.DbErrors != 0)
                {
                    FailTarget(run, target, Messages.Format(Messages.MirrorPreflightIncomplete, target.Label));
                    continue;
                }

                if (FilePathMap.IsUnix)
                {
                    try
                    {
                        CheckUnixMirrorNames(run, target, limits);
                    }
                    catch (FilePathMap.DestinationSpellingConflict)
                    {
                        if (!ConfirmUnixComparison(run, target, local, limits))
                        {
                            throw;
                        }
                        limits = target.PathLimits!;
                        CheckUnixMirrorNames(run, target, limits);
                    }
                }
                foreach (string relative in PlannedMirrorPaths(run, target))
                {
                    run.Cancellation.ThrowIfCancellationRequested();
                    if (limits.Problem(target.Root, relative) is { } problem)
                    {
                        FailTarget(run, target, Messages.Format(Messages.MirrorPreflightFailed, target.Label, relative, problem));
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupException)
            {
                FailTarget(run, target, Messages.Format(Messages.DestinationUnavailable, target.Label, ex.Message));
            }
        }
    }

    // A case-only rename can otherwise copy A and subsequently delete it via the previous path a on
    // the same insensitive share. Include the existing tree and ancestors before any changes.
    private static void CheckUnixMirrorNames(RunContext run, Target target, FilePathLimits limits)
    {
        var spellings = new HashSet<string>(FilePathMap.DestinationNames(limits));
        void Reserve(string path)
        {
            string? current = path;
            while (!string.IsNullOrEmpty(current))
            {
                if (!spellings.Add(current) && spellings.TryGetValue(current, out string? first))
                {
                    if (!string.Equals(first, current, StringComparison.Ordinal))
                    {
                        throw new FilePathMap.DestinationSpellingConflict(first + " / " + current);
                    }
                    break;
                }
                current = Path.GetDirectoryName(current);
            }
        }

        foreach (string path in target.Existing.Keys)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            Reserve(path);
        }
        var files = new HashSet<string>(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, folder) in LogicalEntries(run))
        {
            run.Cancellation.ThrowIfCancellationRequested();
            if ((folder && files.Contains(path)) || (!folder && (!files.Add(path) || folders.Contains(path))))
            {
                throw new IOException(Messages.Format(Messages.CopyPathCollision, path));
            }
            for (string? parent = folder ? path : Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            {
                if (files.Contains(parent))
                {
                    throw new IOException(Messages.Format(Messages.CopyPathCollision, parent));
                }
                if (!folders.Add(parent))
                {
                    break;
                }
            }

            string top = path.Split(Path.DirectorySeparatorChar, 2)[0];
            if (top.Equals(MirrorBinName, StringComparison.OrdinalIgnoreCase) || path.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(Messages.Format(Messages.CopyPathCollision, path));
            }
            if (FilePathMap.Problem(limits, target.Root, path, folder: true) is { } reason)
            {
                throw new IOException(Messages.Format(Messages.CopyPathProblem, path, reason));
            }
            Reserve(path);
        }
    }

    private static IEnumerable<string> PlannedMirrorPaths(RunContext run, Target target)
    {
        yield return SetManifest.FileName;
        yield return TemporaryNameExample;
        // The safe bin preserves the tree. Unmanaged files simply lying under the mirror root never go there.
        var old = IsSafeMirror(run) ? target.Previous.Keys.Where(target.Existing.ContainsKey).ToHashSet(PathNames.Comparer) : null;
        foreach (var context in run.Sources)
        {
            var scan = context.Scan!;
            if (!scan.IsFile && !run.Task.Layout.DeleteEmptyDirs)
            {
                foreach (string folder in scan.Folders)
                {
                    yield return Path.Combine(context.Target, folder);
                }
            }

            foreach (var file in scan.Files)
            {
                string path = StoredPath(context, file);
                yield return path;
                if (target.Needed.Contains(path))
                {
                    yield return Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, TemporaryNameExample);
                    if (target.Existing.ContainsKey(path))
                    {
                        old?.Add(path);
                    }
                }
                else
                {
                    old?.Remove(path);
                }
            }
        }

        foreach (var dump in DumpsToTake(run))
        {
            string path = LocalSetPath(dump.File!);
            yield return path;
            yield return Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, TemporaryNameExample);
        }

        if (old is { Count: > 0 })
        {
            string bin = target.Store.Relative(target.Root, NextMirrorBin(run, target));
            foreach (string relative in old)
            {
                yield return Path.Combine(bin, relative);
            }
        }
    }

    private static string NextMirrorBin(RunContext run, Target target)
    {
        var store = target.Store;
        var local = TimeZoneInfo.ConvertTime(run.Request.StartedAt, run.Request.TimeZone).DateTime;
        string name = local.ToString(BinTimeFormat, CultureInfo.InvariantCulture);
        string bins = store.Combine(target.Root, MirrorBinName);
        var taken = SetNaming.TakenNames(store, bins);
        string bin = name;
        for (int i = 2; taken.Contains(bin); i++)
        {
            bin = SetNaming.Numbered(name, i);
        }

        return store.Combine(bins, bin);
    }

    /// <summary>Moves a file of the mirror into the bin of this run, keeping its place in the tree.</summary>
    private static void MoveToBin(RunContext run, Target target, string path)
    {
        var store = target.Store;
        // Another writer may have taken the predicted bin since the scan.
        target.Bin ??= NextMirrorBin(run, target);
        string relative = store.Relative(target.Root, path);
        if (target.PathLimits?.Problem(target.Bin, relative) is { } problem)
        {
            throw new IOException(Messages.Format(Messages.CopyPathProblem, target.CombineNative(target.Bin, relative), problem));
        }
        CreateFolder(target, target.Bin);
        string moved = target.CombineNative(target.Bin, relative);
        if (store.Parent(moved) is { } folder)
        {
            CreateFolder(target, folder);
        }

        if (target.PathLimits is not null && store is LocalStore local)
        {
            local.MoveFileWithoutReplacing(path, moved);
        }
        else
        {
            store.MoveFile(path, moved);
        }
        target.MirrorRemoved++;
    }

    /// <summary>Removes from every mirror the files the last run put there that the sources no longer have.</summary>
    private void DeleteFromMirror(RunContext run)
    {
        // The source may have disappeared after the scan or a file may have been readable but refused on
        // replacement. Preserve the previous manifest and bin until every payload is accounted for.
        foreach (var target in run.ActiveTargets.Where(t => t.PathLimits is not null))
        {
            if (run.FailedFiles != 0 || run.Vanished.Count != 0 || run.DbErrors != 0 || target.Refused.Count != 0)
            {
                FailTarget(run, target, Messages.Format(Messages.MirrorCopyIncomplete, target.Label));
            }
        }

        if (run.SourceErrors > 0 || run.ActiveTargets.Count == 0)
        {
            return;
        }

        if (run.UnreadableFolders > 0)
        {
            run.Result.Warnings++;
            _log.Write(RunLogLevel.Warning, Messages.MirrorDeletionsSkipped);
            return;
        }

        // Every file and folder the sources have now, under its path in the mirror (also files gone since the scan:
        // they are still in the mirror and listed, so the next run deletes them).
        var present = new HashSet<string>(PathNames.Comparer);
        var folders = new HashSet<string>(PathNames.Comparer);
        foreach (var context in run.Sources.Where(s => s.Scan is { Found: true }))
        {
            foreach (var file in context.Scan!.Files)
            {
                present.Add(StoredPath(context, file));
            }

            if (!context.Scan.IsFile)
            {
                folders.Add(context.Target);
                foreach (string folder in context.Scan.Folders)
                {
                    folders.Add(context.Target.Length == 0 ? folder : Path.Combine(context.Target, folder));
                }
            }
        }

        bool safe = IsSafeMirror(run);
        foreach (var target in run.ActiveTargets)
        {
            int deleted = 0;
            foreach (string path in target.Previous.Keys.Where(p => !present.Contains(p) && target.Existing.ContainsKey(p)).ToList())
            {
                run.Cancellation.ThrowIfCancellationRequested();
                string full = target.CombineNative(target.Root, path);
                try
                {
                    if (safe)
                    {
                        MoveToBin(run, target, full);
                    }
                    else
                    {
                        target.Store.DeleteFile(full);
                    }

                    RemoveEmptyParents(target, full, folders);
                    target.Existing.Remove(path);
                    deleted++;
                    _log.Write(RunLogLevel.Detail, safe ? Messages.Format(Messages.MirrorFileMoved, path, target.Bin) : Messages.Format(Messages.MirrorFileDeleted, path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (target.PathLimits is not null)
                    {
                        FailTarget(run, target, Messages.Format(Messages.MirrorDeleteFailed, full, ex.Message));
                        break;
                    }

                    run.Result.Warnings++;
                    _log.Write(RunLogLevel.Warning, Messages.Format(Messages.MirrorDeleteFailed, full, ex.Message));
                }
            }

            if (safe && target.MirrorRemoved > 0)
            {
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.MirrorMoved, target.MirrorRemoved, target.Label, target.Bin));
            }
            else if (!safe && deleted > 0)
            {
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.MirrorDeleted, deleted, target.Label));
            }
        }
    }

    /// <summary>Deletes the folders a deleted file leaves empty, up to the first folder the sources still have.</summary>
    private static void RemoveEmptyParents(Target target, string file, HashSet<string> keep)
    {
        var store = target.Store;
        if (!store.HasFolders)
        {
            return;
        }

        int top = Path.TrimEndingDirectorySeparator(target.Root).Length;
        string? folder = store.Parent(file);
        while (folder is not null && folder.Length > top)
        {
            if (keep.Contains(MirrorPath(store, target.Root, folder)) || !store.RemoveEmptyFolder(folder))
            {
                return;
            }

            target.CreatedFolders.Remove(folder);
            folder = store.Parent(folder);
        }
    }

    /// <summary>
    /// The manifest of a mirror after the run: every file it holds now, with the SHA-256 of this run or the one the
    /// last manifest had for the same version, and the files of the sources it could not get (not in the set).
    /// </summary>
    private static List<ManifestFile> MirrorFiles(RunContext run, Target target)
    {
        var files = new List<ManifestFile>();
        var listed = new HashSet<string>(PathNames.Comparer);
        foreach (var context in run.Sources.Where(s => s.Scan is { Found: true }))
        {
            foreach (var file in context.Scan!.Files)
            {
                string stored = StoredPath(context, file);
                listed.Add(stored);
                if (target.Needed.Contains(stored) && !target.Refused.Contains(stored) && run.Copied.TryGetValue(file.OriginalPath, out string? hash))
                {
                    files.Add(new ManifestFile(stored, file.Size, file.LastWriteUtc, true, hash));
                }
                else if (target.Existing.TryGetValue(stored, out var held))
                {
                    string? retained = target.Needed.Contains(stored) ? CarriedHash(target, stored, held) : file.ComparedSha256;
                    files.Add(new ManifestFile(stored, held.Size, held.ModifiedUtc, true, retained));
                }
                else
                {
                    files.Add(new ManifestFile(stored, file.Size, file.LastWriteUtc, false, null));
                }
            }
        }

        if (target.MappedFormat && !run.Task.Layout.DeleteEmptyDirs)
        {
            foreach (string folder in run.Sources.Where(s => s.Scan is { Found: true, IsFile: false }).SelectMany(LogicalFolders).Distinct(PathNames.Comparer))
            {
                files.Add(new ManifestFile(folder, 0, DateTime.UnixEpoch, true, null) { IsDirectory = true });
            }
        }

        // Files that should have gone but could not be deleted stay listed, so a later run deletes them.
        foreach (var (path, held) in target.Existing)
        {
            if (!listed.Contains(path) && target.Previous.ContainsKey(path))
            {
                files.Add(new ManifestFile(path, held.Size, held.ModifiedUtc, true, CarriedHash(target, path, held)));
            }
        }

        return files;
    }

    private static string? CarriedHash(Target target, string path, MirrorEntry held) =>
        target.Previous.TryGetValue(path, out var previous) && SameFile(held, previous.Size, previous.ModifiedUtc) ? previous.Sha256 : null;

    /// <summary>Deletes the folders of <see cref="MirrorBinName"/> older than the days the task keeps them.</summary>
    private void CleanMirrorBins(RunContext run)
    {
        int days = run.Task.Retention.SafeMirrorDays;
        if (run.BackupType != BackupTypes.Mirror || days <= 0)
        {
            return;
        }

        var limit = TimeZoneInfo.ConvertTime(run.Request.StartedAt, run.Request.TimeZone).DateTime.AddDays(-days);
        foreach (var target in run.Targets.Where(t => t.Completed))
        {
            var store = target.Store;
            string bin = store.Combine(target.Root, MirrorBinName);
            List<StoreEntry> old;
            try
            {
                old = [.. store.List(bin).Where(e => e.IsFolder
                    && !string.Equals(e.Path, target.Bin, StringComparison.OrdinalIgnoreCase)
                    && BinTime(e, run.Request.TimeZone) is { } made && made < limit)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                run.Result.Warnings++;
                _log.Write(RunLogLevel.Warning, Messages.Format(Messages.MirrorBinRemoveFailed, bin, target.Label, ex.Message));
                continue;
            }

            foreach (var folder in old)
            {
                try
                {
                    store.DeleteFolder(folder.Path);
                    _log.Write(RunLogLevel.Info, Messages.Format(Messages.MirrorBinRemoved, folder.Path, target.Label));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    run.Result.Warnings++;
                    _log.Write(RunLogLevel.Warning, Messages.Format(Messages.MirrorBinRemoveFailed, folder.Path, target.Label, ex.Message));
                }
            }
        }
    }

    /// <summary>When a bin folder was made (local time): from its name, or else from the folder itself; null where
    /// the server does not tell (such a folder is left alone).</summary>
    private static DateTime? BinTime(StoreEntry folder, TimeZoneInfo zone)
    {
        if (folder.Name.Length >= BinTimeFormat.Length
            && DateTime.TryParseExact(folder.Name[..BinTimeFormat.Length], BinTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return time;
        }

        return folder.ModifiedUtc == DateTime.MinValue
            ? null
            : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(folder.ModifiedUtc, DateTimeKind.Utc), zone);
    }
}
