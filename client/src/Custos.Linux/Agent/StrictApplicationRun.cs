using System.Runtime.InteropServices;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Service.Platform;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Agent;

/// <summary>One physical point in time for every destination. No database dumps, file engine or live fallback.</summary>
internal static partial class StrictApplicationRun
{
    internal delegate Task Capture(string output, Action<string> mounted, CancellationToken token);

    internal static Task<BackupResult> RunAsync(PreparedApplication plan, string runId, IRunLog log,
        Action<BackupProgress> progress, CancellationToken token) =>
        CaptureAndDeliverAsync(plan, runId, log, progress,
            path => SameMount(plan, path, MountTable.Read()) && StrictApplicationPlanner.PrivateDirectory(path), token);

    internal static Task<BackupResult> CaptureAndDeliverAsync(PreparedApplication plan, string runId, IRunLog log,
        Action<BackupProgress> progress, Func<string, bool> current, CancellationToken token)
    {
        var strict = plan.Strict!;
        var source = strict.Source;
        return DeliverAsync(plan, runId, log, progress,
            (output, mounted, ct) => StrictLvmSnapshot.CaptureAsync(source.Volume!, source.Extents,
                source.Mount.FileSystem, strict.Roots, output, ct, confirmLayout: mounted, expectedOriginUuid: strict.OriginUuid),
            current, token);
    }

    internal static bool SameMount(PreparedApplication plan, string path, MountTable mounts) =>
        plan.Mounts.TryGetValue(path, out var expected) && expected is [var original]
        && mounts.Of(path) is { } current && SourceMounts.Describe(current) == original && !mounts.Below(path).Any();

    internal static async Task<BackupResult> DeliverAsync(PreparedApplication plan, string runId, IRunLog log,
        Action<BackupProgress> progress, Capture capture, Func<string, bool> current, CancellationToken token)
    {
        var strict = plan.Strict!;
        var task = plan.Task;
        var app = task.Application!;
        if (!StrictSet.Supports(app) || !plan.Targets.Matches(task.Destinations))
        {
            return new BackupResult { BackupType = BackupTypes.Full, Status = RunStatuses.Error, Errors = 1, ErrorMessage = LinuxStrings.AppStrictDestinationError };
        }
        string prefix = app.Version == 1 ? "custos-carbonio" : "custos-application";
        string set = $"{prefix}-{Guid.Parse(runId):N}";
        var result = new BackupResult { BackupType = BackupTypes.Full, SetName = set };
        var stages = new List<Stage>();
        bool capturing = false;
        try
        {
            foreach (var target in plan.Targets.Copy())
            {
                token.ThrowIfCancellationRequested();
                Require(target.Path);
                stages.Add(new Stage(target, set));
            }

            var first = stages[0];
            capturing = true;
            Phase(BackupPhases.Vss);
            DateTimeOffset? captured = null;
            await capture(Path.Combine(first.Path, StrictSet.ArchiveName), root =>
            {
                captured = DateTimeOffset.UtcNow;
                strict.ConfirmLayout(root, token);
                Require(first.Target.Path);
                Phase(BackupPhases.Copy);
            }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (captured is null)
            {
                throw new IOException("Missing snapshot confirmation.");
            }

            capturing = false;
            Require(first.Target.Path);
            Phase(BackupPhases.Verify);
            var metadata = new StrictMetadata(app.Kind, task.Id, app.PlanId, runId, captured.Value, strict.OriginUuid,
                strict.Source.Mount.FileSystem, strict.Roots, strict.Components) { Capture = app.Capture };
            string digest = StrictSet.Seal(first.Path, metadata, token, out long entries);
            long bytes = new FileInfo(Path.Combine(first.Path, StrictSet.ArchiveName)).Length;
            result.SourceFiles = entries;
            log.Write(RunLogLevel.Info, $"{set}  SHA-256 ({StrictSet.ManifestName}) = {digest}");

            // Write replicas from the sealed bytes, never take another snapshot. Validate every replica
            // against the same digest before publishing the first one.
            foreach (var stage in stages)
            {
                token.ThrowIfCancellationRequested();
                if (stage != first)
                {
                    Require(first.Target.Path);
                    Require(stage.Target.Path);
                    Phase(BackupPhases.Copy);
                    foreach (string file in StrictSet.Files)
                    {
                        using var input = MonitorRestoreFiles.OpenSource(first.Path, Path.Combine(first.Path, file));
                        using var output = new FileStream(Path.Combine(stage.Path, file), new FileStreamOptions
                        {
                            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite, Options = FileOptions.Asynchronous,
                        });
                        await input.CopyToAsync(output, token).ConfigureAwait(false);
                        output.Flush(flushToDisk: true);
                    }
                }
                Require(stage.Target.Path);
                Phase(BackupPhases.Verify);
                bool ok = StrictSet.Check(stage.Path, task.Id, app, digest, token) == "verified";
                if (!ok)
                {
                    result.Verify.Checks.Add(new SetCheck(stage.Target.Id, set, Ok: false, runId));
                    throw new InvalidDataException("Staged archive verification failed.");
                }
            }

            foreach (var stage in stages)
            {
                Require(stage.Target.Path);
            }
            token.ThrowIfCancellationRequested();
            // The final rename on each volume is atomic. Once commit starts, finish all renames
            // and keep separate receipts if a later disk fails. No earlier set is removed.
            foreach (var stage in stages)
            {
                Require(stage.Target.Path);
                stage.Publish(set);
                Require(stage.Target.Path);
                result.ApplicationManifests.Add(stage.Target.Id, digest);
                result.Verify.Checks.Add(new SetCheck(stage.Target.Id, set, Ok: true, runId));
                result.Destinations.Add(new DestinationResult
                {
                    DestinationId = stage.Target.Id, Status = RunStatuses.Success, SetName = set, Bytes = bytes,
                });
                result.FilesProcessed = entries;
                result.BytesWritten = bytes;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result.Status = RunStatuses.Aborted;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        {
            result.VssFailed = capturing;
            Fail(ex);
        }
        finally
        {
            foreach (var stage in stages)
            {
                try { stage.Dispose(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Fail(ex); }
            }
        }
        return result;

        void Require(string path)
        {
            if (!current(path))
            {
                throw new IOException(LinuxStrings.AppStrictDestinationError);
            }
        }

        void Phase(string phase) => progress(new BackupProgress { Phase = phase, BackupType = BackupTypes.Full });
        void Fail(Exception ex)
        {
            log.Write(RunLogLevel.Error, ex.Message);
            result.Status = RunStatuses.Error;
            result.ErrorMessage = LinuxStrings.AppStrictCaptureError;
            result.Errors++;
            foreach (var dest in task.Destinations.Where(d => !result.Destinations.Exists(r => r.DestinationId == d.Id)))
            {
                result.Destinations.Add(new() { DestinationId = dest.Id, Status = RunStatuses.Error, Error = result.ErrorMessage });
            }
        }
    }

    // Keep an open reference for cleanup even when a filesystem is detached. Only the exact files
    // created for this invocation may be removed. Never follow a changed path into another mount.
    private sealed class Stage : IDisposable
    {
        public TaskDestination Target { get; }
        public string Path { get; }
        private readonly SafeFileHandle _parent;
        private readonly string _name;
        private bool _published;

        internal Stage(TaskDestination target, string set)
        {
            Target = target;
            _name = "." + set + "-" + Guid.NewGuid().ToString("N") + ".partial";
            Path = System.IO.Path.Combine(target.Path, _name);
            _parent = Native.open(target.Path, Native.DirectoryPathFlags & ~Native.PathOnly);
            if (_parent.IsInvalid || Native.mkdir(PinnedPath, 0x1c0) != 0)
            {
                _parent.Dispose();
                throw new IOException(LinuxStrings.AppStrictDestinationError);
            }
        }

        private string PinnedPath => FormattableString.Invariant($"/proc/self/fd/{_parent.DangerousGetHandle()}/{_name}");

        public void Publish(string set)
        {
            using var directory = Native.open(PinnedPath, Native.DirectoryPathFlags & ~Native.PathOnly);
            if (directory.IsInvalid || Sync(directory) != 0 || Rename(_parent, _name, _parent, set, 1) != 0)
            {
                throw new IOException("Cannot publish strict backup directory.");
            }
            _published = true;
            if (Sync(_parent) != 0)
            {
                throw new IOException("Cannot sync strict backup directory.");
            }
        }

        public void Dispose()
        {
            using (_parent)
            {
                if (!_published)
                {
                    foreach (string file in StrictSet.Files)
                    {
                        File.Delete(System.IO.Path.Combine(PinnedPath, file));
                    }
                    Directory.Delete(PinnedPath);
                }
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "renameat2", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Rename(SafeFileHandle from, string oldName, SafeFileHandle to, string newName, uint flags);

    [LibraryImport("libc", EntryPoint = "fsync")]
    private static partial int Sync(SafeFileHandle directory);
}
