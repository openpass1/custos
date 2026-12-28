using System.Text.Json.Serialization;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Linux.Profiles;

namespace Custos.Linux.Analysis;

// Validate the envelope without requiring the CLI to read the agent's private
// catalog. The agent must resolve an installed ID before looking at any source.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ApplicationRequest(string Action, string TaskId, int Revision)
{
    internal const string Method = "linux.application";

    public string? Kind { get; init; }
    public string? Root { get; init; }
    public string? Destination { get; init; }
    public string? Name { get; init; }
    public string? ReplaceId { get; init; }
    public int? ReplaceRevision { get; init; }
    public string? Accept { get; init; }
    public bool Remote { get; init; }
    public string? SetRunId { get; init; }
    public string? DestinationId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Preset { get; init; }

    internal bool IsValid() =>
        (Destination is null ? ValidId(TaskId) && Revision >= 0 : TaskId is "" && Revision == 0) && ValidOptions()
        && (ReplaceId is null ? ReplaceRevision is null
            : ValidId(ReplaceId) && ReplaceRevision >= 0 && !ReplaceId.Equals(TaskId, StringComparison.OrdinalIgnoreCase));

    internal bool ValidOptions() => Action switch
    {
        "plan" => SetRunId is null && DestinationId is null && ValidProfile() && (!Preset || Destination is null && !ProfileCatalog.IsStrict(Kind))
            && Name is { Length: > 0 and <= 200 } && Name.Trim() == Name && !Name.Any(char.IsControl)
            && (Accept is null || ValidDigest(Accept)),
        "check" or "receipt" => Kind is null && Root is null && Destination is null && Name is null && ReplaceId is null
            && ReplaceRevision is null && Accept is null && !Remote && !Preset
            && (Action == "check" ? SetRunId is null && DestinationId is null : ValidId(SetRunId) && ValidId(DestinationId)),
        _ => false,
    };

    private bool ValidProfile() => ProfileCatalog.Find(Kind) switch
    {
        { IsStrict: false } => Destination is null && Root is not null && AnalysisRequest.ValidRoot(Root)
            && (!Remote || ApplicationPolicy.AllowsRemoteProfile(Kind)),
        { IsStrict: true } => Root is null && !Remote && (Destination is null
            || TaskId is "" && AnalysisRequest.ValidRoot(Destination) && !Custos.Core.Backup.PathVariables.HasVariables(Destination)),
        null => ProfileCatalog.IsExternalId(Kind) && Destination is null && !Remote
            && Root is not null && AnalysisRequest.ValidRoot(Root),
    };

    internal static bool ValidDigest(string? text) => ProfileRequest.ValidDigest(text);

    private static bool ValidId(string? id) => id is { Length: 36 } && Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty;
}

internal sealed record ApplicationResponse(string State, string? PlanId = null, TaskDefinition? Task = null,
    string[]? Notices = null, ApplicationStatus? Status = null, ProfilePin? Profile = null, string? ManifestSha256 = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApplicationRequest))]
[JsonSerializable(typeof(ApplicationResponse))]
internal sealed partial class ApplicationJson : JsonSerializerContext;
