using System.Globalization;
using System.Text;
using System.Text.Json;
using Custos.Linux.Profiles;

namespace Custos.Linux.Analysis;

// Only a candidate database identity and fixed rejection codes may leave a reader. It has no
// access to task objects, credentials, the network, archive paths or destinations.
internal static class DatabaseConfig
{
    private const int FileLimit = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static AppDatabase? Parse(ProfileStep step, string? text, DatabaseKeys keys, out bool unrelated) =>
        Parse(step, text, keys, out unrelated, null, "", out _);

    internal static AppDatabase? Parse(ProfileStep step, string? text, DatabaseKeys keys, out bool unrelated,
        ApplicationProfile? profile, string root, out string? issue)
    {
        unrelated = false;
        issue = null;
        if (step == ProfileStep.JsonDatabase)
        {
            // Preserve the v1 semantics, in particular integer ports and flat keys.
            return JsonDatabaseConfig.Parse(text, keys, out unrelated);
        }

        HashSet<string> typed = [];
        var fields = step switch
        {
            ProfileStep.IniDatabase => IniConfig.Parse(text),
            ProfileStep.EnvDatabase => EnvConfig.Parse(text),
            ProfileStep.YamlDatabase => YamlConfig.Parse(text, out typed),
            ProfileStep.NestedJsonDatabase => ReadObjects(text, keys),
            _ => null,
        };
        if (fields is null || fields.Count == 0)
        {
            return null;
        }
        if (!fields.TryGetValue(keys.Engine, out string? engine) || !fields.TryGetValue(keys.Host, out string? host)
            || !fields.TryGetValue(keys.Name, out string? name))
        {
            // No evidence at all is different from a partial or case-mismatched config.
            // A parent .env or config.yml must not hide a real installation one level lower.
            string?[] paths = [keys.Engine, keys.Host, keys.Name, keys.Port];
            unrelated = !paths.Any(path => path is not null && fields.Keys.Any(field =>
                First(field).Equals(First(path), StringComparison.OrdinalIgnoreCase)));
            return null;
        }
        if (step == ProfileStep.YamlDatabase && fields.Keys.Any(path => Alternative(path, keys.Host)))
        {
            return null;
        }
        if (typed.Contains(keys.Engine) || typed.Contains(keys.Host) || typed.Contains(keys.Name)
            || (step == ProfileStep.EnvDatabase && (Reserved(host) || Reserved(name))))
        {
            return null;
        }

        if (profile?.Config?.Storage is { } storage)
        {
            // Validate the same parsed assignments that supplied the DB. Do not fetch
            // another document or retain the field dictionary beyond this call.
            issue = storage.Check(fields, root, profile);
            if (step == ProfileStep.EnvDatabase && host.Contains(':') && !(host.StartsWith('[') && host.EndsWith(']')))
            {
                return null;
            }
        }

        int? port = null;
        if (keys.Port is { } key)
        {
            if (!fields.TryGetValue(key, out string? literal) || !ValidPort(literal, out int number))
            {
                return null;
            }
            port = number;
        }
        else
        {
            int colon = host.LastIndexOf(':');
            if (step != ProfileStep.IniDatabase || colon <= 0 || !ValidPort(host[(colon + 1)..], out _)
                || fields.Keys.Any(k => k.Equals(keys.Host[..(keys.Host.LastIndexOf('.') + 1)] + "port", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
        }

        string? family = engine switch
        {
            "mysql" or "mysql2" or "mariadb" => "mysql",
            "postgresql" or "postgres" or "pgsql" or "pg" => "postgresql",
            _ => null,
        };
        return family is not null
            && AppEndpoints.Parse(family, host, name, port) is { Port: not null, Socket: null } database
            && AppEndpoints.ExplicitHost(database.Host) ? database : null;

        static string First(string path)
        {
            int dot = path.IndexOf('.');
            return dot < 0 ? path : path[..dot];
        }
        static bool Reserved(string value) => value.ToLowerInvariant() is "true" or "false" or "null" or "empty";
        static bool ValidPort(string literal, out int port) =>
            int.TryParse(literal, NumberStyles.None, CultureInfo.InvariantCulture, out port)
                && port is >= 1 and <= 65535 && literal[0] != '0' && literal.Length <= 5 && literal.All(char.IsAsciiDigit);
    }

    // A site may have its own top-level URL. A URL next to a selected database
    // address, or a socket/DSN on the same connection path, needs manual review.
    private static bool Alternative(string path, string host)
    {
        int start = path.LastIndexOf('.') + 1;
        if (!host.StartsWith(path[..start], StringComparison.OrdinalIgnoreCase)) return false;
        return IsConnectionOverride(path[start..], allowSiteUrl: start == 0 && host.Contains('.'));
    }

    // Only normalize spellings for refusal. Positive mappings still require exact keys.
    // For example, an application can use dbURL in preference to the whole db object.
    internal static bool IsConnectionOverride(string name, bool allowSiteUrl)
    {
        string key = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (key.StartsWith("database", StringComparison.Ordinal))
        {
            key = key[8..];
            allowSiteUrl = false;
        }
        else if (key.StartsWith("db", StringComparison.Ordinal))
        {
            key = key[2..];
            allowSiteUrl = false;
        }
        return key is "socket" or "socketpath" or "unixsocket" or "dsn" or "connectionstring"
            or "connectionurl" or "connectionuri" or "hostfile" or "portfile" or "urlfile"
            || !allowSiteUrl && key is "url" or "uri";
    }

    // Only descend into literal objects. Dotted property names must not alias
    // nested paths. No arrays as selectors, JSONPath, includes or substitution.
    private static Dictionary<string, string>? ReadObjects(string? text, DatabaseKeys keys)
    {
        if (text is null or { Length: 0 or > FileLimit } || keys.Port is null)
        {
            return null;
        }
        try
        {
            if (Utf8.GetByteCount(text) > FileLimit) return null;
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            int budget = 1024;
            return doc.RootElement.ValueKind == JsonValueKind.Object && Visit(doc.RootElement, "") ? values : null;

            bool Visit(JsonElement current, string prefix)
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var member in current.EnumerateObject())
                {
                    string key = member.Name;
                    if (--budget < 0 || key.Length is 0 or > 256 || key.Contains('.') || key.Any(char.IsControl) || !names.Add(key))
                    {
                        return false;
                    }
                    string path = prefix + key;
                    var value = member.Value;
                    if (path == keys.Engine || path == keys.Host || path == keys.Name || path == keys.Port)
                    {
                        if (path == keys.Port && value.ValueKind == JsonValueKind.Number)
                        {
                            values.Add(path, value.GetRawText());
                        }
                        else if (value.ValueKind == JsonValueKind.String)
                        {
                            values.Add(path, value.GetString()!);
                        }
                        else return false;
                    }
                    else
                    {
                        // Only the presence of unrelated fields matters. Never retain their values.
                        if (prefix.Length == 0) values.Add(path, "");
                        if (value.ValueKind == JsonValueKind.Object && !Visit(value, path + ".")) return false;
                        if (Alternative(path, keys.Host)) return false;
                    }
                }
                return true;
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
