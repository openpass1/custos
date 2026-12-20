using System.Globalization;
using Custos.Gui;
using Custos.Linux.Profiles;

namespace Custos.Desktop;

/// <summary>Render the verified description. No filename, IPC diagnostics or approval token is display text.</summary>
internal static class ProfileDetails
{
    internal static void AddTo(FormDialog dialog, ApplicationProfile current, string publisher, ApplicationProfile? previous = null)
    {
        var items = dialog.Items;
        items.Add(new LabelItem(Strings.Format(DesktopStrings.ProfilesIdentity, current.Id, current.Revision), strong: true));
        items.Add(new LabelItem(DesktopStrings.ProfilesPublisher));
        items.Add(new LabelItem(publisher, strong: true));
        Field(DesktopStrings.ProfilesName, profile => Quote(profile.Name));
        if (previous is not null)
        {
            Field(DesktopStrings.ProfilesRevision, profile => profile.Revision.ToString(CultureInfo.InvariantCulture));
        }
        Field(DesktopStrings.ApplicationFingerprint, profile => profile.Digest);
        Field(DesktopStrings.ProfilesConfig, profile => profile.Discovery switch
        {
            ProfileStep.WordPressConfig => "wp-config.php",
            ProfileStep.DovecotConfig => "dovecot.conf",
            _ => profile.Config?.Path,
        });
        Field(DesktopStrings.ProfilesKeys, profile => profile.Config?.Keys is { } keys
            ? $"engine={keys.Engine}, host={keys.Host}, port={keys.Port ?? "host:port"}, name={keys.Name}" : null);
        Field(DesktopStrings.ProfilesSteps, Steps);
        Field(DesktopStrings.ProfilesRestoreRu, profile => Quote(profile.RestoreRu));
        Field(DesktopStrings.ProfilesRestoreEn, profile => Quote(profile.RestoreEn));

        void Field(string title, Func<ApplicationProfile, string?> select)
        {
            string? before = previous is null ? null : select(previous);
            string? after = select(current);
            if (before is null && after is null)
            {
                return;
            }
            items.Add(new LabelItem(title, strong: true));
            if (previous is not null && before != after)
            {
                items.Add(new NoteItem(DesktopStrings.ProfilesBefore, Tone.Caution));
                items.Add(new LabelItem(before ?? "—"));
                items.Add(new NoteItem(DesktopStrings.ProfilesAfter, Tone.Ok));
            }
            items.Add(new LabelItem(after ?? "—"));
        }
    }

    private static string Quote(string value) => "«" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("«", "\\«", StringComparison.Ordinal).Replace("»", "\\»", StringComparison.Ordinal) + "»";

    private static string Steps(ApplicationProfile profile)
    {
        static string Operation(ProfileStep step)
        {
            var op = ProfileOperations.All.Single(item => item.Step == step);
            return op.Id + " v" + op.Version.ToString(CultureInfo.InvariantCulture);
        }

        var steps = new List<string> { Operation(profile.Discovery) };
        if (profile.Config?.MarkerDirectory is { } marker)
        {
            steps.Add(Operation(ProfileStep.MatchDirectory) + " · " + marker);
        }
        if (profile.Config?.Storage is { } storage)
        {
            steps.Add(Operation(ProfileStep.LocalStorage) + " · " + storage.Describe());
        }
        foreach (var include in profile.Includes)
        {
            steps.Add(Operation(include.IsFile ? ProfileStep.IncludeFile : ProfileStep.IncludeDirectory) + " · " + include.Path);
        }
        steps.Add(Operation(profile.Capture));
        return string.Join(Environment.NewLine, steps);
    }

    internal static string Problem(string code) => code switch
    {
        "invalid_signature" => DesktopStrings.ProfilesBadSignature,
        "package_too_large" or "too_large" => DesktopStrings.ProfilesTooLarge,
        "invalid_package" or "invalid_profile" or "duplicate_property" or "invalid_json" or "invalid_sequence"
            or "invalid_path" or "invalid_operation" => DesktopStrings.ProfilesBadFile,
        "reserved_profile" or "restricted_operation" or "incompatible_operation" or "incompatible_schema" => DesktopStrings.ProfilesUnsupported,
        "publisher_changed" or "untrusted_publisher" => DesktopStrings.ProfilesWrongPublisher,
        "revision_conflict" => DesktopStrings.ProfilesRevisionConflict,
        "approval_changed" or "not_found" => DesktopStrings.ProfilesStale,
        "profile_limit" => DesktopStrings.ProfilesLimit,
        "profile_storage" => DesktopStrings.ProfilesStorage,
        _ => DesktopStrings.ProfilesBadResponse,
    };
}
