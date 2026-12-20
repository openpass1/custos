using Avalonia.Platform.Storage;
using Custos.Gui;
using Custos.Linux.Profiles;

namespace Custos.Desktop;

/// <summary>Anyone may inspect a local package. Only a connected local administrator receives the IPC callback.</summary>
internal sealed class ProfileDialog : FormDialog
{
    private readonly Func<ProfileRequest, Task<ProfileResponse>>? _request;
    private readonly ServiceMonitor? _monitor;
    private readonly TextItem _trust = new(DesktopStrings.ProfilesKey)
    {
        Placeholder = DesktopStrings.ProfilesKeyHint,
    };
    private readonly int _header;
    private byte[]? _package;
    private SignedProfile? _signed;

    internal ProfileDialog(Func<ProfileRequest, Task<ProfileResponse>>? request, ServiceMonitor? monitor = null)
        : base(DesktopStrings.ProfilesTitle, 760, sizable: true)
    {
        _request = request;
        _monitor = monitor;
        Items.Add(new NoteItem(DesktopStrings.ProfilesIntro));
        Items.Add(new ButtonItem("folder_open", DesktopStrings.ProfilesOpen, () => RunAsync(OpenAsync)));
        if (request is not null)
        {
            Items.Add(new ButtonItem("history", DesktopStrings.ProfilesHistory, () => RunAsync(HistoryAsync), ButtonLook.Outlined));
        }
        else
        {
            Items.Add(new NoteItem(DesktopStrings.ProfilesAdmin));
        }
        _header = Items.Count;
        _trust.OnChange = () =>
        {
            ShowError(null);
            AllowOk = _request is not null && _signed is not null && Trust() == _signed.Publisher;
            if (!AllowOk && _trust.Text.Trim().Length >= 64)
            {
                _trust.Error = DesktopStrings.ProfilesKeyMismatch;
            }
        };
        CancelButton.Content = Strings.ButtonClose;
        OkButton.Content = DesktopStrings.ProfilesCompare;
        OkButton.IsVisible = request is not null;
        AllowOk = false;
    }

    internal bool Unchanged { get; private set; }

    private string? Trust()
    {
        string key = _trust.Text.Trim();
        return key.Length == 64 && key.All(char.IsAsciiHexDigit) ? key.ToUpperInvariant() : null;
    }

    private void ClearPackage()
    {
        AllowOk = false;
        _package = null;
        _signed = null;
        _trust.Text = string.Empty;
        _trust.Error = null;
        ShowError(null);
        while (Items.Count > _header)
        {
            Items.RemoveAt(Items.Count - 1);
        }
        Scroll.ScrollToHome();
    }

    internal bool LoadPackage(byte[] package)
    {
        ClearPackage();
        try
        {
            // Own a snapshot. Choosing the file again, even under the same name, clears consent.
            if (package.Length > SignedProfile.MaxBytes)
            {
                throw new ProfileException("package_too_large");
            }
            byte[] copy = [.. package];
            var signed = SignedProfile.Verify(copy);
            _package = copy;
            _signed = signed;
            Items.Add(new NoteItem(DesktopStrings.ProfilesVerified, Tone.Ok));
            ProfileDetails.AddTo(this, signed.Profile, signed.Publisher);
            if (_request is not null)
            {
                Items.Add(new NoteItem(DesktopStrings.ProfilesIndependent, Tone.Caution));
                Items.Add(_trust);
            }
            return true;
        }
        catch (ProfileException ex)
        {
            ShowError(ProfileDetails.Problem(ex.Code));
            return false;
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (Busy)
        {
            return;
        }
        ShowError(null);
        Busy = true;
        Scroll.IsEnabled = false;
        try
        {
            await action();
        }
        catch (ProfileException ex)
        {
            ShowError(ProfileDetails.Problem(ex.Code));
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or InvalidDataException)
        {
            ShowError(DesktopStrings.ProfilesUnavailable);
        }
        finally
        {
            Scroll.IsEnabled = true;
            Busy = false;
        }
    }

    private async Task OpenAsync()
    {
        // A non-local selection may have no path. Do not retain consent for the previous file.
        ClearPackage();
        try
        {
            string? path = await PickFileAsync(this, DesktopStrings.ProfilesOpen, types: [FilePickerFileTypes.Json, FilePickerFileTypes.All]);
            if (path is null)
            {
                return;
            }
            var bytes = await Task.Run(() =>
            {
                using var input = DesktopPlatform.Current.OpenProfile(path);
                return ProfileFile.Read(input, SignedProfile.MaxBytes);
            });
            LoadPackage(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            ShowError(DesktopStrings.ProfilesReadError);
        }
    }

    private async Task HistoryAsync()
    {
        if (_request is null)
        {
            return;
        }
        var entries = ProfileReplies.List(await _request(new("list")));
        if (entries.Length == 0)
        {
            await Dialogs.Show(this, DesktopStrings.ProfilesEmpty);
            return;
        }
        await new ProfileHistoryDialog(entries, _request).ShowAsync(this, _monitor);
    }

    protected override async Task<bool> OkAsync()
    {
        if (_request is null || _signed is not { } signed || _package is not { } package || Trust() != signed.Publisher)
        {
            return false;
        }
        Scroll.IsEnabled = false;
        bool attempted = false;
        try
        {
            ProfileRequest Request(string? accept) => new("install", Package: [.. package], Trust: signed.Publisher, Accept: accept);
            var preview = await _request(Request(null));
            var previous = ProfileReplies.Install(signed, preview, confirmed: false);
            if (preview.State == "unchanged")
            {
                Unchanged = true;
                return true;
            }
            var review = new ProfileReviewDialog(signed, previous);
            if (!await review.ShowAsync(this) || !ReferenceEquals(package, _package) || Trust() != signed.Publisher)
            {
                return false;
            }
            attempted = true;
            var result = await _request(Request(preview.Approval));
            ProfileReplies.Install(signed, result, confirmed: true);
            Unchanged = result.State == "unchanged";
            return true;
        }
        catch (ProfileException ex)
        {
            _trust.Text = string.Empty;
            ShowError(attempted && ex.Code is "invalid_response" or "profile_storage"
                ? DesktopStrings.ProfilesUnverified : ProfileDetails.Problem(ex.Code));
            return false;
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or InvalidDataException)
        {
            _trust.Text = string.Empty;
            ShowError(attempted ? DesktopStrings.ProfilesUnverified : DesktopStrings.ProfilesUnavailable);
            return false;
        }
        finally
        {
            Scroll.IsEnabled = true;
        }
    }
}

internal sealed class ProfileReviewDialog : FormDialog
{
    private readonly CheckItem _consent = new(DesktopStrings.ProfilesConsent);

    internal ProfileReviewDialog(SignedProfile signed, ApplicationProfile? previous)
        : base(DesktopStrings.ProfilesReview, 760, sizable: true)
    {
        Items.Add(new NoteItem(previous is null ? DesktopStrings.ProfilesFirst : DesktopStrings.ProfilesUpdate));
        ProfileDetails.AddTo(this, signed.Profile, signed.Publisher, previous);
        Items.Add(new NoteItem(DesktopStrings.ProfilesTasks, Tone.Caution));
        Items.Add(_consent);
        AllowOk = false;
        _consent.OnChange = () => AllowOk = _consent.On;
        OkButton.Content = DesktopStrings.ProfilesInstall;
    }

    protected override Task<bool> OkAsync() => Task.FromResult(_consent.On);
}

internal sealed class ProfileHistoryDialog : FormDialog
{
    private readonly ProfileEntry[] _entries;
    private readonly Func<ProfileRequest, Task<ProfileResponse>> _request;
    private readonly ChoiceItem _choice;

    internal ProfileHistoryDialog(ProfileEntry[] entries, Func<ProfileRequest, Task<ProfileResponse>> request)
        : base(DesktopStrings.ProfilesHistory, 760, sizable: true)
    {
        _entries = entries;
        _request = request;
        _choice = new ChoiceItem(DesktopStrings.ProfilesRevision, [.. entries.Select(entry =>
            Strings.Format(DesktopStrings.ProfilesIdentity, entry.Id, entry.Revision))], width: double.NaN) { OnChange = Clear };
        Items.Add(_choice);
        Items.Add(new NoteItem(DesktopStrings.ProfilesTasks));
        CancelButton.Content = Strings.ButtonClose;
        OkButton.Content = DesktopStrings.ProfilesView;
    }

    private void Clear()
    {
        ShowError(null);
        while (Items.Count > 2)
        {
            Items.RemoveAt(Items.Count - 1);
        }
    }

    protected override async Task<bool> OkAsync()
    {
        Clear();
        Scroll.IsEnabled = false;
        try
        {
            var entry = _entries[_choice.Selected];
            var result = await _request(new("show", entry.Id, entry.Revision));
            var selected = ProfileReplies.Show(entry, result);
            ProfileDetails.AddTo(this, selected, entry.Publisher);
        }
        catch (ProfileException ex)
        {
            ShowError(ProfileDetails.Problem(ex.Code));
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or InvalidDataException)
        {
            ShowError(DesktopStrings.ProfilesUnavailable);
        }
        finally
        {
            Scroll.IsEnabled = true;
        }
        return false;
    }
}
