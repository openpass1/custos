using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>Bound to one administrator session. A clean client needs no tasks to preview or restore from a folder.</summary>
internal sealed record RecoveryActions(
    Func<bool> HasAccess, Func<Task<bool>> Unlock,
    Func<RecoveryExportRequest, Task<RecoveryExportResult>> Export,
    Func<RecoveryRequest, Task<RecoveryPreviewResult>> Preview,
    Func<RecoveryRequest, Task<RestoreStartResult>> Start,
    Func<bool, bool, Task<string?>>? PickFile = null, Func<string, Task<bool>>? Confirm = null);

internal sealed partial class RestoreDialog
{
    private readonly RecoveryActions? _recovery;
    private readonly ButtonItem _trial;
    private readonly ButtonItem _export;
    private readonly ButtonItem _open;
    private readonly ButtonItem _remove;
    private readonly ButtonItem _preview;
    private readonly ButtonItem _save;
    private readonly NoteItem _receiptHelp = new(DesktopStrings.RecoveryHelp, Tone.Caution);
    private readonly NoteItem _receiptInfo = new(string.Empty);
    private readonly NoteItem _recoveryIssue = new(string.Empty) { IsVisible = false };
    private readonly NoteItem _planWarning = new(string.Empty, Tone.Caution);
    private readonly TextItem _plan = new(DesktopStrings.RecoveryPlan) { ReadOnly = true, Multiline = true, FitWidth = true, Lines = 12 };
    private readonly CheckItem _consent = new(DesktopStrings.RecoveryConsent);

    // Keep the checked mode even if the receipt was bad or a different set is now selected.
    // Only the explicit "remove" action may return to ordinary restore.
    private bool _checked;
    private byte[]? _receipt;
    private RecoveryRequest? _reviewed;
    private string? _instructions;
    private int _revision;
    private bool _workingRecovery;
    private bool _revoked;
    private bool _closed;

    internal Button Start => OkButton;
    internal bool Working => Busy;
    internal TextItem RestoreTarget => _target;

    private static bool CanPreview(RestoreSetInfo set) =>
        set.Header.Application is null && !RestoreEngine.IsRemote(set.Header);

    private static bool CanCheck(RestoreSetInfo set) =>
        CanPreview(set) && !set.Header.InPlace && set.Header.BackupType != BackupTypes.Mirror && !set.IsIncomplete;

    private RecoveryExportRequest? ExportRequest(RestoreSetInfo set) =>
        CanCheck(set) && _byTask.On && Source().TaskId is { Length: > 0 } id
        && Describe.SameId(id, set.Header.TaskId) && set.Header.RunId.Length > 0
        && set.DestinationId is { Length: > 0 } destination
            ? new RecoveryExportRequest(id, set.Header.RunId, destination) : null;

    private void UpdateRecovery(RestoreSetInfo? set, bool idle)
    {
        if (_recovery is null || _revoked)
        {
            return;
        }

        bool supported = set is not null && CanCheck(set);
        _receiptHelp.IsVisible = supported && _receipt is null;
        _trial.IsVisible = _export.IsVisible = set is not null && ExportRequest(set) is not null;
        _open.IsVisible = supported;
        _remove.IsVisible = _receiptInfo.IsVisible = _checked;
        if (_checked && _receipt is null)
        {
            _receiptInfo.Show(DesktopStrings.RecoveryReopen, Tone.Caution);
        }
        _preview.IsVisible = set is not null && CanPreview(set);
        _preview.IsEnabled = idle && (!_checked || (supported && _receipt is not null && LocalPath(_target.Value)));
        _trial.IsEnabled = _export.IsEnabled = _open.IsEnabled = _remove.IsEnabled = _save.IsEnabled = _consent.IsEnabled = idle;
        _plan.IsVisible = _save.IsVisible = _instructions is not null;
        _planWarning.IsVisible = _plan.IsVisible || _checked && _receipt is not null;
        if (!_plan.IsVisible && _planWarning.IsVisible)
        {
            _planWarning.Text = Messages.RecoveryTarget;
        }
        _consent.IsVisible = _checked && _reviewed?.Receipt is not null;
        OkButton.IsDefault = !_checked;
        OkButton.Content = _checked ? DesktopStrings.RecoveryStart : Strings.RestoreStart;
    }

    private void ClearPlan()
    {
        _revision++;
        _reviewed = null;
        _instructions = null;
        _plan.Load(null);
        _consent.Load(false);
        _recoveryIssue.Show(null);
    }

    private void ClearReceipt()
    {
        _receipt = null;
        _receiptInfo.Show(null);
        ClearPlan();
    }

    private void SetChanged()
    {
        ClearReceipt();
        UpdateControls();
    }

    private void OptionsChanged()
    {
        ClearPlan();
        UpdateControls();
    }

    private void RemoveReceipt()
    {
        if (Busy || _running || _searching || !HasAccess())
        {
            return;
        }
        _checked = false;
        SetChanged();
    }

    private bool HasAccess()
    {
        if (!_closed && !_revoked && _recovery is not null && !_recovery.HasAccess())
        {
            RevokeAccess();
        }
        return !_closed && !_revoked;
    }

    internal void RevokeAccess()
    {
        if (_revoked || _closed)
        {
            return;
        }
        _revoked = true;
        _poll.Stop();
        CloseChildren(this);
        _password.Load(null);
        ClearReceipt();
        Items.Clear();
        Items.Add(_recoveryIssue);
        _recoveryIssue.Show(DesktopStrings.RecoveryAccess, Tone.Error);
        ShowError(null);
        AllowOk = false;
        OkButton.IsVisible = _stop.IsVisible = false;

        static void CloseChildren(Window owner)
        {
            foreach (var child in owner.OwnedWindows.ToArray())
            {
                CloseChildren(child);
                if (child is FormDialog dialog)
                {
                    dialog.CloseOnAccessLoss();
                }
                else
                {
                    child.Close();
                }
            }
        }
    }

    private bool Current(int revision, RestoreSetInfo set) =>
        HasAccess() && revision == _revision && Chosen() == set && !_running && !_searching;

    private ButtonItem RecoveryButton(string icon, string label, Func<RecoveryActions, RestoreSetInfo, int, Task> work) =>
        new(icon, label, () => RunRecoveryAsync(work), ButtonLook.Outlined);

    private async Task RunRecoveryAsync(Func<RecoveryActions, RestoreSetInfo, int, Task> work, bool starting = false)
    {
        if (_recovery is not { } actions || _workingRecovery || (Busy && !starting)
            || _running || _searching || Chosen() is not { } set || !HasAccess())
        {
            return;
        }
        int revision = _revision;
        _workingRecovery = Busy = true;
        _recoveryIssue.Show(null);
        ShowError(null);
        UpdateControls();
        try
        {
            bool unlocked = await actions.Unlock();
            if (!Current(revision, set))
            {
                return;
            }
            if (!unlocked)
            {
                _recoveryIssue.Show(Strings.PasswordNotTyped, Tone.Error);
                return;
            }
            await work(actions, set, revision);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (HasAccess())
            {
                string message = ex switch
                {
                    ServiceUnavailableException when ex.Message.Length is > 0 and <= 2000 => TransferReview.Literal(ex.Message),
                    InvalidDataException => Messages.RecoveryUnverified,
                    IOException or UnauthorizedAccessException => DesktopStrings.RecoveryFileError,
                    _ => DesktopStrings.RecoveryFailed,
                };
                if (starting)
                {
                    message += Environment.NewLine + DesktopStrings.RecoveryUnknownStart;
                }
                _recoveryIssue.Show(message, Tone.Error);
            }
        }
        finally
        {
            _workingRecovery = false;
            if (!starting)
            {
                Busy = false;
            }
            UpdateControls();
            if (!_revoked && !_closed && (_recoveryIssue.IsVisible || _plan.IsVisible))
            {
                Dispatcher.UIThread.Post(Scroll.ScrollToEnd, DispatcherPriority.Background);
            }
        }
    }

    private static bool Hidden(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.Control
        or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    private async Task PreviewAsync(RecoveryActions actions, RestoreSetInfo set, int revision)
    {
        ClearPlan();
        revision = _revision;
        if (!CanPreview(set) || _checked && (!CanCheck(set) || _receipt is null))
        {
            _recoveryIssue.Show(Messages.RecoveryUnverified, Tone.Error);
            return;
        }
        if (PrepareRestore(set) is not { } restore)
        {
            return;
        }
        if (_checked && !CheckedTarget(restore))
        {
            _recoveryIssue.Show(Messages.RecoveryTarget, Tone.Error);
            return;
        }
        var request = new RecoveryRequest(restore, _receipt);
        if (!FitsRequest(request))
        {
            return;
        }
        var result = await actions.Preview(request);
        if (!Current(revision, set))
        {
            return;
        }
        // Never clip the end of a guide: the warnings there are part of what is being confirmed.
        if (string.IsNullOrWhiteSpace(result.Text) || result.Text.Length > RecoveryGuide.MaxBytes
            || Encoding.UTF8.GetByteCount(result.Text) > RecoveryGuide.MaxBytes
            || result.Text.Any(c => c is not ('\r' or '\n' or '\t') && Hidden(c)))
        {
            _recoveryIssue.Show(DesktopStrings.RecoveryInvalidPlan, Tone.Error);
            return;
        }
        _instructions = result.Text;
        _plan.Load(result.Text);
        _planWarning.Text = _checked ? DesktopStrings.RecoveryLimits : Messages.RecoveryGuideUnchecked;
        _reviewed = _checked ? request : null;
    }

    private bool FitsRequest(RecoveryRequest request)
    {
        // Use the larger method name and the longest possible ID for both preview and start.
        var message = PipeMessage.Request(long.MinValue, PipeProtocol.Methods.RecoveryPreview, request,
            IpcJsonContext.Default.RecoveryRequest);
        if (JsonSerializer.SerializeToUtf8Bytes(message, IpcJsonContext.Default.PipeMessage).Length <= PipeProtocol.MaxRequestBytes)
        {
            return true;
        }
        _recoveryIssue.Show(DesktopStrings.RecoveryTooLarge, Tone.Error);
        return false;
    }

    // Only the service can verify the directory in the identity used to perform this restore.
    private static bool CheckedTarget(RestoreStartRequest restore) =>
        restore.TargetFolder is { Length: > 0 } path && LocalPath(path)
        && restore.DumpsFolder is null && restore.Existing == RestoreExisting.Skip && restore.ExpectedIncomplete == false;

    private bool CanStartChecked(RestoreSetInfo set) =>
        CanCheck(set) && _consent.On && _receipt is not null && _reviewed is { } reviewed
        && ReferenceEquals(reviewed.Receipt, _receipt) && CheckedTarget(reviewed.Restore)
        && _toFolder.On && _existing.Selected == 0 && _dumps.Value.Length == 0
        && reviewed.Restore.TargetFolder == _target.Value && reviewed.Restore.SetRunId == set.Header.RunId
        && reviewed.Restore.Location == set.Location && reviewed.Restore.DestinationId == set.DestinationId;

    private async Task CheckedStartAsync(RecoveryActions actions, RestoreSetInfo set, int revision)
    {
        if (!CanStartChecked(set) || _reviewed is not { } request)
        {
            return;
        }
        string question = Strings.Format(DesktopStrings.RestoreCopyFrom, CopyLocation(set)) + Environment.NewLine + Environment.NewLine
            + Strings.RestoreQuestion(set, request.Restore.TargetFolder, null, RestoreExisting.Skip)
            + Environment.NewLine + Environment.NewLine + DesktopStrings.RecoveryLimits;
        bool confirmed = actions.Confirm is { } ask ? await ask(question)
            : await Dialogs.Ask(this, question, DesktopStrings.RecoveryStart, defaultNo: true);
        if (!Current(revision, set) || !confirmed || !CanStartChecked(set) || !ReferenceEquals(request, _reviewed))
        {
            return;
        }

        // Consume the reviewed request once, even if the response is lost. No retry through ordinary restore.
        ClearPlan();
        UpdateControls();
        var started = await actions.Start(request);
        if (!HasAccess())
        {
            return;
        }
        if (!started.Ok || string.IsNullOrWhiteSpace(started.JobId))
        {
            _recoveryIssue.Show(DesktopStrings.RecoveryUnknownStart, Tone.Error);
            return;
        }
        Track(started);
    }
}
