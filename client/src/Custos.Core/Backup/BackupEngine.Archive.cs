using System.Globalization;
using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Archives.SevenZip;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Text;

namespace Custos.Core.Backup;

/// <summary>Sets written as 7z or ZIP archives (section 6.5).</summary>
/// <remarks>
/// The archive is packed once and its bytes go to every destination at the same time (<see cref="MultiTargetStream"/>).
/// Each destination gets <c>name.7z.partial</c> (or <c>name.7z.001.partial</c>, <c>.002.partial</c> … for volumes),
/// renamed when the archive is complete and, if due, verified. The set manifest is the last item of the archive.
/// </remarks>
public sealed partial class BackupEngine
{
    private const int ArchiveBufferSize = 1024 * 1024;

    private static bool IsArchive(TaskDefinition task) => task.Archive.Format != ArchiveFormats.None;

    /// <summary>The password, the writer and the access to stored archives. A missing or broken 7z.dll stops only
    /// the tasks that need it, with its reason in the log.</summary>
    private void PrepareArchive(RunContext run)
    {
        var options = run.Task.Archive;
        string? password = null;
        if (options.Encrypt)
        {
            if (string.IsNullOrEmpty(options.PasswordCredentialId))
            {
                throw new BackupException(Messages.ArchivePasswordNotSet);
            }

            password = _platform.GetArchivePassword(options.PasswordCredentialId);
            if (password.Length == 0)
            {
                throw new BackupException(Messages.ArchivePasswordNotSet);
            }
        }

        try
        {
            run.Writer = _platform.Archives.CreateWriter(options.Format);
        }
        catch (ArchiveException ex)
        {
            throw new BackupException(ex.Message, ex);
        }

        run.Access = new ArchiveAccess(_platform.Archives, password);
        bool sevenZip = options.Format == ArchiveFormats.SevenZip;
        string details = string.Empty;
        if (password is not null)
        {
            details += Messages.ArchiveEncryptedPart + (sevenZip && options.EncryptNames ? Messages.ArchiveNamesEncryptedPart : string.Empty);
        }

        if (sevenZip && options.SplitMb > 0)
        {
            details += Messages.Format(Messages.ArchiveVolumesPart, Sizes.Format(options.SplitMb * 1024L * 1024));
        }

        if (sevenZip && _platform.Archives.SevenZipVersion is { } version)
        {
            details += Messages.Format(Messages.ArchiveLibraryPart, version);
        }

        _log.Write(RunLogLevel.Info, Messages.Format(Messages.ArchiveSettings, sevenZip ? "7z" : "ZIP", Math.Clamp(options.Level, 0, 9), details));
    }

    private void WriteArchive(RunContext run)
    {
        if (run.SourceErrors > 0)
        {
            // A set missing a whole source is not a backup of the task: nothing is packed.
            return;
        }

        var task = run.Task;
        var options = task.Archive;
        bool sevenZip = options.Format == ArchiveFormats.SevenZip;
        if (sevenZip)
        {
            PrepareBinaryArchiveDumps(run);
        }
        string extension = sevenZip ? ".7z" : ".zip";
        long splitSize = sevenZip && options.SplitMb > 0 ? options.SplitMb * 1024L * 1024 : 0;
        var startedLocal = TimeZoneInfo.ConvertTime(run.Request.StartedAt, run.Request.TimeZone).DateTime;
        run.SetName = UniqueAcrossTargets(run, SetNaming.Expand(task.Layout.NameTemplate, task.Name, startedLocal, _platform.ComputerName, run.BackupType));

        var compression = sevenZip && options.Level > 0 && _platform.SupportsAdaptiveCompression
            ? PlanSevenZip(options)
            : null;

        _diagnostics?.Stage("open_archive_outputs");
        var outputs = new List<StreamTarget>();
        foreach (var target in run.ActiveTargets)
        {
            target.SetName = run.SetName;
            target.SetFolder = target.Root;
            string first = target.Store.Combine(target.Root, run.SetName + extension);
            var mode = sevenZip ? StoreWriteMode.Seekable : StoreWriteMode.Stream;

            // A cloud drive may take files of a limited size only: the archive goes there in parts (section 6.3).
            long volumeSize = splitSize > 0 ? splitSize : PartSize(target.Destination);
            try
            {
                Stream stream = volumeSize > 0
                    ? new VolumeStream(volumeSize, n => CreatePart(target, string.Concat(first, ".", n.ToString("000", CultureInfo.InvariantCulture)), mode), n => ReopenPart(target, n))
                    : CreatePart(target, first, mode);
                _diagnostics?.Write($"Archive output: destination={run.Targets.IndexOf(target) + 1}, kind={target.Destination.Kind}, mode={mode}, volume_bytes={volumeSize}");
                target.Output = stream;
                target.Progress.State = DestinationStates.Writing;
                outputs.Add(new StreamTarget(target, stream));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _diagnostics?.Error("open_archive_output", ex);
                FailWriteTarget(run, target, ex);
            }
        }

        if (outputs.Count == 0)
        {
            return;
        }

        var writeOptions = new ArchiveWriteOptions
        {
            Level = Math.Clamp(options.Level, 0, 9),
            Password = run.Access!.Password,
            EncryptNames = sevenZip && options.EncryptNames,
            Compression = compression,
            DebugLog = _diagnostics is { } diagnostics ? diagnostics.Write : null,
        };
        using (var output = new MultiTargetStream(outputs, (failed, ex) =>
        {
            var target = (Target)failed.Owner;
            var (operation, offset, argument) = failed.FailedRequest;
            _diagnostics?.Write($"Archive output failed: destination={run.Targets.IndexOf(target) + 1}, kind={target.Destination.Kind}, operation={operation}, offset={offset}, argument={argument}, input_bytes_read={_progress.BytesDone}, input_bytes_processed={run.StoredBytes}");
            _diagnostics?.Error(operation, ex);
            CloseOutput(target, abandon: true);
            FailWriteTarget(run, target, ex);
        }))
        {
            try
            {
                _diagnostics?.Stage("encode_archive");
                _diagnostics?.Memory("before_encoding");
                run.Writer!.Write(ArchiveItems(run), output, writeOptions, run.Cancellation);
                _diagnostics?.Stage("flush_archive");
                output.Flush();
                run.ArchiveBytes = output.Length;
                _diagnostics?.Write($"Archive stream complete: input_bytes_stored={run.StoredBytes}, output_bytes={run.ArchiveBytes}");
            }
            catch (AllTargetsFailedException)
            {
                // Every destination failed and says why.
                return;
            }
            catch (ArchiveException ex)
            {
                _diagnostics?.Write($"Archive encoder stopped: input_bytes_read={_progress.BytesDone}, input_bytes_processed={run.StoredBytes}, output_bytes={output.Length}");
                throw new BackupException(ex.Message, ex);
            }
        }

        _diagnostics?.Stage("close_archive_outputs");
        foreach (var target in run.ActiveTargets)
        {
            try
            {
                target.Output?.Dispose();
                target.Output = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _diagnostics?.Error("close_archive_output", ex);
                FailWriteTarget(run, target, ex);
            }
        }

        if (run.Header is null)
        {
            // The writer never got to the manifest: not a set.
            throw new BackupException(Messages.CopyIncomplete);
        }

        // A lost snapshot invalidates this run before the first volume becomes visible.
        CheckSnapshots(run);
        CheckWorkspaceDumps(run);
        if (run.ChangedArchiveSource is { } changed)
        {
            throw new BackupException(Messages.Format(Messages.VerifyFileProblem, changed, Messages.VerifyContentDiffers));
        }
        // A failed alias must not borrow the recorded success of another path.
        if (run.Failed.Overlaps(run.Copied.Keys) || run.Vanished.Overlaps(run.Copied.Keys))
        {
            throw new BackupException(Messages.CopyIncomplete);
        }
        if (sevenZip)
        {
            CheckSevenZipInputs(run, run.Header);
        }
        FinishArchives(run);
    }

    // 7-Zip treats a null input as a skipped item and can return a perfectly valid archive.
    // Before publishing any volume, reconcile the promises already sealed in the manifest
    // with the callbacks that completed. This is required even if read-back verification is off.
    private static void CheckSevenZipInputs(RunContext run, SetManifestHeader header)
    {
        run.Cancellation.ThrowIfCancellationRequested();
        if (run.Remote is null && run.ArchivedFiles != header.SetFileCount)
        {
            throw new BackupException(Messages.CopyIncomplete);
        }

        // ManifestDatabases takes a snapshot of run.Dumps in order. A failure recorded at
        // planning time can be recovered around, but cannot excuse a second, unreported one.
        for (int i = 0; i < header.Databases.Count; i++)
        {
            if (header.Databases[i] is { File: not null, Ok: not false } && run.Dumps[i] is not { Ok: true, InSet: true })
            {
                throw new BackupException(Messages.CopyIncomplete);
            }
        }
    }

    private SevenZipPlan PlanSevenZip(ArchiveOptions options)
    {
        _diagnostics?.Stage("plan_compression");
        var memory = _platform.ReadCompressionMemory();
        long? budget = memory?.CompressionBudget();
        int? cores = _platform.CompressionPhysicalCores;
        var plan = SevenZipCompression.Fit(options, cores ?? 1, budget);
        _diagnostics?.Write($"7-Zip memory plan: physical_cores={cores}, physical_available_bytes={memory?.AvailablePhysicalBytes}, commit_available_bytes={memory?.AvailableCommitBytes}, virtual_available_bytes={memory?.AvailableVirtualBytes}, process_limit_available_bytes={memory?.AvailableLimitBytes}, budget_bytes={budget}, requested_dictionary_bytes={options.SevenZipDictionaryBytes}, requested_threads={options.SevenZipThreads}, dictionary_bytes={plan?.DictionaryBytes}, thread_limit={plan?.Threads}, estimated_bytes={plan?.EstimatedBytes}");
        if (plan is not null)
        {
            return plan;
        }

        string message = options.SevenZipDictionaryBytes.HasValue || options.SevenZipThreads.HasValue
            ? Messages.SevenZipPreflightMemoryManual
            : Messages.SevenZipPreflightMemory;
        throw new BackupException(Messages.Format(message, Math.Clamp(options.Level, 1, 9)));
    }

    /// <summary>Verifies (if due) and renames the archive in every destination that is still fine.</summary>
    private void FinishArchives(RunContext run)
    {
        Phase(run.VerifyNew ? BackupPhases.Verify : BackupPhases.Copy);
        if (!SnapshotPublicationReady(run))
        {
            return;
        }
        foreach (var target in run.ActiveTargets)
        {
            try
            {
                if (run.VerifyNew && run.Request.Snapshot is null)
                {
                    VerifyNewArchive(run, target);
                }

                run.Request.SnapshotGuard?.Invoke();
                run.Request.WorkspaceDatabaseGuard?.Invoke(run.Task, run.Cancellation);
                target.SnapshotSpace?.Recheck();
                _diagnostics?.Stage("publish_archive");
                // The last volume first: until the first one has its name, the others are no archive to anybody.
                for (int i = target.Writers.Count - 1; i >= 0; i--)
                {
                    target.Writers[i].Commit();
                    target.Renamed.Add(target.Parts[i]);
                }

                target.Completed = true;
                target.RecoverySha256 = run.ArchiveRecoverySha256;
                target.Files = run.ArchivedFiles + run.Dumps.Count(d => d.InSet) + (int)(run.Remote?.StoredFiles ?? 0);
                target.Bytes = run.ArchiveBytes;
                target.NewSet = new StoredSet(target.Parts[0], run.Header!)
                {
                    Storage = SetStorage.Archive,
                    Format = run.Task.Archive.Format,
                    Parts = [.. target.Parts],
                    Bytes = run.ArchiveBytes,
                };
                target.Progress.State = DestinationStates.Done;
                string volumes = target.Parts.Count > 1 ? Messages.Format(Messages.ArchiveVolumeCount, target.Parts.Count) : string.Empty;
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.ArchiveWritten, target.Store.Name(target.Parts[0]), target.Label, target.Files, Sizes.Format(run.ArchiveBytes), volumes));
            }
            catch (BackupException ex)
            {
                _diagnostics?.Error("verify_archive", ex);
                FailTarget(run, target, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _diagnostics?.Error("finish_archive", ex);
                FailWriteTarget(run, target, ex);
            }
            if (StopIncompleteFirstSnapshot(run))
            {
                return;
            }
        }

        run.Result.BytesWritten = run.ArchiveBytes;
        run.SetsFinished = run.Targets.All(t => t.Completed);
        run.Verified = run.VerifyNew && run.SetsFinished;
    }

    /// <summary>A set name free in every destination: "name", or "name (2)" … if any of them has it already.</summary>
    private string UniqueAcrossTargets(RunContext run, string name)
    {
        string candidate = name;
        for (int i = 2; IsTakenAnywhere(run, candidate); i++)
        {
            candidate = SetNaming.Numbered(name, i);
        }

        return candidate;
    }

    private bool IsTakenAnywhere(RunContext run, string name)
    {
        bool taken = false;
        foreach (var target in run.ActiveTargets)
        {
            try
            {
                // One look into the folder serves every name tried.
                target.TakenNames ??= SetNaming.TakenNames(target.Store, target.Root);
                taken |= SetNaming.IsTaken(target.TakenNames, name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                FailWriteTarget(run, target, ex);
            }
        }

        return taken;
    }

    /// <summary>The size of the parts of an archive in a cloud drive; 0 = one file.</summary>
    private static long PartSize(TaskDestination destination) =>
        DestinationKinds.IsCloudDrive(destination.Kind) && destination.PartMb > 0 ? Math.Max(1, destination.PartMb) * 1024L * 1024 : 0;

    /// <summary>Starts a file of the archive (the archive itself or a volume) under its temporary name.</summary>
    private static PartStream CreatePart(Target target, string final, StoreWriteMode mode)
    {
        var writer = target.Store.BeginWrite(final, SetCatalog.PartialSuffix, mode);
        target.Parts.Add(final);
        target.Writers.Add(writer);
        return new PartStream(writer.Stream, writer, target.SnapshotSpace);
    }

    /// <summary>Opens a volume written before, to change it in place (the header of a 7z archive in volumes).</summary>
    private static PartStream ReopenPart(Target target, int number) => new(target.Writers[number - 1].Reopen(), null);

    /// <param name="abandon">The destination failed: what is being uploaded stops at once instead of being completed.</param>
    private static void CloseOutput(Target target, bool abandon = false)
    {
        if (abandon)
        {
            foreach (var writer in target.Writers)
            {
                writer.Abort();
            }
        }

        try
        {
            target.Output?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The destination failed already; its partial files are removed at the end.
        }

        target.Output = null;
    }

    /// <summary>Removes what an unfinished archive left in a destination.</summary>
    private void RemoveArchiveLeftovers(Target target)
    {
        if (target.Writers.Count == 0)
        {
            CloseOutput(target);
            return;
        }

        // The run is over or stopped: the leftovers are removed whatever happened to it.
        target.Store.Cancellation = CancellationToken.None;
        CloseOutput(target, abandon: true);
        try
        {
            foreach (string file in target.Renamed)
            {
                target.Store.DeleteFile(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _log.Write(RunLogLevel.Warning, Messages.Format(Messages.PartialFileNotRemoved, target.Parts[0], ex.Message));
        }
    }

    /// <summary>
    /// An archive part or a staged snapshot manifest. Closing it ends the writing in the destination, which is
    /// where an upload reports its failure. Only forward-only snapshot outputs have a space budget.
    /// </summary>
    private sealed class PartStream(Stream inner, StoreWriter? writer, SnapshotSpace? space = null) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            space?.BeforeWrite(count);
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            space?.BeforeWrite(buffer.Length);
            inner.Write(buffer);
        }

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (writer is not null)
                {
                    writer.Close();
                }
                else
                {
                    inner.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Database dumps, folders (full copies), files, and the manifest last. ZIP packs them in this order. 7-Zip packs
    /// the files sorted by path, so the manifest («custos-set.json») comes before every path that sorts after it, the
    /// dumps («db/…») included; see <see cref="ManifestStream"/>.
    /// </summary>
    private List<ArchiveItem> ArchiveItems(RunContext run)
    {
        var items = DumpItems(run);
        if (run.BackupType == BackupTypes.Full && !run.Task.Layout.DeleteEmptyDirs)
        {
            foreach (var context in run.Sources.Where(s => s.Scan is { Found: true, IsFile: false }))
            {
                foreach (string folder in context.Scan!.Folders)
                {
                    items.Add(new ArchiveItem { Path = Path.Combine(context.Target, folder), IsFolder = true });
                }
            }
        }

        if (run.Remote is not null)
        {
            items.Add(RemoteTarItem(run));
        }

        foreach (var (context, file) in run.ToCopy)
        {
            items.Add(new ArchiveItem
            {
                Path = StoredPath(context, file),
                // Force the SDK to request even a zero-length stream so that a file that
                // vanished or grew after scanning cannot silently become an empty entry.
                Size = file.Size == 0 && run.Task.Archive.Format == ArchiveFormats.SevenZip ? null : file.Size,
                ModifiedUtc = file.LastWriteUtc,
                CreatedUtc = file.CreationUtc,
                Attributes = file.Attributes & ZipWriter.KeptAttributes,
                Open = () => OpenSource(run, context, file),
            });
        }

        items.Add(new ArchiveItem
        {
            Path = SetManifest.FileName,
            Separate = true,
            ModifiedUtc = DateTime.UtcNow,
            Open = () => ManifestStream(run),
        });
        return items;
    }

    /// <summary>
    /// The manifest, made when the writer gets to it. In ZIP every file has been read by then. In 7z the files whose
    /// path sorts after «custos-set.json» are still to come: the manifest lists them as in the set without a SHA-256
    /// (the CRC of 7z guards them). A later omission must stop publication, see <see cref="CheckSevenZipInputs"/>.
    /// </summary>
    private MemoryStream ManifestStream(RunContext run)
    {
        lock (_sync)
        {
            if (run.Remote is not null)
            {
                var files = RemoteManifestFiles(run, out int setFiles, out long setBytes);
                run.Header = BuildHeader(run, run.SetName!, DateTimeOffset.UtcNow, SetStatus(run));
                run.Header.SetFileCount = setFiles;
                run.Header.SetBytes = setBytes;
                var remoteStream = new MemoryStream();
                SetManifest.Write(remoteStream, run.Header, files);
                remoteStream.Position = 0;
                return remoteStream;
            }

            // Copied is keyed by original filename for change tracking. A folder and one of
            // its files can both be selected, so count the actual archive paths separately.
            var pending = new HashSet<string>(PathNames.Comparer);
            long listedFiles = 0;
            long listedBytes = 0;
            foreach (var (_, file) in run.ToCopy)
            {
                if (run.Failed.Contains(file.OriginalPath) || run.Vanished.Contains(file.OriginalPath))
                {
                    continue;
                }
                listedFiles++;
                listedBytes += file.Size;
                if (!run.Copied.ContainsKey(file.OriginalPath))
                {
                    pending.Add(file.OriginalPath);
                }
            }
            run.Header = BuildHeader(run, run.SetName!, DateTimeOffset.UtcNow, SetStatus(run));
            run.Header.SetFileCount = listedFiles;
            // A binary dump already staged for 7z is in the manifest with its size and digest.
            // Record has not counted it yet. DumpDone will compare the bytes before publication.
            run.Header.FileCount += run.Dumps.Count(d => d.Ok is null && d.Sha256 is not null);
            run.Header.SetBytes = listedBytes + run.Header.Databases.Where(d => d.Ok == true).Sum(d => d.Bytes ?? 0);
            var stream = new MemoryStream();
            run.ArchiveRecoverySha256 = WriteRecoveryManifest(run, stream, run.Header, ManifestFiles(run, pending));
            stream.Position = 0;
            return stream;
        }
    }

    /// <summary>Opens a source file for the archive writer. Null leaves it out: gone, or unreadable after the retries.</summary>
    private SourceReader? OpenSource(RunContext run, SourceContext context, ScannedFile file)
    {
        run.Pause.WaitWhilePaused(run.Cancellation);
        run.Cancellation.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _progress.CurrentFile = file.OriginalPath;
        }

        Report(force: false);
        int attempts = 1 + Math.Clamp(run.Task.Copy.ReadRetries, 0, 5);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return new SourceReader(this, run, context, file, OpenSourceFile(context, file));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                lock (_sync)
                {
                    run.Vanished.Add(file.OriginalPath);
                    _progress.FilesDone++;
                }

                ReportVanishedSource(file);
                return null;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < attempts)
            {
                _log.Write(RunLogLevel.Detail, Messages.Format(Messages.FileRetry, file.OriginalPath, ex.Message));
                Delay(run);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SourceFailed(run, file, ex.Message);
                return null;
            }
        }
    }

    private FileStream OpenSourceFile(SourceContext context, ScannedFile file, int bufferSize = BufferSize) =>
        Lowered(context.Session.Run(() => _platform.OpenSourceFile(file.ReadPath, bufferSize)));

    /// <summary>
    /// Reads on from <paramref name="position"/>. On a read error the file is opened again and read on from the same
    /// place, as many times as the task allows. Returns -1 when it gives up: the item ends there, the file counts as
    /// not copied (the manifest says so, and the next run tries it again).
    /// </summary>
    private int ReadSourceWithRetries(RunContext run, SourceContext context, ScannedFile file, ref FileStream? stream, long position, Span<byte> buffer)
    {
        int attempts = 1 + Math.Clamp(run.Task.Copy.ReadRetries, 0, 5);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (stream is null)
                {
                    stream = OpenSourceFile(context, file);
                    stream.Seek(position, SeekOrigin.Begin);
                }

                return stream.Read(buffer);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < attempts)
            {
                stream?.Dispose();
                stream = null;
                _log.Write(RunLogLevel.Detail, Messages.Format(Messages.FileRetry, file.OriginalPath, ex.Message));
                Delay(run);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                stream?.Dispose();
                stream = null;
                SourceFailed(run, file, Messages.Format(Messages.FileCutInArchive, ex.Message));
                return -1;
            }
        }
    }

    private void SourceFailed(RunContext run, ScannedFile file, string reason)
    {
        lock (_sync)
        {
            run.Result.Warnings++;
            run.FailedFiles++;
            run.Failed.Add(file.OriginalPath);
            _progress.FilesDone++;
            _log.Write(RunLogLevel.Warning, Messages.Format(Messages.FileFailed, file.OriginalPath, reason));
        }
    }

    private void SourceRead(int count)
    {
        lock (_sync)
        {
            _progress.BytesDone += count;
            _speed.Add(count);
        }

        Report(force: false);
    }

    private void SourceDone(RunContext run, ScannedFile file, string hash, long bytes)
    {
        lock (_sync)
        {
            // Both names of an overlapping input share one digest. If their reads differ,
            // no such digest can verify both. Stop outside the native writer callback.
            if (run.Task.Archive.Format == ArchiveFormats.SevenZip && bytes != file.Size
                || run.Copied.TryGetValue(file.OriginalPath, out var previous) && previous != hash)
            {
                run.ChangedArchiveSource ??= file.OriginalPath;
            }
            RememberCopied(run, file, hash);
            run.ArchivedFiles++;
            run.Result.FilesProcessed++;
            run.StoredBytes += bytes;
            _progress.FilesDone++;
            if (run.Request.LogEveryFile)
            {
                _log.Write(RunLogLevel.Detail, Messages.Format(Messages.FileCopied, file.OriginalPath, Sizes.Format(bytes)));
            }
        }
    }

    /// <summary>
    /// A source file as the archive writer reads it: SHA-256 on the way, read retries, progress, pause. The writer
    /// may read it from any thread (7-Zip reads on its own threads), but never from two at once.
    /// </summary>
    private sealed class SourceReader(BackupEngine engine, RunContext run, SourceContext context, ScannedFile file, FileStream stream) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private FileStream? _stream = stream;
        private long _position;
        private bool _ended;
        private bool _failed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_ended || buffer.Length == 0)
            {
                return 0;
            }

            run.Pause.WaitWhilePaused(run.Cancellation);
            run.Cancellation.ThrowIfCancellationRequested();
            int read = engine.ReadSourceWithRetries(run, context, file, ref _stream, _position, buffer);
            if (read < 0)
            {
                _ended = true;
                _failed = true;
                if (ListedAlready())
                {
                    // The manifest is packed and says this file is whole: a cut file would be restored cut.
                    throw new ArchiveException(Messages.Format(Messages.ArchiveListedFileCut, file.OriginalPath));
                }

                return 0;
            }

            if (read == 0)
            {
                End();
                return 0;
            }

            _hash.AppendData(buffer[..read]);
            _position += read;
            engine.SourceRead(read);
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // A writer that stops at the declared size without asking for more has still taken everything.
                if (!_ended && !_failed && !run.Cancellation.IsCancellationRequested && _position >= file.Size)
                {
                    End();
                }

                _stream?.Dispose();
                _stream = null;
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }

        private void End()
        {
            _ended = true;
            engine.SourceDone(run, file, SetManifest.ToHex(_hash.GetHashAndReset()), _position);
        }

        private bool ListedAlready()
        {
            lock (engine._sync)
            {
                return run.Header is not null;
            }
        }
    }
}
