using System.Globalization;
using System.Net;
using System.Text;

namespace Custos.Linux.Analysis;

/// <summary>One YAML block mapping with two-space indentation. Only simple keys and
/// single-line literals. Do not resolve tags, merge keys, references or templates.</summary>
internal static class YamlConfig
{
    private const int FileLimit = 256 * 1024;
    private const int MaxDepth = 6;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static Dictionary<string, string>? Parse(string? text) => Parse(text, out _);

    // Keep the type information for plain booleans and integers so they cannot silently
    // turn into string-valued database names or hosts. Quoted digits are strings.
    internal static Dictionary<string, string>? Parse(string? text, out HashSet<string> typed)
    {
        typed = new(StringComparer.Ordinal);
        // Some readers expand $(NAME) before parsing YAML, including inside comments.
        if (text is null or { Length: 0 or > FileLimit } || text.Contains("$(", StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            if (Utf8.GetByteCount(text) > FileLimit)
            {
                return null;
            }
        }
        catch (EncoderFallbackException)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var nonStrings = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parents = new Stack<string>();
        bool needsChild = false;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            if (raw.Length > 4096 || raw.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            {
                return null;
            }
            string line = raw.TrimStart(' ');
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            int indent = raw.Length - line.Length;
            int depth = indent / 2;
            if (indent % 2 != 0 || depth >= MaxDepth || depth > parents.Count || needsChild && depth != parents.Count)
            {
                return null;
            }
            while (parents.Count > depth)
            {
                parents.Pop();
            }

            int colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon is < 1 or > 64 || colon + 1 < line.Length && line[colon + 1] != ' ')
            {
                return null;
            }
            string key = line[..colon];
            if (!(char.IsAsciiLetter(key[0]) || key[0] == '_') || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                || Reserved(key))
            {
                return null;
            }
            // A dot can only come from joining keys. Track parents too, even if a second
            // spelling would have a completely different set of leaf names.
            string path = parents.Count == 0 ? key : parents.Peek() + "." + key;
            if (seen.Count >= 1024 || !seen.Add(path))
            {
                return null;
            }
            string value = line[(colon + 1)..].Trim(' ');
            needsChild = value.Length == 0;
            if (needsChild)
            {
                parents.Push(path);
            }
            else if (Scalar(value, out bool nonString) is { } literal)
            {
                values.Add(path, literal);
                if (nonString)
                {
                    nonStrings.Add(path);
                }
            }
            else
            {
                return null;
            }
        }

        if (needsChild || values.Count == 0)
        {
            return null;
        }
        typed = nonStrings;
        return values;
    }

    private static bool Reserved(string value) =>
        value.ToUpperInvariant() is "TRUE" or "FALSE" or "NULL" or "YES" or "NO" or "ON" or "OFF" or "Y" or "N";

    private static string? Scalar(string value, out bool nonString)
    {
        nonString = false;
        if (value[0] is '"' or '\'')
        {
            if (value.Length < 2 || value[^1] != value[0])
            {
                return null;
            }
            string inner = value[1..^1];
            return inner.All(c => Literal(c) || c is ' ' or ':' or '[' or ']' or '#' or '@' or '=' or '+') ? inner : null;
        }
        if (value is "true" or "false" || value.Length <= 9 && (value.Length == 1 || value[0] != '0') && value.All(char.IsAsciiDigit))
        {
            nonString = true;
            return value;
        }

        // Other digit-leading literals can be timestamps, floats, octal or hex. Require
        // quotes for those strings, except for canonical dotted IPv4 addresses.
        if (char.IsAsciiDigit(value[0]))
        {
            return value.Contains('.') && IPAddress.TryParse(value, out var address) && address.ToString() == value ? value : null;
        }
        return (char.IsLetter(value[0]) || value[0] is '_' or '/') && value.All(Literal) && !Reserved(value) ? value : null;

        static bool Literal(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '/';
    }
}
