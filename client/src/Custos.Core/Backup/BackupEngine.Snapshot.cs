using Custos.Core.Archives;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Backup;

public sealed partial class BackupEngine
{
    // This branch has no server-controlled planning step. All paths, the grant and the
    // limits were approved on the receiver. There is no retry with the v1 protocol.
    private void PrepareSnapshot(RunContext run, RemoteRun remote, SshTarget target, SnapshotGrant grant)
    {
        grant.CheckKey(target.KeySeed);
        var info = new HelperInfo
        {
            Protocol = grant.Scope is null ? 2 : 3,
            HelperVersion = grant.Scope is null ? "2.1" : grant.Scope.Engine == DbEngines.Sqlite ? "2.3" : "2.2",
            Os = "Linux",
            Roots = [.. grant.RelativeRoots.Select(path => new HelperRoot("/" + path, null))],
            ConfigSha256 = SetManifest.ToHex(grant.Pin.ToArray()),
        };
        foreach (var set in run.ActiveTargets.SelectMany(t => t.Sets))
        {
            if (set.Header.Remote is not { } prior || prior.SnapshotMount != grant.Mount || (prior.SnapshotMethod ?? "lvm") != grant.Method
                || prior.HostKeySha256 != target.HostKeySha256 || prior.ConfigSha256 != info.ConfigSha256
                || !SameSnapshotSelection(prior, grant))
            {
                throw new BackupException(Messages.SnapshotRequired);
            }
        }

        // A crash between independent renames can leave a complete set but no first
        // committed receipt. It is not safe to adopt that set, or to request another
        // transfer as if the task were new. Recheck the local receipts at commit too.
        if (run.State.LastRunId is null && run.ActiveTargets.Any(t => t.Sets.Count != 0))
        {
            throw new BackupException(Messages.SnapshotMissingReceipt);
        }
        ReadSnapshotBaseline(run, remote, grant);

        try
        {
            remote.Session = _platform.Ssh.Connect(target, run.Cancellation);
        }
        catch (SshHostKeyException)
        {
            throw new BackupException(Messages.SnapshotHostKey);
        }
        catch (Exception ex) when (ex is SshFailedException or IOException or TimeoutException)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            throw new BackupException(Messages.SnapshotConnect);
        }
        if (remote.Session.HostKeySha256 != target.HostKeySha256)
        {
            throw new BackupException(Messages.SnapshotHostKey);
        }
        remote.Helper = new HelperClient(remote.Session);
        remote.Info = info;
        run.Result.Remote = new RemoteResult { HelperVersion = info.HelperVersion };
        if (grant.Scope is { Databases.Length: > 0 } scope)
        {
            var client = new SnapshotDatabaseClient(remote.Helper, grant);
            remote.Exports = client;
            var server = new TaskDatabaseServer
            {
                Engine = scope.Engine, Host = remote.Source.Host ?? string.Empty, Port = scope.Port, AllDatabases = false,
            };
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DbTools.UsersFileStem };
            foreach (string name in scope.Databases)
            {
                string path = SnapshotDatabaseClient.SetPath(scope.Engine, name, used);
                run.Dumps.Add(new PlannedDump(server, client, string.Empty, name, path, DbEngines.Title(scope.Engine))
                    { Address = server.Host });
            }
        }
    }

    // Every active medium must agree with the receiver's last committed generation.
    // Do not mix a cached header on one disk with a listing from another, or pick
    // one of two copies of the same run ID. Uncommitted later sets never become the base.
    private void ReadSnapshotBaseline(RunContext run, RemoteRun remote, SnapshotGrant grant)
    {
        var (history, _) = SnapshotHistory(run.Task.Id, run.State);
        if (run.State.LastRunId is not { } id)
        {
            return;
        }

        var receipt = history[^1];
        SetManifestHeader? reference = null;
        foreach (var target in run.ActiveTargets)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            // A new approval can be for an unrelated edit. It does not establish that
            // an empty catalog is a new drive rather than a missing or unreadable copy.
            if (target.Sets.Where(s => string.Equals(s.Header.RunId, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToList()
                is not [var set])
            {
                throw new BackupException(Messages.SnapshotHistory);
            }
            try
            {
                var (header, files) = SetCatalog.ReadManifest(set, run.Access?.WithStore(target.Store), target.Store);
                if (header.TaskId != run.Task.Id || header.RunId != id || !RunStatuses.IsSuccessful(header.Status)
                    || header.ParentFullRunId is not null || SetCatalog.IsIncomplete(header)
                    || header.Remote is not { } previous || previous.SnapshotTarSha256 != receipt.Tar
                    || previous.HostKeySha256 != remote.Source.HostKeySha256 || previous.ConfigSha256 != SetManifest.ToHex(grant.Pin)
                    || !SameSnapshotSelection(previous, grant)
                    || header.Databases.Any(db => db.Engine != grant.Scope?.Engine)
                    || !header.Databases.Select(db => db.Name).SequenceEqual(grant.Scope?.Databases ?? [], StringComparer.Ordinal)
                    || SnapshotReplay.ForStored(reference ?? set.Header, header, files) is null)
                {
                    throw new BackupException(Messages.SnapshotHistory);
                }
                // Archive catalogs already check member presence. For folders only
                // use receiver-assigned dump paths validated by ForStored above.
                if (set.Storage == SetStorage.Folder
                    && (!target.Store.FileExists(target.Store.Combine(set.Location, RemoteTarName))
                        || header.Databases.Any(db => !target.Store.FileExists(target.Store.Combine(set.Location, LocalSetPath(db.File!))))))
                {
                    throw new BackupException(Messages.SnapshotHistory);
                }
                var sqlite = previous.HelperVersion == "2.3" ? header.Databases : null;
                ReadSnapshotTree(files, receipt, run.Cancellation, sqlite);
                reference ??= header;
                remote.PreviousSnapshot ??= (previous, files, sqlite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or ArchiveException or System.Text.Json.JsonException or FormatException or ArgumentException)
            {
                throw new BackupException(Messages.SnapshotHistory);
            }
        }
        if (reference is null)
        {
            throw new BackupException(Messages.SnapshotHistory);
        }
    }

    private static bool SameSnapshotSelection(ManifestRemote remote, SnapshotGrant grant) =>
        remote.Roots.SequenceEqual(grant.RelativeRoots.Select(root => "/" + root), StringComparer.Ordinal)
        && (remote.HelperVersion == "2.3") == (grant.Scope?.Engine == DbEngines.Sqlite)
        && remote.SnapshotDatabaseCount == grant.Scope?.Databases.Length
        && (grant.Scope is null ? remote.SnapshotExcludes is null
            : remote.SnapshotExcludes?.SequenceEqual(grant.RelativeExcludes, StringComparer.Ordinal) == true);

    private RemoteTarStream OpenSnapshot(RunContext run, SnapshotGrant grant)
    {
        CheckWorkspaceDumps(run);
        run.Request.SnapshotGuard?.Invoke();
        var remote = run.Remote!;
        if ((remote.Exports?.Bytes ?? 0) >= grant.ByteLimit)
        {
            throw new BackupException(Messages.SnapshotLimit);
        }
        var remaining = remote.Exports?.Remaining ?? grant.Timeout;
        if (remaining <= TimeSpan.Zero)
        {
            throw new BackupException(Messages.SnapshotDeadline);
        }
        CancellationTokenSource deadline;
        RemoteStream? stream = null;
        if (remote.Exports is { Sqlite: true } sqlite)
        {
            // Continue on the same connection with the same deadline. A second command
            // would create a different point in time for the rest of the files.
            (stream, deadline) = sqlite.TakeSnapshot();
            remote.SnapshotStart = sqlite.Started;
        }
        else
        {
            deadline = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation);
            deadline.CancelAfter(remaining);
        }
        try
        {
            if (stream is null)
            {
                _log.Write(RunLogLevel.Info, Messages.SnapshotStarted);
                remote.SnapshotStart = DateTimeOffset.UtcNow;
                stream = remote.Helper!.Start(SnapshotWire.Command, deadline.Token);
            }
            return new RemoteTarStream(this, run, stream, grant, deadline);
        }
        catch (Exception ex) when (IsTransferError(ex))
        {
            var token = deadline.Token;
            stream?.Dispose();
            deadline.Dispose();
            throw SnapshotError(run, ex, token);
        }
    }

    private static string SnapshotDumpError(RunContext run)
    {
        var client = run.Remote?.Exports;
        run.Result.VssFailed |= client?.Failure?.IsSnapshotError == true;
        return client?.Error ?? Messages.SnapshotDatabaseFailed;
    }

    private static bool IsTransferError(Exception ex) =>
        ex is IOException or InvalidDataException or SshFailedException or OperationCanceledException or TimeoutException;

    // Do not put remote stderr, untrusted filenames or a transport exception in the run log.
    private static BackupException SnapshotError(RunContext run, Exception error, CancellationToken deadline)
    {
        run.Cancellation.ThrowIfCancellationRequested();
        if (error is SnapshotFailure failure)
        {
            run.Result.VssFailed |= failure.IsSnapshotError;
            return new BackupException(failure.Message);
        }
        if (deadline.IsCancellationRequested)
        {
            return new BackupException(Messages.SnapshotDeadline);
        }
        if (error is IOException && error.Message == Messages.SnapshotIsolation)
        {
            return new BackupException(Messages.SnapshotIsolation);
        }
        if (error is InvalidDataException)
        {
            string message = error.Message;
            return new BackupException(message == Messages.RemoteSourceMismatch || message == Messages.SnapshotLimit
                || message == Messages.SnapshotRefused || message == Messages.SnapshotUnconfirmed
                ? message : Messages.SnapshotInvalid);
        }
        return new BackupException(Messages.SnapshotUnconfirmed);
    }

    private static void RecordSnapshotEntry(RunContext run, TarMember member)
    {
        var entry = new RemoteEntry
        {
            Path = member.AbsolutePath, Type = TypeLetter(member.Type), Size = member.Size,
            MTimeTicks = member.MTimeTicks, CTimeTicks = 0, Mode = member.Mode,
            Uid = member.Uid, Gid = member.Gid, User = member.User, Group = member.Group, Link = member.Link,
        };
        if (!run.Remote!.Index.TryAdd(member.Key, entry))
        {
            throw new InvalidDataException(Messages.SnapshotInvalid);
        }
        if (member.IsFile)
        {
            run.Result.SourceFiles++;
            run.Result.SourceBytes += member.Size;
        }
    }

    private void CompleteSnapshot(RunContext run, RemoteTarStream tar)
    {
        var remote = run.Remote!;
        if (remote.PreviousSnapshot is { } previous)
        {
            CheckRemoteRoots(remote, previous.Header, previous.Files);
            remote.FilesDeleted = previous.Files.Count(f => f.Posix?.Type is "f" or "l" && !remote.Index.ContainsKey(RemotePath.Key(f)));
            run.Result.Remote!.FilesDeleted = remote.FilesDeleted;
        }
        CheckSnapshotChanges(run);
        run.Request.SnapshotGuard?.Invoke();
        run.Result.SourceVolumeBytes = run.Result.SourceBytes;
        lock (_sync)
        {
            _progress.FilesTotal = run.Result.SourceFiles;
            _progress.BytesTotal = tar.Bytes + (remote.Exports?.Bytes ?? 0);
        }
        if (remote.Exports?.Window is { } databaseWindow)
        {
            remote.SnapshotWindow = SnapshotDatabaseClient.Interval(remote.SnapshotStart);
            _log.Write(RunLogLevel.Info, remote.Exports.Sqlite
                ? Messages.Format(Messages.SnapshotSqliteInterval, remote.SnapshotWindow)
                : Messages.Format(Messages.SnapshotIntervals, remote.SnapshotWindow, databaseWindow));
        }
        FinishRemoteTar(run, tar);
        _log.Write(RunLogLevel.Info, Messages.SnapshotReceived);
    }
}
