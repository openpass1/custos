#if !CUSTOS_LEGACY
using System.Text.Json.Serialization;

namespace Custos.Core.Ipc;

// The wizard can select an existing template, never supply a destination or
// credentials. OperatorId is assigned by the authenticated panel, not Desktop.
public sealed record ApplicationWizardRequest
{
    public const string Method = "linux.application-wizard";
    public string Action { get; init; } = "";
    public string? OperatorId { get; init; }
    public string[]? Roots { get; init; }
    public string? Kind { get; init; }
    public string? Root { get; init; }
    public string? TemplateId { get; init; }
    public int? TemplateRevision { get; init; }
    public string? Name { get; init; }
    public string? ReplaceId { get; init; }
    public int? ReplaceRevision { get; init; }
    public string? Confirmation { get; init; }

    // Local Desktop only. Opt in on discovery so older clients with strict JSON
    // readers see their original fields. Only a plan may select a schedule.
    public bool? IncludePresetSchedules { get; init; }
    public string? PresetSchedule { get; init; } // "manual" or one daily HH:mm in agent time
}

public sealed record ApplicationWizardResult
{
    public bool Ok { get; init; }
    public string? Code { get; init; }
    public ApplicationWizardDiscovery? Discovery { get; init; }
    public ApplicationWizardPlan? Plan { get; init; }
    public string? TaskId { get; init; }
}

public sealed record ApplicationWizardDiscovery
{
    public bool Partial { get; init; }
    public string[] Roots { get; init; } = [];
    public ApplicationWizardTemplate[] Templates { get; init; } = [];
    public ApplicationWizardSite[] Sites { get; init; } = [];
    public ApplicationWizardTask[] Tasks { get; init; } = [];
}

public sealed record ApplicationWizardTemplate
{
    public string Id { get; init; } = "";
    public int Revision { get; init; }
    public string Name { get; init; } = "";
    public bool? CanSchedulePreset { get; init; }
}

public sealed record ApplicationWizardSite
{
    public string Kind { get; init; } = "";
    public string Root { get; init; } = "";
    public int ProfileRevision { get; init; }
    public bool External { get; init; }
    public bool Ready { get; init; }
}

public sealed record ApplicationWizardTask
{
    public string Id { get; init; } = "";
    public int Revision { get; init; }
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Root { get; init; } = "";
    public string TemplateId { get; init; } = "";
    public string? PresetSchedule { get; init; }
}

public sealed record ApplicationWizardPlan
{
    public string Kind { get; init; } = "";
    public string Root { get; init; } = "";
    public string Name { get; init; } = "";
    public int ProfileRevision { get; init; }
    public string ProfileSha256 { get; init; } = "";
    public bool External { get; init; }
    public bool Manual { get; init; }
    public bool Enabled { get; init; }
    public string Schedule { get; init; } = "";
    public string? PresetSchedule { get; init; }
    public string[] Sources { get; init; } = [];
    public string[] Destinations { get; init; } = [];
    public string? Engine { get; init; }
    public string? Database { get; init; }
    public string[] Changes { get; init; } = [];
    public string? Blocked { get; init; }
    public string? Confirmation { get; init; }
    public string[]? PreviousSources { get; init; }
    public string? PreviousDatabase { get; init; }
    public string? PreviousEngine { get; init; }
    public int? PreviousProfileRevision { get; init; }
    public string? PreviousProfileSha256 { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ApplicationWizardRequest))]
[JsonSerializable(typeof(ApplicationWizardResult))]
public sealed partial class ApplicationWizardJson : JsonSerializerContext;
#endif
