using System.Security.Cryptography;
using System.Text;
using Custos.Core.Archives;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Core.Text;

namespace Custos.Core.Backup;

/// <summary>
/// Restore of a set of a Linux server (CUSTOS-remote-pull.md 4.5), only into a folder: a tar per root with the newest
/// version of every entry the chosen set lists, the dumps in «db» and README.txt with the commands for the server.
/// The tars are made by copying the blocks of the sets' files.tar as they are, newest set first; nothing is unpacked
/// on Windows (4.6).
/// </summary>
public sealed partial class RestoreEngine
{
    /// <summary>Missing files named one by one in the log; the rest only counted.</summary>
    private const int MissingListed = 20;

    /// <summary>Whether a set comes from a Linux server and is restored by <see cref="RunRemote"/>.</summary>
    public static bool IsRemote(SetManifestHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        // A missing source_kind must not route a damaged snapshot through ordinary file restore.
        return header.SourceKind == SourceKinds.Ssh || SnapshotReplay.IsSnapshot(header.Remote);
    }

    /// <summary>The name of the tar of a root: "/var/www" → "var-www.tar".</summary>
    public static string TarName(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var name = new StringBuilder();
        foreach (char c in root.Trim('/'))
        {
            name.Append(c == '/' ? '-' : char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' ? c : '_');
        }

        return (name.Length > 0 ? name.ToString() : "root") + ".tar";
    }

    private RestoreResult RunRemote(RestoreRequest request, List<StoredSet> chain, RestoreResult result, CancellationToken cancellationToken)
    {
        if (request.TargetFolder is not { } folder)
        {
            result.Status = RunStatuses.Error;
            result.ErrorMessage = Messages.RestoreRemoteNeedsFolder;
            _log.Write(RunLogLevel.Error, result.ErrorMessage);
            return result;
        }

        var header = request.Set.Header;
        var manifest = SetCatalog.ReadManifest(request.Set, request.Access);
        var listing = manifest.Files;
        var snapshot = SnapshotReplay.ForStored(header, manifest.Header, listing);
        if (chain.Count != 1 && chain.Any(set => SnapshotReplay.IsSnapshot(set.Header.Remote)))
        {
            // A snapshot is one independent full set. Replaying only part of it in a v1
            // chain could skip the root, the last block or the whole-stream digest.
            throw new InvalidDataException(Messages.SnapshotReplayFailed);
        }
        var state = new RemoteRestore();
        foreach (var file in listing)
        {
            state.Wanted[RemotePath.Key(file)] = file;
        }

        var dumps = PlanDumps(request, result);
        if (SnapshotSqliteTargetError(request, dumps) is { } problem)
        {
            Failed(result, problem);
            result.Status = RunStatuses.Error;
            return result;
        }
        try
        {
            PlanTars(request, folder, header.Remote?.Roots ?? [], state, result);
            _progress.FilesTotal = state.Wanted.Values.Count(f => f.Posix?.Type != "d") + dumps.Count;
            _progress.BytesTotal = state.Wanted.Values.Sum(f => f.Size) + dumps.Sum(d => d.File.Size);
            Report(force: true);

            for (int i = chain.Count - 1; i >= 0 && (state.Wanted.Count > 0 || snapshot is not null); i--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var set = chain[i];
                bool selected = i == chain.Count - 1;
                var files = listing;
                if (!selected)
                {
                    var earlier = SetCatalog.ReadManifest(set, request.Access);
                    if (SnapshotReplay.ForStored(set.Header, earlier.Header, earlier.Files) is not null)
                    {
                        throw new InvalidDataException(Messages.SnapshotReplayFailed);
                    }
                    files = earlier.Files;
                }
                var candidates = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var file in files.Where(f => f.InSet))
                {
                    string key = RemotePath.Key(file);
                    // A missing recent version is not a request for older content under the same name.
                    // 7z writes its manifest before the tar, so even entries with no hash need this check.
                    if (state.Wanted.TryGetValue(key, out var wanted) &&
                        (selected || (!wanted.InSet && wanted.Size == file.Size &&
                            wanted.ModifiedUtc == file.ModifiedUtc && wanted.Posix == file.Posix)))
                    {
                        candidates[key] = file.Sha256;
                    }
                }

                ReadSetTar(request, set, state, candidates, result, snapshot, cancellationToken);
                if (state.WriteError is not null)
                {
                    break;
                }
            }

            if (state.WriteError is null)
            {
                ReportMissing(state, result);
                if (snapshot is not null && (result.FilesFailed > 0 || state.Wanted.Count != 0))
                {
                    state.WriteError = Messages.SnapshotReplayFailed;
                }
                else
                {
                    if (snapshot is not null)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (dumps.Count != header.Databases.Count)
                        {
                            throw new InvalidDataException(Messages.SnapshotReplayFailed);
                        }
                        if (dumps.Count > 0)
                        {
                            StageSnapshotDumps(request, state, dumps, result, cancellationToken);
                        }
                    }
                    if (state.WriteError is null)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        FinishTars(request, state, result);
                        if (result.FilesFailed == 0)
                        {
                            PublishSnapshotDumps(request, state, result);
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var output in state.Outputs.Where(o => !o.Written && !o.Skipped))
            {
                output.Abandon(request.WriteSession);
            }
            foreach (var output in state.PendingDumps.Values)
            {
                output.Abandon(request.WriteSession);
            }
        }

        if (state.WriteError is { } error)
        {
            Failed(result, error);
        }
        else if (snapshot is null && dumps.Count > 0)
        {
            var todo = dumps.Where(p => Wanted(request, p, result)).ToList();
            if (request.Set.Storage == SetStorage.Archive)
            {
                RestoreFromArchive(request, request.Set, todo, result, cancellationToken);
            }
            else
            {
                foreach (var planned in todo)
                {
                    RestoreFromFolder(request, request.Set, planned, result, cancellationToken);
                }
            }
        }

        _progress.CurrentFile = null;
        Report(force: true);
        if (state.WriteError is null && (snapshot is null || result.FilesFailed == 0))
        {
            var lines = snapshot is null && dumps.Count > 0 ? CheckDumps(request, dumps, result) : state.PublishedDumps;
            WriteRemoteReadme(request, folder, state, lines);
        }

        result.Status = result.FilesFailed > 0 ? RunStatuses.Error : result.Warnings > 0 ? RunStatuses.Warning : RunStatuses.Success;
        _log.Write(result.FilesFailed > 0 ? RunLogLevel.Error : RunLogLevel.Info, Messages.Format(Messages.RestoreFinished,
            result.FilesRestored, Sizes.Format(result.Bytes), result.FilesSkipped, result.FilesFailed));
        return result;
    }

    // Keep every output under a temporary name until both the complete tar and all approved
    // dumps have passed verification. A skipped destination never counts as a verified dump.
    private void StageSnapshotDumps(RestoreRequest request, RemoteRestore state, List<Planned> dumps,
        RestoreResult result, CancellationToken token)
    {
        var set = request.Set;
        var pending = state.PendingDumps;
        var verified = new HashSet<Planned>();
        var skipped = new HashSet<Planned>();
        try
        {
            if (set.Storage == SetStorage.Archive)
            {
                using var reader = request.Access.Open(set);
                var required = dumps.ToDictionary(p => p.File.Path, StringComparer.Ordinal);
                var wanted = new Dictionary<int, Planned>();
                foreach (var entry in reader.Entries.Where(e => !e.IsFolder))
                {
                    if (ArchivePaths.ToZip(entry.Path).StartsWith(DbTools.SetFolder + "/", StringComparison.OrdinalIgnoreCase)
                        && (!required.Remove(entry.Path.Replace('\\', '/'), out var plan)
                            || entry.Size != plan.File.Size || !wanted.TryAdd(entry.Index, plan)))
                    {
                        throw new InvalidDataException();
                    }
                }
                if (required.Count != 0)
                {
                    throw new InvalidDataException();
                }
                reader.Extract(wanted.Keys, entry => Open(wanted[entry.Index]),
                    (entry, outcome) => Finish(wanted[entry.Index], outcome), token);
            }
            else
            {
                var store = request.Access.Store;
                var buffer = new byte[BufferSize];
                foreach (var plan in dumps)
                {
                    token.ThrowIfCancellationRequested();
                    string location = store.Combine(set.Location, plan.File.Path);
                    if (store is LocalStore local)
                    {
                        local.Session.Run(() => SetManifest.CheckLocalPath(set.Location, location));
                    }
                    using var input = store.OpenRead(location);
                    var output = Open(plan);
                    int count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        output.Write(buffer.AsSpan(0, count));
                    }
                    Finish(plan, ExtractOutcome.Ok);
                }
            }
            if (verified.Count != dumps.Count)
            {
                throw new InvalidDataException();
            }
            // A writer may have created a journal while the archive was being read.
            // Recheck all outputs before publishing even the first tar.
            state.WriteError = SnapshotSqliteTargetError(request, dumps);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArchiveException)
        {
            token.ThrowIfCancellationRequested();
            state.WriteError = Messages.SnapshotReplayFailed;
        }

        Output Open(Planned plan)
        {
            token.ThrowIfCancellationRequested();
            if (pending.ContainsKey(plan) || verified.Contains(plan)
                || OperatingSystem.IsWindows() && !FilePathLimits.IsWindowsCompatibleName(Path.GetFileName(plan.Destination)))
            {
                throw new InvalidDataException();
            }
            request.WriteSession.Run(() =>
            {
                SetManifest.CheckLocalPath(request.DumpsFolder ?? request.TargetFolder!, plan.Destination);
                if (Directory.Exists(plan.Destination))
                {
                    throw new InvalidDataException();
                }
            });
            bool restore = Wanted(request, plan, result);
            if (!restore)
            {
                skipped.Add(plan);
            }
            _progress.CurrentFile = plan.Destination;
            Report(force: false);
            var output = Output.Create(request.WriteSession, plan);
            pending.Add(plan, output);
            output.Written = count =>
            {
                if (output.Length > plan.File.Size)
                {
                    throw new InvalidDataException();
                }
                if (restore)
                {
                    _progress.BytesDone += count;
                    Report(force: false);
                }
            };
            return output;
        }

        void Finish(Planned plan, ExtractOutcome outcome)
        {
            if (outcome != ExtractOutcome.Ok || !pending.TryGetValue(plan, out var output) || !verified.Add(plan)
                || output.Length != plan.File.Size || !string.Equals(output.Finish(), plan.File.Sha256, StringComparison.OrdinalIgnoreCase)
                || !request.WriteSession.Run(() => CompleteSnapshotDump(plan, output.Temp)))
            {
                throw new InvalidDataException();
            }
            output.Dispose();
            if (skipped.Contains(plan))
            {
                output.Abandon(request.WriteSession);
                pending.Remove(plan);
            }
        }
    }

    private static bool CompleteSnapshotDump(Planned plan, string temporary)
    {
        string engine = plan.Database!.Engine;
        if (!SnapshotScope.Sqlite(engine))
        {
            return DumpCheck.HasEndLine(engine, ReadTail(temporary));
        }

        // The database is untrusted. Never open it with a SQLite library on the receiver.
        using var stream = File.OpenRead(temporary);
        Span<byte> header = stackalloc byte[100];
        stream.ReadExactly(header);
        return stream.Length == plan.File.Size && SnapshotDatabaseClient.ValidSqlite(header, stream.Length);
    }

    private static string? SnapshotSqliteTargetError(RestoreRequest request, List<Planned> dumps)
    {
        if (request.Set.Header.Remote?.HelperVersion != "2.3")
        {
            return null;
        }

        try
        {
            return request.WriteSession.Run<string?>(() =>
            {
                foreach (var plan in dumps)
                {
                    SetManifest.CheckLocalPath(request.DumpsFolder ?? request.TargetFolder!, plan.Destination);
                    if (HasSqliteSidecar(plan.Destination))
                    {
                        return Messages.SnapshotSqliteSidecar;
                    }
                }
                return null;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Messages.SnapshotReplayFailed;
        }
    }

    // A previous database may have a hot journal or WAL under this name. Do not
    // remove it or let it be replayed into the clean copy. Directories, broken
    // links and unreadable entries must not count as an absent file either.
    private static bool HasSqliteSidecar(string destination)
    {
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
        {
            try
            {
                _ = File.GetAttributes(destination + suffix);
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // This suffix is absent.
            }
        }
        return false;
    }

    private void PublishSnapshotDumps(RestoreRequest request, RemoteRestore state, RestoreResult result)
    {
        foreach (var (plan, output) in state.PendingDumps.ToArray())
        {
            try
            {
                request.WriteSession.Run(() => SetManifest.CheckLocalPath(request.DumpsFolder ?? request.TargetFolder!, plan.Destination));
                PublishRestoredFile(request, plan, output, result);
                state.PublishedDumps.Add((plan.Database!, plan.Destination, true));
                state.PendingDumps.Remove(plan);
                _progress.FilesDone++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Failed(result, Messages.Format(Messages.RestoreFileFailed, plan.Destination, ex.Message));
                return;
            }
        }
    }

    /// <summary>A tar per root, opened under a temporary name. A tar that is there already is left alone with
    /// <see cref="RestoreExisting.Skip"/> (its entries are skipped) and replaced otherwise.</summary>
    private void PlanTars(RestoreRequest request, string folder, IReadOnlyList<string> roots, RemoteRestore state, RestoreResult result)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots.Where(r => r.StartsWith('/') && r.Length > 1).Distinct(StringComparer.Ordinal).OrderByDescending(r => r.Length))
        {
            string name = TarName(root);
            if (request.Set.Header.Remote?.SnapshotExcludes is not null)
            {
                // Deep paths from the same mount can share a long prefix. Keep enough room for
                // the collision suffix and extension, even on a Windows restore workstation.
                if (name.Length > 240)
                {
                    name = name[..236] + ".tar";
                }
                if (!FilePathLimits.IsWindowsCompatibleName(name))
                {
                    name = "_" + name;
                }
            }
            state.Outputs.Add(new TarOutput(root, Path.Combine(folder, Unique(name))));
        }

        // Entries outside every root (none, unless the set was made in an odd way) go into one more tar.
        if (state.Wanted.Keys.Any(k => state.OutputFor(RemotePath.FromKey(k)) is null))
        {
            state.Outputs.Add(new TarOutput(string.Empty, Path.Combine(folder, Unique("other.tar"))));
        }

        foreach (var output in state.Outputs)
        {
            if (request.Set.Header.Remote?.SnapshotExcludes is not null && request.WriteSession.Run(() => Directory.Exists(output.Path)))
            {
                throw new InvalidDataException(Messages.SnapshotReplayFailed);
            }
            bool exists = request.WriteSession.Run(() => File.Exists(output.Path));
            if (exists && request.Existing == RestoreExisting.Skip)
            {
                output.Skipped = true;
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.RestoreSkipped, output.Path));
            }
        }

        foreach (var key in state.Wanted.Keys.ToList())
        {
            if (state.OutputFor(RemotePath.FromKey(key)) is { Skipped: true })
            {
                if (state.Wanted[key].Posix?.Type != "d")
                {
                    result.FilesSkipped++;
                }

                state.Wanted.Remove(key);
            }
        }

        foreach (var output in state.Outputs.Where(o => !o.Skipped))
        {
            output.Open(request.WriteSession);
        }

        string Unique(string name)
        {
            string unique = name;
            for (int n = 2; !names.Add(unique); n++)
            {
                unique = string.Concat(Path.GetFileNameWithoutExtension(name), "-", n.ToString(System.Globalization.CultureInfo.InvariantCulture), ".tar");
            }

            return unique;
        }
    }

    /// <summary>Streams files.tar of a set through the router: what is still wanted is copied into the tars.</summary>
    private void ReadSetTar(RestoreRequest request, StoredSet set, RemoteRestore state, Dictionary<string, string?> candidates,
        RestoreResult result, SnapshotReplay? snapshot, CancellationToken cancellationToken)
    {
        _progress.CurrentFile = set.Header.SetName;
        Report(force: true);
        using var router = new TarRouterStream(this, state, candidates, result, snapshot, cancellationToken);
        string? problem = null;
        try
        {
            if (set.Storage == SetStorage.Archive)
            {
                using var reader = request.Access.Open(set);
                var entry = reader.Entries.FirstOrDefault(e => !e.IsFolder && string.Equals(ArchivePaths.ToZip(e.Path), BackupEngine.RemoteTarName, StringComparison.Ordinal));
                if (snapshot is not null && reader.Entries.Count(e => !e.IsFolder && ArchivePaths.ToZip(e.Path) == BackupEngine.RemoteTarName) != 1)
                {
                    problem = Messages.SnapshotReplayFailed;
                }
                else if (entry is null)
                {
                    problem = Messages.VerifyFileMissing;
                }
                else
                {
                    reader.Extract([entry.Index], _ => router, (_, outcome) =>
                    {
                        if (outcome != ExtractOutcome.Ok)
                        {
                            problem = BackupEngine.OutcomeText(outcome);
                        }
                    }, cancellationToken);
                }
            }
            else
            {
                var store = request.Access.Store;
                using var input = store.OpenRead(store.Combine(set.Location, BackupEngine.RemoteTarName));
                var buffer = new byte[BufferSize];
                int read;
                while (state.WriteError is null && (snapshot is null || router.Broken is null)
                    && (read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    router.Write(buffer, 0, read);
                }
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            problem = Messages.VerifyFileMissing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = ex.Message;
        }

        if (snapshot is not null)
        {
            if (problem is null && state.WriteError is null)
            {
                router.CompleteSnapshot();
                problem = router.Problem;
            }
            if (problem is not null)
            {
                state.WriteError ??= Messages.Format(Messages.RestoreRemoteTarProblem, set.Header.SetName, problem);
            }
            return;
        }

        router.EndOfTar();
        problem ??= state.WriteError is null ? router.Problem : null;
        if (problem is not null)
        {
            Failed(result, Messages.Format(Messages.RestoreRemoteTarProblem, set.Header.SetName, problem));
        }
    }

    /// <summary>Files (not folders: tar makes them) that no set of the chain holds.</summary>
    private void ReportMissing(RemoteRestore state, RestoreResult result)
    {
        var missing = state.Wanted.Where(w => w.Value.Posix?.Type != "d").Select(w => w.Key).ToList();
        foreach (string key in missing.Take(MissingListed))
        {
            Failed(result, Messages.Format(Messages.RestoreNotInChain, RemotePath.Display(key)));
        }

        if (missing.Count > MissingListed)
        {
            result.FilesFailed += missing.Count - MissingListed;
            _log.Write(RunLogLevel.Warning, Messages.Format(Messages.RestoreRemoteMoreMissing, missing.Count - MissingListed));
        }

        _progress.FilesDone += missing.Count;
    }

    /// <summary>Ends every tar with its two zero blocks and gives it its name.</summary>
    private void FinishTars(RestoreRequest request, RemoteRestore state, RestoreResult result)
    {
        foreach (var output in state.Outputs.Where(o => o.Stream is not null))
        {
            try
            {
                output.Close(request.WriteSession);
                result.FilesRestored += output.PendingFiles;
                result.Bytes += output.Length;
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.RestoreRemoteTarWritten, output.Path, output.Members, Sizes.Format(output.Length)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                output.Abandon(request.WriteSession);
                Failed(result, Messages.Format(Messages.RestoreFileFailed, output.Path, ex.Message));
            }
        }
    }

    private void WriteRemoteReadme(RestoreRequest request, string folder, RemoteRestore state, IReadOnlyList<(ManifestDatabase Database, string Path, bool Complete)> dumps)
    {
        string readme = Path.Combine(folder, "README.txt");
        try
        {
            var tars = state.Outputs.Where(o => o.Written || o.Skipped).Select(o => (o.Root, Path.GetFileName(o.Path))).ToList();
            string text = RemoteReadme.Build(request.Set.Header, folder, tars, dumps);
            request.WriteSession.Run(() =>
            {
                Directory.CreateDirectory(folder);
                if (SnapshotReplay.IsSnapshot(request.Set.Header.Remote))
                {
                    SetManifest.CheckLocalPath(folder, readme);
                }
                File.WriteAllText(readme, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            });
            _log.Write(RunLogLevel.Info, Messages.Format(Messages.RestoreRemoteReadme, readme));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write(RunLogLevel.Warning, Messages.Format(Messages.RestoreFileFailed, readme, ex.Message));
        }
    }

    /// <summary>What a restore of a Linux server still looks for, and where it goes.</summary>
    private sealed class RemoteRestore
    {
        public Dictionary<Planned, Output> PendingDumps { get; } = [];
        public List<(ManifestDatabase Database, string Path, bool Complete)> PublishedDumps { get; } = [];

        /// <summary>The selected date's entries not taken yet, including the version of each file.</summary>
        public Dictionary<string, ManifestFile> Wanted { get; } = new(StringComparer.Ordinal);

        /// <summary>The tars, longest root first; the one for entries outside the roots (root "") last.</summary>
        public List<TarOutput> Outputs { get; } = [];

        /// <summary>A tar could not be written: the restore stops.</summary>
        public string? WriteError { get; set; }

        public TarOutput? OutputFor(byte[] path)
        {
            foreach (var output in Outputs)
            {
                if (output.Holds(path))
                {
                    return output;
                }
            }

            return null;
        }
    }

    /// <summary>A tar being written under a temporary name.</summary>
    private sealed class TarOutput(string root, string path)
    {
        private readonly byte[] _root = Encoding.UTF8.GetBytes(root);

        public string Root { get; } = root;

        public string Path { get; } = path;

        private string? _temp;

        public bool Skipped { get; set; }

        /// <summary>Got its name.</summary>
        public bool Written { get; private set; }

        public FileStream? Stream { get; private set; }

        public long Members { get; set; }

        /// <summary>For v2 the entire tar must be accepted before a file counts as restored.</summary>
        public long PendingFiles { get; set; }

        public long Length { get; private set; }

        /// <summary>Whether a path belongs into this tar (the tar without a root takes everything).</summary>
        public bool Holds(ReadOnlySpan<byte> path) =>
            _root.Length == 0
            || (path.StartsWith(_root) && (path.Length == _root.Length || path[_root.Length] == (byte)'/'));

        public void Open(INetworkSession session) => Stream = session.Run(() =>
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var file = TemporaryCopyFile.Open(Path, BackupEngine.TempSuffix, FileAccess.ReadWrite, BufferSize);
            _temp = file.Name;
            return file;
        });

        public void Close(INetworkSession session)
        {
            var stream = Stream!;
            stream.Write(new byte[2 * TarParser.BlockSize]);
            Length = stream.Length;
            stream.Dispose();
            Stream = null;
            session.Run(() =>
            {
                if (OperatingSystem.IsWindows() && File.Exists(Path) && (File.GetAttributes(Path) & FileAttributes.ReparsePoint) == 0)
                {
                    File.SetAttributes(Path, FileAttributes.Normal);
                }

                File.Move(_temp!, Path, overwrite: true);
                _temp = null;
            });
            Written = true;
        }

        public void Abandon(INetworkSession session)
        {
            try
            {
                Stream?.Dispose();
                Stream = null;
                if (_temp is { } path)
                {
                    session.Run(() => File.Delete(path));
                    _temp = null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The temporary name never looks like a restored tar.
            }
        }
    }

    /// <summary>
    /// Follows files.tar of one set and copies every member still wanted (header blocks, data, padding) into the tar
    /// of its root. A file whose SHA-256 differs from the manifest is cut out again and counts as failed.
    /// </summary>
    private sealed class TarRouterStream(RestoreEngine engine, RemoteRestore state, Dictionary<string, string?> candidates,
        RestoreResult result, SnapshotReplay? snapshot, CancellationToken token) : TarFeedStream(snapshot, token)
    {
        private static readonly byte[] Zeros = new byte[TarParser.BlockSize];

        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private TarMember? _member;
        private TarOutput? _output;
        private long _start;
        private string? _expected;
        private bool _counted;

        public override void MemberStart(TarMember member, ReadOnlySpan<byte> header)
        {
            ArgumentNullException.ThrowIfNull(member);
            _output = null;
            if (state.WriteError is not null)
            {
                return;
            }

            string key = member.Key;
            if (!candidates.TryGetValue(key, out string? hash) || !state.Wanted.Remove(key, out var wanted))
            {
                // Not of this date, or a newer set gave it already.
                return;
            }

            var output = state.OutputFor(member.AbsolutePath);
            if (output?.Stream is not { } stream)
            {
                return;
            }

            _member = member;
            _output = output;
            _counted = wanted.Posix?.Type != "d";
            _expected = member.IsFile ? hash : null;
            if (_counted)
            {
                engine._progress.CurrentFile = IsSnapshot ? BackupEngine.RemoteTarName : RemotePath.Display(member.AbsolutePath);
                engine.Report(force: false);
            }

            try
            {
                _start = stream.Position;
                stream.Write(header);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Stop(ex);
            }
        }

        public override void MemberData(ReadOnlySpan<byte> data)
        {
            if (_output?.Stream is not { } stream)
            {
                return;
            }

            if (_expected is not null)
            {
                _hash.AppendData(data);
            }

            try
            {
                stream.Write(data);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Stop(ex);
                return;
            }

            engine._progress.BytesDone += data.Length;
            engine.Report(force: false);
        }

        public override void MemberEnd()
        {
            if (_output?.Stream is not { } stream || _member is not { } member)
            {
                return;
            }

            int padding = (int)((TarParser.BlockSize - (member.Size % TarParser.BlockSize)) % TarParser.BlockSize);
            Guard(() => stream.Write(Zeros, 0, padding));
            if (_output is null)
            {
                return;
            }

            if (_expected is not null && !string.Equals(SetManifest.ToHex(_hash.GetHashAndReset()), _expected, StringComparison.OrdinalIgnoreCase))
            {
                if (IsSnapshot)
                {
                    _output = null;
                    _member = null;
                    state.WriteError = Messages.SnapshotReplayFailed;
                    return;
                }
                Cut();
                engine.Failed(result, Messages.Format(Messages.RestoreFileFailed, RemotePath.Display(member.AbsolutePath), Messages.VerifyContentDiffers));
            }
            else
            {
                _output.Members++;
                if (_counted && IsSnapshot)
                {
                    _output.PendingFiles++;
                }
                else if (_counted)
                {
                    result.FilesRestored++;
                    engine._log.Write(RunLogLevel.Detail, Messages.Format(Messages.RestoreFileDone, RemotePath.Display(member.AbsolutePath), Sizes.Format(member.Size)));
                }
            }

            if (_counted)
            {
                engine._progress.FilesDone++;
            }

            _output = null;
            _member = null;
        }

        /// <summary>The tar of the set ended or broke off: a member in the middle is cut out again.</summary>
        public void EndOfTar()
        {
            if (_output is null || _member is not { } member)
            {
                return;
            }

            Cut();
            if (_counted)
            {
                engine._progress.FilesDone++;
                engine.Failed(result, Messages.Format(Messages.RestoreFileFailed, RemotePath.Display(member.AbsolutePath), Messages.RemoteRestoreCut));
            }

            _output = null;
            _member = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }

        private void Cut()
        {
            _hash.GetHashAndReset();
            if (_output?.Stream is { } stream)
            {
                Guard(() =>
                {
                    stream.SetLength(_start);
                    stream.Position = _start;
                });
            }
        }

        private void Guard(Action write)
        {
            try
            {
                write();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Stop(ex);
            }
        }

        private void Stop(Exception ex)
        {
            state.WriteError ??= Messages.Format(Messages.RestoreFileFailed, _output?.Path ?? string.Empty, ex.Message);
            _output = null;
            _member = null;
        }
    }
}
