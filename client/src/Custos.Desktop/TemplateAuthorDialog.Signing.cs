using System.Text;
using Avalonia.Platform.Storage;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop;

internal sealed partial class TemplateAuthorDialog
{
    // Both review screens read the same UTF-8 bytes that PublishAsync receives. No serialization on approval.
    private static TextItem Json(byte[] payload) => new(DesktopStrings.TemplateJson, Encoding.UTF8.GetString(payload))
    {
        ReadOnly = true, Multiline = true, Mono = true, Lines = 10,
    };

    private void ShowReview(byte[] payload, TextItem text, TemplateInspection? original)
    {
        if (original is not null)
        {
            Items.Add(new HeadingItem(DesktopStrings.TemplateRevisionOld));
            TemplateSummary.AddTo(Items, original.Definition);
            Items.Add(new HeadingItem(DesktopStrings.TemplateRevisionNew));
        }
        TemplateSummary.AddTo(Items, TemplateDocument.Read(payload));
        Items.Add(new InfoItem("lock", DesktopStrings.TemplateLocal, DesktopStrings.TemplatePrivate));
        Items.Add(new NoteItem(DesktopStrings.TemplatePublic, Tone.Caution));
        Items.Add(text);
    }

    private void ChooseKey(byte[] payload, Action back, TemplateInspection? original, bool existing = false)
    {
        ForgetPassword();
        SegmentsItem? choice = null;
        var preview = Json(payload);
        Page(DesktopStrings.TemplateReview, DesktopStrings.TemplateCreateKey, OpenAsync, back);
        ShowReview(payload, preview, original);
        Items.Add(new HeadingItem(DesktopStrings.TemplateKeyHeading));
        Items.Add(new NoteItem(DesktopStrings.TemplateProtect, Tone.Warning));
        if (original is null)
        {
            choice = new SegmentsItem(DesktopStrings.TemplateKey,
                [DesktopStrings.TemplateNew, DesktopStrings.TemplateExisting], existing ? 1 : 0);
            Items.Add(choice);
            choice.OnChange = Refresh;
        }
        else
        {
            Items.Add(new InfoItem("key", DesktopStrings.TemplateRevisionKey, original.Publisher));
        }
        Items.Add(_password);
        if (choice is not null)
        {
            Items.Add(_repeat);
        }
        Items.Add(new NoteItem(Strings.Format(DesktopStrings.TemplatePasswordHint, TemplateSigningKey.MinimumPasswordLength)));
        Refresh();
        void Refresh()
        {
            ForgetPassword();
            _repeat.IsVisible = choice?.Selected == 0;
            Next.Content = choice?.Selected == 0 ? DesktopStrings.TemplateCreateKey : DesktopStrings.TemplateOpenKey;
        }
        async Task OpenAsync()
        {
            bool create = choice?.Selected == 0;
            if (string.IsNullOrWhiteSpace(_password.Text) || _password.Text.Length < TemplateSigningKey.MinimumPasswordLength)
            {
                throw new TemplateException("invalid_password");
            }
            if (create && _password.Text != _repeat.Text)
            {
                Problem(Strings.PasswordMismatch);
                return;
            }
            if (await PathAsync(key: true, create) is not { } path)
            {
                return;
            }
            RequireAdmin();
            if (preview.Text != Encoding.UTF8.GetString(payload))
            {
                throw new TemplateException("invalid_template");
            }
            string fingerprint = create
                ? await TemplateFiles.CreateKeyAsync(path, _password.Text, _accessToken)
                : await TemplateFiles.FingerprintAsync(path, _password.Text, _accessToken);
            _repeat.Text = string.Empty;
            _password.Reveal = false;
            RequireAdmin();
            if (original is not null && !string.Equals(original.Publisher, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                ForgetPassword();
                throw new TemplateException("wrong_publisher");
            }
            Confirm(payload, path, fingerprint, create, original, () => ChooseKey(payload, back, original, existing: true));
        }
    }

    private void Confirm(byte[] payload, string keyPath, string fingerprint, bool created, TemplateInspection? original, Action back)
    {
        var consent = new CheckItem(DesktopStrings.TemplateConsent);
        var preview = Json(payload);
        Page(DesktopStrings.TemplateConfirm, DesktopStrings.TemplateSign, PublishAsync, back);
        Items.Add(new InfoItem("key", created ? DesktopStrings.TemplateKeyCreated : DesktopStrings.TemplateKeyOpened,
            TransferReview.Literal(keyPath)));
        ShowFingerprint(fingerprint);
        ShowReview(payload, preview, original);
        Items.Add(consent);
        AllowOk = false;
        consent.OnChange = () => AllowOk = consent.On;

        async Task PublishAsync()
        {
            if (!consent.On)
            {
                return;
            }
            try
            {
                if (await PathAsync(key: false, create: true) is not { } path)
                {
                    return;
                }
                RequireAdmin();
                if (!consent.On || preview.Text != Encoding.UTF8.GetString(payload))
                {
                    throw new TemplateException("invalid_template");
                }
                string publisher = original is null
                    ? await TemplateFiles.PublishAsync(path, payload, keyPath, _password.Text, fingerprint, _accessToken)
                    : await TemplateFiles.PublishRevisionAsync(path, payload, keyPath, _password.Text, original, _accessToken);
                ForgetPassword();
                RequireAdmin();
                Page(DesktopStrings.TemplateDone, Strings.ButtonClose, () => Task.CompletedTask, null,
                    new InfoItem("check", DesktopStrings.TemplateSaved, TransferReview.Literal(path)),
                    new NoteItem(DesktopStrings.TemplateSend));
                Next.IsVisible = false;
                CancelButton.Content = Strings.ButtonClose;
                ShowFingerprint(publisher);
            }
            catch (TemplateException ex) when (!_accessToken.IsCancellationRequested &&
                ex.Code is "invalid_signing_key" or "signing_key_changed" or "unlock")
            {
                back();
                throw;
            }
            finally
            {
                if (Items.Contains(consent))
                {
                    consent.On = false;
                }
            }
        }
    }

    private void ShowFingerprint(string fingerprint)
    {
        Items.Add(new InfoItem("key", DesktopStrings.ProfilesPublisher, fingerprint));
        var result = new NoteItem(string.Empty) { IsVisible = false };
        Items.Add(new ButtonItem("content_copy", DesktopStrings.TemplateCopy, async () =>
        {
            if (Clipboard is null)
            {
                result.Show(DesktopStrings.TemplateCopyFailed, Tone.Error);
                return;
            }
            await CopyAsync(this, fingerprint);
            result.Show(DesktopStrings.TemplateCopied, Tone.Ok);
        }, ButtonLook.Outlined) { Failed = _ => result.Show(DesktopStrings.TemplateCopyFailed, Tone.Error) });
        Items.Add(result);
        Items.Add(new NoteItem(DesktopStrings.TemplateIndependent));
    }

    private async Task<string?> PathAsync(bool key, bool create)
    {
        _password.Reveal = _repeat.Reveal = false;
        string? selected = await _pickFile(key, create);
        RequireAdmin();
        if (selected is null)
        {
            return null;
        }
        // The program unlock may have expired while reviewing the JSON or choosing a file.
        try
        {
            if (_unlock is not null && !await _unlock())
            {
                ForgetPassword();
                throw new TemplateException("unlock");
            }
        }
        catch (ServiceUnavailableException)
        {
            ForgetPassword();
            throw new TemplateException("unlock");
        }
        RequireAdmin();
        string extension = key ? TemplateFiles.KeyExtension : TemplateFiles.PackageExtension;
        string path = Path.GetFullPath(selected);
        if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }
        return create ? path + extension : throw new TemplateException(key ? "invalid_signing_key" : "invalid_package");
    }

    private async Task<string?> PickLocalFileAsync(bool key, bool create)
    {
        string extension = key ? TemplateFiles.KeyExtension : TemplateFiles.PackageExtension;
        var type = new FilePickerFileType(key ? DesktopStrings.TemplateKey : DesktopStrings.TemplatePackage)
        {
            Patterns = ["*" + extension],
        };
        IStorageFile? selected;
        if (create)
        {
            selected = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = key ? DesktopStrings.TemplateCreateKey : DesktopStrings.TemplateSign,
                SuggestedFileName = (key ? "author" : "backup") + extension,
                FileTypeChoices = [type],
                DefaultExtension = extension[1..],
                ShowOverwritePrompt = false,
            });
        }
        else
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = key ? DesktopStrings.TemplateOpenKey : DesktopStrings.TemplateNewRevision,
                AllowMultiple = false, FileTypeFilter = [type],
            });
            selected = files.Count > 0 ? files[0] : null;
        }
        using (selected)
        {
            return selected is null ? null : selected.TryGetLocalPath() ?? throw new TemplateException("file_path");
        }
    }
}
