using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Backup;

/// <summary>
/// Verification (section 6.5): the new copy every N-th run, before it gets its final name; the stored copies every N
/// days, after a successful run. Archives are unpacked into nowhere (7-Zip and SharpZipLib check the CRC or the AES
/// authentication code) and every file is compared with the SHA-256 of the manifest; plain copies are read back and
/// compared with the manifest. Nothing is written to disk.
/// </summary>
public sealed partial class BackupEngine
{
    internal static bool VerifyDue(TaskDefinition task, TaskBackupState state) =>
        task.Verify.EveryRuns > 0 && state.RunsSinceVerify + 1 >= task.Verify.EveryRuns;

    // An hour of slack: a daily run at the same time must not miss its turn by a few seconds.
    internal static TimeSpan StoredCheckInterval(int days) =>
        days > TimeSpan.MaxValue.TotalDays ? TimeSpan.MaxValue : TimeSpan.FromDays(days) - TimeSpan.FromHours(1);

    /// <summary>Reads back every file of this run in a plain set and compares it with what was copied.</summary>
    /// <exception cref="BackupException">A file differs or cannot be read.</exception>
    private void VerifyNewFolder(RunContext run, Target target) => NoteNewCheck(run, target, target.SetName, () => VerifyNewFolderCore(run, target));

    /// <summary>Unpacks the new archive (still under its partial name) and compares it with what was packed.</summary>
    /// <exception cref="BackupException">The archive is damaged or differs.</exception>
    private void VerifyNewArchive(RunContext run, Target target) =>
        NoteNewCheck(run, target, run.Header?.SetName ?? run.SetName ?? target.SetName, () => VerifyNewArchiveCore(run, target));

    /// <summary>Runs the check of the new copy and notes its result for the report (A.5) and the inventory (A.8).</summary>
    private static void NoteNewCheck(RunContext run, Target target, string setName, Action check)
    {
        run.Result.Verify.Scope ??= VerifyScopes.New;
        try
        {
            check();
            run.Result.Verify.Checks.Add(new SetCheck(target.Destination.Id, setName, Ok: true, run.Request.RunId));
        }
        catch (BackupException)
        {
            run.Result.Verify.Checks.Add(new SetCheck(target.Destination.Id, setName, Ok: false, run.Request.RunId));
            throw;
        }
    }

    private void VerifyNewFolderCore(RunContext run, Target target)
    {
        foreach (var (context, file) in run.ToCopy)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            if (!run.Copied.TryGetValue(file.OriginalPath, out string? expected))
            {
                continue;
            }

            string stored = StoredPath(context, file);
            if ((run.BackupType == BackupTypes.Mirror && !target.Needed.Contains(stored)) || target.Refused.Contains(stored))
            {
                // This mirror had the file already, the stored check looks at it; or the destination kept its own
                // version. A file a shared folder held already is read back: it has to be what the source is.
                continue;
            }

            string? problem = CheckFile(run, target.Store, target.CombinePhysical(target.WriteFolder, stored), expected);
            if (problem is not null)
            {
                throw new BackupException(Messages.Format(Messages.VerifyNewFailed, target.Label, Messages.Format(Messages.VerifyFileProblem, stored, problem)));
            }
        }

        foreach (var dump in run.Dumps.Where(d => d.InSet && d.Sha256 is not null))
        {
            run.Cancellation.ThrowIfCancellationRequested();
            string stored = LocalSetPath(dump.File!);
            if (CheckFile(run, target.Store, target.Store.Combine(target.WriteFolder, stored), dump.Sha256!,
                run.Remote?.Exports?.Sqlite == true ? dump.Bytes : null) is { } problem)
            {
                throw new BackupException(Messages.Format(Messages.VerifyNewFailed, target.Label, Messages.Format(Messages.VerifyFileProblem, stored, problem)));
            }
        }

        if (run.Remote is { } remote && CheckTarFile(run, target.Store, target.Store.Combine(target.WriteFolder, RemoteTarName),
            RemoteExpected(remote), SnapshotReplay.ForNew(run.Request.Snapshot, remote.SnapshotTarSha256)) is { } tarProblem)
        {
            throw new BackupException(Messages.Format(Messages.VerifyNewFailed, target.Label, tarProblem));
        }

        _log.Write(RunLogLevel.Info, Messages.Format(Messages.VerifyNewOk, target.Label));
    }

    private void VerifyNewArchiveCore(RunContext run, Target target)
    {
        var expected = new Dictionary<string, string>(PathNames.Comparer);
        foreach (var (context, file) in run.ToCopy)
        {
            if (run.Copied.TryGetValue(file.OriginalPath, out string? hash))
            {
                expected[ArchivePaths.ToWindows(StoredPath(context, file))] = hash;
            }
        }

        foreach (var dump in run.Dumps.Where(d => d.InSet && d.Sha256 is not null))
        {
            expected[ArchivePaths.ToWindows(dump.File!)] = dump.Sha256!;
        }

        string? problem = CheckArchive(run, run.Access!.WithStore(target.Store), run.Task.Archive.Format, target.Temps, expected,
            run.Remote is { } remote ? RemoteExpected(remote) : null,
            snapshot: SnapshotReplay.ForNew(run.Request.Snapshot, run.Remote?.SnapshotTarSha256));
        if (problem is not null)
        {
            throw new BackupException(Messages.Format(Messages.VerifyNewFailed, target.Label, problem));
        }

        _log.Write(RunLogLevel.Info, Messages.Format(Messages.VerifyNewOk, target.Label));
    }

    /// <summary>Verifies every set of the task in the destinations, if the time has come.</summary>
    private void VerifyStored(RunContext run)
    {
        int days = run.Task.Verify.StoredEveryDays;
        if (days <= 0 || (!run.SetsFinished && !run.Result.NothingToDo))
        {
            return;
        }

        var now = run.Request.StartedAt;
        if (run.State.StoredCheckedAt is { } last && now - last < StoredCheckInterval(days))
        {
            return;
        }

        Phase(BackupPhases.Verify);
        _log.Write(RunLogLevel.Info, Messages.StoredVerifyStarted);
        int checkedSets = 0;
        int damaged = 0;
        foreach (var target in run.Targets.Where(t => t.Completed || (run.Result.NothingToDo && !t.Failed)))
        {
            var problems = SeparateSets(run.Task) || IsArchive(run.Task) ? SetCatalog.ChainProblems(target.Kept) : [];
            foreach (var set in target.Kept)
            {
                run.Cancellation.ThrowIfCancellationRequested();
                if (run.Verified && ReferenceEquals(set, target.NewSet) && !problems.ContainsKey(set))
                {
                    continue;
                }

                lock (_sync)
                {
                    _progress.CurrentFile = set.Location;
                }

                Report(force: true);
                string? problem = problems.GetValueOrDefault(set) ?? CheckSet(run, target, set);
                checkedSets++;
                run.Result.Verify.Scope = VerifyScopes.Stored;
                run.Result.Verify.Checks.Add(new SetCheck(target.Destination.Id, set.Header.SetName, problem is null, set.Header.RunId));
                if (problem is null)
                {
                    _log.Write(RunLogLevel.Detail, Messages.Format(Messages.StoredSetOk, set.Header.SetName, target.Label));
                    continue;
                }

                damaged++;
                string message = Messages.Format(Messages.StoredSetDamaged, set.Header.SetName, target.Label, problem);
                run.Result.Errors++;
                run.Result.ErrorMessage ??= message;
                _log.Write(RunLogLevel.Error, message);
            }
        }

        lock (_sync)
        {
            _progress.CurrentFile = null;
        }

        if (run.Targets.All(t => !t.Failed))
        {
            _store.SetStoredChecked(run.Task.Id, now);
        }
        _log.Write(damaged == 0 ? RunLogLevel.Info : RunLogLevel.Error, Messages.Format(Messages.StoredVerifyDone, checkedSets, damaged));
    }

    /// <summary>Null if the set is whole, or what is wrong with it.</summary>
    private static string? CheckSet(RunContext run, Target target, StoredSet set)
    {
        var access = run.Access?.WithStore(target.Store);
        List<ManifestFile> files;
        List<ManifestDatabase> databases;
        SnapshotReplay? snapshot;
        try
        {
            var manifest = SetCatalog.ReadManifest(set, access, target.Store);
            if (SetCatalog.IsIncomplete(manifest.Header))
            {
                return Messages.CopyIncomplete;
            }
            databases = manifest.Header.Databases;
            files = manifest.Files;
            if (set.Storage == SetStorage.Archive)
            {
                // A legacy manifest can claim a path twice even if the directory contains
                // only one physical member. Verification must report an error for that set.
                var names = new HashSet<string>(PathNames.Comparer);
                if (databases.Any(d => d.File is not null && !names.Add(ArchivePaths.ToWindows(d.File)))
                    || !RestoreEngine.IsRemote(set.Header) && files.Any(f => !names.Add(ArchivePaths.ToWindows(f.Path))))
                {
                    return Messages.CopyIncomplete;
                }
            }
            snapshot = SnapshotReplay.ForStored(set.Header, manifest.Header, files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArchiveException)
        {
            return ex.Message;
        }

        var dumps = databases.Where(d => d.File is not null && d.Sha256 is not null).ToList();
        if (RestoreEngine.IsRemote(set.Header))
        {
            // The files of a Linux server lie in files.tar, by their paths there (case matters).
            var inTar = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var file in files.Where(f => f.InSet && f.Sha256 is not null))
            {
                inTar[Remote.RemotePath.Key(file)] = file.Sha256!;
            }

            files = [];
            if (set.Storage == SetStorage.Archive)
            {
                var expectedDumps = dumps.ToDictionary(d => ArchivePaths.ToWindows(d.File!), d => d.Sha256!, PathNames.Comparer);
                return CheckArchive(run, access!, set.Format ?? ArchiveFormats.SevenZip, set.Parts, expectedDumps, inTar, databases, snapshot: snapshot);
            }

            if (CheckTarFile(run, target.Store, target.Store.Combine(set.Location, RemoteTarName), inTar, snapshot) is { } tarProblem)
            {
                return tarProblem;
            }
        }
        else if (set.Storage == SetStorage.Archive)
        {
            var expected = files.Where(f => f.InSet && f.Sha256 is not null)
                .ToDictionary(f => ArchivePaths.ToWindows(f.Path), f => f.Sha256!, PathNames.Comparer);
            foreach (var dump in dumps)
            {
                expected[ArchivePaths.ToWindows(dump.File!)] = dump.Sha256!;
            }

            return CheckArchive(run, access!, set.Format ?? ArchiveFormats.SevenZip, set.Parts, expected, databases: databases, files: files);
        }

        foreach (var dump in dumps)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            string stored = LocalSetPath(dump.File!);
            if (CheckFile(run, target.Store, target.Store.Combine(set.Location, stored), dump.Sha256!,
                snapshot is not null && SnapshotScope.Sqlite(dump.Engine) ? dump.Bytes : null) is { } problem)
            {
                return Messages.Format(Messages.VerifyFileProblem, stored, problem);
            }
        }

        foreach (var file in files.Where(f => f.InSet && (f.Sha256 is not null || f.IsDirectory)))
        {
            run.Cancellation.ThrowIfCancellationRequested();
            try
            {
                string relative = file.PhysicalPath ?? file.Path;
                string location = set.Header.HasUnixPaths ? target.Store.CombineUnixPath(set.Location, relative) : target.Store.Combine(set.Location, relative);
                if (set.Header.IsMappedPaths && target.Store is LocalStore local)
                {
                    local.Session.Run(() => SetManifest.CheckLocalPath(set.Location, location));
                }

                if (file.IsDirectory)
                {
                    if (!target.Store.FolderExists(location))
                    {
                        return Messages.Format(Messages.VerifyFileProblem, file.Path, Messages.VerifyFileMissing);
                    }
                }
                else if (CheckFile(run, target.Store, location, file.Sha256!) is { } problem)
                {
                    return Messages.Format(Messages.VerifyFileProblem, file.Path, problem);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Messages.Format(Messages.VerifyFileProblem, file.Path, ex.Message);
            }
        }

        return null;
    }

    /// <summary>What the tar of this run holds, by key, with the SHA-256 of every file.</summary>
    private static Dictionary<string, string> RemoteExpected(RemoteRun remote) =>
        remote.Stored.Where(s => s.Value.Sha256 is not null).ToDictionary(s => s.Key, s => s.Value.Sha256!, StringComparer.Ordinal);

    private static bool IsRemoteTar(string archivePath) => string.Equals(ArchivePaths.ToZip(archivePath), RemoteTarName, StringComparison.Ordinal);

    /// <summary>Null if the tar file of a plain set holds every expected file with its SHA-256, or what is wrong.</summary>
    private static string? CheckTarFile(RunContext run, DestinationStore store, string path, IReadOnlyDictionary<string, string> expected, SnapshotReplay? snapshot)
    {
        try
        {
            using var stream = store.OpenRead(path);
            using var check = new TarCheckStream(expected, snapshot, run.Cancellation);
            var buffer = new byte[BufferSize];
            int read;
            while ((snapshot is null || check.Broken is null) && (read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                run.Cancellation.ThrowIfCancellationRequested();
                check.Write(buffer, 0, read);
            }

            return check.Finish();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Messages.Format(Messages.VerifyFileProblem, RemoteTarName, Messages.VerifyFileMissing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Messages.Format(Messages.VerifyFileProblem, RemoteTarName, ex.Message);
        }
    }

    /// <summary>"db/mysql/a.sql" → a relative path of this system.</summary>
    private static string LocalSetPath(string setPath) => ArchivePaths.ToWindows(setPath).Replace('\\', Path.DirectorySeparatorChar);

    /// <summary>Null if the file has this SHA-256, or what is wrong with it.</summary>
    private static string? CheckFile(RunContext run, DestinationStore store, string path, string expected, long? sqliteBytes = null)
    {
        try
        {
            using var stream = store.OpenRead(path);
            using var hash = new HashingStream { SqliteLength = sqliteBytes };
            var buffer = new byte[BufferSize];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                run.Cancellation.ThrowIfCancellationRequested();
                hash.Write(buffer, 0, read);
            }

            return hash.SqliteValid && string.Equals(hash.Finish(), expected, StringComparison.OrdinalIgnoreCase)
                ? null : Messages.VerifyContentDiffers;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Messages.VerifyFileMissing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Unpacks every item of an archive into nowhere. Null if all is well: every item passes its own check, every
    /// expected file is there with its SHA-256. Otherwise the first problem, in words.
    /// </summary>
    /// <param name="inTar">For a set of a Linux server: what its files.tar must hold, by key, with the SHA-256.</param>
    private static string? CheckArchive(RunContext run, ArchiveAccess access, string format, IReadOnlyList<string> parts, IReadOnlyDictionary<string, string> expected,
        IReadOnlyDictionary<string, string>? inTar = null, List<ManifestDatabase>? databases = null, List<ManifestFile>? files = null, SnapshotReplay? snapshot = null)
    {
        try
        {
            using var reader = access.Open(format, parts);
            if (snapshot is not null && reader.Entries.Count(e => !e.IsFolder && IsRemoteTar(e.Path)) != 1)
            {
                return Messages.SnapshotReplayFailed;
            }
            // 7z may have packed the manifest before the data. A good CRC alone cannot tell whether a
            // promised file actually made it into the archive, or whether the SQL dump was interrupted.
            var pending = new Dictionary<string, string>(PathNames.Comparer);
            if (databases is not null)
            {
                foreach (var dump in databases.Where(d => d.File is not null && d.Sha256 is null))
                {
                    pending[ArchivePaths.ToWindows(dump.File!)] = dump.Engine;
                }
            }

            // The archive may have been replaced since the catalog was loaded. Check
            // the binary envelope, even when the new manifest carries a matching hash.
            Dictionary<string, long?>? sqlite = null;
            if (snapshot?.Selection.SqliteParents.Count > 0)
            {
                sqlite = databases is not null
                    ? databases.ToDictionary(d => ArchivePaths.ToWindows(d.File!), d => d.Bytes, PathNames.Comparer)
                    : run.Dumps.ToDictionary(d => ArchivePaths.ToWindows(d.File!), d => (long?)d.Bytes, PathNames.Comparer);
            }
            // A text dump has an unknown length, but an unhashed early source entry still
            // promises the size captured during the scan. Verify it even if other files grew.
            var required = pending.Keys.ToDictionary(key => key, _ => (long?)null, PathNames.Comparer);
            if (files is not null)
            {
                foreach (var file in files.Where(f => f.InSet && !f.IsDirectory && f.Sha256 is null))
                {
                    required[ArchivePaths.ToWindows(file.Path)] = file.Size;
                }
            }
            var sinks = new Dictionary<int, Stream>();
            var seen = new HashSet<string>(PathNames.Comparer);
            string? problem = null;
            bool tarSeen = false;
            try
            {
                reader.Extract(
                    [.. reader.Entries.Where(e => !e.IsFolder).Select(e => e.Index)],
                    entry => sinks[entry.Index] = inTar is not null && IsRemoteTar(entry.Path)
                        ? new TarCheckStream(inTar, snapshot, run.Cancellation)
                        : new HashingStream
                        {
                            Tail = pending.ContainsKey(entry.Path) ? new DumpTail() : null,
                            SqliteLength = sqlite?.GetValueOrDefault(entry.Path),
                        },
                    (entry, outcome) =>
                    {
                        string? hash = null;
                        if (sinks.Remove(entry.Index, out var sink))
                        {
                            using var done = sink;
                            if (sink is TarCheckStream tar)
                            {
                                tarSeen = true;
                                if (outcome == ExtractOutcome.Ok && tar.Finish() is { } tarProblem)
                                {
                                    problem ??= tarProblem;
                                }
                            }
                            else
                            {
                                var content = (HashingStream)sink;
                                hash = content.Finish();
                                if (!content.SqliteValid)
                                {
                                    problem ??= Messages.SnapshotReplayFailed;
                                }
                                if (content.Tail is { } tail && !DumpCheck.HasEndLine(pending[entry.Path], tail.Bytes))
                                {
                                    problem ??= Messages.Format(Messages.VerifyFileProblem, entry.Path, Messages.DumpNoEndLine);
                                }
                                if (required.Remove(entry.Path, out var length) && length is not null && length != content.Length)
                                {
                                    problem ??= Messages.Format(Messages.VerifyFileProblem, entry.Path, Messages.VerifyContentDiffers);
                                }
                            }
                        }

                        if (outcome != ExtractOutcome.Ok)
                        {
                            problem ??= Messages.Format(Messages.VerifyFileProblem, entry.Path, OutcomeText(outcome));
                            return;
                        }

                        if (expected.TryGetValue(entry.Path, out string? want))
                        {
                            if (!seen.Add(entry.Path) && sqlite is not null)
                            {
                                problem ??= Messages.SnapshotReplayFailed;
                            }
                            if (!string.Equals(hash, want, StringComparison.OrdinalIgnoreCase))
                            {
                                problem ??= Messages.Format(Messages.VerifyFileProblem, entry.Path, Messages.VerifyContentDiffers);
                            }
                        }
                    },
                    run.Cancellation);
            }
            finally
            {
                foreach (var sink in sinks.Values)
                {
                    sink.Dispose();
                }
            }

            if (problem is null && (required.Keys.FirstOrDefault() ?? expected.Keys.FirstOrDefault(k => !seen.Contains(k))) is { } missing)
            {
                problem = Messages.Format(Messages.VerifyFileProblem, missing, Messages.VerifyFileMissing);
            }

            if (problem is null && (inTar is not null || snapshot is not null) && !tarSeen)
            {
                problem = Messages.Format(Messages.VerifyFileProblem, RemoteTarName, Messages.VerifyFileMissing);
            }

            return problem;
        }
        catch (Exception ex) when (ex is ArchiveException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return ex.Message;
        }
    }

    internal static string OutcomeText(ExtractOutcome outcome) => outcome switch
    {
        ExtractOutcome.WrongPassword => Messages.OutcomeWrongPassword,
        ExtractOutcome.Unsupported => Messages.OutcomeUnsupported,
        ExtractOutcome.Truncated => Messages.OutcomeTruncated,
        _ => Messages.OutcomeDamaged,
    };
}

/// <summary>A stream that computes the SHA-256 of what is written into it.</summary>
public sealed class HashingStream : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _length;

    internal DumpTail? Tail { get; init; }

    /// <summary>Optional output, owned and committed by the caller.</summary>
    internal Stream? ForwardTo { get; init; }
    private byte[]? _sqliteHeader;
    internal long? SqliteLength { get; init; }
    internal bool SqliteValid => SqliteLength is null || SqliteLength == _length
        && _sqliteHeader is not null && SnapshotDatabaseClient.ValidSqlite(_sqliteHeader, _length);

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => _length;

    public override long Position
    {
        get => _length;
        set => throw new NotSupportedException();
    }

    /// <summary>The SHA-256 in lower-case hex.</summary>
    public string Finish() => SetManifest.ToHex(_hash.GetHashAndReset());

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Tail?.Append(buffer);
        if (SqliteLength is not null && _length < 100)
        {
            _sqliteHeader ??= new byte[100];
            int offset = (int)_length;
            buffer[..Math.Min(buffer.Length, _sqliteHeader.Length - offset)].CopyTo(_sqliteHeader.AsSpan(offset));
        }
        _hash.AppendData(buffer);
        _length += buffer.Length;
        ForwardTo?.Write(buffer);
    }

    public override void Flush() => ForwardTo?.Flush();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }
}
