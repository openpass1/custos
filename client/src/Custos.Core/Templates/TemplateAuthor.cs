using Custos.Core.Agent;
using Custos.Core.Model;

namespace Custos.Core.Templates;

/// <summary>Create portable rules from scratch or from an explicit selection in the author's task.</summary>
public static class TemplateAuthor
{
    /// <summary>Protected tasks need new local approval and cannot be reduced to ordinary sources.</summary>
    public static bool SupportsTask(TaskDefinition task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Application is null && task.Sources is not null && task.DbServers is not null
            && (task.Sources.Count > 0 || task.DbServers.Count > 0)
            && !ConfigStore.IsSnapshotTask(task) && !ConfigStore.IsWorkspaceDatabaseTask(task)
            && task.Sources.All(source => source is not null && source.Kind != SourceKinds.Ssh)
            && task.DbServers.All(db => db is not null);
    }

    /// <summary>Indices are zero-based. Only selected slots and explicitly requested masks are exported.</summary>
    public static TemplateDefinition FromTask(TaskDefinition task, string title, IReadOnlyList<int> sources,
        IReadOnlyList<int> databases, bool includeFilters)
    {
        if (task is null || task.Sources is null || task.DbServers is null || sources is null || databases is null
            || (sources.Count == 0 && databases.Count == 0))
        {
            throw new TemplateException("invalid_selection");
        }
        if (!SupportsTask(task))
        {
            throw new TemplateException("unsupported_task");
        }

        // Only copy public properties. Local IDs, names, credentials and extension data stay in the task.
        var files = new List<TemplateSource>();
        foreach (var source in Selected(task.Sources, sources))
        {
            string slot = FormattableString.Invariant($"files-{files.Count + 1}");
            files.Add(source.Kind switch
            {
                SourceKinds.Folder or SourceKinds.Unc => new TemplateSource(slot, SourceKinds.Folder, source.Recursive),
                SourceKinds.File => new TemplateSource(slot, SourceKinds.File, false),
                _ => throw new TemplateException("unsupported_source"),
            });
        }

        var servers = new List<TemplateDatabase>();
        foreach (var server in Selected(task.DbServers, databases))
        {
            string slot = FormattableString.Invariant($"database-{servers.Count + 1}");
            servers.Add(new TemplateDatabase(slot, server.Engine));
        }

        var filters = new TemplateFilters([], [], []);
        if (includeFilters)
        {
            if (files.Count == 0 || task.Filters is not { } selected)
            {
                throw new TemplateException("invalid_mask");
            }
            filters = new TemplateFilters(Masks(selected.Include), Masks(selected.Exclude), Masks(selected.ExcludeDirs),
                selected.SkipHidden, selected.SkipSystem, selected.SkipTemp);
        }

        return Create(title, files, servers, filters);
    }

    /// <summary>Give a new draft its own ID and derive the instructions from the chosen inputs.</summary>
    public static TemplateDefinition Create(string title, IReadOnlyList<TemplateSource> sources,
        IReadOnlyList<TemplateDatabase> databases, TemplateFilters filters) =>
        Draft(Guid.NewGuid(), 1, "2.0.0", title, sources, databases, filters);

    /// <summary>Derive the next draft from the inspected package. Editing the draft again keeps the same revision.</summary>
    public static TemplateDefinition Revise(TemplateInspection original, string title, IReadOnlyList<TemplateSource> sources,
        IReadOnlyList<TemplateDatabase> databases, TemplateFilters filters)
    {
        var previous = original?.Definition ?? throw new TemplateException("invalid_revision");
        return Draft(previous.Id, NextRevision(previous), previous.MinimumClient, title, sources, databases, filters);
    }

    internal static int NextRevision(TemplateDefinition previous) =>
        previous.Revision == int.MaxValue ? throw new TemplateException("revision_overflow") : previous.Revision + 1;

    private static TemplateDefinition Draft(Guid id, int revision, string minimumClient, string title,
        IReadOnlyList<TemplateSource> sources, IReadOnlyList<TemplateDatabase> databases, TemplateFilters filters)
    {
        if (sources is null || databases is null || sources.Count == 0 && databases.Count == 0)
        {
            throw new TemplateException("invalid_selection");
        }
        string consistency = databases.Count == 0 ? "files" : sources.Count == 0 ? "database" : "quiesce";
        string[] steps = databases.Count == 0 ? ["files", "verify"] : sources.Count == 0
            ? ["database", "verify"] : ["files", "database", "verify"];
        var definition = new TemplateDefinition(id, revision, title, minimumClient, sources, databases, filters, consistency, steps);
        return TemplateDocument.Read(TemplateDocument.WriteForReview(definition));
    }

    private static IEnumerable<T> Selected<T>(List<T> items, IReadOnlyList<int> indices) where T : class
    {
        var seen = new HashSet<int>();
        foreach (int index in indices)
        {
            if (index < 0 || index >= items.Count || !seen.Add(index) || items[index] is not { } item)
            {
                throw new TemplateException("invalid_selection");
            }
            yield return item;
        }
    }

    // TemplateDocument validates these normalized masks with the same rules as at import.
    private static List<string> Masks(List<string> masks) =>
        masks?.ConvertAll(mask => mask?.Replace('\\', '/') ?? throw new TemplateException("invalid_mask"))
        ?? throw new TemplateException("invalid_mask");
}
