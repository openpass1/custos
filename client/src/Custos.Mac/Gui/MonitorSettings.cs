using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Custos.Core.Ipc;
using Custos.Core.Monitor;
using Custos.Gui;

namespace Custos.Mac.Gui;

internal sealed class MonitorSettings
{
    private const string Example = "http://custos.example.lan#K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#3F2A-91C0-77DE-0B14";
    private readonly Window _owner;
    private readonly ServiceMonitor _monitor;
    private readonly TextBlock _state = Ui.Note(string.Empty);
    private readonly TextBlock _details = Ui.Note(string.Empty);
    private readonly TextBlock _error = Ui.Error();
    private readonly TextBlock _adminOnly = Ui.Note(Strings.ServerAdminOnly);
    private readonly TextBox _line = Ui.TextBox(watermark: Example);
    private readonly Control _lineRow;
    private readonly Control _editorActions;
    private readonly Button _change;
    private readonly Button _reset;
    private bool _editing;
    private bool _busy;

    public MonitorSettings(Window owner, ServiceMonitor monitor, Control allowRemoteEdit)
    {
        _owner = owner;
        _monitor = monitor;
        ScrollViewer.SetHorizontalScrollBarVisibility(_line, ScrollBarVisibility.Hidden);
        var paste = Ui.IconButton("content_paste", Strings.ServerPasteTip, () => { });
        Avalonia.Automation.AutomationProperties.SetName(paste, Strings.ServerPasteTip);
        paste.OnClick(PasteAsync, ShowError);
        _line.InnerRightContent = paste;
        _lineRow = Ui.Row(Strings.ServerLineLabel, _line, Strings.ServerLineHelp, labelWidth: 160);

        var connect = Ui.Tonal("link", Strings.ServerConnectButton, () => { });
        connect.OnClick(() => ChangeAsync(ConnectAsync), ShowError);
        _change = Ui.Outlined(MacStrings.ChangeMonitor, () =>
        {
            _editing = true;
            Refresh();
            _line.Focus();
        });
        var cancel = Ui.Text(Strings.ButtonCancel, Clear);
        _reset = Ui.Outlined(Strings.ServerResetButton, () => { });
        _reset.OnClick(() => ChangeAsync(ResetAsync), ShowError);
        _editorActions = Ui.Actions(connect, cancel);
        View = Ui.Page(Ui.Title(Strings.SettingsServer), _state, _details, Ui.Actions(_change, _reset),
            _lineRow, _editorActions, allowRemoteEdit, _adminOnly, _error);
        monitor.StatusChanged += OnChanged;
        monitor.SnapshotChanged += OnChanged;
        owner.Closing += (_, args) => args.Cancel |= _busy;
        owner.Closed += (_, _) =>
        {
            monitor.StatusChanged -= OnChanged;
            monitor.SnapshotChanged -= OnChanged;
            _line.Clear();
        };
        Refresh();
    }

    public Control View { get; }

    private bool CanChange => !_busy && _monitor.IsConnected && _monitor.Status.Hello?.IsAdmin == true && _monitor.Snapshot is not null;

    private void OnChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        var server = _monitor.Snapshot?.Server;
        bool configured = server?.ServerUrl is not null;
        bool admin = _monitor.Status.Hello?.IsAdmin == true;
        _lineRow.IsVisible = _editorActions.IsVisible = admin && (!configured || _editing);
        _lineRow.IsEnabled = _editorActions.IsEnabled = _change.IsEnabled = _reset.IsEnabled = CanChange;
        _change.IsVisible = admin && configured && !_editing;
        _reset.IsVisible = admin && configured;
        _adminOnly.IsVisible = _monitor.IsConnected && !admin;
        if (server is null)
        {
            _state.Text = Strings.ProblemNoConnection;
            _details.Text = string.Empty;
            return;
        }

        string state = ServerLink.StateText(server.State);
        if (server.ServerName is { Length: > 0 } name && server.State is ServerLinkStates.Approved or ServerLinkStates.Pending)
        {
            state += " " + Strings.Format(Strings.ServerNamed, name);
        }

        _state.Text = state;
        var lines = new List<string>();
        if (DisplayUrl(server.ServerUrl) is { } address)
        {
            lines.Add(Strings.Format(Strings.ServerAddress, address));
        }

        lines.Add(Strings.Format(Strings.ServerFingerprints, server.ServerFingerprint ?? "—", server.AgentFingerprint ?? "—"));
        if (server.LastContact is { } contact)
        {
            lines.Add(Strings.Format(Strings.ServerLastContact, contact.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
        }

        if (server.Waiting > 0)
        {
            lines.Add(Strings.Format(Strings.ServerWaiting, server.Waiting));
        }

        _details.Text = string.Join(Environment.NewLine, lines);
    }

    private void Clear()
    {
        _editing = false;
        _line.Clear();
        Ui.Show(_error, null);
        Refresh();
    }

    private async Task PasteAsync()
    {
        if (_owner.Clipboard is { } clipboard && await clipboard.TryGetTextAsync() is { } text
            && text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() is { } line)
        {
            _line.Text = line;
            _line.CaretIndex = line.Length;
            _line.Focus();
            Ui.Show(_error, null);
        }
        else
        {
            Ui.Show(_error, Strings.ServerPasteEmpty);
        }
    }

    private async Task ChangeAsync(Func<Task> change)
    {
        if (!CanChange)
        {
            return;
        }

        _busy = true;
        Ui.Show(_error, null);
        Refresh();
        try
        {
            await change();
        }
        finally
        {
            _busy = false;
            Refresh();
        }
    }

    private async Task ConnectAsync()
    {
        string line = (_line.Text ?? string.Empty).Trim();
        if (line.Length == 0)
        {
            Ui.Show(_error, Strings.ServerLineRequired);
            return;
        }

        if (!RegistrationCode.TrySplitConnection(line, out string url, out string code)
            || !MonitorClient.IsValidServerUrl(url, out string normalized) || new Uri(normalized).UserInfo.Length != 0
            || RegistrationCode.TryParse(code, out _) is null)
        {
            Ui.Show(_error, Strings.Format(Strings.ServerLineBad, Example));
            return;
        }

        string? previous = _monitor.Snapshot?.Server.ServerUrl;
        if (previous is not null && !MonitorClient.HaveSameServerUrl(previous, normalized)
            && !await Dialogs.Ask(_owner, Strings.Format(MacStrings.ChangeMonitorConfirm, DisplayUrl(previous), DisplayUrl(normalized)), Strings.ServerConnectButton))
        {
            return;
        }

        if (await IsCurrentAsync(previous))
        {
            var result = await _monitor.RequestAsync(PipeProtocol.Methods.ServerConnect, new ServerConnectRequest { ServerUrl = normalized, Code = code },
                IpcJsonContext.Default.ServerConnectRequest, IpcJsonContext.Default.OkResult);
            if (result.Ok)
            {
                Clear();
                await Dialogs.Show(_owner, Strings.ServerConnectDone);
            }
            else
            {
                Ui.Show(_error, result.Message ?? Strings.ProblemNoAnswer);
            }
        }
    }

    private async Task ResetAsync()
    {
        var server = _monitor.Snapshot?.Server;
        if (server?.ServerUrl is { } previous
            && await Dialogs.Ask(_owner, Strings.Format(Strings.ServerResetConfirm, server.ServerHost ?? "—"), Strings.ServerResetButton.TrimEnd('…', '.'))
            && await IsCurrentAsync(previous))
        {
            var result = await _monitor.CommandAsync(PipeProtocol.Methods.ServerReset);
            if (result.Ok)
            {
                Clear();
            }
            else
            {
                Ui.Show(_error, result.Message ?? Strings.ProblemNoAnswer);
            }
        }
    }

    private async Task<bool> IsCurrentAsync(string? previous)
    {
        if (!await _monitor.EnsureUnlockedAsync())
        {
            return false;
        }

        if (MonitorClient.HaveSameServerUrl(previous, _monitor.Snapshot?.Server.ServerUrl))
        {
            return true;
        }

        Ui.Show(_error, MacStrings.MonitorChanged);
        return false;
    }

    private static string? DisplayUrl(string? value) => MonitorClient.IsValidServerUrl(value, out string normalized)
        ? new Uri(normalized).GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
        : null;

    private void ShowError(Exception error) => Ui.Show(_error, error.Message);
}
