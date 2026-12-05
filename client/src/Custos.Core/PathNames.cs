namespace Custos.Core;

/// <summary>
/// The identity of a source name is its exact spelling on Unix. A Mac can read a case-sensitive APFS volume
/// or a network filesystem even when its system volume is case-insensitive.
/// </summary>
public static class PathNames
{
    /// <summary>For sets and dictionaries of paths of source files.</summary>
    public static StringComparer Comparer => CustosEdition.IsLinux || CustosEdition.IsMac ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>For <see cref="string.Equals(string, string, StringComparison)"/> and <c>StartsWith</c> on such paths.</summary>
    public static StringComparison Comparison => CustosEdition.IsLinux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
}
