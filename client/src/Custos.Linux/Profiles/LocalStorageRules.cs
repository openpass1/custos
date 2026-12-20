using System.Text.Json;

namespace Custos.Linux.Profiles;

// Restrict one already selected configuration. The profile cannot supply a literal to
// compare against, an additional filename, an expression or a fallback storage location.
internal sealed partial class LocalStorageRules
{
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
}
