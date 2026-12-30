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

    /// <summary>File imports that require revision-bound commands even after restart. Never sent to a panel.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ImportedTaskIds { get; set; }

    /// <summary>Deleted IDs whose panel-assigned revision still exceeds the local configuration counter.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? DeletedTaskRevisions { get; set; }

    /// <summary>Local installation records, never part of a task, an export or a Monitor snapshot.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TemplateTaskLink>? TemplateLinks { get; set; }

    /// <summary>Machine-protected history keyed by template ID. Older agents preserve unknown root fields.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(TemplateHistoryConverter))]
    public Dictionary<string, ProtectedTemplateHistory>? TemplateHistory { get; set; }

    /// <summary>Keeps new, literal wildcard masks out of the one-time repair for old Cobian imports.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CobianMasksRepaired { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>TaskRevision is the original local revision, even after subsequent local edits.</summary>
public sealed record TemplateTaskLink(Guid TemplateId, string Publisher, string Digest, int Revision, string TaskId, int TaskRevision);

/// <summary>Restored entries can have a stale maximum revision and cannot authorize changes.</summary>
public sealed record ProtectedTemplateHistory(string Data, bool FromBackup = false);

// Damage confined to an optional history entry must not make ConfigStore.Load replace every task
// with an older backup. Keep an unusable entry for that ID so that it cannot authorize an update.
internal sealed class TemplateHistoryConverter : JsonConverter<Dictionary<string, ProtectedTemplateHistory>>
{
    private static readonly ProtectedTemplateHistory Invalid = new("", true);

    public override Dictionary<string, ProtectedTemplateHistory> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var records = new Dictionary<string, ProtectedTemplateHistory>(StringComparer.Ordinal);
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in document.RootElement.EnumerateObject())
            {
                if (!records.TryAdd(item.Name, Parse(item.Value)))
                {
                    records[item.Name] = Invalid;
                }
            }
        }
        return records;
    }

    private static ProtectedTemplateHistory Parse(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object || entry.EnumerateObject().Count() != 2
            || !entry.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String
            || !entry.TryGetProperty("from_backup", out var restored)
            || restored.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return Invalid;
        }
        return new(data.GetString()!, restored.GetBoolean());
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, ProtectedTemplateHistory> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (id, entry) in value)
        {
            writer.WriteStartObject(id);
            writer.WriteString("data", entry.Data);
            writer.WriteBoolean("from_backup", entry.FromBackup);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
}

// Keep the signed package separate from the local before/after rules. A resolved conflict can
// deliberately leave the installed rules different from the publisher's new defaults.
internal sealed record TemplateHistoryEntry(string Format, TemplateTaskLink Link, int MaxRevision, int AppliedRevision,
    byte[] Package, Dictionary<string, string> SlotIds, byte[]? PreviousPackage,
    Templates.TemplateRules? Before, Templates.TemplateRules? Applied);

[JsonSourceGenerationOptions(
#if !CUSTOS_LEGACY
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
#endif
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(TemplateHistoryEntry))]
internal sealed partial class TemplateHistoryJson : JsonSerializerContext;

/// <summary><c>config\credentials.json</c>.</summary>
public sealed class CredentialsFile
{
    public List<StoredCredential> Credentials { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}
