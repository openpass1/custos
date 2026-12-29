using Custos.Core.Archives;
using Custos.Core.Model;

namespace Custos.Core.Backup;

public sealed partial class BackupEngine
{
    // The change index records the original path once, but restoration looks up names
    // inside the set. A changed layout or a relaxed folder filter can introduce a new
    // name for a file whose contents have not changed. Only consult the manifests when
    // roots overlap or the source-to-target mapping has changed.
    private HashSet<string>? InputsToRefresh(RunContext run, out bool overlap)
    {
        overlap = false;
        if (run.BackupType is not (BackupTypes.Incremental or BackupTypes.Differential)
            || run.Sources.Count == 0 || !SeparateSets(run.Task) && !IsArchive(run.Task))
        {
            return null;
        }

        var sources = run.Sources.Where(s => s.Scan is { Found: true }).ToList();
        var mappings = sources.Select(s => (s.Source.Path, s.Target)).ToHashSet();
        // The scanner strips all trailing separators. Normalize before walking parent
        // directories so that, for example, Docs/// also covers Docs/record.txt.
        var roots = sources.Select(s => NormalizeLocalPath(s.Source.Path)).ToHashSet(PathNames.Comparer);
        overlap = roots.Count != sources.Count || roots.Any(HasAncestor);
        string? parentId = run.BackupType == BackupTypes.Incremental ? run.State.LastRunId : run.State.FullRunId;
        HashSet<string>? refresh = null;
        foreach (var target in run.ActiveTargets)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            var parent = target.Sets.Find(s => string.Equals(s.Header.RunId, parentId, StringComparison.OrdinalIgnoreCase));
            var names = parent?.Header.Sources.Select(s => (s.Path, s.Target)).ToHashSet();
            // The state index cannot tell that one of two names has been removed. Compare
            // against the latest recovery point even when inheriting from the original full.
            var last = run.BackupType == BackupTypes.Incremental ? parent
                : target.Sets.Find(s => string.Equals(s.Header.RunId, run.State.LastRunId, StringComparison.OrdinalIgnoreCase));
            if (last is not null)
            {
                run.StoredNamesChanged |= last.Header.FileCount != run.Result.SourceFiles ||
                    !mappings.SetEquals(last.Header.Sources.Select(s => (s.Path, s.Target)));
            }
            if (!overlap && names is not null && names.SetEquals(mappings))
            {
                continue;
            }

            try
            {
                if (parent is null || names is null)
                {
                    throw new InvalidDataException(Messages.CopyIncomplete);
                }
                var previous = RestoreEngine.InheritableNames(new RestoreRequest
                {
                    Set = parent, Sets = target.Sets,
                    Access = run.Access?.WithStore(target.Store) ?? new ArchiveAccess(_platform.Archives, null, target.Store),
                }, run.Cancellation);
                foreach (var source in sources)
                {
                    bool mapped = names.Contains((source.Source.Path, source.Target));
                    foreach (var file in source.Scan!.Files)
                    {
                        run.Cancellation.ThrowIfCancellationRequested();
                        if (!mapped || !previous.Contains(StoredPath(source, file)))
                        {
                            (refresh ??= new(PathNames.Comparer)).Add(file.OriginalPath);
                        }
                    }
                }
            }
            catch (Exception ex) when (ManifestReadFailed(ex))
            {
                run.BackupType = _progress.BackupType = run.Result.BackupType = BackupTypes.Full;
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.FullBecauseChain, target.Label));
                return null;
            }
        }
        return refresh;

        bool HasAncestor(string path)
        {
            for (string? parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            {
                if (roots.Contains(parent))
                {
                    return true;
                }
            }
            return false;
        }
    }

    // Two filters can leave the same number of aliases for the same original files,
    // but different names inside the set. Only an otherwise quiet differential can
    // miss that change: increments already compare against the most recent manifest.
    private static bool FilteredNamesChanged(RunContext run)
    {
        if (run.BackupType != BackupTypes.Differential || run.State.LastRunId == run.State.FullRunId
            || run.StoredNamesChanged || run.ToCopy.Count != 0 || HasDatabases(run.Task))
        {
            return false;
        }

        var current = run.Sources.Where(s => s.Scan is { Found: true })
            .SelectMany(s => s.Scan!.Files.Select(f => StoredPath(s, f))).ToHashSet(StringComparer.Ordinal);
        foreach (var target in run.ActiveTargets)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            var last = target.Sets.Find(s => string.Equals(s.Header.RunId, run.State.LastRunId, StringComparison.OrdinalIgnoreCase));
            try
            {
                if (last is null || !current.SetEquals(SetCatalog.ReadManifest(last, run.Access, target.Store).Files
                        .Where(f => !f.IsDirectory).Select(f => f.Path)))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ManifestReadFailed(ex))
            {
                // The latest differential is not part of this restore chain.
                return true;
            }
        }
        return false;
    }

    private static bool ManifestReadFailed(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or ArchiveException or System.Text.Json.JsonException or FormatException or NotSupportedException;
}
