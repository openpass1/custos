using Custos.Core.Model;

namespace Custos.Core.Templates;

/// <summary>Local choices by the recipient. Never part of the signed template or its export.</summary>
public sealed class TemplateBindings
{
    public string Name { get; set; } = string.Empty;
    public List<TemplateFileBinding> Sources { get; set; } = [];
    public List<TemplateDatabaseBinding> Databases { get; set; } = [];
    public List<TaskDestination> Destinations { get; set; } = [];
    public ScheduleOptions Schedule { get; set; } = new() { Type = ScheduleTypes.Manual, CatchUp = false };
    public bool QuiesceConfirmed { get; set; }
    public bool GlobalRolesConfirmed { get; set; }
}

public sealed record TemplateFileBinding(string Slot, string Path, string? CredentialId = null);

/// <summary>For a server the recipient must explicitly choose its host, engine and database list.</summary>
public sealed record TemplateDatabaseBinding(string Slot, TaskDatabaseServer Server);
