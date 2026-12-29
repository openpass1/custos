using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Core.Text;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>Show the same read-only selection rules to the author and the recipient.</summary>
internal static class TemplateSummary
{
    internal static void AddTo(ICollection<FormItem> items, TemplateDefinition template)
    {
        items.Add(new InfoItem("description", template.Title,
            Strings.Format(DesktopStrings.TemplateIdentity, template.Id, template.Revision, template.MinimumClient)));
        if (template.Sources.Count > 0)
        {
            items.Add(new InfoItem("folder", Strings.PageSources, string.Join(Environment.NewLine, template.Sources.Select(source =>
                $"{source.Slot} · {(source.Kind == SourceKinds.File ? Strings.SourceFile
                    : source.Recursive ? DesktopStrings.TemplateTree : DesktopStrings.TemplateFlat)}"))));
            var rules = template.Filters;
            items.Add(new InfoItem("description", Strings.FiltersHeading, string.Join(Environment.NewLine,
                $"{Strings.FilterInclude} {List(rules.Include)}",
                $"{Strings.FilterExclude} {List(rules.Exclude)}",
                $"{Strings.FilterExcludeDirs} {List(rules.ExcludeDirs)}",
                $"{Strings.SkipHidden} — {Flag(rules.SkipHidden)}",
                $"{Strings.SkipSystem} — {Flag(rules.SkipSystem)}",
                $"{Strings.SkipTemp} — {Flag(rules.SkipTemp)}")));
            if (template.Sources.Any(s => s.Kind == SourceKinds.File))
            {
                items.Add(new NoteItem(DesktopStrings.TemplateDirect, Tone.Caution));
            }
        }
        if (template.Databases.Count > 0)
        {
            items.Add(new InfoItem("database", Strings.PageDatabases, string.Join(Environment.NewLine,
                template.Databases.Select(db => $"{db.Slot} · {DbEngines.Title(db.Engine)}"))));
        }
        if (template.Consistency == "quiesce")
        {
            items.Add(new NoteItem(DesktopStrings.TemplateQuiesce, Tone.Warning));
        }
        items.Add(new InfoItem("check", DesktopStrings.TemplateRestore, string.Join(" → ", template.RestoreSteps.Select(step =>
            step switch
            {
                "files" => DesktopStrings.TemplateFiles,
                "database" => Strings.PageDatabases,
                _ => DesktopStrings.TemplateVerify,
            }))));

        static string Flag(bool value) => value ? Strings.Yes : Strings.No;
        static string List(IReadOnlyList<string> masks) => masks.Count > 0 ? string.Join(", ", masks) : "—";
    }

    // Show which local resources correspond to each signed input even when the report only lists totals.
    internal static void AddLocalChoices(ICollection<FormItem> items, TaskDefinition task, TemplateDefinition rules, EditorContext context)
    {
        items.Add(new InfoItem("description", TransferReview.Literal(task.Name),
            Words.BackupType(task.BackupType) + " · " + Describe.Archive(task) + " · " + TaskDescriber.ScheduleWithCatchUp(task.Schedule)));
        items.Add(new NoteItem(DesktopStrings.TemplateDefaults, Tone.Caution));
        foreach (var (slot, source) in rules.Sources.Zip(task.Sources))
        {
            items.Add(new InfoItem("folder", slot.Slot, WithAccount(source.Path, source.CredentialId)));
        }
        foreach (var (slot, server) in rules.Databases.Zip(task.DbServers))
        {
            var details = new List<string> { WithAccount(DatabasesPage.DescribeServer(server), server.CredentialId) };
            if (!DbEngines.IsSingleDatabase(server.Engine))
            {
                details.Add(TransferReview.Literal(DatabasesPage.DescribeDatabases(server)));
            }
            if (server.BinDir.Length > 0)
            {
                details.Add(Strings.DbBinDir + " " + TransferReview.Literal(server.BinDir));
            }
            if (server.BackupDirectory is { } folder)
            {
                details.Add(DesktopStrings.DbBackupFolder + " · " + TransferReview.Literal(folder));
            }
            items.Add(new InfoItem("database", slot.Slot, string.Join(Environment.NewLine, details)));
        }
        foreach (var target in task.Destinations)
        {
            var details = new List<string> { WithAccount(TaskDescriber.Destination(target), target.CredentialId) };
            if (target.Endpoint is not null || target.Region is not null)
            {
                details.Add(TransferReview.Literal((target.Endpoint + " " + target.Region).Trim()));
            }
            if (target.ServerFingerprint is { } fingerprint)
            {
                details.Add(TransferReview.Literal(fingerprint));
            }
            items.Add(new InfoItem("hard_drive", DestinationsPage.KindText(target.Kind), string.Join(Environment.NewLine, details)));
        }

        string WithAccount(string path, string? id) => id is null ? TransferReview.Literal(path)
            : Strings.Format(Strings.CardAsAccount, TransferReview.Literal(path),
                TransferReview.Literal(context.FindCredential(id)?.DisplayName ?? Strings.AccountUnknown));
    }
}
