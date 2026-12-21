using System.Text.Json.Serialization;
using Custos.Core.Model;

namespace Custos.Linux.Profiles;

// All data crosses the local admin socket as bounded bytes. The agent never opens a
// filename chosen by the author or CLI, resolves a repository, or accepts a target.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProfileRequest(string Action, string? Id = null, int? Revision = null, byte[]? Package = null,
    string? Trust = null, string? Accept = null)
{
    internal const string Method = "linux.profile";

    internal static bool ValidDigest(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitUpper);

    internal bool IsValid() => Action switch
    {
        "list" => Id is null && Revision is null && Package is null && Trust is null && Accept is null,
        "show" => ApplicationPolicy.IsValidId(Id) && Revision is null or > 0
            && Package is null && Trust is null && Accept is null,
        "install" => Id is null && Revision is null && Package is { Length: > 0 and <= SignedProfile.MaxBytes }
            && ValidDigest(Trust) && (Accept is null || ValidDigest(Accept)),
        _ => false,
    };
}

internal sealed record ProfileEntry(string Id, string Name, int Revision, string Sha256, string Publisher)
{
    internal static ProfileEntry Describe(SignedProfile signed) =>
        new(signed.Profile.Id, signed.Profile.Name, signed.Profile.Revision, signed.Profile.Digest, signed.Publisher);
}

internal sealed record ProfileResponse(string State, ProfileEntry[]? Items = null, byte[]? Source = null,
    byte[]? Previous = null, string? Approval = null, string? Error = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ProfileRequest))]
[JsonSerializable(typeof(ProfileResponse))]
#if CUSTOS_LINUX
[JsonSerializable(typeof(ProfileArchive))]
#endif
internal sealed partial class ProfileJson : JsonSerializerContext;
