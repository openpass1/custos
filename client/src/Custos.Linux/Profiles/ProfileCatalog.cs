using Custos.Core.Model;
using Custos.Linux.Analysis;

namespace Custos.Linux.Profiles;

// Find, All and Source are the immutable, offline built-in catalog. Only the agent
// resolves additional, locally approved editions. Validation never registers one.
internal static class ProfileCatalog
{
    private const string Prefix = "Custos.Profiles.";
    private static readonly Dictionary<string, byte[]> Sources = new(StringComparer.Ordinal);

    internal static IReadOnlyList<ApplicationProfile> All { get; } = Load();

    internal static ApplicationProfile? Find(string? id) => All.FirstOrDefault(p => p.Id == id);
    internal static byte[] Source(string id) => [.. Sources[id]];
    internal static bool IsStrict(string? id) => Find(id) is { IsStrict: true };

    internal static bool IsExternalId(string? id) => ApplicationPolicy.IsValidId(id) && Find(id) is null;

    internal static bool IsExternalPin(string? id, ProfilePin? pin) =>
        IsExternalId(id) && pin is { Revision: > 0 } && ApplicationRequest.ValidDigest(pin.Sha256)
            && ApplicationRequest.ValidDigest(pin.Publisher);

    internal static ApplicationProfile? Resolve(string? id, ProfilePin? pin = null)
    {
        if (Find(id) is { } builtin)
        {
            return pin is null || pin == builtin.Pin ? builtin : null;
        }
        return IsExternalId(id) ? InstalledProfiles.Store.Resolve(id!, pin) : null;
    }

    internal static bool Matches(string? id, ProfilePin? pin)
    {
        if (Find(id) is not { } current)
        {
            return IsExternalPin(id, pin) && Resolve(id, pin) is not null;
        }
        // Plans made before profile pins existed have exactly these semantics.
        // Never update these hashes to follow a new revision.
        return pin is not null ? current.Pin == pin
            : current.Revision == 1 && current.Digest == (id switch
            {
                "wordpress" => "3C74C0E9A07D1112A78D40D9D4693ED6A616F0BD24D72D2E6C405F4A4DC336EE",
                "dovecot" => "7F359711890593B3FA0BEF3EEDB769DFBFE24C590A4E9D73363D772C4296989F",
                "carbonio" => "3F1837D004956D6C8264FC603458A1C9111A2737AA4C569EAA7B2AC3FABBF3DB",
                _ => null,
            });
    }

    private static System.Collections.ObjectModel.ReadOnlyCollection<ApplicationProfile> Load()
    {
        var assembly = typeof(ProfileCatalog).Assembly;
        List<ApplicationProfile> profiles = [];
        foreach (string key in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(key)!;
            if (stream.Length > ProfileReader.MaxBytes)
            {
                throw new ProfileException("too_large");
            }
            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            var profile = ProfileReader.Parse(data);
            // Keep the fixed built-in meanings and permissions, even when reviewing a new revision.
            bool compatible = profile.Id switch
            {
                "wordpress" => profile.Discovery == ProfileStep.WordPressConfig,
                "dovecot" => profile.Discovery == ProfileStep.DovecotConfig,
                "nextcloud" => profile.Discovery == ProfileStep.NextcloudConfig,
                "carbonio" => profile.Discovery == ProfileStep.CarbonioLayout,
                _ => true,
            };
            if (!compatible || key != Prefix + profile.Id + ".json" || !Sources.TryAdd(profile.Id, data))
            {
                throw new ProfileException("invalid_profile");
            }
            profiles.Add(profile);
        }
        return profiles.AsReadOnly();
    }
}
