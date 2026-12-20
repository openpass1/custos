using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Gui;

#if CUSTOS_MAC
using Custos.Desktop;
namespace Custos.Mac.Gui;
#else
namespace Custos.Desktop;
#endif

/// <summary>Two separate, explicit decisions: save a reviewed plan, or allow the next attempt
/// at the changed source. Neither confirmation can be repurposed as a task edit or a deletion.</summary>
internal sealed class SnapshotDecisionDialog : FormDialog
{
    private readonly CheckItem _consent;

    private SnapshotDecisionDialog(string title, string button, string consent)
        : base(title, 710, sizable: true)
    {
        OkButton.Content = button;
        _consent = new CheckItem(consent);
    }

    protected override Task<bool> OkAsync()
    {
        if (!_consent.On)
        {
            ShowError(DesktopStrings.SnapshotConsent);
        }
        return Task.FromResult(_consent.On);
    }

    internal static SnapshotDecisionDialog Plan(EditorContext context, HelperResult plan)
    {
        if (plan.Task is not { Sources: [{ SnapshotGrantId: { } grantId }], Destinations.Count: > 0 } task
            || plan.Connection is not { Confirmed: true } connection || grantId != connection.Id
            || string.IsNullOrWhiteSpace(plan.Confirmation))
        {
            throw new ServiceUnavailableException(Messages.SnapshotRequired);
        }

        var dialog = new SnapshotDecisionDialog(DesktopStrings.SnapshotPlan, DesktopStrings.SnapshotSave, DesktopStrings.SnapshotPlanConsent);
        var items = dialog.Items;
        string host = context.Monitor.Snapshot?.ComputerName is { Length: > 0 } computer ? computer : Environment.MachineName;
        items.Add(new InfoItem("description", SnapshotWorkspace.Literal(task.Name),
            Strings.Format(DesktopStrings.SnapshotExecutor, host) + " · " + (task.Enabled ? Strings.CardEnabled : Strings.CardDisabled)));
        items.Add(new HeadingItem(Strings.CardSources));
        items.Add(SnapshotWorkspace.Details(connection));
        SnapshotScopeForm.Show(items, connection.Scope);
        items.Add(new NoteItem(DesktopStrings.SnapshotRules));
        items.Add(new NoteItem(DesktopStrings.SnapshotStreamLimit));
        items.Add(new HeadingItem(Strings.CardDestinations));
        foreach (var destination in task.Destinations)
        {
            var details = new List<string> { SnapshotWorkspace.Literal(TaskDescriber.Destination(destination)) };
            if (destination.Kind == DestinationKinds.S3)
            {
                details.Add(SnapshotWorkspace.Literal((destination.Endpoint + " " + destination.Region).Trim()));
            }
            if (destination.CredentialId is { } account)
            {
                string name = context.FindCredential(account)?.DisplayName ?? Strings.AccountUnknown;
                details.Add(SnapshotWorkspace.Literal(name + " · " + account));
            }
            if (destination.ServerFingerprint is { } fingerprint)
            {
                details.Add(SnapshotWorkspace.Literal(fingerprint));
            }
            items.Add(new InfoItem("hard_drive", DestinationsPage.KindText(destination.Kind), string.Join(Environment.NewLine, details)));
        }
        if (Describe.Protection(task) is { } protection)
        {
            items.Add(new NoteItem(protection));
        }
        items.Add(new NoteItem(Strings.CardArchive + " · " + Describe.Archive(task)));
        items.Add(new NoteItem(Strings.CardSchedule + " · " + TaskDescriber.ScheduleWithCatchUp(task.Schedule)));
        items.Add(dialog._consent);
        return dialog;
    }

    internal static SnapshotDecisionDialog Review(TaskDefinition task, HelperResult result)
    {
        if (result.Review is not { } review || string.IsNullOrWhiteSpace(result.Confirmation))
        {
            throw new ServiceUnavailableException(Messages.SnapshotReviewChanged);
        }
        var dialog = new SnapshotDecisionDialog(DesktopStrings.SnapshotReview, DesktopStrings.SnapshotRetry, DesktopStrings.SnapshotReviewConsent);
        var items = dialog.Items;
        items.Add(new InfoItem("dns", SnapshotWorkspace.Literal(task.Name), Describe.Sources(task)));
        if (review.Rollback)
        {
            items.Add(new NoteItem(DesktopStrings.SnapshotRollback, Tone.Warning));
        }
        string change = review.CurrentBytes >= review.PreviousBytes
            ? "+" + Sizes.Format(review.CurrentBytes - review.PreviousBytes)
            : "−" + Sizes.Format(review.PreviousBytes - review.CurrentBytes);
        items.Add(new InfoItem("description",
            Strings.Format(DesktopStrings.SnapshotCounts, Describe.Number(review.Added), Describe.Number(review.Changed), Describe.Number(review.Removed)),
            Strings.Format(DesktopStrings.SnapshotBytes, Sizes.Format(review.PreviousBytes), Sizes.Format(review.CurrentBytes)) + " (" + change + ")"));
        if (review.Examples.Count > 0)
        {
            string examples = string.Join(Environment.NewLine, review.Examples.Select(SnapshotWorkspace.Literal));
            items.Add(new HeadingItem(DesktopStrings.SnapshotExamples));
            items.Add(new TextItem(null, examples) { ReadOnly = true, Multiline = true, Lines = Math.Clamp(review.Examples.Count, 3, 7) });
            items.Add(new NoteItem(DesktopStrings.SnapshotLegend));
        }
        items.Add(new NoteItem(DesktopStrings.SnapshotOnce));
        items.Add(dialog._consent);
        return dialog;
    }
}
