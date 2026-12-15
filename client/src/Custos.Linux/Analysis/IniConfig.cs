using System.Buffers;
using System.Globalization;
using System.Text;

namespace Custos.Linux.Analysis;

/// <summary>Plain INI assignments, with at most one section component per key.</summary>
internal static class IniConfig
{
    internal static Dictionary<string, string>? Parse(string? text) => LiteralAssignments.Parse(text, ini: true);
}

/// <summary>Shared, bounded subset of INI and dotenv. Only the local reader can use
/// this short-lived map. Never put it in a report or log, even on a parse failure.</summary>
internal static class LiteralAssignments
{
    private const int FileLimit = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly SearchValues<char> Unsupported = SearchValues.Create("\t\\`$\"'#;%{}()<>|&");

    internal static Dictionary<string, string>? Parse(string? text, bool ini)
    {
        if (text is null or { Length: 0 or > FileLimit })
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

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        ReadOnlySpan<char> remaining = text;
        while (!remaining.IsEmpty)
        {
            int lf = remaining.IndexOf('\n');
            var line = lf < 0 ? remaining : remaining[..lf];
            if (lf >= 0 && line.EndsWith("\r"))
            {
                line = line[..^1];
            }
            remaining = lf < 0 ? default : remaining[(lf + 1)..];
            if (line.Length > 4096 || !PlainLine(line))
            {
                return null;
            }
            line = line.Trim();
            if (line.IsEmpty || line[0] == '#' || ini && line[0] == ';')
            {
                continue;
            }

            if (ini && line[0] == '[' && line[^1] == ']')
            {
                section = line[1..^1].ToString();
                if (!Identifier(section, ini) || section.Equals("default", StringComparison.OrdinalIgnoreCase)
                    || sections.Count >= 128 || !sections.Add(section))
                {
                    return null;
                }
                continue;
            }

            int equals = line.IndexOf('=');
            if (equals <= 0 || result.Count >= 512)
            {
                return null;
            }
            string key = line[..equals].TrimEnd().ToString();
            var value = line[(equals + 1)..].TrimStart();
            if (!Identifier(key, ini))
            {
                return null;
            }

            // No escapes, interpolation, inline comments, shell or continuation syntax,
            // even in ignored assignments. Different loaders disagree on their meaning.
            if (value.Length >= 2 && value[0] is '\'' or '"' && value[^1] == value[0])
            {
                value = value[1..^1];
            }
            else if (!ini && value.Contains(' '))
            {
                return null;
            }
            if (value.ContainsAny(Unsupported) || !value.IsEmpty && OverridesEndpoint(section, key))
            {
                return null;
            }

            string path = section.Length == 0 ? key : section + "." + key;
            if (!seen.Add(path))
            {
                return null;
            }
            result.Add(path, value.ToString());
        }
        return result.Count == 0 ? null : result;
    }

    private static bool Identifier(string text, bool ini) =>
        text.Length is > 0 and <= 128 && (char.IsAsciiLetter(text[0]) || text[0] == '_')
        && (!ini || text != "_") && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || ini && c == '-')
        && text.ToUpperInvariant() is not ("SOURCE" or "INCLUDE" or "INCLUDEIF" or "INCLUDEDIR" or "INCLUDE_DIR" or "INCLUDE-DIR");

    private static bool PlainLine(ReadOnlySpan<char> line)
    {
        foreach (char c in line)
        {
            if (c is not (' ' or '\t') && (char.IsControl(c) || char.IsWhiteSpace(c)
                || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            {
                return false;
            }
        }
        return true;
    }

    // Alternative connection settings may take precedence over the displayed fields.
    // Do not open referenced files or try to extract credentials from a DSN.
    private static bool OverridesEndpoint(string section, string key)
    {
        if (DatabaseConfig.IsConnectionOverride(key, allowSiteUrl: !section.Equals("database", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (key.StartsWith("DB_", StringComparison.OrdinalIgnoreCase))
        {
            key = key[3..];
        }
        else if (key.StartsWith("DATABASE_", StringComparison.OrdinalIgnoreCase))
        {
            key = key[9..];
        }
        else if (!section.Equals("database", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return key.EndsWith("_FILE", StringComparison.OrdinalIgnoreCase);
    }
}
