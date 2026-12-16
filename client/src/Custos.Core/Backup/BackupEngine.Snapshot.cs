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
            Protocol = 2,
            HelperVersion = "2.1",
            Os = "Linux",
            Roots = [new HelperRoot("/" + grant.RelativeRoot, null)],
            ConfigSha256 = SetManifest.ToHex(grant.Pin.ToArray()),
        };
        foreach (var set in run.ActiveTargets.SelectMany(t => t.Sets))
        {
            if (set.Header.Remote is not { } prior || prior.SnapshotMount != grant.Mount || (prior.SnapshotMethod ?? "lvm") != grant.Method
                || prior.HostKeySha256 != target.HostKeySha256 || prior.ConfigSha256 != info.ConfigSha256
                || prior.Roots is not [var root] || root != info.Roots[0].Path)
            {
                throw new BackupException(Messages.SnapshotRequired);
            }
        }

        if (run.State.LastRunId is not null)
        {
            var last = RemoteSetHeader(run, run.State.LastRunId);
            if (last?.Remote is not { } previous || ReadRemoteListing(run, last) is not { } files)
            {
                throw new BackupException(Messages.SnapshotHistory);
            }
            remote.PreviousSnapshot = (previous, files);
        }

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
    }

    private RemoteTarStream OpenSnapshot(RunContext run, SnapshotGrant grant)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation);
        deadline.CancelAfter(grant.Timeout);
        RemoteStream? stream = null;
        try
        {
            _log.Write(RunLogLevel.Info, Messages.SnapshotStarted);
            stream = run.Remote!.Helper!.Start(SnapshotWire.Command, deadline.Token);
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
            _progress.BytesTotal = tar.Bytes;
        }
        FinishRemoteTar(run, tar);
        _log.Write(RunLogLevel.Info, Messages.SnapshotReceived);
    }
}
