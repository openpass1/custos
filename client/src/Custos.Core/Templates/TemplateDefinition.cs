namespace Custos.Core.Templates;

/// <summary>Portable rules only. Each slot is resolved independently by the recipient.</summary>
public sealed record TemplateDefinition(
    Guid Id, int Revision, string Title, string MinimumClient,
    IReadOnlyList<TemplateSource> Sources, IReadOnlyList<TemplateDatabase> Databases,
    TemplateFilters Filters, string Consistency, IReadOnlyList<string> RestoreSteps);

/// <summary>Slot is a public label, never a folder, a file name or a local task source ID.</summary>
public sealed record TemplateSource(string Slot, string Kind, bool Recursive);

/// <summary>The recipient chooses the connection, credentials and database for this slot.</summary>
public sealed record TemplateDatabase(string Slot, string Engine);

/// <summary>Only portable masks. A slash separates components below a bound source folder.</summary>
public sealed record TemplateFilters(
    IReadOnlyList<string> Include, IReadOnlyList<string> Exclude, IReadOnlyList<string> ExcludeDirs,
    bool SkipHidden = false, bool SkipSystem = true, bool SkipTemp = true);

/// <summary>A stable error code. Do not copy untrusted names, file contents or provider errors to the journal.</summary>
public sealed class TemplateException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
