namespace Custos.Service.Platform;

// Only the full agent writes local archives, chooses an automatic size and runs agent recovery at startup.
internal static partial class StrictLvmSnapshot
{
    private static readonly SnapshotScope Agent = new("custos-strict");

    internal static async Task RecoverAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Native.IsRoot || !Lvm.Installed)
        {
            return;
        }

        using var runLock = await AcquireLockAsync(Agent, token).ConfigureAwait(false);
        RecoverLeftovers(Agent, token);
    }

    internal static Task CaptureAsync(LogicalVolume origin, long extents, string fileSystem,
        IReadOnlyList<string> absolutePaths, string outputPath, CancellationToken token, bool replace = false,
        Action<string>? confirmLayout = null, string? expectedOriginUuid = null) =>
        WithSnapshotAsync(Agent, origin, extents, fileSystem, expectedOriginUuid, confirmLayout, AutomaticExtents,
            (root, finish, cancellation) => StrictArchive.WriteAsync(root, absolutePaths, outputPath, finish, cancellation, replace), token);

    private static long AutomaticExtents(MountEntry mount, LogicalVolume volume)
    {
        var plan = SnapshotPlan.Describe([mount], [volume], null).Single();
        return plan.CanSnapshot ? plan.Extents : throw new IOException(plan.Problem);
    }
}
