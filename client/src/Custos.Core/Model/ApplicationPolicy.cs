namespace Custos.Core.Model;

/// <summary>Validate the persisted application marker. The Linux agent separately verifies
/// the locally approved profile, its revision, inputs and capture operation before execution.</summary>
public static class ApplicationPolicy
{
    // Version 1 has a fixed meaning. A newer profile cannot reuse a reserved name to
    // change its capture mode or inherit the remote permissions of an older profile.
    private static bool Reserved(string kind) => kind is "wordpress" or "dovecot" or "carbonio";

    public static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= 48 } && id[0] is >= 'a' and <= 'z'
        && !id.EndsWith('-') && !id.Contains("--", StringComparison.Ordinal)
        && id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    internal static bool IsPlanId(string? id) =>
        id is { Length: 64 } && id.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    public static bool IsLogical(ApplicationReference? reference) =>
        reference is not null && IsPlanId(reference.PlanId)
        && (reference is { Version: 1, Capture: null } && AllowsRemoteProfile(reference.Kind)
            || reference is { Version: 2, Capture: "logical" } && IsValidId(reference.Kind) && !Reserved(reference.Kind));

    public static bool IsStrict(ApplicationReference? reference) =>
        reference is { CredentialId: null } && IsPlanId(reference.PlanId)
        && (reference is { Version: 1, Kind: "carbonio", Capture: null }
            || reference is { Version: 2, Capture: "lvm" } && IsValidId(reference.Kind) && !Reserved(reference.Kind));

    // Capture mode and permission to run unattended are independent.
    public static bool RequiresManualApproval(ApplicationReference? reference) =>
        IsStrict(reference) || reference is { Kind: "nextcloud", Version: 2 };

    public static bool AllowsRemoteProfile(string? kind) => kind is "wordpress" or "dovecot";

    public static bool CanRemote(ApplicationReference? reference) => reference is { Version: 1 } && IsLogical(reference);

    public static ApplicationReference Reference(string kind, string planId, bool strict)
    {
        if (!IsValidId(kind))
        {
            throw new ArgumentException("Invalid application profile ID.", nameof(kind));
        }
        if (!IsPlanId(planId))
        {
            throw new ArgumentException("Invalid application plan ID.", nameof(planId));
        }
        if (!Reserved(kind))
        {
            return new ApplicationReference(kind, planId, 2) { Capture = strict ? "lvm" : "logical" };
        }
        if (strict != (kind == "carbonio"))
        {
            throw new ArgumentException("The selected capture mode is incompatible with this profile.", nameof(strict));
        }

        return new ApplicationReference(kind, planId);
    }
}
