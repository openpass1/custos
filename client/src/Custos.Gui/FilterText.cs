namespace Custos.Gui;

/// <summary>Folders use one line each. File masks normally use the compact semicolon list.
/// A mask received from the panel can itself contain a semicolon, so edit that field by line too.</summary>
internal static class FilterText
{
    // Keep distinct Unix names as entered, even if the backup engine matches both with one mask.
    public static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool NeedsLines(List<string> masks) => masks.Exists(mask => mask.Contains(';', StringComparison.Ordinal));

    public static string Display(List<string> masks, bool multiline) =>
        string.Join(multiline ? Environment.NewLine : "; ", masks);

    public static List<string> Read(string text, bool multiline, List<string>? original = null)
    {
        if (original is not null && text == Display(original, multiline))
        {
            return original;
        }

        char[] separators = multiline ? ['\r', '\n'] : [';', '\r', '\n'];
        return [.. text.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(Comparer)];
    }
}
