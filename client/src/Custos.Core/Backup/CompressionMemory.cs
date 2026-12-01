namespace Custos.Core.Backup;

/// <summary>Memory available to the backup process without budgeting for swap.</summary>
/// <remarks>Each additional value is a ceiling. An absent value means this platform has no such limit or cannot report it.</remarks>
public readonly record struct CompressionMemory(
    long AvailablePhysicalBytes,
    long? AvailableCommitBytes = null,
    long? AvailableVirtualBytes = null,
    long? AvailableLimitBytes = null)
{
    internal long CompressionBudget()
    {
        const long MiB = 1024 * 1024;
        long available = Math.Max(0, Math.Min(AvailablePhysicalBytes, Math.Min(
            AvailableCommitBytes ?? long.MaxValue, Math.Min(AvailableVirtualBytes ?? long.MaxValue, AvailableLimitBytes ?? long.MaxValue))));
        long reserve = Math.Clamp(available / 8, 256 * MiB, 1024 * MiB);
        // A small container or address-space limit may leave less than the usual fixed reserve.
        if (AvailableLimitBytes.HasValue || !OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            reserve = Math.Min(reserve, available / 3);
        }

        return Math.Max(0, available - reserve);
    }
}
