using Custos.Core.Destinations;

namespace Custos.Core.Backup;

public sealed partial class RestoreEngine
{
    /// <summary>Plan the ordinary restore without publishing files, probing writes or generating a run log.
    /// A later Run independently reopens the chain. No decisions from this preview are cached as authority.</summary>
    public RecoveryPlan Preview(RestoreRequest request, CancellationToken cancellationToken)
    {
        var layout = PrepareRestore(request, preview: true, cancellationToken);
        request = layout.Request;
        var header = request.Set.Header;
        var examples = new List<RecoveryExample>();
        var dumps = new List<RecoveryDump>();
        var problems = new List<string>();
        bool incomplete = layout.Result.SourceIncomplete || SetCatalog.IsIncomplete(header);
        long conflicts = layout.Result.FilesFailed;
        long skipped = 0;
        if (layout.LegacyChain)
        {
            problems.Add(Messages.RestoreLegacyChain);
        }
        if (layout.OriginalNetworkPath)
        {
            problems.Add(Messages.RecoveryOriginalNetwork);
        }
        string? dumpRoot = request.DumpsFolder ?? request.TargetFolder;
        if (dumpRoot is null && header.Databases.Exists(database => !string.IsNullOrEmpty(database.File)))
        {
            problems.Add(Messages.RestoreDumpsNoFolder);
        }

        request.WriteSession.Run(() =>
        {
            foreach (var (root, path) in layout.Directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!CanPlace(root, path, directory: true))
                {
                    conflicts++;
                }
            }
            foreach (var (set, files) in layout.Work)
            {
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (file.Database is not null)
                    {
                        continue;
                    }
                    var state = InspectTarget(file);
                    if (!state.Available)
                    {
                        conflicts++;
                        continue;
                    }
                    if (state.Skip)
                    {
                        skipped++;
                    }
                    if (examples.Count < 10)
                    {
                        examples.Add(new(set.Header.SetName, file.File.Path, file.Destination, state.Skip));
                    }
                }
            }

            var exports = layout.Dumps.ToDictionary(dump => dump.Database!);
            foreach (var database in header.Databases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool? complete = string.IsNullOrEmpty(database.Error) ? database.Ok : false;
                if (!exports.TryGetValue(database, out var item))
                {
                    dumps.Add(new(database.Engine, database.Name, database.File, null, false, complete));
                    continue;
                }
                var state = InspectTarget(item);
                if (complete == false && state.Available && !state.Skip)
                {
                    // The normal name is tested first, just as in Wanted. The old restore mode can
                    // still salvage a partial SQL export under a separate, unambiguous warning name.
                    item = item with { Destination = IncompletePath(item.Destination) };
                    state = InspectTarget(item);
                }
                if (!state.Available)
                {
                    conflicts++;
                }
                dumps.Add(new(database.Engine, database.Name, database.File, state.Available ? item.Destination : null,
                    state.Skip, complete));
            }
        });
        if (request.Receipt is not null && (conflicts != 0 || skipped != 0 || dumps.Exists(dump => dump.Skipped)))
        {
            throw new InvalidDataException(Messages.RecoveryTarget);
        }
        return new RecoveryPlan(header, layout.Chain, request.TargetFolder, dumpRoot, request.Existing,
            request.Receipt is not null, layout.FilesSelected, skipped, conflicts, incomplete, examples, dumps, problems);

        (bool Available, bool Skip) InspectTarget(Planned file)
        {
            try
            {
                if (!CanPlace(file.CheckedRoot, file.Destination, directory: false))
                {
                    return (false, false);
                }
                bool skip = ShouldSkip(request, file);
                if (!skip && file.Database?.Engine == Model.DbEngines.Sqlite && HasSqliteSidecar(file.Destination))
                {
                    return (false, false);
                }
                return (true, skip);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (false, false);
            }
        }
    }

    private static bool CanPlace(string? checkedRoot, string path, bool directory)
    {
        try
        {
            if (checkedRoot is not null)
            {
                SetManifest.CheckLocalPath(checkedRoot, path);
            }
            if (directory ? File.Exists(path) : Directory.Exists(path))
            {
                return false;
            }
            // A missing output folder is normal. An ordinary file occupying an ancestor is a conflict.
            for (string? parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            {
                if (Directory.Exists(parent))
                {
                    break;
                }
                if (File.Exists(parent))
                {
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // RestoreChain already rejects ambiguous predecessors. A selected full or terminal set can also
    // have a second copy with the same run ID. Never silently choose between two such sets.
    private static void RequireUniqueRuns(RestoreRequest request, List<StoredSet> chain)
    {
        var wanted = chain.Select(set => set.Header.RunId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var set in request.Sets)
        {
            if (string.Equals(request.Set.Header.TaskId, set.Header.TaskId, StringComparison.OrdinalIgnoreCase)
                && wanted.Contains(set.Header.RunId) && !found.Add(set.Header.RunId))
            {
                throw new InvalidDataException(Messages.RecoveryUnverified);
            }
        }
    }

    private static bool NetworkName(string path) => BackupEngine.IsNetworkPath(path)
        || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    private static void RequireRecoveryTarget(RestoreRequest request)
    {
        if (request.Existing != RestoreExisting.Skip || request.DumpsFolder is not null
            || request.TargetFolder is not { Length: > 0 } target || !Path.IsPathFullyQualified(target)
            || NetworkName(target))
        {
            throw new InvalidDataException(Messages.RecoveryTarget);
        }
        try
        {
            if (request.Access.Store is LocalStore)
            {
                string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
                // Retention can remove a whole set. A sibling outside all set folders is safe even
                // when the user selected an entire disk as the storage location.
                if (request.Sets.Append(request.Set).Any(set => set.Storage == SetStorage.Folder
                    && InsideStorage(destination, set.Location)))
                {
                    throw new InvalidDataException(Messages.RecoveryTarget);
                }
            }
            request.WriteSession.Run(() =>
            {
                if (OperatingSystem.IsLinux())
                {
                    ApplicationFiles.RequireDirectory(target);
                }
                CheckRecoveryPath(request, target);
                if ((OperatingSystem.IsWindows() ? WindowsFileVolume.Read(target).Network : UnixFileVolume.Read(target).Mount.Network)
                    || Directory.EnumerateFileSystemEntries(target).Any())
                {
                    throw new InvalidDataException(Messages.RecoveryTarget);
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException(Messages.RecoveryTarget, ex);
        }
    }

    private static bool InsideStorage(string destination, string folder)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return string.Equals(destination, root, PathNames.Comparison)
            || destination.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                PathNames.Comparison);
    }

    // Check ancestors of the chosen root as well as components below it. Recheck at temporary-file
    // creation and before publication, since archive extraction or a remote download can take minutes.
    private static void CheckRecoveryPath(RestoreRequest? request, string path)
    {
        if (request?.Receipt is not null)
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.TargetFolder!));
            SetManifest.CheckLocalPath(Path.GetPathRoot(root)!, root);
            SetManifest.CheckLocalPath(root, path);
        }
    }
}
