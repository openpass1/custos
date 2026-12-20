using Custos.Core.Destinations;

namespace Custos.Core.Backup;

public sealed partial class BackupEngine
{
    private const long DestinationReserve = 1024 * 1024;

    // The peer cannot predict the final size. Count actual output, after ZIP compression or across
    // all dumps, the tar and the manifest. A refreshed measurement can reduce the budget but must
    // not give back bytes still buffered by the writer. Unknown space is not evidence of a full disk.
    private sealed class SnapshotSpace(Target target, long? available)
    {
        private const int Interval = 16 * 1024 * 1024;
        private long? _remaining = available;
        private int _untilRefresh = Interval;

        public bool Insufficient { get; private set; }

        public void Recheck() => BeforeWrite(0, refresh: true);

        public void BeforeWrite(int count, bool refresh = false)
        {
            if (refresh || count > _untilRefresh)
            {
                if (FreeSpace(target) is { } free && (_remaining is null || _remaining > free))
                {
                    _remaining = free;
                }
                _untilRefresh = Interval;
            }
            if (_remaining < DestinationReserve + count)
            {
                Insufficient = true;
                throw new IOException(Messages.HelperDestinationFull);
            }
            _remaining -= count;
            _untilRefresh -= count;
        }
    }

    // An uncommitted first set looks exactly like lost local history on the next run. Do not
    // expose one when a destination failed before publication. Later runs retain their baseline.
    private bool StopIncompleteFirstSnapshot(RunContext run)
    {
        if (run.Request.Snapshot is null || run.State.LastRunId is not null || !run.Targets.Any(t => t.Failed))
        {
            return false;
        }
        foreach (var target in run.ActiveTargets.Where(t => !t.Completed))
        {
            FailTarget(run, target, Messages.CopyIncomplete);
        }
        return true;
    }

    private bool SnapshotPublicationReady(RunContext run, List<ManifestFile>? files = null, DateTimeOffset finished = default)
    {
        if (run.Request.Snapshot is null)
        {
            return true;
        }
        if (StopIncompleteFirstSnapshot(run))
        {
            return false;
        }

        // Verify every destination before committing any of them. A remote read can fail
        // even when the local copy and its free-space checks have already passed.
        foreach (var target in run.ActiveTargets)
        {
            try
            {
                if (files is null)
                {
                    VerifyNewArchive(run, target);
                    continue;
                }

                VerifyNewFolder(run, target);
                if (target.SnapshotSpace is { } space)
                {
                    // Charge the local manifest too. Leave remote manifests to the publication
                    // pass, since some providers expose an object as soon as its writer closes.
                    run.Request.SnapshotGuard?.Invoke();
                    var header = FolderHeader(run, target, files, finished, SetStatus(run));
                    var store = target.Store;
                    var writer = store.BeginWrite(store.Combine(target.WriteFolder, SetManifest.FileName), TempSuffix, StoreWriteMode.Stream);
                    target.SnapshotManifest = (writer, header);
                    writer.Durable = true;
                    using var output = new PartStream(writer.Stream, writer, space);
                    SetManifest.Write(output, header, files);
                }
            }
            catch (BackupException ex)
            {
                FailTarget(run, target, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                FailTarget(run, target, Messages.Format(Messages.DestinationWriteFailed, target.Label, ex.Message));
            }
        }

        // Verification of another drive may take hours. Check the entire first batch after
        // staging. Each local destination is also checked immediately before its own rename.
        if (run.State.LastRunId is null && run.Targets.Count > 1)
        {
            foreach (var target in run.ActiveTargets)
            {
                try
                {
                    target.SnapshotSpace?.Recheck();
                }
                catch (IOException ex)
                {
                    FailTarget(run, target, Messages.Format(Messages.DestinationWriteFailed, target.Label, ex.Message));
                }
            }
        }
        return !StopIncompleteFirstSnapshot(run);
    }
}
