namespace Custos.Linux.Profiles;

internal static partial class ProfileCatalog
{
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
}
