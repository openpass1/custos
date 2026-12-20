namespace Custos.Core.Remote;

/// <summary>All operator-facing diagnostics come from local resources. Neither stderr, a remote exception
/// message nor an unrecognized status is a trusted explanation of what happened on the server.</summary>
internal sealed class SnapshotFailure(string message, SnapshotStatus? status = null) : IOException(message)
{
    internal SnapshotStatus? Status { get; } = status;

    internal bool IsSnapshotError => Status is SnapshotStatus.SourceChanged or SnapshotStatus.Unsupported
        or SnapshotStatus.NoSpace or SnapshotStatus.NativeNoSpace or SnapshotStatus.CreateFailed or SnapshotStatus.InvalidSnapshot
        or SnapshotStatus.CleanupFailed or SnapshotStatus.MixedVolumes;

    internal static void CheckExit(SshExit exit)
    {
        var status = (SnapshotStatus)exit.Code;
        string? text = status switch
        {
            SnapshotStatus.Success => null,
            SnapshotStatus.Refused => Messages.SnapshotRefused,
            SnapshotStatus.Policy => Messages.SnapshotPolicy,
            SnapshotStatus.SourceChanged => Messages.SnapshotChanged,
            SnapshotStatus.Unsupported => Messages.SnapshotUnsupported,
            SnapshotStatus.NoSpace => Messages.SnapshotNoSpace,
            SnapshotStatus.NativeNoSpace => Messages.SnapshotNativeNoSpace,
            SnapshotStatus.CreateFailed => Messages.SnapshotCreation,
            SnapshotStatus.InvalidSnapshot => Messages.SnapshotLvmLost,
            SnapshotStatus.CleanupFailed => Messages.SnapshotCleanup,
            SnapshotStatus.ArchiveFailed => Messages.SnapshotRead,
            SnapshotStatus.Interrupted => Messages.SnapshotInterrupted,
            SnapshotStatus.TransferFailed => Messages.SnapshotTransfer,
            SnapshotStatus.TimedOut => Messages.SnapshotTimeout,
            SnapshotStatus.UnsafeEnvironment => Messages.SnapshotUnsafe,
            SnapshotStatus.MixedVolumes => Messages.SnapshotMixedVolumes,
            SnapshotStatus.DatabaseFailed => Messages.SnapshotDatabaseFailed,
            SnapshotStatus.SqliteNoSpace => Messages.SnapshotSqliteNoSpace,
            SnapshotStatus.SqliteUnavailable => Messages.SnapshotSqliteUnavailable,
            _ => throw new InvalidDataException(Messages.SnapshotUnconfirmed),
        };
        if (text is not null)
        {
            throw new SnapshotFailure(text, status);
        }
        if (!string.IsNullOrEmpty(exit.Errors))
        {
            throw new InvalidDataException(Messages.SnapshotInvalid);
        }
    }
}
