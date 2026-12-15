using System.Text.Json;
using Custos.Service.Platform;

namespace Custos.Linux.Profiles;

// Restrict one already selected configuration. The profile cannot supply a literal to
// compare against, an additional filename, an expression or a fallback storage location.
internal sealed class LocalStorageRules
{
    internal const string Unknown = "storage_unconfirmed";
    internal const string Outside = "storage_outside";
    internal const string Override = "storage_override";
    internal const string Attachments = "storage_attachments";
    internal const string Images = "storage_images";
    internal const string Documents = "storage_documents";

    internal static string? Explain(string code) => code switch
    {
        Unknown => LinuxStrings.AppStorageUnconfirmed,
        Outside => LinuxStrings.AppStorageOutside,
        Override => LinuxStrings.AppStorageOverride,
        Attachments => LinuxStrings.AppStorageAttachments,
        Images => LinuxStrings.AppStorageImages,
        Documents => LinuxStrings.AppStorageDocuments,
        _ => null,
    };

    private readonly Dictionary<string, string> _rules = new(StringComparer.Ordinal);

    private LocalStorageRules() { }

    internal static LocalStorageRules Read(ProfileStep step, JsonElement fields)
    {
        if (step is not (ProfileStep.EnvDatabase or ProfileStep.IniDatabase) || fields.ValueKind != JsonValueKind.Object)
        {
            throw new ProfileException("invalid_operation");
        }
        var result = new LocalStorageRules();
        foreach (var field in fields.EnumerateObject())
        {
            if (result._rules.Count >= 32 || field.Value.ValueKind != JsonValueKind.String
                || field.Value.GetString() is not { } rule || !Allowed(step, field.Name, rule))
            {
                throw new ProfileException("invalid_operation");
            }
            if (!result._rules.TryAdd(field.Name, rule))
            {
                throw new ProfileException("duplicate_property");
            }
        }
        if (!result._rules.Values.Any(rule => rule is "local" or "directory" or "marker"))
        {
            throw new ProfileException("invalid_operation");
        }
        return result;
    }

    private static bool Allowed(ProfileStep step, string key, string rule)
    {
        if (step == ProfileStep.EnvDatabase)
        {
            return key switch
            {
                "STORAGE_TYPE" or "FILESYSTEM_DISK" or "PROTECTED_DOWNLOAD_DISK" or "DOCUMENT_DISK" => rule == "local",
                "STORAGE_IMAGE_TYPE" or "STORAGE_ATTACHMENT_TYPE" => rule is "local" or "local_if_set",
                "MULTI_DB_ENABLED" => rule == "disabled",
                "LARAVEL_STORAGE_PATH" or "APP_CONFIG_CACHE" => rule == "absent",
                _ => false,
            };
        }
        return key switch
        {
            "server.APP_DATA_PATH" => rule == "directory",
            "repository.ROOT" => rule == "marker",
            "server.LFS_CONTENT_PATH" or "picture.AVATAR_UPLOAD_PATH" or "picture.REPOSITORY_AVATAR_UPLOAD_PATH"
                or "security.SECRET_KEY_URI" or "security.INTERNAL_TOKEN_URI" or "server.LFS_JWT_SECRET_URI"
                or "oauth2.JWT_SECRET_URI" or "oauth2.JWT_SIGNING_PRIVATE_KEY_FILE" => rule == "absent",
            "picture.AVATAR_STORAGE_TYPE" or "picture.REPOSITORY_AVATAR_STORAGE_TYPE" => rule == "local_if_set",
            _ => key.Split('.') is ["storage" or "attachment" or "lfs" or "packages" or "avatar" or "repo-avatar"
                or "repo-archive", var leaf] && (leaf, rule) is ("PATH", "absent") or ("STORAGE_TYPE", "local_if_set"),
        };
    }

    internal void ValidateSources(List<ProfilePath> includes, string? marker)
    {
        if (includes.Count == 0 || _rules.ContainsValue("directory") && includes.Count(p => !p.IsFile) != 1
            || _rules.ContainsValue("marker") && marker is null
            || _rules.ContainsValue("local_if_set") && !_rules.ContainsValue("local") && !_rules.ContainsValue("directory"))
        {
            throw new ProfileException("invalid_sequence");
        }
    }

    internal string Describe() => string.Join(", ", _rules.Select(pair => pair.Key + "=" + pair.Value));

    // No configuration value ever becomes a path. Even for a path-valued key the
    // comparison is against a directory the administrator is already reviewing.
    internal string? Check(Dictionary<string, string> fields, string root, ApplicationProfile profile)
    {
        foreach (string key in fields.Keys)
        {
            if (profile.Discovery == ProfileStep.EnvDatabase && IsAlternateDatabase(key))
            {
                return Override;
            }
            // Do not silently interpret a differently cased optional field as missing.
            if (!_rules.ContainsKey(key) && _rules.Keys.Any(expected =>
                key.Equals(expected, StringComparison.OrdinalIgnoreCase)
                || key.Equals(expected + "_FILE", StringComparison.OrdinalIgnoreCase)))
            {
                return Override;
            }
        }
        foreach (var (key, rule) in _rules)
        {
            if (!fields.TryGetValue(key, out string? value))
            {
                if (rule is "absent" or "local_if_set") continue;
                return Unknown;
            }
            if (rule == "absent") return Override;
            if (value.Length == 0) return Unknown;
            bool matches = rule switch
            {
                "local" or "local_if_set" => value == "local",
                "disabled" => value == "false",
                "directory" => value == Path.Combine(root, profile.Includes.Single(p => !p.IsFile).Path),
                "marker" => value == Path.Combine(root, profile.Config!.MarkerDirectory!),
                _ => false,
            };
            if (!matches)
            {
                return key switch
                {
                    "STORAGE_IMAGE_TYPE" => Images,
                    "STORAGE_ATTACHMENT_TYPE" or "attachment.STORAGE_TYPE" => Attachments,
                    "DOCUMENT_DISK" or "PROTECTED_DOWNLOAD_DISK" => Documents,
                    "MULTI_DB_ENABLED" => Override,
                    _ => Outside,
                };
            }
        }
        return null;
    }

    private static bool IsAlternateDatabase(string key)
    {
        // Numbered connection settings may take precedence even with multi-DB mode disabled.
        return char.IsAsciiDigit(key[^1]) && (key.StartsWith("DB_", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("DATABASE_", StringComparison.OrdinalIgnoreCase));
    }
}
