using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Core.Agent;

public sealed partial class ConfigStore
{
    /// <summary>Compare signed and local rules without accessing any resources named by the task.</summary>
    public TemplateStatusResult GetTemplateStatus(TrustedTemplate template, string version, long expectedConfigRevision)
    {
        lock (_lock)
        {
            return ReviewTemplate(template, version, expectedConfigRevision, null).Status;
        }
    }

    /// <summary>Return a detached plan for the service to check against actual files and accounts.</summary>
    public TaskDefinition PreviewTemplateChange(TrustedTemplate template, string version, TemplateChangeChoice choice,
        long expectedConfigRevision)
    {
        lock (_lock)
        {
            return PrepareTemplateChange(template, version, choice, expectedConfigRevision).Task;
        }
    }

    /// <summary>Recompute the reviewed change under the writer lock. The caller cannot supply a replacement task.</summary>
    public TaskChange SaveTemplateChange(TrustedTemplate template, string version, TemplateChangeChoice choice,
        long expectedConfigRevision, string updatedBy, DateTimeOffset now)
    {
        lock (_lock)
        {
            var (existing, copy, history) = PrepareTemplateChange(template, version, choice, expectedConfigRevision);
            copy.Revision = NextTaskRevision(existing.Revision);
            copy.ImportStamp = checked(_tasks.ConfigRevision + 1);
            copy.UpdatedAt = Truncate(now);
            copy.UpdatedBy = updatedBy;
            var links = _tasks.TemplateLinks!.ConvertAll(link => link.TemplateId == history.Link.TemplateId ? history.Link : link);
            var tasks = new List<TaskDefinition>(_tasks.Tasks);
            tasks[tasks.IndexOf(existing)] = copy;
            WriteTasks(tasks, links, WithTemplateHistory(history with { AppliedRevision = copy.Revision }));
            return new TaskChange(copy.Clone(), existing.Clone());
        }
    }

    private sealed record TemplateReview(TemplateStatusResult Status, TaskDefinition? Existing = null,
        TemplateHistoryEntry? History = null, TrustedTemplate? Target = null, TemplateRules? Local = null,
        TemplateMergeResult? Merge = null);

    private TemplateReview ReviewTemplate(TrustedTemplate template, string version, long revision, TemplateChangeChoice? choice)
    {
        ArgumentNullException.ThrowIfNull(template);
        CheckConfigRevision(revision);
        var incoming = TemplateReader.Inspect(template.CopyPackage(), version).Trust(template.Publisher);
        var id = incoming.Definition.Id;
        bool hasHistory = _tasks.TemplateHistory?.ContainsKey(id.ToString()) == true;
        if (_tasks.TemplateLinks?.Find(item => item?.TemplateId == id) is not { } link)
        {
            return new(new TemplateStatusResult(hasHistory ? "incompatible" : "new"));
        }
        if (link.Publisher != incoming.Publisher)
        {
            throw new TemplateException("publisher_changed");
        }
        bool same = incoming.Definition.Revision == link.Revision;
        if (same && incoming.Digest != link.Digest)
        {
            throw new TemplateException("revision_conflict");
        }
        if (incoming.Definition.Revision < link.Revision)
        {
            throw new TemplateException("revision_downgrade");
        }

        var existing = Find(link.TaskId);
        var status = new TemplateStatusResult("incompatible", link.TaskId, existing?.Name,
            existing?.Revision ?? 0, link.Revision, link.Revision);
        if (existing is null || existing.Id != link.TaskId || !Guid.TryParseExact(link.TaskId, "D", out var taskId)
            || _tasks.Tasks.Exists(t => !ReferenceEquals(t, existing) && Guid.TryParse(t.Id, out var other) && other == taskId)
            || _tasks.TemplateLinks.Any(item => item is null
                || !ReferenceEquals(item, link) && (item.TemplateId == id || SameLocalId(item.TaskId, link.TaskId))))
        {
            return new(status);
        }
        if (!hasHistory)
        {
            return new(status with { State = "legacy" });
        }
        var installed = ReadTemplateHistory(link, version, _tasks.TemplateHistory![id.ToString()]);
        if (installed is null || installed.History.AppliedRevision > existing.Revision)
        {
            return new(status);
        }
        var history = installed.History;
        if (!same && incoming.Definition.Revision <= history.MaxRevision)
        {
            throw new TemplateException("revision_downgrade");
        }

        // Opening the exact current package is the only way to offer an undo. Never accept a
        // caller-provided older package, even when it was once installed on this computer.
        var target = same ? installed.Previous : incoming;
        var slots = history.SlotIds;
        if (!CompatibleInputs(existing, installed.Current.Definition, slots)
            || target is not null && !CompatibleInputs(existing, target.Definition, slots))
        {
            return new(status);
        }
        try
        {
            var local = TemplateMerge.Read(existing, slots);
            bool rollback = same && target is not null;
            var baseline = rollback ? history.Applied! : TemplateMerge.Read(installed.Current.Definition);
            var next = rollback ? history.Before! : TemplateMerge.Read(incoming.Definition);
            var merge = TemplateMerge.Merge(baseline, local, next, choice?.ConflictChoice ?? "");
            var result = status with
            {
                State = same ? "installed" : "update",
                MaxRevision = history.MaxRevision,
                LocalChanges = existing.Revision != history.AppliedRevision
                    || merge.Diffs.Any(d => !d.Before.SequenceEqual(d.Local, StringComparer.Ordinal)),
                CurrentPackage = history.Package,
                PreviousPackage = history.PreviousPackage,
                SlotIds = slots,
                Changes = merge.Changes,
                Conflicts = merge.Conflicts,
                Rules = merge.Diffs,
            };
            return new(result, existing, history, target, local, merge);
        }
        catch (TemplateException ex) when (ex.Code == "incompatible")
        {
            return new(status);
        }
    }

    private (TaskDefinition Existing, TaskDefinition Task, TemplateHistoryEntry History) PrepareTemplateChange(
        TrustedTemplate template, string version, TemplateChangeChoice choice, long expectedConfigRevision)
    {
        ArgumentNullException.ThrowIfNull(choice);
        var review = ReviewTemplate(template, version, expectedConfigRevision, choice);
        if (review is not { Existing: { } existing, Target: { } target, History: { } history, Local: { } local, Merge: { } merge })
        {
            throw new TemplateException("invalid_choice");
        }
        if (choice.TaskId != existing.Id || choice.TaskRevision != existing.Revision)
        {
            throw new ConfigException(Messages.TemplateChanged) { IsConflict = true };
        }
        if (choice.Rollback != (review.Status.State == "installed") || !choice.AcceptChanges
            || (merge.Conflicts.Length == 0 ? choice.ConflictChoice != "" : choice.ConflictChoice is not ("local" or "incoming")))
        {
            throw new TemplateException("invalid_choice");
        }

        // Re-run the binding checks on the actual local paths, account references, schedule and
        // provider settings. Discard newly generated IDs and defaults. Only rules may change.
        var ids = history.SlotIds;
        var bindings = existing.Clone();
        foreach (var db in bindings.DbServers)
        {
            // The desktop connection test records this advisory value. It is not a binding input.
            db.DataDir = null;
        }
        _ = TemplateRecipient.Bind(target, new TemplateBindings
        {
            Name = existing.Name,
            Sources = [.. target.Definition.Sources.Select(rule =>
            {
                var source = existing.Sources.Find(s => SameLocalId(s.Id, ids[rule.Slot]))!;
                return new TemplateFileBinding(rule.Slot, source.Path, source.CredentialId);
            })],
            Databases = [.. target.Definition.Databases.Select(db => new TemplateDatabaseBinding(db.Slot,
                bindings.DbServers.Find(s => SameLocalId(s.Id, ids[db.Slot]))!))],
            Destinations = existing.Destinations,
            Schedule = existing.Schedule,
            QuiesceConfirmed = choice.QuiesceConfirmed,
            GlobalRolesConfirmed = choice.GlobalRolesConfirmed,
        });
        var task = existing.Clone();
        task.Enabled = false;
        TemplateMerge.Apply(task, ids, merge.Rules);
        var copy = ValidateTemplateTask(task, existing.Revision);
        var link = history.Link with { Digest = target.Digest, Revision = target.Definition.Revision };
        return (existing, copy, history with
        {
            Link = link,
            MaxRevision = Math.Max(history.MaxRevision, link.Revision),
            Package = target.CopyPackage(),
            PreviousPackage = choice.Rollback ? null : history.Package,
            Before = choice.Rollback ? null : local,
            Applied = choice.Rollback ? null : merge.Rules,
        });
    }

    private static bool SameLocalId(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool CompatibleInputs(TaskDefinition task, TemplateDefinition definition, Dictionary<string, string> slots)
    {
        if (IsProtected(task) || task.ExtensionData is not null
            || task.Events is not { Pre.Count: 0, Post.Count: 0, After: AfterActions.None, ExtensionData: null }
            || task.BackupType is not (BackupTypes.Full or BackupTypes.Incremental or BackupTypes.Differential)
            || task.Vss is not { Enabled: false } || task.Copy is not { PreserveAcl: false }
            || task.Archive is null || task.Layout is null
            || definition.Consistency == "quiesce" && !BackupEngine.KeepsSeparateSets(task)
            || task.Filters is not { ExtensionData: null } || task.Destinations is not { Count: > 0 }
            || task.Sources.Count != definition.Sources.Count || task.DbServers.Count != definition.Databases.Count)
        {
            return false;
        }
        foreach (var rule in definition.Sources)
        {
            if (!slots.TryGetValue(rule.Slot, out string? id)
                || task.Sources.Find(s => s is not null && SameLocalId(s.Id, id)) is not
                    { Helper: null, Databases: null, ExtensionData: null, Host: null, User: null, HostKeySha256: null, Path: not null } source
                || (BackupEngine.IsNetworkPath(source.Path)
                    ? rule.Kind != SourceKinds.Folder || source.Kind != SourceKinds.Unc
                    : source.Kind != rule.Kind))
            {
                return false;
            }
        }
        return definition.Databases.All(rule => slots.TryGetValue(rule.Slot, out string? id)
            && task.DbServers.Exists(db => db is not null && SameLocalId(db.Id, id) && db.Engine == rule.Engine));
    }
}
