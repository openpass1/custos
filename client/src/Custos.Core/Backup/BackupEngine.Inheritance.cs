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
        if (run.BackupType is not (BackupTypes.Incremental or BackupTypes.Differential) || run.Sources.Count == 0)
        {
            return null;
        }

        var sources = run.Sources.Where(s => s.Scan is { Found: true }).ToList();
        var mappings = sources.Select(s => (s.Source.Path, s.Target)).ToHashSet();
        // The scanner strips all trailing separators. Normalize before walking parent
        // directories so that, for example, Docs/// also covers Docs/record.txt.
        var roots = sources.Select(s => NormalizeLocalPath(s.Source.Path)).ToHashSet(PathNames.Comparer);
        overlap = roots.Count != sources.Count || roots.Any(HasAncestor);
        bool shared = !SeparateSets(run.Task) && !IsArchive(run.Task);
        string? parentId = run.BackupType == BackupTypes.Incremental ? run.State.LastRunId : run.State.FullRunId;
        HashSet<string>? refresh = null;
        foreach (var target in run.ActiveTargets)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            var parent = shared
                ? target.SharedManifest is { } header ? new StoredSet(target.Root, header) : null
                : target.Sets.Find(s => string.Equals(s.Header.RunId, parentId, StringComparison.OrdinalIgnoreCase));
            var names = parent?.Header.Sources.Select(s => (s.Path, s.Target)).ToHashSet();
            // The state index cannot tell that one of two names has been removed. Compare
            // against the latest recovery point even when inheriting from the original full.
            var last = shared || run.BackupType == BackupTypes.Incremental ? parent
                : target.Sets.Find(s => string.Equals(s.Header.RunId, run.State.LastRunId, StringComparison.OrdinalIgnoreCase));
            if (last is not null)
            {
                run.StoredNamesChanged |= last.Header.FileCount != run.Result.SourceFiles ||
                    !mappings.SetEquals(last.Header.Sources.Select(s => (s.Path, s.Target)));
            }
            try
            {
                if (parent is null || names is null)
                {
                    throw new InvalidDataException(Messages.CopyIncomplete);
                }
                // A previous layout change can be hidden behind several increments
                // that inherited the same missing name. Inspect only cached headers
                // on a stable, non-overlapping chain.
                var chain = shared ? null : SetCatalog.RestoreChain(target.Sets, parent);
                if (!overlap && names.SetEquals(mappings) && (chain is null ||
                    chain.All(s => mappings.SetEquals(s.Header.Sources.Select(m => (m.Path, m.Target))))))
                {
                    continue;
                }

                // An in-place manifest lists the current names even when the previous
                // run did not rewrite their bytes. It has no separate chain of owners.
                var previous = chain is null
                    ? SetCatalog.ReadManifest(parent, null, target.Store).Files.Where(f => !f.IsDirectory)
                        .Select(f => f.Path).ToHashSet(StringComparer.Ordinal)
                    : RestoreEngine.InheritableNames(chain, run.Access?.WithStore(target.Store)
                        ?? new ArchiveAccess(_platform.Archives, null, target.Store), run.Cancellation);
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
        if (run.BackupType != BackupTypes.Differential || !SeparateSets(run.Task) && !IsArchive(run.Task)
            || run.State.LastRunId == run.State.FullRunId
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
