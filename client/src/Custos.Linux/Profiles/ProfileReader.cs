using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Model;

namespace Custos.Linux.Profiles;

// Pure validation shared by the embedded catalog and the unprivileged CLI. Never open
// a path, run a tool, resolve a host or print any part of an untrusted document here.
internal static class ProfileReader
{
    internal const int MaxBytes = 64 * 1024;

    internal static ApplicationProfile Parse(byte[] utf8)
    {
        if (utf8.Length > MaxBytes)
        {
            throw new ProfileException("too_large");
        }
        try
        {
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 5 });
            var root = document.RootElement;
            Fields(root, "schema", "id", "revision", "name", "operations", "restore");
            if (Number(root, "schema") != 1)
            {
                throw new ProfileException("incompatible_schema");
            }

            string id = Text(root, "id", 48);
            if (!ApplicationPolicy.IsValidId(id))
            {
                throw new ProfileException("invalid_profile");
            }
            int revision = Number(root, "revision");
            string name = Text(root, "name", 80);
            var restore = root.GetProperty("restore");
            Fields(restore, "en", "ru");
            string en = Text(restore, "en", 1024);
            string ru = Text(restore, "ru", 1024);

            var operations = root.GetProperty("operations");
            if (operations.ValueKind != JsonValueKind.Array || operations.GetArrayLength() is < 2 or > 17)
            {
                throw new ProfileException("invalid_sequence");
            }

            // One source, zero or more bounded additions, then exactly one compatible capture.
            var first = operations[0];
            var discovery = Step(first);
            if ((id == "nextcloud") != (discovery == ProfileStep.NextcloudConfig))
            {
                throw new ProfileException("invalid_profile");
            }
            ProfileConfig? config = null;
            switch (discovery)
            {
                case ProfileStep.JsonDatabase:
                    Fields(first, "op", "version", "path", "keys");
                    config = new(RelativePath(first), Keys(first.GetProperty("keys")));
                    break;
                case ProfileStep.WordPressConfig:
                case ProfileStep.DovecotConfig:
                case ProfileStep.NextcloudConfig:
                case ProfileStep.CarbonioLayout:
                    Fields(first, "op", "version");
                    break;
                default:
                    throw new ProfileException("invalid_sequence");
            }

            int last = operations.GetArrayLength() - 1;
            var capture = Step(operations[last]);
            Fields(operations[last], "op", "version");
            bool compatible = discovery switch
            {
                ProfileStep.CarbonioLayout => capture == ProfileStep.LvmCapture && last == 1,
                ProfileStep.NextcloudConfig => capture == ProfileStep.LogicalCapture && last == 1,
                ProfileStep.JsonDatabase => capture == ProfileStep.LogicalCapture && last > 1,
                _ => capture == ProfileStep.LogicalCapture,
            };
            if (!compatible)
            {
                throw new ProfileException("invalid_sequence");
            }

            List<ProfilePath> includes = [];
            for (int i = 1; i < last; i++)
            {
                var item = operations[i];
                var type = Step(item);
                if (type is not (ProfileStep.IncludeFile or ProfileStep.IncludeDirectory))
                {
                    throw new ProfileException("invalid_sequence");
                }
                Fields(item, "op", "version", "path");
                string path = RelativePath(item);
                if (path == config?.Path || includes.Any(p => p.Path == path))
                {
                    throw new ProfileException("invalid_path");
                }
                includes.Add(new(path, type == ProfileStep.IncludeFile));
            }

            var pin = new ProfilePin(revision, Convert.ToHexString(SHA256.HashData(utf8)));
            return new(id, name, pin, discovery, config, includes.AsReadOnly(), capture, en, ru);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // JsonException and decoder diagnostics can include input. Keep only a fixed code.
            throw new ProfileException("invalid_json");
        }
    }

    private static ProfileStep Step(JsonElement operation)
    {
        if (operation.ValueKind != JsonValueKind.Object)
        {
            throw new ProfileException("invalid_operation");
        }
        return ProfileOperations.Resolve(Text(operation, "op", 48), Number(operation, "version"));
    }

    private static void Fields(JsonElement item, params ReadOnlySpan<string> expected)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new ProfileException("invalid_profile");
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in item.EnumerateObject())
        {
            if (!expected.Contains(field.Name))
            {
                throw new ProfileException("invalid_profile");
            }
            if (!seen.Add(field.Name))
            {
                throw new ProfileException("duplicate_property");
            }
        }
        if (seen.Count != expected.Length)
        {
            throw new ProfileException("invalid_profile");
        }
    }

    private static int Number(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int n) && n > 0 ? n : throw new ProfileException("invalid_profile");

    private static string Text(JsonElement item, string key, int limit)
    {
        if (!item.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { Length: > 0 } text || text.Length > limit || text.Trim() != text
            || text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator))
        {
            throw new ProfileException("invalid_profile");
        }
        return text;
    }

    private static DatabaseKeys Keys(JsonElement item)
    {
        Fields(item, "engine", "host", "port", "name");
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new(Key("engine"), Key("host"), Key("port"), Key("name"));

        string Key(string field)
        {
            var key = Text(item, field, 64);
            if (!char.IsAsciiLetter(key[0]) || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                || !used.Add(key) || key.Contains("pass", StringComparison.OrdinalIgnoreCase)
                || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || key.Contains("token", StringComparison.OrdinalIgnoreCase)
                || key.Contains("pwd", StringComparison.OrdinalIgnoreCase))
            {
                throw new ProfileException("invalid_operation");
            }
            return key;
        }
    }

    private static string RelativePath(JsonElement item)
    {
        string path = Text(item, "path", 512);
        var parts = path.Split('/');
        if (parts.Length > 16 || parts.Any(part => part.Length is 0 or > 255 || part is "." or ".."
            || !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')))
        {
            throw new ProfileException("invalid_path");
        }
        return path;
    }
}
