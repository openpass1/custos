using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop;

internal sealed partial class TemplateAuthorDialog
{
    // All entry points use the same editor. Local paths, host names and task IDs have no fields here.
    private sealed class Input
    {
        private readonly ChoiceItem _kind;
        private readonly CheckItem _recursive;

        public Input(string slot, string type, bool recursive, Action<Input> remove)
        {
            Database = DbEngines.IsKnown(type);
            Slot = new TextItem(Database ? DesktopStrings.TemplateDbSlot : DesktopStrings.TemplateFileSlot, slot, 180)
            {
                MaxLength = 32,
            };
            _kind = Database
                ? new ChoiceItem(null, [.. DbEngines.LocalEngines.Select(DbEngines.Title)],
                    DbEngines.LocalEngines.ToList().IndexOf(type), 220)
                : new ChoiceItem(null, [Strings.SourceFolder, Strings.SourceFile], type == SourceKinds.File ? 1 : 0, 115);
            _recursive = new CheckItem(DesktopStrings.TemplateSubfolders, recursive)
            {
                IsVisible = !Database && _kind.Selected == 0,
            };
            _kind.OnChange = () => _recursive.IsVisible = !Database && _kind.Selected == 0;
            var delete = ButtonItem.Of("delete", Strings.ButtonRemove, () => remove(this), ButtonLook.Text);
            Row = Database ? new RowItem(Slot, _kind, delete) : new RowItem(Slot, _kind, _recursive, delete);
        }

        public bool Database { get; }
        public TextItem Slot { get; }
        public RowItem Row { get; }

        public TemplateSource Source() => new(Slot.Text.Trim(), _kind.Selected == 0 ? SourceKinds.Folder : SourceKinds.File,
            _kind.Selected == 0 && _recursive.On);

        public TemplateDatabase Server() => new(Slot.Text.Trim(), DbEngines.LocalEngines[_kind.Selected]);
    }

    private Action Editor(TemplateDefinition initial, TextItem title, Action back, TemplateInspection? original = null)
    {
        var inputs = new List<Input>();
        var mixed = new NoteItem(DesktopStrings.TemplateQuiesce, Tone.Warning);
        var include = Masks(Strings.FilterInclude, initial.Filters.Include);
        var exclude = Masks(Strings.FilterExclude, initial.Filters.Exclude);
        var folders = Masks(Strings.FilterExcludeDirs, initial.Filters.ExcludeDirs);
        var hidden = new CheckItem(Strings.SkipHidden, initial.Filters.SkipHidden);
        var system = new CheckItem(Strings.SkipSystem, initial.Filters.SkipSystem);
        var temp = new CheckItem(Strings.SkipTemp, initial.Filters.SkipTemp);
        FormItem[] filters = [new HeadingItem(Strings.FiltersHeading), new NoteItem(DesktopStrings.TemplateDirect),
            new NoteItem(DesktopStrings.TemplateMasks),
            include, exclude, folders, hidden, system, temp];
        RowItem add = null!;
        add = new RowItem(ButtonItem.Of("add", DesktopStrings.TemplateAddSource, () => Add(false)),
            ButtonItem.Of("add", DesktopStrings.TemplateAddDatabase, () => Add(true)));

        void Refresh()
        {
            bool files = inputs.Any(i => !i.Database);
            mixed.IsVisible = files && inputs.Any(i => i.Database);
            foreach (var item in filters)
            {
                item.IsVisible = files;
            }
            add.IsEnabled = inputs.Count < TemplateDocument.MaxInputs;
        }
        void Remove(Input input)
        {
            inputs.Remove(input);
            Items.Remove(input.Row);
            Refresh();
        }
        void Add(bool database)
        {
            if (inputs.Count >= TemplateDocument.MaxInputs)
            {
                return;
            }
            string prefix = database ? "database" : "files";
            int number = 1;
            string slot;
            do
            {
                slot = FormattableString.Invariant($"{prefix}-{number++}");
            }
            while (inputs.Any(i => i.Slot.Text.Trim() == slot));
            var next = new Input(slot, database ? DbEngines.LocalEngines[0] : SourceKinds.Folder, !database, Remove);
            inputs.Add(next);
            Items.Insert(Items.IndexOf(add), next.Row);
            Refresh();
        }

        void Edit()
        {
            Page(DesktopStrings.TemplateEdit, DesktopStrings.TemplatePreview, Review, back, [
                new LabelItem(title.Text.Trim(), strong: true),
                new NoteItem(DesktopStrings.TemplateRevisionSlots) { IsVisible = original is not null },
                new NoteItem(Strings.Format(DesktopStrings.TemplateSlots, TemplateDocument.MaxInputs)),
                .. inputs.Select(i => i.Row), add, mixed, .. filters]);
            Refresh();
        }

        Task Review()
        {
            if (inputs.Count == 0)
            {
                Problem(DesktopStrings.TemplateSelection);
                return Task.CompletedTask;
            }
            var slots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
                string slot = input.Slot.Text.Trim();
                input.Slot.Error = slot.Length == 0 || !slots.Add(slot) ? DesktopStrings.TemplateUnique : null;
            }
            if (inputs.Any(i => i.Slot.HasError))
            {
                Problem(DesktopStrings.TemplateUnique);
                return Task.CompletedTask;
            }
            var rules = include.IsVisible
                ? new TemplateFilters(Lines(include), Lines(exclude), Lines(folders), hidden.On, system.On, temp.On)
                : original?.Definition.Sources.Count == 0 ? initial.Filters : new TemplateFilters([], [], []);
            var sources = inputs.Where(i => !i.Database).Select(i => i.Source()).ToList();
            var databases = inputs.Where(i => i.Database).Select(i => i.Server()).ToList();
            if (original is not null && !SameInputs(original.Definition, sources, databases))
            {
                var separate = TemplateAuthor.Create(title.Text.Trim(), sources, databases, rules)
                    with { MinimumClient = original.Definition.MinimumClient };
                OfferSeparateTemplate(original.Definition, separate, Edit);
                return Task.CompletedTask;
            }
            // Always start at the verified revision. Going back and editing must not increment it again.
            var definition = original is null
                ? TemplateAuthor.Create(title.Text.Trim(), sources, databases, rules)
                : TemplateAuthor.Revise(original, title.Text.Trim(), sources, databases, rules);
            ChooseKey(TemplateDocument.WriteForReview(definition), Edit, original);
            return Task.CompletedTask;
        }

        foreach (var source in initial.Sources)
        {
            inputs.Add(new Input(source.Slot, source.Kind, source.Recursive, Remove));
        }
        foreach (var db in initial.Databases)
        {
            inputs.Add(new Input(db.Slot, db.Engine, false, Remove));
        }
        return Edit;
    }

    // The recipient binds a named slot to one kind of local resource. Recursion, filters and display order may change.
    private static bool SameInputs(TemplateDefinition previous, List<TemplateSource> sources, List<TemplateDatabase> databases) =>
        previous.Sources.Select(s => (s.Slot, s.Kind)).ToHashSet().SetEquals(sources.Select(s => (s.Slot, s.Kind)))
        && previous.Databases.Select(d => (d.Slot, d.Engine)).ToHashSet().SetEquals(databases.Select(d => (d.Slot, d.Engine)));

    private void OfferSeparateTemplate(TemplateDefinition previous, TemplateDefinition separate, Action edit)
    {
        byte[] payload = TemplateDocument.WriteForReview(separate);
        ShowChoice();

        void ShowChoice()
        {
            var consent = new CheckItem(DesktopStrings.TemplateRevisionFork);
            Page(DesktopStrings.TemplatePreview, DesktopStrings.TemplateNext, Continue, edit,
                new NoteItem(DesktopStrings.TemplateRevisionStructure, Tone.Warning),
                new HeadingItem(DesktopStrings.TemplateRevisionOld));
            TemplateSummary.AddTo(Items, previous);
            Items.Add(new HeadingItem(DesktopStrings.TemplateAuthor));
            TemplateSummary.AddTo(Items, separate);
            Items.Add(consent);
            AllowOk = false;
            consent.OnChange = () => AllowOk = consent.On;

            Task Continue()
            {
                if (consent.On)
                {
                    // This is revision one of a different template. Show the same new ID through final signing.
                    ChooseKey(payload, ShowChoice, original: null, existing: true);
                }
                return Task.CompletedTask;
            }
        }
    }

    private static TextItem Masks(string label, IReadOnlyList<string> masks) =>
        new(label.TrimEnd(':'), string.Join(Environment.NewLine, masks)) { Multiline = true, Lines = 2 };

    private static string[] Lines(TextItem item) =>
        [.. item.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(mask => mask.Replace('\\', '/'))];
}
