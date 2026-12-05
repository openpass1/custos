using System.Text;

namespace Custos.Core.Destinations;

/// <summary>Upper bounds established for one destination. Each bound uses its own unit; null means unknown.</summary>
public sealed record FilePathLimits(int? MaxComponentUtf16 = null, int? MaxComponentUtf8 = null,
    int? MaxPathUtf16 = null, int? MaxPathUtf8 = null)
{
    public string? Problem(string absoluteRoot, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(absoluteRoot);
        ArgumentNullException.ThrowIfNull(relativePath);
        var full = relativePath.Length == 0 ? absoluteRoot
            : Path.Combine(absoluteRoot, relativePath);
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            full = @"\\" + full[8..];
        }
        else if (full.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            full = full[4..];
        }

        // Do not count the server and share as names the backup will write.
        ReadOnlySpan<char> parts = full.AsSpan(Path.GetPathRoot(full)?.Length ?? 0);
        while (!parts.IsEmpty)
        {
            int slash = parts.IndexOfAny('/', '\\');
            var name = slash < 0 ? parts : parts[..slash];
            if (MaxComponentUtf16 is int units && name.Length > units)
            {
                return Messages.Format(Messages.PathNameTooLongUtf16, name.ToString(), name.Length, units);
            }
            if (MaxComponentUtf8 is int bytes)
            {
                int length = Encoding.UTF8.GetByteCount(name);
                if (length > bytes)
                {
                    return Messages.Format(Messages.PathNameTooLongUtf8, name.ToString(), length, bytes);
                }
            }

            parts = slash < 0 ? [] : parts[(slash + 1)..];
        }

        if (MaxPathUtf16 is int chars && full.Length > chars)
        {
            return Messages.Format(Messages.FullPathTooLongUtf16, full.Length, chars);
        }
        if (MaxPathUtf8 is int budget)
        {
            int size = Encoding.UTF8.GetByteCount(full);
            if (size > budget)
            {
                return Messages.Format(Messages.FullPathTooLongUtf8, size, budget);
            }
        }

        return null;
    }
}

/// <summary>Result of a metadata query and any permitted, successful write tests.</summary>
public sealed record DestinationPathProfile(FilePathLimits Limits, string[] Details, bool WriteTested, bool HasUnconfirmedLimits)
{
    public bool NameProbeInterrupted { get; init; }

    /// <summary>A diagnostic object remained after testing. Confirmed name bounds are still usable.</summary>
    public string? CleanupWarning { get; init; }
}
