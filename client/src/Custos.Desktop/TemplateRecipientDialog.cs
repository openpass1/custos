using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>Inspect locally first. Only the service can turn a reviewed, one-use plan into a disabled task.</summary>
internal sealed partial class TemplateRecipientDialog : FormDialog
{
    private readonly ServiceMonitor _monitor;
    private readonly Func<bool> _isAdmin;
    private readonly Func<Task<bool>> _unlock;
    private readonly Func<TemplatePreviewRequest, Task<TemplatePreviewResult>> _preview;
    private readonly Func<TemplateApplyRequest, Task<TaskSaveResult>> _apply;
    private readonly Func<TemplateStatusRequest, Task<TemplateStatusResult>>? _status;
    private readonly Func<Task<string?>> _pickFile;
    private readonly Func<byte[], TemplateInspection> _inspect;
    private readonly Func<string, bool, string?, Task<string?>>? _pickBinding;
    private readonly Func<TaskDestination, bool, Task<TaskDestination?>>? _editDestination;
    private readonly NoteItem _issue = new(string.Empty, Tone.Error);
    private Func<Task>? _advance;
    private Action? _previous;
    private bool _revoked;
    private bool _applying;

    internal TemplateRecipientDialog(ServiceMonitor monitor, Func<bool> isAdmin, Func<Task<bool>> unlock,
        Func<TemplatePreviewRequest, Task<TemplatePreviewResult>> preview, Func<TemplateApplyRequest, Task<TaskSaveResult>> apply,
        Func<Task<string?>>? pickFile = null, Func<byte[], TemplateInspection>? inspect = null,
        Func<string, bool, string?, Task<string?>>? pickBinding = null,
        Func<TaskDestination, bool, Task<TaskDestination?>>? editDestination = null,
        Func<TemplateStatusRequest, Task<TemplateStatusResult>>? status = null)
        : base(DesktopStrings.TemplateOpen, 840, sizable: true)
    {
        _monitor = monitor;
        _isAdmin = isAdmin;
        _unlock = unlock;
        _preview = preview;
        _apply = apply;
        _status = status;
        _pickFile = pickFile ?? PickPackageAsync;
        _inspect = inspect ?? TemplateReader.Inspect;
        _pickBinding = pickBinding;
        _editDestination = editDestination;
        Back = AddButton(DesktopStrings.ApplicationBack, () =>
        {
            if (!Busy && !_revoked)
            {
                _previous?.Invoke();
            }
            return Task.CompletedTask;
        });
        Next.IsDefault = false;
        OpenPage();
    }

    internal Button Next => OkButton;
    internal Button Back { get; }
    internal bool Working => Busy;
    internal string? SavedId { get; private set; }
    internal bool ChangedTask { get; private set; }

    private bool HasAccess => !_revoked && _isAdmin();

    private void Page(string heading, string? button, Func<Task>? advance, Action? back)
    {
        _advance = advance;
        _previous = back;
        Back.IsVisible = back is not null;
        Next.Content = button;
        Next.IsVisible = AllowOk = advance is not null;
        CancelButton.Content = advance is null ? Strings.ButtonClose : Strings.ButtonCancel;
        Items.Clear();
        Items.Add(new HeadingItem(heading));
        _issue.Show(null);
        Items.Add(_issue);
        Scroll.ScrollToHome();
        ShowError(null);
    }

    private void Problem(string text)
    {
        _issue.Show(text);
        Scroll.ScrollToHome();
    }

    internal void RevokeAccess()
    {
        if (_revoked)
        {
            return;
        }
        _revoked = true;
        CloseChildren(this);
        Page(DesktopStrings.TemplateOpen, null, null, null);
        Problem(_applying ? DesktopStrings.TemplateUnknownSave : DesktopStrings.TemplateRecipientAccess);

        static void CloseChildren(Window owner)
        {
            foreach (var child in owner.OwnedWindows.ToArray())
            {
                CloseChildren(child);
                if (child is FormDialog form)
                {
                    form.CloseOnAccessLoss();
                }
                else
                {
                    child.Close();
                }
            }
        }
    }

    private async Task<bool> UnlockAsync()
    {
        bool unlocked = HasAccess && await _unlock();
        if (!HasAccess)
        {
            RevokeAccess();
            return false;
        }
        if (!unlocked)
        {
            Problem(Strings.PasswordNotTyped);
        }
        return unlocked;
    }

    protected override async Task<bool> OkAsync()
    {
        if (_revoked || _advance is not { } advance)
        {
            return false;
        }
        _issue.Show(null);
        Scroll.IsEnabled = Back.IsEnabled = false;
        try
        {
            await advance();
        }
        catch (TemplateException ex)
        {
            Problem(Message(ex.Code));
        }
        catch (ServiceUnavailableException ex)
        {
            if (!_revoked)
            {
                Problem(ex.Message);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // File pickers and local providers may include sensitive paths in exceptions.
            if (!_revoked)
            {
                Problem(DesktopStrings.TemplateFailed);
            }
        }
        finally
        {
            Scroll.IsEnabled = Back.IsEnabled = true;
        }
        return SavedId is not null;
    }

    private static string Message(string code) => code switch
    {
        "incompatible_client" => DesktopStrings.TemplateUnsupportedVersion,
        "unsupported_capability" => DesktopStrings.TemplateCapability,
        "untrusted_publisher" => DesktopStrings.TemplateUntrusted,
        "invalid_source" => DesktopStrings.TemplateSourceProblem,
        "invalid_database" => DesktopStrings.TemplateDatabaseProblem,
        "invalid_bindings" or "invalid_slot" => DesktopStrings.TemplateBindingProblem,
        "invalid_destination" => DesktopStrings.TemplateTargetProblem,
        "invalid_schedule" => DesktopStrings.TemplateScheduleProblem,
        "quiesce_required" => DesktopStrings.TemplateQuiesce,
        "global_roles_required" => DesktopStrings.TemplateRoles,
        _ => DesktopStrings.TemplateBadPackage,
    };

    private Task<string?> PickPackageAsync() => PickFileAsync(this, DesktopStrings.TemplateOpen, types:
        [new FilePickerFileType(DesktopStrings.TemplatePackage) { Patterns = ["*" + TemplateFiles.PackageExtension] }]);

    private void OpenPage()
    {
        Page(DesktopStrings.TemplateOpenHeading, DesktopStrings.TemplateChooseFile, OpenAsync, null);
        Items.Add(new NoteItem(DesktopStrings.TemplateOffline));
        Items.Add(new InfoItem("lock", DesktopStrings.TemplatePublisher, DesktopStrings.TemplateTrustHint));
    }

    private async Task OpenAsync()
    {
        if (await _pickFile() is not { } path || _revoked)
        {
            return;
        }
        // Keep the inspected bytes. A file replaced after this point cannot change the approved description.
        byte[] package = await TemplateReader.ReadAsync(path);
        if (!_revoked)
        {
            Review(package, _inspect(package));
        }
    }

    private void Review(byte[] package, TemplateInspection inspection)
    {
        var expected = new TextItem(DesktopStrings.TemplateExpectedPublisher) { Mono = true };
        bool configure = HasAccess;
        Page(DesktopStrings.TemplateReviewReceived, DesktopStrings.TemplateConfigure, configure ? TrustAsync : null, OpenPage);
        Items.Add(new NoteItem(DesktopStrings.TemplateSignatureOk, Tone.Ok));
        TemplateSummary.AddTo(Items, inspection.Definition);
        Items.Add(new TextItem(DesktopStrings.TemplatePublisher, inspection.Publisher) { ReadOnly = true, Mono = true });
        Items.Add(new TextItem(DesktopStrings.TemplateDigest, inspection.Digest) { ReadOnly = true, Mono = true });
        if (configure)
        {
            Items.Add(new NoteItem(DesktopStrings.TemplateTrustHint, Tone.Caution));
            Items.Add(expected);
        }
        else
        {
            Items.Add(new NoteItem(DesktopStrings.TemplateReadOnly));
        }

        async Task TrustAsync()
        {
            // A valid signature alone must not trigger an unlock request or access to the user's resources.
            string fingerprint = expected.Text.Trim();
            var trusted = inspection.Trust(fingerprint);
            if (await UnlockAsync())
            {
                void BackToReview() => Review(package, inspection);
                if (_status is not null && _monitor.Snapshot is { } snapshot)
                {
                    long revision = snapshot.ConfigRevision;
                    var state = await _status(new TemplateStatusRequest(package, fingerprint, revision));
                    if (!StillCurrent(revision, BackToReview))
                    {
                        return;
                    }
                    if (state.State != "new")
                    {
                        ChangePage(package, trusted, state, revision, BackToReview);
                        return;
                    }
                }
                Bind(package, trusted, fingerprint, BackToReview);
            }
        }
    }

    private void ShowPlan(TemplatePreviewResult result, TaskDefinition draft, TemplateDefinition rules, Func<bool> current,
        Action back, TemplateChangeChoice? change = null, Action? showRules = null)
    {
        var consent = new CheckItem(change is null ? DesktopStrings.TemplateApplyConsent
            : change.Rollback ? Strings.Format(DesktopStrings.TemplateRollbackConsent, rules.Revision)
            : DesktopStrings.TemplateSaveChangeConsent);
        string? confirmation = result.Confirmation;
        bool complete = !string.IsNullOrWhiteSpace(result.Text) && confirmation is { Length: 64 }
            && confirmation.All(char.IsAsciiHexDigit);
        Page(change is null ? DesktopStrings.TemplateReviewPlan : change.Rollback ? DesktopStrings.TemplateRollbackPlan
            : DesktopStrings.TemplateUpdatePlan, change?.Rollback == true ? DesktopStrings.TemplateRollbackApply
            : DesktopStrings.TemplateApply, complete ? ApplyAsync : null, back);
        Items.Add(new TextItem(DesktopStrings.TemplatePlan, result.Text ?? string.Empty)
        {
            ReadOnly = true, Multiline = true, Lines = 13,
        });
        if (!complete)
        {
            Items.Add(new NoteItem(DesktopStrings.TemplateIncompletePlan, Tone.Warning));
            return;
        }

        showRules?.Invoke();
        TemplateSummary.AddLocalChoices(Items, draft, rules, _context, installed: change is not null);
        Items.Add(new NoteItem(change is null ? DesktopStrings.TemplateDisabled : DesktopStrings.TemplateChangeDeadline));
        Items.Add(consent);
        AllowOk = false;
        consent.OnChange = () => AllowOk = consent.On;

        async Task ApplyAsync()
        {
            if (!consent.On || !await UnlockAsync() || !current())
            {
                return;
            }
            // Discard the ticket before sending, including when a reply is lost. No retry on unlock.
            _advance = null;
            AllowOk = false;
            _applying = true;
            try
            {
                var response = await _apply(new TemplateApplyRequest(confirmation!));
                if (!HasAccess)
                {
                    RevokeAccess();
                    return;
                }
                if (response.Task is { Enabled: false } saved && Guid.TryParseExact(saved.Id, "D", out var id) && id != Guid.Empty
                    && (change is null || saved.Id == change.TaskId && saved.Revision == change.TaskRevision + 1))
                {
                    SavedId = saved.Id;
                    ChangedTask = change is not null;
                    return;
                }
                Problem(DesktopStrings.TemplateUnknownSave);
            }
            catch (ServiceUnavailableException ex)
            {
                if (!_revoked)
                {
                    Problem(ex.Message + Environment.NewLine + DesktopStrings.TemplateUnknownSave);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Problem(DesktopStrings.TemplateUnknownSave);
            }
            finally
            {
                _applying = false;
                Next.IsVisible = false;
                CancelButton.Content = Strings.ButtonClose;
            }
        }
    }
}
