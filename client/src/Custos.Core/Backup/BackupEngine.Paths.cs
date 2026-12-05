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
        if (header?.FormatVersion != SetManifestHeader.MappedPathsVersion)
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
                if (file.InSet && limits.Problem(target.Root, file.PhysicalPath ?? file.Path) is not null)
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
        if (!run.Task.Layout.ShortenIncompatiblePaths || !run.ActiveTargets.Any(t => t.PathLimits is not null))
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
        target.MappedFormat && target.PathMap is not null && (error is PathTooLongException || error.HResult == unchecked((int)0x800700CE));

    private static string OverflowPath(Target target, string logical, bool isDirectory) =>
        target.Store.Combine(target.WriteFolder, target.PathMap!.Overflow(logical, isDirectory));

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

    private static void PlanOutputPaths(RunContext run, Target target)
    {
        if (run.BackupType == BackupTypes.Mirror || target.PathLimits is not { } limits)
        {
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

        IEnumerable<(string Path, bool IsDirectory)> Entries()
        {
            foreach (var source in run.Sources.Where(s => s.Scan is { Found: true }))
            {
                if (!source.Scan!.IsFile && !task.Layout.DeleteEmptyDirs)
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

        target.MappedFormat = task.Layout.ShortenIncompatiblePaths;
        // An existing shared tree owns its aliases, including those now claimed by new source files.
        if (!target.MappedFormat && target.Previous.Count == 0)
        {
            foreach (var (relative, folder) in Entries())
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
            string full = target.Store.Combine(target.WriteFolder, relative);
            return target.Store.FileExists(full) || target.Store.FolderExists(full);
        }
        target.PathMap = new FilePathMap(limits, target.WriteFolder, target.MappedFormat, Entries(),
            SeparateSets(task) ? null : Taken, target.Previous.Values, run.Cancellation);
    }
}
