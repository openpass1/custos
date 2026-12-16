namespace Custos.Core.Remote;

// The SSH exit status is separate from stdout, even when a partial frame has already been sent.
// Keep codes within the portable exit-status range. Never relay arbitrary stderr to an operator.
internal enum SnapshotStatus
{
    Success = 0,
    Refused = 64,
    Policy = 65,
    SourceChanged = 66,
    Unsupported = 67,
    NoSpace = 68,
    CreateFailed = 69,
    InvalidSnapshot = 70,
    CleanupFailed = 71,
    ArchiveFailed = 72,
    Interrupted = 73,
    TransferFailed = 74,
    TimedOut = 75,
    NativeNoSpace = 76,
    UnsafeEnvironment = 78,
    DatabaseFailed = 79,
    MixedVolumes = 80,
    SqliteNoSpace = 81,
    SqliteUnavailable = 82,
}
