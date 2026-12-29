using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Model;

namespace Custos.Core.Json;

/// <summary>
/// JSON of the files in C:\ProgramData\CUSTOS\config and of the set manifests: snake_case like appendix A,
/// indented so that an administrator can read them, nulls written out.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    WriteIndented = true,
    Converters = [typeof(UtcTimeConverter)])]
[JsonSerializable(typeof(TaskDefinition))]
[JsonSerializable(typeof(TasksFile))]
[JsonSerializable(typeof(Dictionary<string, List<Backup.SourceMount>>), TypeInfoPropertyName = "SourceMountMap")]
[JsonSerializable(typeof(CredentialsFile))]
[JsonSerializable(typeof(AgentSettings))]
[JsonSerializable(typeof(Cloud.CloudAppsFile))]
[JsonSerializable(typeof(Transfer.ExportFile))]
[JsonSerializable(typeof(Transfer.ExportSecrets))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class ConfigJsonContext : JsonSerializerContext;

/// <summary><c>config\tasks.json</c>.</summary>
public sealed class TasksFile
{
    /// <summary>Grows with every change of the configuration (A.4, A.6).</summary>
    public long ConfigRevision { get; set; }

    public List<TaskDefinition> Tasks { get; set; } = [];

    /// <summary>Local installation records, never part of a task, an export or a Monitor snapshot.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TemplateTaskLink>? TemplateLinks { get; set; }

    /// <summary>Keeps new, literal wildcard masks out of the one-time repair for old Cobian imports.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CobianMasksRepaired { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>TaskRevision is the original local revision, even after subsequent local edits.</summary>
public sealed record TemplateTaskLink(Guid TemplateId, string Publisher, string Digest, int Revision, string TaskId, int TaskRevision);

/// <summary><c>config\credentials.json</c>.</summary>
public sealed class CredentialsFile
{
    public List<StoredCredential> Credentials { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}
