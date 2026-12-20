using System.Globalization;
using System.Text;
using Custos.Service.Platform;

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

        if (DataDirectory(settings) is { } data)
        {
            paths.Add(new("data", data));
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
        if (database is null || settings.GetValueOrDefault("dbport") is not (null or ""))
        {
            issues.Add("nc_database_unknown");
        }
        return new("nextcloud", root, [.. paths], database, [.. issues]);
    }

    // The executable profile is deliberately narrower than the inventory. Checking a marker
    // or a PHP literal never proves that the DB, apps or directories actually exist.
    internal static AppDefinition ForBackup(string root, string? text, string? version)
    {
        if (!AnalysisRequest.ValidRoot(root))
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcRoot);
        }
        root = Path.TrimEndingDirectorySeparator(root);
        var settings = PhpSettings.Read(text) ?? throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcConfig);
        if (settings.GetValueOrDefault("installed") is not true
            || settings.GetValueOrDefault("instanceid") is not string { Length: 12 } id
            || !id.StartsWith("oc", StringComparison.Ordinal) || !id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))
            || settings.GetValueOrDefault("passwordsalt") is not true || settings.GetValueOrDefault("secret") is not true)
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcInstalled);
        }
        if (settings.GetValueOrDefault("maintenance") is not true)
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcLive);
        }
        if (settings.GetValueOrDefault("version") is not string installed || !PhpSettings.Matches(version, installed))
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcVersion);
        }
        if (settings.ContainsKey("objectstore") || settings.ContainsKey("objectstore_multibucket"))
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcObjectStore);
        }
        if (settings.ContainsKey("apps_paths"))
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcApps);
        }
        if (settings.ContainsKey("complex_storage"))
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcStorage);
        }
        if (settings.ContainsKey("unsupported"))
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcOverrides);
        }
        if (DataDirectory(settings) is not { } data || data == root || root.StartsWith(data + "/", StringComparison.Ordinal)
            || (data.StartsWith(root + "/", StringComparison.Ordinal) && data != Path.Combine(root, "data")))
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcData);
        }

        // Nextcloud 32 ConnectionFactory::createConnectionParams splits dbhost. A separate
        // dbport on its own does not select that port. Never bind a guessed source DB.
        if (Database(settings) is not { Port: int port } db
            || settings.GetValueOrDefault("dbuser") is not true || settings.GetValueOrDefault("dbpassword") is not true
            || settings.GetValueOrDefault("dbtableprefix") is not "oc_"
            || (settings.TryGetValue("dbport", out var separate) && separate is not "")
            || settings.GetValueOrDefault("dbhost") is not string host
            || (host != FormattableString.Invariant($"127.0.0.1:{port}") && host != FormattableString.Invariant($"[::1]:{port}"))
            || db.Name.Contains('.') || Encoding.UTF8.GetByteCount(db.Name) > (db.Family == "mysql" ? 64 : 63))
        {
            throw new ApplicationPlanException("database", LinuxStrings.AppNcEndpoint);
        }

        return new("nextcloud", root,
            [new("config", Path.Combine(root, "config")), new("data", data), new("appdata", Path.Combine(data, "appdata_" + id)),
             new("themes", Path.Combine(root, "themes")), new("apps", Path.Combine(root, "apps")),
             new("version", Path.Combine(root, "version.php"))], db, []);
    }

    private static string? DataDirectory(Dictionary<string, object?> settings) =>
        settings.GetValueOrDefault("datadirectory") is string data && AnalysisRequest.ValidRoot(data)
        && Encoding.UTF8.GetByteCount(data) < 4096 && data.Count(c => c == '/') <= 64
        && data.All(c => char.IsLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or ' ' or '+' or '@' or '(' or ')')
            ? Path.TrimEndingDirectorySeparator(data) : null;

    private static AppDatabase? Database(Dictionary<string, object?> settings)
    {
        string? family = settings.GetValueOrDefault("dbtype") switch
        {
            "mysql" => "mysql",
            "pgsql" => "postgresql",
            _ => null,
        };
        if (family is null || settings.ContainsKey("unsupported_db")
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

    // Both files are bounded PHP data documents. Parse all nested values for syntax and
    // duplicates but keep only selected literals. No expressions, imports or trailing code.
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
                var parser = Start(text);
                if (!parser.Assign("$CONFIG"))
                {
                    return null;
                }
                Dictionary<string, object?> settings = new(StringComparer.Ordinal);
                parser.ReadArray(1, settings);
                return parser.End() ? settings : null;
            }
            catch (Exception ex) when (ex is InvalidDataException or EncoderFallbackException)
            {
                return null;
            }
        }

        private static PhpSettings Start(string? text)
        {
            if (text is null or { Length: > FileLimit } || text.Contains('\0') || Utf8.GetByteCount(text) > FileLimit)
            {
                throw new InvalidDataException();
            }
            // Before the opening tag, comment delimiters are plain output. Do not let
            // them hide a preceding PHP block or a second assignment.
            var source = text.AsSpan().TrimStart('\uFEFF');
            if (!source.StartsWith("<?php", StringComparison.Ordinal) || source.Length <= 5 || !Space(source[5]))
            {
                throw new InvalidDataException();
            }
            return new PhpSettings(source[5..]);
        }

        internal static bool Matches(string? version, string installed)
        {
            try
            {
                var parser = Start(version);
                return parser.Release(installed);
            }
            catch (Exception ex) when (ex is InvalidDataException or EncoderFallbackException)
            {
                return false;
            }
        }

        // Match the complete stable release manifest. The fourth number is part of the
        // installed version even though it does not appear in the human-facing label.
        private bool Release(string installed)
        {
            if (!Assign("$OC_Version"))
            {
                return false;
            }
            string end = ArrayEnd();
            if (Value(1) is not 32L || !Take(",") || Value(1) is not long minor || minor < 0
                || !Take(",") || Value(1) is not long patch || patch < 0
                || !Take(",") || Value(1) is not long revision || revision < 0)
            {
                return false;
            }
            Take(",");
            string label = FormattableString.Invariant($"32.{minor}.{patch}");
            if (installed != FormattableString.Invariant($"{label}.{revision}") || !Take(end) || !Take(";")
                || !Assign("$OC_VersionString") || Value(1) as string != label || !Take(";")
                || !Assign("$OC_Edition") || Value(1) is not "" || !Take(";")
                || !Assign("$OC_Channel") || Value(1) is not "stable" || !Take(";")
                || !Assign("$OC_VersionCanBeUpgradedFrom"))
            {
                return false;
            }
            end = ArrayEnd();
            HashSet<string> vendors = new(StringComparer.Ordinal);
            while (!Take(end))
            {
                if (Value(1) is not string vendor || vendor is not ("nextcloud" or "owncloud")
                    || !vendors.Add(vendor) || !Take("=>"))
                {
                    return false;
                }
                ReadArray(2);
                if (!Take(","))
                {
                    if (!Take(end))
                    {
                        return false;
                    }
                    break;
                }
            }
            return vendors.Contains("nextcloud") && Take(";")
                && Assign("$OC_Build") && Value(1) is string { Length: > 0 } && Take(";")
                && Assign("$vendor") && Value(1) is "nextcloud" && End();
        }

        private bool Assign(string name) => Take(name) && Take("=");

        private bool End()
        {
            bool terminated = Take(";");
            bool closed = Take("?>");
            return (terminated || closed) && _input.Trim().IsEmpty;
        }

        private string ArrayEnd() =>
            Take("[") ? "]" : (Take("array") || Take("ARRAY")) && Take("(") ? ")" : throw new InvalidDataException();

        private void ReadArray(int depth, Dictionary<string, object?>? settings = null)
        {
            if (depth > 8)
            {
                throw new InvalidDataException();
            }
            string end = ArrayEnd();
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
                        Keep(settings, key, value);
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

        private static void Keep(Dictionary<string, object?> settings, string key, object? value)
        {
            switch (key)
            {
                case "installed" or "maintenance" or "datadirectory" or "dbtype" or "dbhost" or "dbport" or "dbname"
                    or "version" or "instanceid" or "dbtableprefix":
                    settings.Add(key, value);
                    break;
                case "passwordsalt" or "secret" or "dbuser" or "dbpassword":
                    settings.Add(key, value is string s && !string.IsNullOrWhiteSpace(s));
                    break;
                case "apps_paths" or "objectstore" or "objectstore_multibucket":
                    settings.Add(key, null);
                    break;
                case "trusted_domains" or "overwrite.cli.url" or "mysql.utf8mb4":
                    break;
                default:
                    // Unknown settings never expand the executable profile. Classify them
                    // for diagnostics without returning arbitrary keys or values.
                    if (key.StartsWith("db", StringComparison.Ordinal) || key == "pgsql_ssl")
                    {
                        settings["unsupported_db"] = null;
                    }
                    else if (key.StartsWith("encryption", StringComparison.Ordinal)
                        || key.StartsWith("files_external", StringComparison.Ordinal)
                        || key.StartsWith("external_storage", StringComparison.Ordinal)
                        || key.StartsWith("objectstore", StringComparison.Ordinal))
                    {
                        settings["complex_storage"] = null;
                    }
                    else
                    {
                        settings["unsupported"] = null;
                    }
                    break;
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
