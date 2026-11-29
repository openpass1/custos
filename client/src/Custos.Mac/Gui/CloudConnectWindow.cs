using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Custos.Core.Cloud;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Gui;

namespace Custos.Mac.Gui;

internal sealed class CloudConnectWindow : DialogWindow
{
    private readonly ServiceMonitor _monitor;
    private readonly CloudService _service;
    private readonly Credential? _existing;
    private readonly TextBox _answer = Ui.TextBox();
    private readonly Button _open;
    private readonly Button _copy;
    private readonly Button _finish;
    private readonly Button _configure;
    private readonly Control _signIn;
    private readonly TextBlock _note = Ui.Note(string.Empty);
    private readonly TextBlock _error = Ui.Error();
    private CloudBeginResult? _attempt;
    private LoopbackReceiver? _receiver;
    private bool _closed;
    private bool _busy;

    public CloudConnectWindow(ServiceMonitor monitor, string kind, Credential? existing)
        : base(existing is null ? Strings.Format(Strings.CloudConnectTitle, DestinationDialog.KindTitle(kind))
            : Strings.Format(Strings.CloudReconnectTitle, existing.DisplayName), 660)
    {
        _monitor = monitor;
        _service = CloudService.Of(kind);
        _existing = existing;
        _open = Ui.Tonal("open_in_new", Strings.CloudOpenPage, () => { });
        _open.OnClick(OpenPageAsync, ShowError);
        _copy = Ui.Outlined(Strings.CloudCopyLink, () => { });
        _copy.OnClick(CopyLinkAsync, ShowError);
        _configure = Ui.Text(Strings.SettingsCloudOwn, () => { });
        _configure.OnClick(ConfigureAsync, ShowError);

        _answer.PasswordChar = '•';
        var paste = Ui.IconButton("content_paste", Strings.CloudPasteTip, () => { });
        Avalonia.Automation.AutomationProperties.SetName(paste, Strings.CloudPasteTip);
        paste.OnClick(PasteAsync, ShowError);
        _answer.InnerRightContent = paste;
        var answer = Ui.Row(Strings.CloudAnswer, _answer);
        string folder = kind == DestinationKinds.GDrive ? "CUSTOS" : Strings.CloudAppFolder;
        _signIn = Ui.Stack(Ui.Note(Strings.Format(Strings.CloudConnectSteps, DestinationDialog.KindTitle(kind), folder)),
            Ui.Horizontal(_open, _copy), answer);
        if (existing is not null)
        {
            Body.Children.Add(Ui.Note(Strings.Format(Strings.CloudReconnectNote, existing.User)));
        }

        Body.Children.AddRange([_signIn, _note, _configure, _error]);
        AddButton(Strings.ButtonCancel, () => Close(null));
        _finish = AddButton(Strings.CloudConnectButton, () => { }, main: true);
        _finish.OnClick(() => FinishAsync((_answer.Text ?? string.Empty).Trim()), ShowError);
        SetReady(false);
        _configure.IsVisible = false;
        Opened += (_, _) => Safe.Run(BeginAsync, ShowError);
        Closed += (_, _) =>
        {
            _closed = true;
            CloseReceiver();
            _answer.Text = string.Empty;
        };
    }

    private Task<CloudAppsResult> GetAppsAsync() => _monitor.RequestAsync(PipeProtocol.Methods.CloudAppsGet, EmptyRequest.Instance,
        IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.CloudAppsResult);

    private async Task BeginAsync()
    {
        if (_closed)
        {
            return;
        }

        _attempt = null;
        CloseReceiver();
        SetReady(false);
        _configure.IsVisible = false;
        _note.Text = Strings.CloudPreparing;
        var apps = await GetAppsAsync();
        if (_closed)
        {
            return;
        }

        string kind = _service.Kind;
        _configure.IsVisible = true;
        bool usable = apps.Own.Of(kind) is { } own
            ? !_service.NeedsSecret || !string.IsNullOrWhiteSpace(own.ClientSecret) : apps.BuiltIn.Contains(kind);
        if (!usable)
        {
            _note.Text = Strings.Format(_service.NeedsSecret ? MacStrings.CloudNeedsAppSecret : MacStrings.CloudNeedsApp, DestinationDialog.KindTitle(kind));
            return;
        }

        // Google uses a loopback redirect. Yandex and Dropbox can display a code without registering a redirect.
        if (_service.CodeOnScreen is null)
        {
            _receiver = LoopbackReceiver.TryStart(_service.LoopbackPort);
            if (_receiver is null)
            {
                _note.Text = MacStrings.CloudLoopbackUnavailable;
                return;
            }
        }

        var receiver = _receiver;
        string? redirect = receiver is null ? null : _service.LoopbackRedirect(receiver.Port);
        CloudBeginResult begun;
        try
        {
            begun = await _monitor.RequestAsync(PipeProtocol.Methods.CloudBegin,
                new CloudBeginRequest { Kind = kind, RedirectUri = redirect, CredentialId = _existing?.Id },
                IpcJsonContext.Default.CloudBeginRequest, IpcJsonContext.Default.CloudBeginResult);
        }
        catch
        {
            CloseReceiver();
            throw;
        }

        if (_closed)
        {
            return;
        }

        _attempt = begun;
        _note.Text = receiver is null ? Strings.CloudReadyCode : Strings.CloudReady;
        SetReady(true);
        if (receiver is not null && redirect is not null)
        {
            Safe.Run(() => ListenAsync(receiver, begun, redirect), ShowError);
        }
    }

    private async Task ListenAsync(LoopbackReceiver receiver, CloudBeginResult attempt, string redirect)
    {
        string target;
        try
        {
            target = await receiver.WaitAsync(Strings.CloudBrowserDone, CancellationToken.None, attempt.State);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
            return;
        }

        if (!_closed && ReferenceEquals(_attempt, attempt))
        {
            Activate();
            await FinishAsync(redirect.TrimEnd('/') + target);
        }
    }

    private async Task FinishAsync(string answer)
    {
        if (_busy || _closed || _attempt is not { } attempt)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(answer))
        {
            Ui.Show(_error, Strings.CloudAnswerRequired);
            return;
        }

        _busy = true;
        SetReady(false);
        _configure.IsEnabled = false;
        _note.Text = Strings.CloudConnecting;
        Ui.Show(_error, null);
        try
        {
            var saved = await _monitor.RequestAsync(PipeProtocol.Methods.CloudFinish, new CloudFinishRequest { State = attempt.State, Answer = answer },
                IpcJsonContext.Default.CloudFinishRequest, IpcJsonContext.Default.CredentialSaveResult, TimeSpan.FromMinutes(3));
            if (!_closed)
            {
                Close(saved.Credential);
            }
        }
        catch (ServiceUnavailableException ex) when (!_closed)
        {
            _answer.Text = string.Empty;
            Ui.Show(_error, ex.Message + " " + Strings.CloudTryAgain);
            await BeginAsync();
        }
        finally
        {
            _busy = false;
            _configure.IsEnabled = true;
        }
    }

    private async Task ConfigureAsync()
    {
        if (_busy || !await _monitor.EnsureUnlockedAsync() || _closed)
        {
            return;
        }

        // Prevent an earlier browser response from completing while the credentials for a new app are being edited.
        _busy = true;
        _configure.IsEnabled = false;
        SetReady(false);
        Ui.Show(_error, null);
        try
        {
            var apps = await GetAppsAsync();
            if (!_closed)
            {
                await EditAppAsync(apps);
                await BeginAsync();
            }
        }
        finally
        {
            _busy = false;
            _configure.IsEnabled = true;
        }
    }

    private async Task EditAppAsync(CloudAppsResult apps)
    {
        string kind = _service.Kind;
        var own = apps.Own.Of(kind);
        var dialog = new DialogWindow(Strings.Format(MacStrings.CloudAppTitle, DestinationDialog.KindTitle(kind)), 600);
        var id = Ui.TextBox(own?.ClientId);
        var secret = Ui.TextBox(own?.ClientSecret);
        secret.PasswordChar = '•';
        var error = Ui.Error();
        dialog.Body.Children.AddRange([Ui.Note(Strings.CloudAppsNote),
            Ui.Note(apps.BuiltIn.Contains(kind) ? Strings.CloudAppsBuiltIn : Strings.CloudAppsNoBuiltIn),
            Ui.Row(Strings.CloudAppsClientId, id), Ui.Row(Strings.CloudAppsSecret, secret), error]);
        dialog.AddButton(Strings.ButtonCancel, () => dialog.Close(false));
        var save = dialog.AddButton(MacStrings.Save, () => { }, main: true);
        save.OnClick(async () =>
        {
            string clientId = (id.Text ?? string.Empty).Trim();
            string appSecret = (secret.Text ?? string.Empty).Trim();
            if (clientId.Length > 0 && _service.NeedsSecret && appSecret.Length == 0)
            {
                Ui.Show(error, MacStrings.CloudSecretRequired);
                return;
            }

            var app = clientId.Length == 0 ? null : new CloudApp { ClientId = clientId, ClientSecret = appSecret };
            var updated = kind switch
            {
                DestinationKinds.GDrive => new CloudAppsFile { Gdrive = app },
                DestinationKinds.YaDisk => new CloudAppsFile { Yadisk = app },
                _ => new CloudAppsFile { Dropbox = app },
            };
            save.IsEnabled = false;
            try
            {
                await _monitor.RequestAsync(PipeProtocol.Methods.CloudAppsSave, new CloudAppsSaveRequest { Apps = updated, Kind = kind },
                    IpcJsonContext.Default.CloudAppsSaveRequest, IpcJsonContext.Default.OkResult);
                dialog.Close(true);
            }
            finally
            {
                save.IsEnabled = true;
            }
        }, ex => Ui.Show(error, ex.Message));
        await dialog.ShowDialog<bool?>(this);
    }

    private async Task OpenPageAsync()
    {
        if (_attempt is { } attempt && (!Uri.TryCreate(attempt.Url, UriKind.Absolute, out var uri) || !await Launcher.LaunchUriAsync(uri)))
        {
            Ui.Show(_error, Strings.Format(Strings.CloudBrowserFailed, attempt.Url));
        }
    }

    private async Task CopyLinkAsync()
    {
        if (_attempt is { } attempt && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(attempt.Url);
            _note.Text = Strings.CloudLinkCopied;
        }
    }

    private async Task PasteAsync()
    {
        if (Clipboard is { } clipboard && await clipboard.TryGetTextAsync() is { } text)
        {
            _answer.Text = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        }
    }

    private void CloseReceiver()
    {
        var receiver = _receiver;
        _receiver = null;
        receiver?.Dispose();
    }

    private void SetReady(bool ready) => _signIn.IsVisible = _finish.IsVisible = ready;

    private void ShowError(Exception ex)
    {
        if (!_closed)
        {
            Ui.Show(_error, ex.Message);
        }
    }
}
