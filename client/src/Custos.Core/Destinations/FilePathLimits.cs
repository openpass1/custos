using System.Text;

namespace Custos.Core.Destinations;

/// <summary>Upper bounds established for one destination. Each bound uses its own unit; null means unknown.</summary>
public sealed record FilePathLimits(int? MaxComponentUtf16 = null, int? MaxComponentUtf8 = null,
    int? MaxPathUtf16 = null, int? MaxPathUtf8 = null)
{
    public bool? CaseSensitive { get; init; }
    public bool? NormalizationSensitive { get; init; }
    public bool? UsesWindowsNames { get; init; }

    /// <summary>One Win32 component, without interpreting a Unix literal backslash as a directory separator.</summary>
    public static bool IsWindowsCompatibleName(string component)
    {
        ArgumentNullException.ThrowIfNull(component);
        return ValidWindowsName(component.AsSpan());
    }

    private static bool ValidWindowsName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name[^1] is ' ' or '.')
        {
            return false;
        }
        foreach (char c in name)
        {
            if (c < 32 || c is '"' or '<' or '>' or ':' or '|' or '?' or '*' or '/' or '\\')
            {
                return false;
            }
        }
        int dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        return !stem.Equals("CON", StringComparison.OrdinalIgnoreCase) && !stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            && !stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) && !stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            && !stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) && !stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase)
            && !(stem.Length == 4 && (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase))
                 && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }

    public string? Problem(string absoluteRoot, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(absoluteRoot);
        ArgumentNullException.ThrowIfNull(relativePath);
        var full = relativePath.Length == 0 ? absoluteRoot
            : Path.Combine(absoluteRoot, relativePath);
        if (OperatingSystem.IsWindows() && full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            full = @"\\" + full[8..];
        }
        else if (OperatingSystem.IsWindows() && full.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            full = full[4..];
        }

        // Do not count the server and share as names the backup will write.
        ReadOnlySpan<char> parts = full.AsSpan(Path.GetPathRoot(full)?.Length ?? 0);
        while (!parts.IsEmpty)
        {
            int slash = OperatingSystem.IsWindows() ? parts.IndexOfAny('/', '\\') : parts.IndexOf('/');
            var name = slash < 0 ? parts : parts[..slash];
            if (UsesWindowsNames is true && !name.IsEmpty && parts.Length <= relativePath.Length && !ValidWindowsName(name))
            {
                return Messages.Format(Messages.PathNameInvalidOnTarget, name.ToString());
            }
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
    /// <summary>For comparing destinations within one preflight only. Never include a mount identifier in a report.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? VolumeIdentity { get; init; }

    public bool NameProbeInterrupted { get; init; }

    /// <summary>A diagnostic object remained after testing. Confirmed name bounds are still usable.</summary>
    public string? CleanupWarning { get; init; }
}
