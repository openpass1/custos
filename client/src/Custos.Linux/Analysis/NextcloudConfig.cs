using System.Globalization;
using System.Text;

namespace Custos.Linux.Analysis;

/// <summary>Inspect one Nextcloud config.php as data. The caller checks the installation markers,
/// config fragments and paths. Even an installed, quiescent instance still needs a storage review.</summary>
internal static class NextcloudConfig
{
    internal static AppDefinition Parse(string root, string? text)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        List<AppPath> paths = [new("config", Path.Combine(root, "config"))];
        if (PhpSettings.Read(text) is not { } settings)
        {
            return new("nextcloud", root, [.. paths], null, ["nc_config_unsupported"]);
        }
        if (settings.GetValueOrDefault("installed") is not true)
        {
            return new("nextcloud", root, [.. paths], null, ["nc_not_installed"]);
        }

        List<string> issues = ["nc_review"];
        if (settings.GetValueOrDefault("maintenance") is not true)
        {
            issues.Add("nc_live");
        }
        if (settings.ContainsKey("objectstore") || settings.ContainsKey("objectstore_multibucket"))
        {
            // The local data directory may still hold metadata. It cannot cover the buckets.
            issues.Add("nc_objectstore");
        }
        if (settings.ContainsKey("complex_storage"))
        {
            issues.Add("nc_complex_storage");
        }

        if (settings.GetValueOrDefault("datadirectory") is string data && AnalysisRequest.ValidRoot(data)
            && Encoding.UTF8.GetByteCount(data) < 4096 && data.Count(c => c == '/') <= 64
            && data.All(c => char.IsLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or ' ' or '+' or '@' or '(' or ')'))
        {
            paths.Add(new("data", Path.TrimEndingDirectorySeparator(data)));
        }
        else
        {
            issues.Add("nc_data_unknown");
        }
        paths.Add(new("themes", Path.Combine(root, "themes")));
        if (settings.ContainsKey("apps_paths"))
        {
            issues.Add("nc_apps_paths");
        }
        else
        {
            paths.Add(new("apps", Path.Combine(root, "apps")));
        }

        var database = Database(settings);
        if (database is null)
        {
            issues.Add("nc_database_unknown");
        }
        return new("nextcloud", root, [.. paths], database, [.. issues]);
    }

    private static AppDatabase? Database(Dictionary<string, object?> settings)
    {
        string? family = settings.GetValueOrDefault("dbtype") switch
        {
            "mysql" => "mysql",
            "pgsql" => "postgresql",
            _ => null,
        };
        if (family is null || settings.ContainsKey("dbreplica") || settings.ContainsKey("dbdriveroptions")
            || settings.GetValueOrDefault("dbhost") is not string host || host.Contains('/')
            || settings.GetValueOrDefault("dbname") is not string name || name.StartsWith('-') || name is "." or "..")
        {
            return null;
        }

        // occ may keep the port in dbhost and write an empty dbport. Do not select one
        // of two explicit ports or infer the default of an unspecified transport.
        int? port = null;
        if (settings.TryGetValue("dbport", out var value) && value is not "")
        {
            port = value switch
            {
                long n when n is >= 1 and <= 65535 => (int)n,
                string s when int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int n) => n,
                _ => null,
            };
            if (port is null)
            {
                return null;
            }
        }

        var db = AppEndpoints.Parse(family, host, name, port);
        return db is not null && (db.Host == "localhost" || AppEndpoints.ExplicitHost(db.Host)) ? db : null;
    }

    // Only the one assignment emitted by Nextcloud is accepted. Parse all nested values
    // for syntax and duplicates, but keep only the literal top-level fields needed above.
    private ref struct PhpSettings(ReadOnlySpan<char> input)
    {
        private const int FileLimit = 256 * 1024;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private ReadOnlySpan<char> _input = input;
        private int _remaining = 4096;

        internal static Dictionary<string, object?>? Read(string? text)
        {
            try
            {
                if (text is null or { Length: > FileLimit } || text.Contains('\0') || Utf8.GetByteCount(text) > FileLimit)
                {
                    return null;
                }
                var parser = new PhpSettings(text.AsSpan().TrimStart('\uFEFF'));
                return parser.Document();
            }
            catch (Exception ex) when (ex is InvalidDataException or EncoderFallbackException)
            {
                return null;
            }
        }

        private Dictionary<string, object?> Document()
        {
            // Before the opening tag, comment delimiters are plain output. Do not let
            // them hide a preceding PHP block or a second assignment.
            if (!_input.StartsWith("<?php", StringComparison.Ordinal) || _input.Length <= 5 || !Space(_input[5]))
            {
                throw new InvalidDataException();
            }
            _input = _input[5..];
            if (!Take("$CONFIG") || !Take("="))
            {
                throw new InvalidDataException();
            }
            Dictionary<string, object?> settings = new(StringComparer.Ordinal);
            ReadArray(1, settings);
            bool terminated = Take(";");
            bool closed = Take("?>");
            if (!(terminated || closed) || !_input.Trim().IsEmpty)
            {
                throw new InvalidDataException();
            }
            return settings;
        }

        private void ReadArray(int depth, Dictionary<string, object?>? settings = null)
        {
            if (depth > 8)
            {
                throw new InvalidDataException();
            }
            string end = Take("[") ? "]" : (Take("array") || Take("ARRAY")) && Take("(") ? ")" : throw new InvalidDataException();
            HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);
            bool unkeyed = false;
            while (!Take(end))
            {
                if (--_remaining < 0)
                {
                    throw new InvalidDataException();
                }
                object? first = Value(depth);
                if (Take("=>"))
                {
                    string key = first switch
                    {
                        string s => s,
                        long n when settings is null => n.ToString(CultureInfo.InvariantCulture),
                        _ => throw new InvalidDataException(),
                    };
                    if (unkeyed || key.Length is 0 or > 256 || !keys.Add(key))
                    {
                        throw new InvalidDataException();
                    }
                    object? value = Value(depth);
                    if (settings is not null)
                    {
                        switch (key)
                        {
                            case "installed" or "maintenance" or "datadirectory" or "dbtype" or "dbhost" or "dbport" or "dbname":
                                settings.Add(key, value);
                                break;
                            case "apps_paths" or "objectstore" or "objectstore_multibucket" or "dbreplica" or "dbdriveroptions":
                                settings.Add(key, null);
                                break;
                            case "files_external_allow_create_new_local" or "encryption.key_storage_root"
                                or "encryption.legacy_format_support" or "encryption.legacy_key_support" or "encryption.skip_signature_check":
                                settings["complex_storage"] = null;
                                break;
                        }
                    }
                }
                else
                {
                    // Accept lists in nested arrays, but not mixed implicit/explicit indices.
                    if (settings is not null || keys.Count != 0)
                    {
                        throw new InvalidDataException();
                    }
                    unkeyed = true;
                }
                if (!Take(","))
                {
                    if (!Take(end))
                    {
                        throw new InvalidDataException();
                    }
                    return;
                }
            }
        }

        private object? Value(int depth)
        {
            Trivia();
            if (_input.IsEmpty)
            {
                throw new InvalidDataException();
            }
            if (_input[0] is '\'' or '"')
            {
                return Quoted();
            }
            if (Take("true") || Take("TRUE"))
            {
                return true;
            }
            if (Take("false") || Take("FALSE"))
            {
                return false;
            }
            if (Take("null") || Take("NULL"))
            {
                return null;
            }
            if (_input[0] is '[' or 'a' or 'A')
            {
                ReadArray(depth + 1);
                return null;
            }

            // Only decimal integers. PHP treats a leading zero as octal.
            int start = _input[0] == '-' ? 1 : 0;
            int n = start;
            while (n < _input.Length && char.IsAsciiDigit(_input[n]))
            {
                n++;
            }
            if (n == start || (n > start + 1 && _input[start] == '0')
                || !long.TryParse(_input[..n], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number))
            {
                throw new InvalidDataException();
            }
            _input = _input[n..];
            return number;
        }

        private string Quoted()
        {
            char quote = _input[0];
            var result = new StringBuilder();
            for (int i = 1; i < _input.Length; i++)
            {
                char c = _input[i];
                if (c == quote)
                {
                    _input = _input[(i + 1)..];
                    return result.ToString();
                }
                if (quote == '"' && c == '$')
                {
                    throw new InvalidDataException(); // No interpolation, even in unrelated settings.
                }
                if (c == '\\' && i + 1 < _input.Length)
                {
                    c = _input[++i];
                    if (c != quote && c != '\\')
                    {
                        if (quote == '\'')
                        {
                            result.Append('\\');
                        }
                        else if (c != '$')
                        {
                            throw new InvalidDataException();
                        }
                    }
                }
                result.Append(c);
            }
            throw new InvalidDataException();
        }

        private bool Take(string literal)
        {
            Trivia();
            if (!_input.StartsWith(literal, StringComparison.Ordinal))
            {
                return false;
            }
            _input = _input[literal.Length..];
            return true;
        }

        private static bool Space(char c) => c is ' ' or '\t' or '\n' or '\r';

        private void Trivia()
        {
            while (!_input.IsEmpty)
            {
                if (Space(_input[0]))
                {
                    _input = _input[1..];
                }
                else if (_input.StartsWith("/*", StringComparison.Ordinal))
                {
                    int end = _input[2..].IndexOf("*/", StringComparison.Ordinal);
                    _input = end < 0 ? throw new InvalidDataException() : _input[(end + 4)..];
                }
                else if (_input.StartsWith("//", StringComparison.Ordinal) || _input[0] == '#')
                {
                    int end = _input.IndexOfAny('\n', '\r');
                    var comment = end < 0 ? _input : _input[..end];
                    if (comment.StartsWith("#[", StringComparison.Ordinal) || comment.Contains("?>", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException();
                    }
                    _input = _input[comment.Length..];
                }
                else
                {
                    return;
                }
            }
        }
    }
}
