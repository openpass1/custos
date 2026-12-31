using System.Globalization;
using Avalonia.Controls;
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

/// <summary>One local review, one choice, then a separate confirmation. The task's retention stays off.</summary>
internal sealed class SnapshotRotationDialog : FormDialog
{
    private readonly TaskDefinition _task;
    private readonly Func<HelperRequest, Task<HelperResult>> _send;
    private readonly TextItem _keep = new(DesktopStrings.SnapshotRetentionKeep, "3", 300);
    private readonly RadioGroup _choices = new();
    private readonly CheckItem _consent = new(DesktopStrings.SnapshotRetentionConsent);
    private readonly NoteItem _checking = new(DesktopStrings.SnapshotRetentionChecking) { IsVisible = false };
    private int _minimum;
    private HelperRotationItem? _selected;
    private string? _ticket;

    internal SnapshotRotationDialog(TaskDefinition task, Func<HelperRequest, Task<HelperResult>> send)
        : base(DesktopStrings.SnapshotRetention, 680, sizable: true)
    {
        _task = task;
        _send = send;
        OkButton.Content = DesktopStrings.SnapshotRetentionPlan;
        ShowTask();
        Items.Add(new NoteItem(DesktopStrings.SnapshotRetentionRules));
        Items.Add(_keep);
        Items.Add(_checking);
    }

    internal static async Task OpenAsync(Window owner, ServiceMonitor monitor, string id, Action<string> snack)
    {
        if (monitor.Status.Hello is not { IsAdmin: true } hello || !await monitor.EnsureUnlockedAsync()
            || monitor.Snapshot?.Tasks.FirstOrDefault(t => t.Id == id) is not
                { Sources: [{ Kind: SourceKinds.Ssh, SnapshotGrantId: { } grant }] } task)
        {
            return;
        }

        bool SameSession() => monitor.CanEdit && ReferenceEquals(hello, monitor.Status.Hello);
        bool Current() => SameSession() && monitor.Snapshot?.Tasks.Any(t => t.Id == id && t.Revision == task.Revision
            && t.Sources is [{ SnapshotGrantId: { } current }] && current == grant) == true;
        if (!Current())
        {
            return;
        }

        async Task<HelperResult> Send(HelperRequest request)
        {
            if (!Current() && request.Action != "rotation-cancel")
            {
                throw new ServiceUnavailableException(Messages.RotationExpired);
            }
            // Never replay a removal automatically, even across a password prompt.
            var result = await monitor.RequestAsync(PipeProtocol.Methods.HelperWorkspace, request,
                IpcJsonContext.Default.HelperRequest, IpcJsonContext.Default.HelperResult,
                request.Action == "rotation-cancel" ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(30),
                retryAfterUnlock: false);
            if (request.Action == "rotation-plan" && !Current())
            {
                throw new ServiceUnavailableException(Messages.RotationExpired);
            }
            return result;
        }

        var dialog = new SnapshotRotationDialog(task, Send);
        void SessionChanged(object? sender, EventArgs e)
        {
            if (!Current() && !dialog.Busy)
            {
                dialog.CloseOnAccessLoss();
            }
        }
        monitor.StatusChanged += SessionChanged;
        monitor.SnapshotChanged += SessionChanged;
        try
        {
            if (await dialog.ShowAsync(owner, monitor) && dialog._selected is { } removed)
            {
                snack(Strings.Format(DesktopStrings.SnapshotRetentionRemoved, Describe.LogTime(removed.StartedAt)));
            }
        }
        finally
        {
            monitor.StatusChanged -= SessionChanged;
            monitor.SnapshotChanged -= SessionChanged;
            if (SameSession())
            {
                await dialog.CancelPlanAsync();
            }
        }
    }

    private void ShowTask()
    {
        Items.Clear();
        Scroll.Offset = default;
        Items.Add(new InfoItem("hard_drive", SnapshotWorkspace.Literal(_task.Name),
            _task.Destinations is [{ Kind: DestinationKinds.Local } destination] ? SnapshotWorkspace.Literal(destination.Path) : null));
        if (_minimum > 0)
        {
            Items.Add(new HeadingItem(Strings.Format(DesktopStrings.SnapshotRetentionLimit, _minimum)));
        }
    }

    protected override async Task<bool> OkAsync()
    {
        if (_selected is { } selected)
        {
            return _consent.On && _ticket is { } ticket && await RemoveAsync(selected, ticket);
        }
        if (_ticket is null)
        {
            await PlanAsync();
        }
        else if (_choices.Items.SingleOrDefault(r => r.On)?.Tag is HelperRotationItem { Candidate: true } choice)
        {
            _selected = choice;
            ShowTask();
            Items.Add(new InfoItem("description", Summary(choice), SnapshotWorkspace.Literal(choice.RunId)));
            Items.Add(new NoteItem(DesktopStrings.SnapshotRetentionWarning, Tone.Warning));
            _consent.OnChange = () => AllowOk = _consent.On;
            Items.Add(_consent);
            Items.Add(_checking);
            AllowOk = false;
            OkButton.IsDefault = false;
            OkButton.Content = DesktopStrings.SnapshotRetentionRemove;
        }
        return false;
    }

    private async Task PlanAsync()
    {
        // Do not round a fractional count or use a fallback minimum for malformed input.
        if (!int.TryParse(_keep.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int keep) || keep is < 2 or > 128)
        {
            _keep.Error = Strings.Format(DesktopStrings.NumberRange, 2, 128);
            return;
        }

        _keep.ReadOnly = _checking.IsVisible = true;
        HelperResult result;
        try
        {
            result = await _send(new HelperRequest { Action = "rotation-plan", TaskId = _task.Id, BaseRevision = _task.Revision, KeepFull = keep });
        }
        finally
        {
            _keep.ReadOnly = _checking.IsVisible = false;
        }
        if (!result.Ok || result.Rotation is not { } plan || plan.KeepFull != keep
            || plan.CanRemove && (string.IsNullOrWhiteSpace(result.Confirmation) || plan.Reason.Length != 0))
        {
            throw new ServiceUnavailableException(string.IsNullOrWhiteSpace(result.Error) ? Messages.RotationExpired : result.Error);
        }
        _minimum = plan.KeepFull;
        ShowTask();
        AllowOk = false;
        if (plan.CanRemove)
        {
            _ticket = result.Confirmation;
            OkButton.Content = DesktopStrings.SnapshotRetentionNext;
            Items.Add(new NoteItem(DesktopStrings.SnapshotRetentionPick));
        }
        else
        {
            CloseOnly();
            Items.Add(new NoteItem(plan.Reason.Length > 0 ? plan.Reason : Messages.RotationEmpty, Tone.Warning));
        }
        foreach (var item in plan.Items)
        {
            string id = SnapshotWorkspace.Literal(item.RunId);
            if (plan.CanRemove && item.Candidate)
            {
                Items.Add(new RadioItem(_choices, Summary(item)) { Tag = item, OnChange = () => AllowOk = _choices.Selected >= 0 });
                Items.Add(new NoteItem(item.Reason + " · " + id) { Indent = 32 });
            }
            else
            {
                Items.Add(new InfoItem("description", Summary(item), string.Join(Environment.NewLine, item.Reason, id).Trim()));
            }
        }
    }

    private static string Summary(HelperRotationItem item) => item.StartedAt == default
        ? "—" : Describe.LogTime(item.StartedAt) + " · " + Sizes.Format(item.Bytes);

    private void CloseOnly()
    {
        AllowOk = false;
        OkButton.IsVisible = false;
        CancelButton.Content = Strings.ButtonClose;
    }

    private async Task<bool> RemoveAsync(HelperRotationItem selected, string ticket)
    {
        // No second use, even if the request times out after the service has already acted.
        _ticket = null;
        _consent.IsEnabled = false;
        CloseOnly();
        _checking.IsVisible = true;
        try
        {
            var result = await _send(new HelperRequest
            {
                Action = "rotation-remove", TaskId = _task.Id, Confirmation = ticket, RunId = selected.RunId, Confirmed = true,
            });
            if (result.Ok)
            {
                return true;
            }
            _checking.Show(string.IsNullOrWhiteSpace(result.Error) ? DesktopStrings.SnapshotRetentionUnknown : result.Error, Tone.Error);
        }
        catch (ServiceUnavailableException)
        {
            _checking.Show(DesktopStrings.SnapshotRetentionUnknown, Tone.Error);
        }
        return false;
    }

    internal async Task CancelPlanAsync()
    {
        if (_ticket is { } ticket)
        {
            _ticket = null;
            var result = await _send(new HelperRequest { Action = "rotation-cancel", TaskId = _task.Id, Confirmation = ticket });
            if (!result.Ok)
            {
                throw new ServiceUnavailableException(string.IsNullOrWhiteSpace(result.Error) ? Messages.RotationExpired : result.Error);
            }
        }
    }
}
