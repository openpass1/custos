using System.Security.Cryptography;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Backup;

public sealed partial class BackupEngine
{
    // The persisted task only has a reference. The agent must have materialized the approved inputs for this run.
    private static void CheckApplicationInputs(RunContext run)
    {
        var task = run.Task;
        if (CustosEdition.IsLegacy || !OperatingSystem.IsLinux() || !ApplicationSetCheck.Supported(task.Application)
            || ApplicationPolicy.RequiresManualApproval(task.Application)
                && (run.Request.ApplicationGuard is null || run.Request.Trigger != RunTriggers.Manual
                    || task.Schedule is not { Type: ScheduleTypes.Manual, CatchUp: false })
            || task.BackupType != BackupTypes.Full || IsArchive(task) || !SeparateSets(task)
            || !task.Layout.KeepTopDir || task.Layout.DeleteEmptyDirs
            || task.Filters is not { Include.Count: 0, Exclude.Count: 0, ExcludeDirs.Count: 0, SkipTemp: false, SkipHidden: false, SkipSystem: false }
            || task.Sources.Count == 0 || task.Sources.Any(s => s.Kind is not (SourceKinds.Folder or SourceKinds.File)
                || !s.Recursive || !Path.IsPathFullyQualified(s.Path) || PathVariables.HasVariables(s.Path)
                || !run.Request.ApplicationPaths.TryGetValue(s.Path, out string? kind) || kind != s.Kind)
            || run.Request.ApprovedTargets?.Matches(task.Destinations) != true
            || task.Events.Pre.Count != 0 || task.Events.Post.Count != 0
            || task.DbServers is not [{ AllDatabases: false, Include.Count: 1, Exclude.Count: 0 } server]
            || !DbEngines.IsSqlDump(server.Engine) || PathVariables.HasVariables(server.BinDir))
        {
            throw new BackupException(Messages.CopyIncomplete);
        }
    }

    private static void CheckApplicationLinks(RunContext run)
    {
        foreach (var (link, target) in run.Request.ApplicationLinks)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(link) || !Path.IsPathFullyQualified(target)
                || Directory.ResolveLinkTarget(link, returnFinalTarget: true)?.FullName != target || !Directory.Exists(target))
            {
                throw new BackupException(Messages.Format(Messages.RestorePathLink, link));
            }
        }
    }

    private static void CheckOmittedEntry(RunContext run, string path, bool link)
    {
        if (!link || !run.Request.ApplicationLinks.TryGetValue(path, out string? target)
            || !run.Task.Sources.Exists(source => IsSameOrBelow(target, source.Path)))
        {
            throw new BackupException(Messages.Format(Messages.SourceEntryUnreadable, path, Messages.SourceNotRegular));
        }
    }

    private static void CheckApplicationCoverage(RunContext run, bool copied)
    {
        CheckApplicationLinks(run);
        if (run.SourceErrors != 0 || run.UnreadableFolders != 0 || run.DbErrors != 0 || run.Dumps.Count != 2
            || !run.Dumps.Exists(dump => dump.Database == run.Task.DbServers[0].Include[0])
            || run.Result.Warnings != 0 || run.FailedFiles != 0 || run.Vanished.Count != 0
            || (copied && (run.Copied.Count != run.ToCopy.Count || run.Dumps.Any(d => d.Ok != true || !d.InSet))))
        {
            throw new BackupException(run.Result.ErrorMessage ?? Messages.CopyIncomplete);
        }

        // The planner collapses overlapping sources. Still require every approved child (e.g. wp-config.php)
        // to be present in the scan, and after copying require it to have actually been read.
        foreach (var (path, kind) in run.Request.ApplicationPaths)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            bool present = kind switch
            {
                SourceKinds.File => copied ? run.Copied.ContainsKey(path) : run.ToCopy.Exists(item => item.File.OriginalPath == path),
                SourceKinds.Folder => run.Sources.Exists(source => source.Scan is { IsFile: false } scan
                    && (source.Source.Path == path || (IsSameOrBelow(path, source.Source.Path)
                        && scan.Folders.Contains(Path.GetRelativePath(source.Source.Path, path), StringComparer.Ordinal)))),
                _ => false,
            };
            if (!present)
            {
                throw new BackupException(Messages.Format(Messages.SourceNotFound, path));
            }
        }
        // Stop before any destination publishes a set if the offline layout changed
        // while the dumps or the files were being read.
        if (copied)
        {
            run.Request.ApplicationGuard?.Invoke(run.Cancellation);
            run.Cancellation.ThrowIfCancellationRequested();
        }
    }

    private string WriteApplicationSet(RunContext run, Target target, SetManifestHeader header, IEnumerable<ManifestFile> files)
    {
        // The digest belongs to the exact bytes emitted by the engine, never to a replacement on the destination.
        string? digest = null;
        NoteNewCheck(run, target, target.SetName, () =>
        {
            try
            {
                if (target.Refused.Count != 0 || !ApplicationSetCheck.Complete(target.WriteFolder, header, files, run.Pause, run.Cancellation))
                {
                    throw new BackupException(Messages.CopyIncomplete);
                }

                string path = target.Store.Combine(target.WriteFolder, SetManifest.FileName);
                using (var writer = target.Store.BeginWrite(path, TempSuffix, StoreWriteMode.Stream))
                {
                    writer.Durable = true;
                    using var hash = SHA256.Create();
                    using (var stream = new CryptoStream(writer.Stream, hash, CryptoStreamMode.Write, leaveOpen: true))
                    {
                        SetManifest.Write(stream, header, files);
                    }
                    digest = SetManifest.ToHex(hash.Hash!);
                    writer.Commit();
                }

                using var saved = ApplicationFiles.Open(path);
                if (!ApplicationSetCheck.Matches(saved, saved.Length, digest, null, new byte[128 * 1024], run.Pause, run.Cancellation))
                {
                    throw new BackupException(Messages.VerifyContentDiffers);
                }
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.VerifyNewOk, target.Label));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupException)
            {
                throw new BackupException(Messages.Format(Messages.VerifyNewFailed, target.Label, ex.Message), ex);
            }
        });
        return digest!;
    }
}
