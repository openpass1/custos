using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Backup;

public sealed partial class BackupEngine
{
    private FilePathLimits? LimitsForBackup(RunContext run, Target target, LocalStore store)
    {
        if (run.Task.Layout.ShortenIncompatiblePaths)
        {
            try
            {
                return _platform.ProbeFilePathLimits(store, Warn, run.Cancellation);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Warn(ex.Message);
            }
        }
        try
        {
            return _platform.GetFilePathLimits(store, run.Cancellation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write(RunLogLevel.Detail, Messages.Format(Messages.CopyPathProbeFailed, target.Label, ex.Message));
            return new FilePathLimits();
        }

        void Warn(string message)
        {
            run.Result.Warnings++;
            _log.Write(RunLogLevel.Warning, Messages.Format(Messages.CopyPathProbeFailed, target.Label, message));
        }
    }

    // Some local filesystems and SMB mounts do not advertise case/normalization rules. A passive check is
    // sufficient for ordinary names. Only an observed spelling conflict justifies a trial before refusing a copy.
    private bool ConfirmUnixComparison(RunContext run, Target target, LocalStore store, FilePathLimits limits)
    {
        if (!FilePathMap.IsUnix || (limits.CaseSensitive.HasValue && limits.NormalizationSensitive.HasValue))
        {
            return false;
        }
        try
        {
            var tested = _platform.ProbeFilePathLimits(store, reason => _log.Write(RunLogLevel.Warning, reason), run.Cancellation);
            if (tested is null || tested == limits)
            {
                return false;
            }
            target.PathLimits = tested;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write(RunLogLevel.Warning, Messages.Format(Messages.CopyPathProbeFailed, target.Label, ex.Message));
            return false;
        }
    }

    private static void ReadMappedSharedState(RunContext run, Target target)
    {
        if (target.PathLimits is not { } limits)
        {
            return;
        }

        var header = target.SharedManifest;
        if (run.Task.Layout.ShortenIncompatiblePaths && (header is null && target.Store.FileExists(target.Store.Combine(target.Root, SetManifest.FileName))
            || header is not null && !string.Equals(header.TaskId, run.Task.Id, StringComparison.OrdinalIgnoreCase)))
        {
            throw new IOException(Messages.Format(Messages.CopyPathCollision, SetManifest.FileName));
        }
        var marker = UnfinishedMarker.TryRead(target.Store, target.Root);
        if (marker?.State == UnfinishedMarker.MappedInPlaceWriting)
        {
            if (!string.Equals(marker.TaskId, run.Task.Id, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(Messages.Format(Messages.CopyPathCollision, UnfinishedMarker.FileName));
            }
            target.SharedNeedsFull = header?.RunId != marker.RunId;
        }
        if (header is not { IsMappedPaths: true })
        {
            return;
        }
        if (!string.Equals(header.TaskId, run.Task.Id, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(Messages.Format(Messages.CopyPathCollision, SetManifest.FileName));
        }
        // Even after interruption we need the old names to avoid clobbering user files during the recovery full.
        try
        {
            using var stream = target.Store.OpenRead(target.Store.Combine(target.Root, SetManifest.FileName));
            foreach (var file in SetManifest.ReadFiles(stream))
            {
                target.Previous.Add(file.Path, file);
                if (file.InSet && (limits.Problem(target.Root, file.PhysicalPath ?? file.Path) is not null ||
                    FilePathMap.IsUnix && !run.Task.Layout.ShortenIncompatiblePaths && file.PhysicalPath is not null))
                {
                    target.SharedNeedsFull = true;
                }
            }
        }
        catch (InvalidDataException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    // Deletions and empty-folder changes also define a restore point, even when there are no bytes to copy.
    private static bool MappedTreeChanged(RunContext run)
    {
        if (!run.ActiveTargets.Any(t => t.PathLimits is not null && (run.Task.Layout.ShortenIncompatiblePaths || t.MappedFormat)))
        {
            return false;
        }
        var current = new Dictionary<string, bool>(PathNames.Comparer);
        foreach (var context in run.Sources.Where(s => s.Scan is { Found: true }))
        {
            foreach (var file in context.Scan!.Files)
            {
                current[StoredPath(context, file)] = false;
            }
            if (!context.Scan.IsFile && !run.Task.Layout.DeleteEmptyDirs)
            {
                foreach (string folder in LogicalFolders(context))
                {
                    current[folder] = true;
                }
            }
        }

        foreach (var target in run.ActiveTargets.Where(t => t.PathLimits is not null))
        {
            IEnumerable<ManifestFile> previous = target.Previous.Values;
            if (SeparateSets(run.Task))
            {
                var latest = target.Sets.MaxBy(s => s.Header.StartedAt);
                if (latest is null)
                {
                    return true;
                }
                try
                {
                    previous = SetCatalog.ReadManifest(latest, null, target.Store).Files;
                }
                catch (InvalidDataException ex)
                {
                    throw new IOException(ex.Message, ex);
                }
            }
            int count = 0;
            foreach (var entry in previous)
            {
                count++;
                if (!current.TryGetValue(entry.Path, out bool folder) || folder != entry.IsDirectory)
                {
                    return true;
                }
            }
            if (count != current.Count)
            {
                return true;
            }
        }
        return false;
    }

    private static bool CanRetryLength(Target target, IOException error) =>
        target.PathMap is { CanAdapt: true } && (error is PathTooLongException || error.HResult == unchecked((int)0x800700CE));

    private static string OverflowPath(Target target, string logical, bool isDirectory) =>
        target.CombineNative(target.WriteFolder, target.PathMap!.Overflow(logical, isDirectory));

    private static string UniqueSetName(RunContext run, Target target, IReadOnlySet<string> taken)
    {
        string requested = run.SetName!;
        if (target.PathLimits is not { } limits)
        {
            return SetNaming.MakeUnique(taken, requested);
        }

        return FilePathMap.UniqueSetName(limits, target.Root, requested, run.Task.Layout.ShortenIncompatiblePaths, taken);
    }

    private static IEnumerable<string> LogicalFolders(SourceContext source)
    {
        if (source.Target.Length > 0)
        {
            yield return source.Target;
        }
        foreach (string folder in source.Scan!.Folders)
        {
            yield return Path.Combine(source.Target, folder);
        }
    }

    private static IEnumerable<(string Path, bool IsDirectory)> LogicalEntries(RunContext run)
    {
        foreach (var source in run.Sources.Where(s => s.Scan is { Found: true }))
        {
            if (!source.Scan!.IsFile && !run.Task.Layout.DeleteEmptyDirs)
            {
                foreach (string folder in LogicalFolders(source))
                {
                    yield return (folder, true);
                }
            }
            foreach (var file in source.Scan.Files)
            {
                yield return (StoredPath(source, file), false);
            }
        }
    }

    // Validate the final logical names, including inherited files, after the scanner has
    // disambiguated explicit sources. A flattened folder can collide with another input.
    private static void ValidateStoredPaths(RunContext run)
    {
        bool archive = IsArchive(run.Task);
        bool mirror = run.BackupType == BackupTypes.Mirror;
        bool checkNames = archive || run.Sources.Count > 1 || (SeparateSets(run.Task) && HasDatabases(run.Task));
        if (!mirror && !checkNames)
        {
            return;
        }

        var entries = checkNames ? new Dictionary<string, bool>(PathNames.Comparer) : null;
        foreach (var (member, folder) in LogicalEntries(run))
        {
            run.Cancellation.ThrowIfCancellationRequested();
            if (mirror && FilePathMap.IsReservedMirrorPath(member))
            {
                throw new BackupException(Messages.Format(Messages.CopyPathCollision, member));
            }
            if (archive)
            {
                if (FilePathMap.IsUnix && !FilePathMap.PortableMember(member))
                {
                    throw new BackupException(Messages.Format(Messages.CopyPathArchiveCannotRepresent, member));
                }
                if (FilePathMap.IsReservedArchivePath(member))
                {
                    throw new BackupException(Messages.Format(Messages.CopyPathCollision, member));
                }
            }
            if (entries is not null)
            {
                FilePathMap.RegisterEntry(entries, member, folder);
            }
        }
    }

    /// <summary>Ordinary native sets remain readable by older clients. Names that v1 could interpret as the
    /// same path need an explicitly POSIX manifest, also when the physical spelling can be kept exactly.</summary>
    private void SelectUnixPathFormat(RunContext run)
    {
        if (!FilePathMap.IsUnix || IsArchive(run.Task) || !run.ActiveTargets.Any(t => t.Store is LocalStore))
        {
            return;
        }
        bool special = run.Task.Sources.Any(source => source.Path.Contains('\\', StringComparison.Ordinal));
        var portable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!special)
        {
            foreach (var (path, _) in LogicalEntries(run))
            {
                run.Cancellation.ThrowIfCancellationRequested();
                if (path.Contains('\\', StringComparison.Ordinal) || !SetManifest.IsSafeMappedPath(path) || !path.IsNormalized())
                {
                    special = true;
                    break;
                }
                for (string? item = path; !string.IsNullOrEmpty(item); item = Path.GetDirectoryName(item))
                {
                    if (portable.TryGetValue(item, out string? seen))
                    {
                        special = !string.Equals(seen, item, StringComparison.Ordinal);
                        break;
                    }
                    portable.Add(item);
                }
                if (special)
                {
                    break;
                }
            }
        }

        bool full = false;
        foreach (var target in run.ActiveTargets.Where(t => t.Store is LocalStore))
        {
            var parent = SeparateSets(run.Task)
                ? target.Sets.Find(s => string.Equals(s.Header.RunId, run.State.FullRunId, StringComparison.OrdinalIgnoreCase))?.Header
                : target.SharedManifest;
            target.MappedFormat = special || (run.BackupType != BackupTypes.Mirror && run.Task.Layout.ShortenIncompatiblePaths)
                || (run.BackupType != BackupTypes.Full && parent?.HasUnixPaths == true);
            full |= run.BackupType is BackupTypes.Incremental or BackupTypes.Differential && target.MappedFormat && parent?.HasUnixPaths != true;
        }
        if (full)
        {
            run.BackupType = _progress.BackupType = run.Result.BackupType = BackupTypes.Full;
            _log.Write(RunLogLevel.Info, Messages.FullBecauseUnixNames);
        }
    }

    private void PlanOutputPaths(RunContext run, Target target)
    {
        if (run.BackupType == BackupTypes.Mirror)
        {
            return;
        }
        if (target.PathLimits is not { } limits)
        {
            // Unmapped stores publish the manifest and the interrupted-write marker by
            // their literal names. Do not let either replace a user's file on that target.
            foreach (var (relative, _) in LogicalEntries(run))
            {
                run.Cancellation.ThrowIfCancellationRequested();
                if (FilePathMap.Reserved(relative))
                {
                    throw new IOException(Messages.Format(Messages.CopyPathCollision, relative));
                }
            }
            return;
        }
        var task = run.Task;
        foreach (string name in new[] { SetManifest.FileName, TemporaryNameExample, UnfinishedMarker.FileName })
        {
            if (limits.Problem(target.WriteFolder, name) is { } issue)
            {
                throw new IOException(Messages.Format(Messages.CopyPathProblem, name, issue));
            }
        }
        foreach (var dump in DumpsToTake(run))
        {
            string relative = LocalSetPath(dump.File!);
            if (FilePathMap.Problem(limits, target.WriteFolder, relative, false) is { } issue)
            {
                throw new IOException(Messages.Format(Messages.CopyPathProblem, relative, issue));
            }
        }

        target.MappedFormat |= task.Layout.ShortenIncompatiblePaths;
        if (target.MappedFormat && !SeparateSets(task) && (target.SharedManifest is { } own
            ? !string.Equals(own.TaskId, task.Id, StringComparison.OrdinalIgnoreCase)
            : target.Store.FileExists(target.Store.Combine(target.Root, SetManifest.FileName))))
        {
            throw new IOException(Messages.Format(Messages.CopyPathCollision, SetManifest.FileName));
        }
        // An existing shared tree owns its aliases, including those now claimed by new source files.
        if (!FilePathMap.IsUnix && !target.MappedFormat && target.Previous.Count == 0)
        {
            foreach (var (relative, folder) in LogicalEntries(run))
            {
                run.Cancellation.ThrowIfCancellationRequested();
                if (FilePathMap.Problem(limits, target.WriteFolder, relative, folder) is { } reason)
                {
                    throw new IOException(Messages.Format(Messages.CopyPathProblem, relative, reason));
                }
            }
            return;
        }

        bool Taken(string relative)
        {
            string full = target.CombineNative(target.WriteFolder, relative);
            return target.Store.FileExists(full) || target.Store.FolderExists(full);
        }
        FilePathMap Plan(FilePathLimits confirmed) => new(confirmed, target.WriteFolder, task.Layout.ShortenIncompatiblePaths,
            LogicalEntries(run), SeparateSets(task) ? null : Taken, target.Previous.Values, run.Cancellation);
        try
        {
            target.PathMap = Plan(limits);
        }
        catch (FilePathMap.DestinationSpellingConflict)
        {
            if (target.Store is not LocalStore local || !ConfirmUnixComparison(run, target, local, limits))
            {
                throw;
            }
            target.PathMap = Plan(target.PathLimits!);
        }
    }
}
