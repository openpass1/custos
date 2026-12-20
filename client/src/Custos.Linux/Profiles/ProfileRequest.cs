using System.Text.Json.Serialization;
using Custos.Core.Model;
using Custos.Linux.Analysis;

namespace Custos.Linux.Profiles;

// All data crosses the local admin socket as bounded bytes. The agent never opens a
// filename chosen by the author or CLI, resolves a repository, or accepts a target.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProfileRequest(string Action, string? Id = null, int? Revision = null, byte[]? Package = null,
    string? Trust = null, string? Accept = null)
{
    internal const string Method = "linux.profile";

    internal bool IsValid() => Action switch
    {
        "list" => Id is null && Revision is null && Package is null && Trust is null && Accept is null,
        "show" => ApplicationPolicy.IsValidId(Id) && Revision is null or > 0
            && Package is null && Trust is null && Accept is null,
        "install" => Id is null && Revision is null && Package is { Length: > 0 and <= SignedProfile.MaxBytes }
            && ApplicationRequest.ValidDigest(Trust) && (Accept is null || ApplicationRequest.ValidDigest(Accept)),
        _ => false,
    };
}

internal sealed record ProfileEntry(string Id, string Name, int Revision, string Sha256, string Publisher);

internal sealed record ProfileResponse(string State, ProfileEntry[]? Items = null, byte[]? Source = null,
    byte[]? Previous = null, string? Approval = null, string? Error = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ProfileRequest))]
[JsonSerializable(typeof(ProfileResponse))]
[JsonSerializable(typeof(ProfileArchive))]
internal sealed partial class ProfileJson : JsonSerializerContext;
