using Custos.Service.Platform;

namespace Custos.Linux.Profiles;

internal sealed partial class LocalStorageRules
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
