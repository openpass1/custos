namespace Custos.Linux.Analysis;

/// <summary>Read literal dotenv assignments without sourcing the file, expanding
/// variables or consulting the agent's own environment.</summary>
internal static class EnvConfig
{
    internal static Dictionary<string, string>? Parse(string? text) => LiteralAssignments.Parse(text, ini: false);
}
