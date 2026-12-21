using Custos.Core.Model;

namespace Custos.Linux.Profiles;

// Find, All and Source are the immutable, offline built-in catalog. Only the agent
// resolves additional, locally approved editions. Validation never registers one.
internal static partial class ProfileCatalog
{
    private const string Prefix = "Custos.Profiles.";
    private static readonly Dictionary<string, byte[]> Sources = new(StringComparer.Ordinal);

    internal static IReadOnlyList<ApplicationProfile> All { get; } = Load();

    internal static ApplicationProfile? Find(string? id) => All.FirstOrDefault(p => p.Id == id);
    internal static byte[] Source(string id) => [.. Sources[id]];
    internal static bool IsStrict(string? id) => Find(id) is { IsStrict: true };

    internal static bool IsExternalId(string? id) => ApplicationPolicy.IsValidId(id) && Find(id) is null;

    internal static bool IsExternalPin(string? id, ProfilePin? pin) =>
        IsExternalId(id) && pin is { Revision: > 0 } && ProfileRequest.ValidDigest(pin.Sha256)
            && ProfileRequest.ValidDigest(pin.Publisher);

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
