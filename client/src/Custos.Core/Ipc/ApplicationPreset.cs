#if !CUSTOS_LEGACY
using System.Text.Json.Serialization;

namespace Custos.Core.Ipc;

// Administrative Linux IPC only. Neither this request nor its database fields
// belong to the signed application wizard protocol used by the panel.
public sealed record ApplicationPresetRequest(string Action)
{
    public const string Method = "linux.application-preset";
    public string? Id { get; init; }
    public ApplicationPresetSpec? Spec { get; init; }
}

public sealed record ApplicationPresetSpec(string Name, string Engine, string Host, int Port,
    string Database, string[] Folders, string? AccountId = null, string? BinDir = null);

public sealed record ApplicationPresetResult(bool Ok, string? Code = null)
{
    public ApplicationWizardTemplate[] Presets { get; init; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ApplicationPresetRequest))]
[JsonSerializable(typeof(ApplicationPresetResult))]
public sealed partial class ApplicationPresetJson : JsonSerializerContext;
#endif
