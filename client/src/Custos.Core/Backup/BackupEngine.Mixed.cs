namespace Custos.Core.Backup;

public sealed partial class BackupEngine
{
    // Only staged sets can be rejected without having already overwritten the old files.
    // A snapshot freezes a filesystem view, but it does not coordinate the DB transaction.
    private void PrepareMixedSources(RunContext run)
    {
        if (!HasDatabases(run.Task) || run.Sources.Count == 0 || IsRemote(run.Task)
            || (!SeparateSets(run.Task) && !IsArchive(run.Task)))
        {
            return;
        }

        // Hash the selected inputs before SQL, then compare the bytes actually copied.
        // Size and mtime alone can miss an attachment replaced during the dump.
        var before = new Dictionary<string, string>(run.ToCopy.Count, PathNames.Comparer);
        byte[] buffer = new byte[BufferSize];
        foreach (var (context, file) in run.ToCopy)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            string digest = MixedSourceDigest(run, context, file, buffer);
            if (!before.TryAdd(file.OriginalPath, digest) && before[file.OriginalPath] != digest)
            {
                throw new BackupException(Messages.MixedSourceChanged);
            }
        }
        _progress.CurrentFile = null;
        run.MixedSourceHashes = before;
    }

    private string MixedSourceDigest(RunContext run, SourceContext context, ScannedFile file, byte[] buffer)
    {
        _progress.CurrentFile = file.OriginalPath;
        int retries = Math.Clamp(run.Task.Copy.ReadRetries, 0, 5);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var input = run.Task.Application is null
                    ? OpenSourceFile(context, file, 1) : Lowered(ApplicationFiles.Open(file.ReadPath));
                using var hash = new HashingStream();
                while (hash.Length <= file.Size)
                {
                    Report(force: false);
                    run.Pause.WaitWhilePaused(run.Cancellation);
                    run.Cancellation.ThrowIfCancellationRequested();
                    int read = input.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                    {
                        break;
                    }
                    hash.Write(buffer, 0, read);
                }
                if (hash.Length != file.Size)
                {
                    throw new BackupException(Messages.MixedSourceChanged);
                }
                return hash.Finish();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < retries)
            {
                _log.Write(RunLogLevel.Detail, Messages.Format(Messages.FileRetry, file.OriginalPath, ex.Message));
                Delay(run);
            }
        }
    }

    private static void RememberCopied(RunContext run, ScannedFile file, string hash)
    {
        // Overlapping sources can copy the same path more than once. Keep any mismatch
        // until publication rather than throwing across a native archive callback.
        if (run.MixedSourceHashes is { } before && before.TryGetValue(file.OriginalPath, out var expected) && expected != hash)
        {
            run.MixedSourceChanged = true;
        }
        run.Copied[file.OriginalPath] = hash;
    }

    private void CheckMixedSources(RunContext run)
    {
        if (run.MixedSourceHashes is not { } before)
        {
            return;
        }
        // A successful read of one name cannot compensate for a failed read of the same
        // source through a different entry. Copied is indexed by the original path.
        if (run.MixedSourceChanged || run.Vanished.Count != 0 || run.FailedFiles != 0 ||
            before.Keys.Any(path => !run.Copied.ContainsKey(path)))
        {
            throw new BackupException(Messages.MixedSourceChanged);
        }

        // A newly created document would have no copied digest. Reuse the original filter,
        // mount policy, application link checks, snapshot mapping and source credentials.
        var filter = new FileFilter(run.Task.Filters);
        var excluded = ExcludedDestinations(run);
        byte[]? buffer = null;
        for (int i = 0; i < run.Sources.Count; i++)
        {
            var context = run.Sources[i];
            if (context.Scan is not { Found: true } scan)
            {
                continue;
            }
            run.Cancellation.ThrowIfCancellationRequested();
            var current = ScanSource(run, context, i, filter, excluded, checking: true);
            if (!current.Found || current.IsFile != scan.IsFile || !scan.Folders.SequenceEqual(current.Folders, StringComparer.Ordinal)
                || !scan.Files.Select(f => (f.RelativePath, f.Size, f.LastWriteUtc))
                    .SequenceEqual(current.Files.Select(f => (f.RelativePath, f.Size, f.LastWriteUtc))))
            {
                throw new BackupException(Messages.MixedSourceChanged);
            }

            // Inherited files have no copy pass. Also re-read selected files for 7z:
            // the SDK may request a file before it has consumed the database stream.
            // A replacement in between is invisible to a final metadata-only walk.
            foreach (var file in scan.Files)
            {
                bool selected = before.TryGetValue(file.OriginalPath, out var expected);
                if (selected && run.Task.Archive.Format != Model.ArchiveFormats.SevenZip)
                {
                    continue;
                }
                expected ??= file.ComparedSha256;
                if (expected is not null && MixedSourceDigest(run, context, file, buffer ??= new byte[BufferSize]) != expected)
                {
                    throw new BackupException(Messages.MixedSourceChanged);
                }
            }
        }
        _progress.CurrentFile = null;
    }
}
