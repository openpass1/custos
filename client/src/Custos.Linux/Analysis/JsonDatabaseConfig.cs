using System.Net;
using System.Text;
using System.Text.Json;
using Custos.Linux.Profiles;

namespace Custos.Linux.Analysis;

/// <summary>Read four literal top-level fields from a bounded local configuration. Never
/// interpret a connection string or use credentials found in the application file.</summary>
internal static class JsonDatabaseConfig
{
    private const int FileLimit = 256 * 1024; // Same byte budget as AppFiles.
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static AppDatabase? Parse(string? json, DatabaseKeys keys)
    {
        if (json is null or { Length: 0 or > FileLimit } || keys is null)
        {
            return null;
        }

        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { keys.Engine, keys.Host, keys.Port, keys.Name };
        if (fields.Count != 4 || fields.Any(string.IsNullOrWhiteSpace))
        {
            return null;
        }

        try
        {
            if (Utf8.GetByteCount(json) > FileLimit)
            {
                return null;
            }

            // Reject duplicates even in ignored subtrees. Never take the last value silently.
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            var root = document.RootElement;
            // Lookups require the exact spelling. A second spelling of a selected key would
            // let a case-insensitive consumer interpret a different endpoint.
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count(p => fields.Contains(p.Name)) != fields.Count
                || !root.TryGetProperty(keys.Port, out var port)
                || port.ValueKind != JsonValueKind.Number || !port.TryGetInt32(out int number) || number is < 1 or > 65535)
            {
                return null;
            }

            string? family = Literal(keys.Engine) switch
            {
                "mysql" or "mariadb" => "mysql",
                "postgresql" => "postgresql",
                _ => null,
            };
            if (family is null || Literal(keys.Host) is not { } host || Literal(keys.Name) is not { } name
                || AppEndpoints.Parse(family, host, name, number) is not { Socket: null } database)
            {
                return null;
            }

            return ExplicitHost(database.Host) ? database : null;

            string? Literal(string key) =>
                root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Invalid UTF-8/UTF-16, malformed JSON, unpaired escaped surrogate. Do not log input.
            return null;
        }
    }

    private static bool ExplicitHost(string host)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            // IPAddress also accepts legacy IPv4 forms such as 127.1 and octal octets.
            return !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any)
                && (host.Contains(':') || host == address.ToString());
        }

        // localhost may silently select a local socket. Keep DNS literal and never resolve it.
        return host != "localhost" && host.Any(char.IsAsciiLetter)
            && host.Split('.').All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-'
                && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }
}
