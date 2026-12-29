using Custos.Core.Model;

namespace Custos.Core.Backup;

public sealed partial class BackupEngine
{
    // Hash only the bytes supplied by this run, never a copy subsequently read back from the destination.
    // Check coverage while the manifest is being written: 7z can request it before reading some of its inputs.
    private static string? WriteRecoveryManifest(RunContext run, Stream output, SetManifestHeader header, IEnumerable<ManifestFile> files)
    {
        if (!KeepsSeparateSets(run.Task) || run.Remote is not null || run.Request.Snapshot is not null
            || run.Request.WorkspaceDatabaseGuard is not null || run.Task.Application is not null)
        {
            SetManifest.Write(output, header, files);
            return null;
        }

        var coverage = new RecoveryCoverage(header);
        using var hash = new HashingStream { ForwardTo = output };
        SetManifest.Write(hash, header, ObservedFiles());
        return coverage.Complete && hash.Length is > 0 and <= RecoveryCheck.MaxManifestBytes ? hash.Finish() : null;

        IEnumerable<ManifestFile> ObservedFiles()
        {
            foreach (var file in files)
            {
                coverage.Add(file);
                yield return file;
            }
        }
    }

    // The writer and all volumes must have committed and no check of this destination's new set may have failed.
    // Another destination can fail independently, so use the name and header of this specific published set.
    private static void AddRecoveryReceipt(RunContext run, Target target)
    {
        if (target.RecoverySha256 is not { } digest || target.NewSet is not { } set
            || run.SourceErrors > 0 || run.FailedFiles > 0 || run.Vanished.Count > 0)
        {
            return;
        }

        var header = set.Header;
        string? previous = header.BackupType == BackupTypes.Differential ? header.ParentFullRunId : header.PreviousRunId;
        if (header.BackupType != BackupTypes.Full && string.IsNullOrEmpty(previous))
        {
            return;
        }

        var receipt = new RecoveryReceipt(header.TaskId, header.RunId, target.Destination.Id, header.SetName,
            set.Format ?? "folder", digest, previous);
        try
        {
            RecoveryFile.ValidateSet(receipt);
        }
        catch (InvalidDataException)
        {
            // A legacy ID or set name outside the portable format must not change the backup outcome.
            return;
        }
        run.Result.RecoveryReceipts.Add(receipt);
    }
}
