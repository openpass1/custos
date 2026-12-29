using System.Text.Json;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplateRuleMergeTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("local", false)]
    [InlineData("incoming", true)]
    public void Conflict_choice_affects_only_fields_edited_differently_on_both_sides(string choice, bool incomingWins)
    {
        var baseline = Rules();
        var local = baseline with
        {
            Include = ["*.pdf", "*.txt"], Exclude = ["*.local"], ExcludeDirs = ["own"],
            SkipHidden = true, SkipTemp = false, Recursive = new() { ["notes"] = true, ["docs"] = false },
        };
        var incoming = baseline with
        {
            Include = [], ExcludeDirs = ["private", "cache"],
            SkipSystem = false, SkipTemp = false, Recursive = new() { ["docs"] = true, ["notes"] = true },
        };
        var merged = TemplateMerge.Merge(baseline, local, incoming, choice);

        Assert.Equal(["include", "excludeDirs", "skipSystem", "skipTemp", "recursive:notes"], merged.Changes);
        Assert.Equal(["include", "excludeDirs"], merged.Conflicts);
        Assert.Equal(["include", "exclude", "excludeDirs", "skipHidden", "skipSystem", "skipTemp", "recursive:docs", "recursive:notes"],
            merged.Diffs.Select(diff => diff.Field));
        Assert.Equal(incomingWins ? incoming.Include : local.Include, merged.Rules.Include);
        Assert.Equal(incomingWins ? incoming.ExcludeDirs : local.ExcludeDirs, merged.Rules.ExcludeDirs);
        Assert.Equal(local.Exclude, merged.Rules.Exclude);
        Assert.True(merged.Rules.SkipHidden);
        Assert.False(merged.Rules.SkipSystem);
        Assert.False(merged.Rules.SkipTemp);
        Assert.False(merged.Rules.Recursive["docs"]);
        Assert.True(merged.Rules.Recursive["notes"]);
        var masks = merged.Diffs.Single(diff => diff.Field == "include");
        Assert.Equal(["*.pdf"], masks.Before);
        Assert.Equal(["*.pdf", "*.txt"], masks.Local);
        Assert.Empty(masks.Incoming);
        var flag = merged.Diffs.Single(diff => diff.Field == "recursive:docs");
        Assert.Equal("true", Assert.Single(flag.Before));
        Assert.Equal("false", Assert.Single(flag.Local));
        Assert.Equal("true", Assert.Single(flag.Incoming));
    }

    [Fact]
    public void Whole_mask_lists_distinguish_order_spelling_and_boundaries_and_accept_converging_edits()
    {
        var baseline = Rules() with { Include = ["a", "b"], Exclude = ["*.txt"], ExcludeDirs = ["tmp"] };
        var local = baseline with { Include = ["b", "a"], Exclude = ["*.TXT"], ExcludeDirs = ["tmp", "cache"] };
        var incoming = baseline with { Include = ["b", "a"], Exclude = ["*.csv"], ExcludeDirs = ["tmp,cache"] };
        var result = TemplateMerge.Merge(baseline, local, incoming);
        Assert.Equal(["include", "exclude", "excludeDirs"], result.Changes);
        Assert.Equal(["exclude", "excludeDirs"], result.Conflicts);
        Assert.Equal(["b", "a"], result.Rules.Include);
        var folders = result.Diffs.Single(diff => diff.Field == "excludeDirs");
        Assert.Equal(["tmp", "cache"], folders.Local);
        Assert.Equal("tmp,cache", Assert.Single(folders.Incoming));
        var unchanged = TemplateMerge.Merge(local, local, local);
        Assert.Empty(unchanged.Changes);
        Assert.Empty(unchanged.Conflicts);
        Assert.Empty(unchanged.Diffs);
    }

    [Fact]
    public void Reordered_local_sources_and_publisher_slots_keep_their_bindings_settings_and_unknown_fields()
    {
        var original = TemplateAuthor.Create("Orders", [new("docs", SourceKinds.Folder, true),
            new("notes", SourceKinds.Folder, false), new("invoice", SourceKinds.File, false)],
            [new("sales", DbEngines.MySql)], new TemplateFilters(["*.pdf"], [], []));
        var next = original with
        {
            Revision = 2,
            Sources = [original.Sources[2], original.Sources[0] with { Recursive = false }, original.Sources[1] with { Recursive = true }],
            Filters = original.Filters with { Include = ["*.txt"], SkipTemp = false },
        };
        var docs = new TaskSource { Kind = SourceKinds.Unc, Path = @"\\host\local-docs", CredentialId = "share-id" };
        var notes = new TaskSource { Path = "local-notes", Recursive = false };
        var file = new TaskSource { Kind = SourceKinds.File, Path = "invoice.txt", Recursive = false };
        var sales = new TaskDatabaseServer { Engine = DbEngines.MySql, CredentialId = "account", Host = "local-server" };
        var slots = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["notes"] = notes.Id, ["sales"] = sales.Id, ["invoice"] = file.Id, ["docs"] = docs.Id.ToUpperInvariant(),
        };
        var task = new TaskDefinition
        {
            Name = "My renamed job", Comment = "local comment", Enabled = false, Revision = 11,
            Sources = [notes, file, docs], DbServers = [sales],
            Destinations = [new() { Path = "local-target" }], Schedule = new() { Times = ["12:34"] },
            Filters = new()
            {
                Include = ["*.pdf"], Exclude = ["*.local"], SkipHidden = true,
                ExtensionData = new() { ["future"] = JsonSerializer.SerializeToElement(true) },
            },
        };
        var expected = task.Clone();
        expected.Filters.Include = ["*.txt"];
        expected.Filters.SkipTemp = false;
        expected.Sources[0].Recursive = true;
        expected.Sources[2].Recursive = false;
        var result = TemplateMerge.Merge(TemplateMerge.Read(original), TemplateMerge.Read(task, slots), TemplateMerge.Read(next));
        Assert.Empty(result.Conflicts);
        Assert.Equal(["include", "skipTemp", "recursive:docs", "recursive:notes"], result.Changes);
        TemplateMerge.Apply(task, slots, result.Rules);
        Assert.Equal(Json(expected), Json(task));
        Assert.Same(notes, task.Sources[0]);
        Assert.Same(file, task.Sources[1]);
        Assert.Same(docs, task.Sources[2]);
        Assert.Same(sales, Assert.Single(task.DbServers));
    }

    [Fact]
    public void Rollback_returns_to_the_local_pre_update_rules_preserving_later_independent_edits()
    {
        var signed = Rules();
        var before = signed with { Include = ["*.my-format"], ExcludeDirs = ["private"] };
        var incoming = signed with { Include = ["*.new-format"], Exclude = ["*.bak"], SkipTemp = false };
        var applied = TemplateMerge.Merge(signed, before, incoming, "incoming").Rules;
        var now = applied with { Exclude = ["*.operator"], SkipHidden = true };
        var rollback = TemplateMerge.Merge(applied, now, before, "local");
        Assert.Equal("exclude", Assert.Single(rollback.Conflicts));
        Assert.Equal("*.my-format", Assert.Single(rollback.Rules.Include));
        Assert.Equal("*.operator", Assert.Single(rollback.Rules.Exclude));
        Assert.Equal("private", Assert.Single(rollback.Rules.ExcludeDirs));
        Assert.True(rollback.Rules.SkipHidden);
        Assert.True(rollback.Rules.SkipTemp);
        Assert.Equal(before.Exclude, TemplateMerge.Merge(applied, now, before, "incoming").Rules.Exclude);
    }

    [Fact]
    public void Reading_merging_reviewing_and_applying_do_not_share_mutable_snapshots()
    {
        var source = new TaskSource { Recursive = false };
        var task = new TaskDefinition { Sources = [source], Filters = new() { Include = ["a"] } };
        var slots = new Dictionary<string, string> { ["docs"] = source.Id };
        var before = TemplateMerge.Read(task, slots);
        task.Filters.Include[0] = "b";
        source.Recursive = true;
        var local = TemplateMerge.Read(task, slots);
        var incoming = before with { Include = ["c"] };
        var merged = TemplateMerge.Merge(before, local, incoming, "incoming");
        var masks = merged.Diffs.Single(diff => diff.Field == "include");
        masks.Before[0] = masks.Local[0] = masks.Incoming[0] = "modified diff";
        Assert.Equal("a", Assert.Single(before.Include));
        Assert.Equal("b", Assert.Single(local.Include));
        Assert.Equal("c", Assert.Single(incoming.Include));
        Assert.False(before.Recursive["docs"]);
        TemplateMerge.Apply(task, slots, merged.Rules);
        merged.Rules.Include[0] = "modified merged array";
        merged.Rules.Recursive["docs"] = false;
        Assert.Equal("c", Assert.Single(task.Filters.Include));
        Assert.True(source.Recursive);
        Assert.True(local.Recursive["docs"]);
        Assert.Equal("c", Assert.Single(incoming.Include));
    }

    [Fact]
    public void Database_only_tasks_have_no_recursion_but_still_need_the_exact_database_identity()
    {
        var server = new TaskDatabaseServer();
        var task = new TaskDefinition { DbServers = [server] };
        var slots = new Dictionary<string, string> { ["db"] = server.Id };
        var rules = TemplateMerge.Read(task, slots);
        Assert.Empty(rules.Recursive);
        TemplateMerge.Apply(task, slots, rules);
        slots["db"] = TaskDefinition.NewId();
        Assert.Equal("incompatible", Assert.Throws<TemplateException>(() => TemplateMerge.Read(task, slots)).Code);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("replaced")]
    [InlineData("duplicate-local")]
    [InlineData("database-swap")]
    [InlineData("wrong-case")]
    public void An_unexplained_map_cannot_partially_replace_rules_or_fall_back_to_input_order(string fault)
    {
        var a = new TaskSource();
        var b = new TaskSource();
        var db = new TaskDatabaseServer();
        var task = new TaskDefinition { Sources = [a, b], DbServers = [db] };
        var slots = new Dictionary<string, string> { ["docs"] = a.Id, ["notes"] = b.Id, ["db"] = db.Id };
        switch (fault)
        {
            case "missing": slots.Remove("notes"); break;
            case "extra": slots["unknown"] = TaskDefinition.NewId(); break;
            case "duplicate": slots["notes"] = a.Id.ToUpperInvariant(); break;
            case "replaced": a.Id = TaskDefinition.NewId(); break;
            case "duplicate-local": a.Id = b.Id; break;
            case "database-swap": (slots["db"], slots["docs"]) = (slots["docs"], slots["db"]); break;
            case "wrong-case": slots.Remove("notes"); slots["Notes"] = b.Id; break;
        }
        string before = Json(task);
        Assert.Equal("incompatible", Assert.Throws<TemplateException>(() => TemplateMerge.Apply(task, slots, Rules())).Code);
        Assert.Equal(before, Json(task));
    }

    [Fact]
    public void Damaged_history_unknown_choices_and_different_slot_sets_cannot_silently_change_scope()
    {
        var valid = Rules();
        Assert.Equal("invalid_choice", Assert.Throws<TemplateException>(() => TemplateMerge.Merge(valid, valid, valid, "both")).Code);
        foreach (var invalid in new[]
        {
            valid with { Exclude = null! }, valid with { Include = [null!] }, valid with { Recursive = null! },
            valid with { Recursive = new(StringComparer.OrdinalIgnoreCase) { ["DOCS"] = true, ["notes"] = false } },
            valid with { Recursive = new() { ["replacement"] = true, ["notes"] = false } },
        })
        {
            Assert.Equal("incompatible", Assert.Throws<TemplateException>(() => TemplateMerge.Merge(invalid, valid, valid)).Code);
            Assert.Equal("incompatible", Assert.Throws<TemplateException>(() => TemplateMerge.Merge(valid, invalid, valid)).Code);
            Assert.Equal("incompatible", Assert.Throws<TemplateException>(() => TemplateMerge.Merge(valid, valid, invalid)).Code);
        }
    }

    private static TemplateRules Rules() => new(["*.pdf"], [], ["cache"], false, true, true,
        new(StringComparer.Ordinal) { ["docs"] = true, ["notes"] = false });

    private static string Json(TaskDefinition task) => JsonSerializer.Serialize(task, ConfigJsonContext.Default.TaskDefinition);
}
