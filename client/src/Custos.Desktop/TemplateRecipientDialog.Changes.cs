using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop;

internal sealed partial class TemplateRecipientDialog
{
    private bool StillCurrent(long revision, Action back)
    {
        if (!HasAccess || _monitor.Snapshot is not { } snapshot)
        {
            RevokeAccess();
            return false;
        }
        if (snapshot.ConfigRevision == revision)
        {
            return true;
        }
        back();
        Problem(DesktopStrings.TemplateChanged);
        return false;
    }

    // Nothing on this page contacts the selected stores before the user authorizes the new scope.
    private void ChangePage(byte[] package, TrustedTemplate opened, TemplateStatusResult state, long revision, Action back)
    {
        string name = TransferReview.Literal(state.TaskName);
        bool rollback = state.State == "installed";
        if (rollback && state.PreviousPackage is null)
        {
            Page(DesktopStrings.TemplateInstalled, null, null, back);
            Items.Add(new NoteItem(name, Tone.Ok));
            return;
        }
        if (state.State is not ("installed" or "update") || state.CurrentPackage is null || state.SlotIds is null
            || _monitor.Snapshot?.Tasks.SingleOrDefault(task => task.Id == state.TaskId) is not { } task
            || task.Revision != state.TaskRevision)
        {
            Page(state.State == "legacy" ? DesktopStrings.TemplateLegacy : DesktopStrings.TemplateIncompatible, null, null, back);
            Items.Add(new NoteItem(name));
            Items.Add(new NoteItem(DesktopStrings.TemplateChangeStopped, Tone.Warning));
            return;
        }

        var saved = _inspect(state.CurrentPackage).Trust(opened.Publisher);
        var target = rollback ? _inspect(state.PreviousPackage!).Trust(opened.Publisher) : opened;
        var rules = target.Definition;
        if (saved.Definition.Id != opened.Definition.Id || rules.Id != opened.Definition.Id
            || (rollback ? saved.Digest != opened.Digest || rules.Revision >= saved.Definition.Revision
                         : rules.Revision <= saved.Definition.Revision))
        {
            throw new TemplateException("invalid_package");
        }

        // The user may have moved rows in the task editor or the author may have reordered slots.
        // Reorder only a detached copy for display. The agent plans the change independently by ID.
        var local = task.Clone();
        local.Sources = [.. rules.Sources.Select(s =>
            task.Sources.Single(t => string.Equals(t.Id, state.SlotIds[s.Slot], StringComparison.OrdinalIgnoreCase)))];
        local.DbServers = [.. rules.Databases.Select(s =>
            task.DbServers.Single(t => string.Equals(t.Id, state.SlotIds[s.Slot], StringComparison.OrdinalIgnoreCase)))];
        _context = new EditorContext(_monitor) { Owner = this };
        bool manual = rules.Consistency == "quiesce";
        bool roles = rules.Databases.Any(slot => DbEngines.IsSqlDump(slot.Engine));
        var conflicts = state.Conflicts ?? [];
        var choice = new ChoiceItem(DesktopStrings.TemplateConflict, [DesktopStrings.TemplateConflictDecide,
            DesktopStrings.TemplateConflictLocal, DesktopStrings.TemplateConflictIncoming]);
        var scope = new CheckItem(DesktopStrings.TemplateChangeConsent);
        var check = new CheckItem(DesktopStrings.TemplateCheckConsent);
        var pause = new CheckItem(DesktopStrings.TemplatePauseConsent);
        var global = new CheckItem(DesktopStrings.TemplateRolesConsent);
        Page(rollback ? DesktopStrings.TemplateRollback : DesktopStrings.TemplateUpdate,
            DesktopStrings.TemplateCheck, PreviewChangeAsync, back);
        Items.Add(new InfoItem("description", name, Strings.Format(DesktopStrings.TemplateChangeRevisions,
            saved.Definition.Revision, rules.Revision, state.MaxRevision)));
        Items.Add(new NoteItem(rollback ? Strings.Format(DesktopStrings.TemplateRollbackHelp, state.MaxRevision)
            : DesktopStrings.TemplateUpdateHelp, Tone.Caution));
        if (state.LocalChanges)
        {
            Items.Add(new NoteItem(DesktopStrings.TemplateEdited, Tone.Caution));
        }
        ChangeRules(state, null);
        if (conflicts.Length > 0)
        {
            Items.Add(choice);
        }
        TemplateSummary.AddLocalChoices(Items, local, rules, _context, installed: true);
        if (manual)
        {
            Items.Add(new NoteItem(DesktopStrings.TemplateManual, Tone.Warning));
            Items.Add(pause);
        }
        if (roles)
        {
            Items.Add(new NoteItem(DesktopStrings.TemplateRoles, Tone.Warning));
            Items.Add(global);
        }
        Items.Add(scope);
        Items.Add(new NoteItem(DesktopStrings.TemplateCheckHelp));
        Items.Add(check);
        check.OnChange = scope.OnChange = pause.OnChange = global.OnChange = () => AllowOk = Ready();
        choice.OnChange = () =>
        {
            scope.On = check.On = false;
            AllowOk = false;
        };
        AllowOk = false;

        bool Ready() => scope.On && check.On && (!manual || pause.On) && (!roles || global.On)
            && (conflicts.Length == 0 || choice.Selected is 1 or 2);
        bool Current() => StillCurrent(revision, back);

        async Task PreviewChangeAsync()
        {
            if (!Ready() || !Current() || !await UnlockAsync() || !Current())
            {
                return;
            }
            string resolution = choice.Selected switch { 1 => "local", 2 => "incoming", _ => "" };
            var change = new TemplateChangeChoice(task.Id, task.Revision, rollback, true, resolution,
                manual && pause.On, roles && global.On);
            check.On = false;
            var result = await _preview(new TemplatePreviewRequest(package, opened.Publisher, new(), revision, change));
            if (Current())
            {
                ShowPlan(result, local, rules, Current,
                    () => { if (Current()) ChangePage(package, opened, state, revision, back); }, change,
                    () => ChangeRules(state, resolution));
            }
        }
    }

    private void ChangeRules(TemplateStatusResult state, string? resolution)
    {
        if (state.Rules is not { Length: > 0 } fields)
        {
            Items.Add(new NoteItem(DesktopStrings.TemplateChangeUnchanged));
            return;
        }
        if (resolution is not null)
        {
            Items.Add(new HeadingItem(DesktopStrings.TemplateChangeResult));
        }
        foreach (var field in fields)
        {
            bool conflict = state.Conflicts?.Contains(field.Field) == true;
            bool keep = field.Before.SequenceEqual(field.Incoming);
            string label = field.Field switch
            {
                "include" => Strings.FilterInclude,
                "exclude" => Strings.FilterExclude,
                "excludeDirs" => Strings.FilterExcludeDirs,
                "skipHidden" => Strings.SkipHidden,
                "skipSystem" => Strings.SkipSystem,
                "skipTemp" => Strings.SkipTemp,
                _ when field.Field.StartsWith("recursive:", StringComparison.Ordinal) =>
                    Strings.Format(DesktopStrings.TemplateChangeRecursive, TransferReview.Literal(field.Field[10..])),
                _ => throw new TemplateException("invalid_package"),
            };
            if (resolution is not null)
            {
                var values = keep || conflict && resolution == "local" ? field.Local : field.Incoming;
                Items.Add(new InfoItem("description", label, Value(values)));
                continue;
            }
            Items.Add(new InfoItem("description", label, string.Join(Environment.NewLine,
                DesktopStrings.TemplateChangeOriginal + " · " + Value(field.Before),
                DesktopStrings.TemplateChangeCurrent + " · " + Value(field.Local),
                DesktopStrings.TemplateChangeProposed + " · " + Value(field.Incoming))));
            if (conflict || keep)
            {
                Items.Add(new NoteItem(conflict ? DesktopStrings.TemplateChangeConflict : DesktopStrings.TemplateChangeKeep,
                    conflict ? Tone.Warning : Tone.Caution));
            }

            string Value(string[] values)
            {
                if (field.Field is not ("include" or "exclude" or "excludeDirs"))
                {
                    return values is ["true"] ? Strings.Yes : Strings.No;
                }
                return TemplateSummary.MaskList(values);
            }
        }
    }
}
