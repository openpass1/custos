using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Core.Templates;

/// <summary>Rules only. The local rollback record must not contain any connection, path binding or account.</summary>
internal sealed record TemplateRules(string[] Include, string[] Exclude, string[] ExcludeDirs,
    bool SkipHidden, bool SkipSystem, bool SkipTemp, Dictionary<string, bool> Recursive);

internal sealed record TemplateMergeResult(TemplateRules Rules, string[] Changes, string[] Conflicts, TemplateRuleDiff[] Diffs);

/// <summary>Compare signed revisions for an update, or the two local snapshots of an update for rollback.
/// The current task owns all bindings. Neither the order of its inputs nor the publisher's order is significant.</summary>
internal static class TemplateMerge
{
    internal static TemplateRules Read(TemplateDefinition definition)
    {
        var recursive = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var source in definition.Sources)
        {
            if (!recursive.TryAdd(source.Slot, source.Recursive))
            {
                throw Incompatible();
            }
        }
        var filters = definition.Filters;
        return new([.. filters.Include], [.. filters.Exclude], [.. filters.ExcludeDirs],
            filters.SkipHidden, filters.SkipSystem, filters.SkipTemp, recursive);
    }

    internal static TemplateRules Read(TaskDefinition task, IReadOnlyDictionary<string, string> slots)
    {
        var sources = SourcesBySlot(task, slots);
        var filters = task.Filters;
        return new([.. filters.Include], [.. filters.Exclude], [.. filters.ExcludeDirs],
            filters.SkipHidden, filters.SkipSystem, filters.SkipTemp,
            sources.ToDictionary(pair => pair.Key, pair => pair.Value.Recursive, StringComparer.Ordinal));
    }

    /// <summary>An empty choice is for review. In that case the result retains the local value of each conflict.
    /// The caller must require explicit resolution before applying any plan with conflicts.</summary>
    internal static TemplateMergeResult Merge(TemplateRules baseline, TemplateRules local, TemplateRules incoming,
        string choice = "")
    {
        if (choice is not ("" or "local" or "incoming"))
        {
            throw new TemplateException("invalid_choice");
        }
        RequireRules(baseline);
        RequireRules(local);
        RequireRules(incoming);
        var slots = new HashSet<string>(baseline.Recursive.Keys, StringComparer.Ordinal);
        if (!slots.SetEquals(local.Recursive.Keys) || !slots.SetEquals(incoming.Recursive.Keys))
        {
            throw Incompatible();
        }

        var changes = new List<string>();
        var conflicts = new List<string>();
        var diffs = new List<TemplateRuleDiff>();
        var recursive = new Dictionary<string, bool>(StringComparer.Ordinal);
        var rules = new TemplateRules(
            Masks("include", baseline.Include, local.Include, incoming.Include),
            Masks("exclude", baseline.Exclude, local.Exclude, incoming.Exclude),
            Masks("excludeDirs", baseline.ExcludeDirs, local.ExcludeDirs, incoming.ExcludeDirs),
            Flag("skipHidden", baseline.SkipHidden, local.SkipHidden, incoming.SkipHidden),
            Flag("skipSystem", baseline.SkipSystem, local.SkipSystem, incoming.SkipSystem),
            Flag("skipTemp", baseline.SkipTemp, local.SkipTemp, incoming.SkipTemp), recursive);
        foreach (string slot in slots.OrderBy(key => key, StringComparer.Ordinal))
        {
            recursive.Add(slot, Flag("recursive:" + slot, baseline.Recursive[slot], local.Recursive[slot], incoming.Recursive[slot]));
        }
        return new(rules, [.. changes], [.. conflicts], [.. diffs]);

        // A mask list is one field. A union of two independently edited lists could silently
        // broaden the selection. Preserve exact spelling, order, empty lists and mask boundaries.
        string[] Masks(string field, string[] before, string[] current, string[] next)
        {
            bool edited = !before.SequenceEqual(current, StringComparer.Ordinal);
            bool changed = !before.SequenceEqual(next, StringComparer.Ordinal);
            if (edited || changed)
            {
                diffs.Add(new(field, [.. before], [.. current], [.. next]));
            }
            if (!changed)
            {
                return [.. current];
            }
            changes.Add(field);
            if (!edited)
            {
                return [.. next];
            }
            if (!current.SequenceEqual(next, StringComparer.Ordinal))
            {
                conflicts.Add(field);
                if (choice == "incoming")
                {
                    return [.. next];
                }
            }
            return [.. current];
        }

        bool Flag(string field, bool before, bool current, bool next)
        {
            if (before != current || before != next)
            {
                diffs.Add(new(field, Literal(before), Literal(current), Literal(next)));
            }
            if (before != next)
            {
                changes.Add(field);
            }
            // Two edits of a boolean necessarily agree.
            return before == current ? next : current;
        }

        static string[] Literal(bool value) => [value ? "true" : "false"];
    }

    /// <summary>Apply to the service's detached task only after validating the entire map.
    /// Keep local settings and extension fields, even inside the filters and source objects.</summary>
    internal static void Apply(TaskDefinition task, IReadOnlyDictionary<string, string> slots, TemplateRules rules)
    {
        RequireRules(rules);
        var sources = SourcesBySlot(task, slots);
        if (!new HashSet<string>(sources.Keys, StringComparer.Ordinal).SetEquals(rules.Recursive.Keys))
        {
            throw Incompatible();
        }
        task.Filters.Include = [.. rules.Include];
        task.Filters.Exclude = [.. rules.Exclude];
        task.Filters.ExcludeDirs = [.. rules.ExcludeDirs];
        task.Filters.SkipHidden = rules.SkipHidden;
        task.Filters.SkipSystem = rules.SkipSystem;
        task.Filters.SkipTemp = rules.SkipTemp;
        foreach (var (slot, source) in sources)
        {
            source.Recursive = rules.Recursive[slot];
        }
    }

    private static void RequireRules(TemplateRules rules)
    {
        if (rules is not { Include: not null, Exclude: not null, ExcludeDirs: not null, Recursive: not null }
            || Array.Exists(rules.Include, mask => mask is null) || Array.Exists(rules.Exclude, mask => mask is null)
            || Array.Exists(rules.ExcludeDirs, mask => mask is null) || rules.Recursive.Keys.Any(string.IsNullOrWhiteSpace))
        {
            throw Incompatible();
        }
    }

    private static Dictionary<string, TaskSource> SourcesBySlot(TaskDefinition task, IReadOnlyDictionary<string, string> slots)
    {
        if (task is not { Sources: not null, DbServers: not null,
                Filters: { Include: not null, Exclude: not null, ExcludeDirs: not null } }
            || slots is null || slots.Count != task.Sources.Count + task.DbServers.Count)
        {
            throw Incompatible();
        }
        var byId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (slot, id) in slots)
        {
            if (string.IsNullOrWhiteSpace(slot) || string.IsNullOrWhiteSpace(id) || !byId.TryAdd(id, slot))
            {
                throw Incompatible();
            }
        }
        var result = new Dictionary<string, TaskSource>(StringComparer.Ordinal);
        foreach (var source in task.Sources)
        {
            if (source is null || source.Id is null || !byId.Remove(source.Id, out string? slot) || !result.TryAdd(slot, source))
            {
                throw Incompatible();
            }
        }
        // Database slots are part of the same identity map, but have no recursive flag.
        foreach (var database in task.DbServers)
        {
            if (database is null || database.Id is null || !byId.Remove(database.Id))
            {
                throw Incompatible();
            }
        }
        return result;
    }

    private static TemplateException Incompatible() => new("incompatible");
}
