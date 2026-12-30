using System.Globalization;
using Avalonia.Input.Platform;
using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Monitor;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>The service's monitoring status and local administrator operations.</summary>
internal sealed class MonitorSettingsSection
{
    // Example values, never the connection line received from the user.
    private const string Example = "http://custos.example.lan#K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#3F2A-91C0-77DE-0B14";

    private readonly FormDialog _owner;
    private readonly ServiceMonitor _monitor;
    private readonly Action<string?> _showError;
    private readonly NoteItem _state = new(string.Empty);
    private readonly NoteItem _details = new(string.Empty);
    private readonly NoteItem _administrators = new(Strings.ServerAdminOnly);
    private readonly NoteItem _permissions = new(string.Empty);
    private readonly ButtonItem _editPermissions;
    private readonly CheckItem? _allowRemoteEdit;
    private readonly TextItem _line;
    private readonly ButtonItem _connect;
    private readonly ButtonItem _reset;
    private readonly ButtonItem _changeServer;
    private readonly ButtonItem _cancelChange;
    private readonly RowItem _editorActions;
    private bool _busy;
    private bool _changingServer;

    public MonitorSettingsSection(FormDialog owner, ServiceMonitor monitor, Action<string?> showError, CheckItem? allowRemoteEdit = null)
    {
        _owner = owner;
        _monitor = monitor;
        _allowRemoteEdit = allowRemoteEdit;
        _showError = showError;
        _line = new TextItem(Strings.ServerLineLabel.TrimEnd(':', ' '))
        {
            Placeholder = Example,
            Help = CustosEdition.IsLinux ? DesktopStrings.WorkspaceConnectionHelp : Strings.ServerLineHelp,
            ActionIcon = "content_paste",
            ActionTip = Strings.ServerPasteTip,
            Action = PasteAsync,
        };
        var failed = (Exception error) => _showError(error.Message);
        _connect = new ButtonItem("link", Strings.ServerConnectButton, () => ChangeAsync(ConnectAsync)) { Failed = failed };
        _reset = new ButtonItem("link_off", Strings.ServerResetButton, () => ChangeAsync(ResetAsync), ButtonLook.Outlined) { Failed = failed };
        _changeServer = ButtonItem.Of("link", DesktopStrings.MonitorChangeServer, StartChangingServer, ButtonLook.Outlined);
        _cancelChange = ButtonItem.Of(null, Strings.ButtonCancel, EndChangingServer, ButtonLook.Text);
        _editorActions = new RowItem(_connect, _cancelChange);
        _editPermissions = new ButtonItem("shield", DesktopStrings.WorkspacePermissions,
            () => ChangeAsync(EditPermissionsAsync), ButtonLook.Outlined) { Failed = failed };

        owner.Items.Add(new HeadingItem(Strings.SettingsServer));
        owner.Items.Add(_state);
        owner.Items.Add(_details);
        owner.Items.Add(_changeServer);
        owner.Items.Add(_line);
        owner.Items.Add(_editorActions);
        owner.Items.Add(_reset);
        owner.Items.Add(_administrators);
        if (CustosEdition.IsLinux)
        {
            owner.Items.Add(_permissions);
            owner.Items.Add(_editPermissions);
        }
        _monitor.StatusChanged += OnChanged;
        _monitor.SnapshotChanged += OnChanged;
        owner.Closing += (_, args) => args.Cancel |= _busy;
        owner.Closed += (_, _) =>
        {
            _monitor.StatusChanged -= OnChanged;
            _monitor.SnapshotChanged -= OnChanged;
            ClearLine();
        };
        Refresh();
    }

    private bool CanChange => !_busy && _monitor.IsConnected && _monitor.Snapshot is not null
        && _monitor.Status.Hello?.IsAdmin == true;

    private void OnChanged(object? sender, EventArgs args) => Refresh();

    private void Refresh()
    {
        var server = _monitor.IsConnected ? _monitor.Snapshot?.Server : null;
        bool configured = server?.ServerUrl is { Length: > 0 };
        bool showEditor = !configured || _changingServer;
        bool canChange = CanChange;
        _line.IsVisible = _editorActions.IsVisible = showEditor;
        _line.ReadOnly = !canChange;
        _line.IsActionEnabled = _connect.IsEnabled = canChange;
        _changeServer.IsVisible = configured && !_changingServer;
        _changeServer.IsEnabled = canChange;
        _reset.IsVisible = configured && showEditor;
        _reset.IsEnabled = canChange;
        _cancelChange.IsVisible = configured && _changingServer;
        _cancelChange.IsEnabled = !_busy;

        _administrators.IsVisible = _monitor.IsConnected && _monitor.Status.Hello?.IsAdmin == false;
        if (CustosEdition.IsLinux && !_changingServer && server is not null
            && _monitor.Status.Hello?.IsAdmin == true && _monitor.Snapshot is { } view)
        {
            bool supported = WorkspaceAccess.Supported(server);
            bool available = view.Settings.AllowRemoteEdit || WorkspaceAccess.HasGrant(server);
            _editPermissions.IsVisible = true;
            _editPermissions.IsEnabled = canChange && supported && available;
            _permissions.Show(!supported ? DesktopStrings.WorkspaceUnsupported
                : available ? WorkspaceAccess.Summary(server) : DesktopStrings.WorkspaceNeedEdit);
        }
        else
        {
            _editPermissions.IsVisible = false;
            _permissions.Show(null);
        }
        if (server is null)
        {
            _state.Show(Strings.ProblemNoConnection, Tone.Caution);
            _details.Show(null);
            return;
        }

        string status = ServerLink.StateText(server.State);
        if (server.ServerName is { Length: > 0 } name && server.State is ServerLinkStates.Approved or ServerLinkStates.Pending)
        {
            status += " " + Strings.Format(Strings.ServerNamed, name);
        }

        bool normal = server.State is ServerLinkStates.Approved or ServerLinkStates.Off or ServerLinkStates.Pending or ServerLinkStates.Connecting;
        if (!CustosEdition.IsLinux && server.Detail is { } detail)
        {
            status = status.TrimEnd('.') + ": " + detail;
        }

        _state.Show(status, normal ? Tone.Plain : Tone.Caution);
        var lines = new List<string>();
        if (DisplayUrl(server.ServerUrl) is { } url)
        {
            lines.Add(Strings.Format(Strings.ServerAddress, url));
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

        _details.Show(string.Join(Environment.NewLine, lines));
    }

    private void StartChangingServer()
    {
        if (CanChange)
        {
            _changingServer = true;
            Refresh();
        }
    }

    private void EndChangingServer()
    {
        _changingServer = false;
        ClearLine();
        Refresh();
    }

    private async Task PasteAsync()
    {
        if (!CanChange)
        {
            return;
        }

        string? text = _owner.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
        if (!CanChange || !_owner.IsVisible || !_line.IsVisible)
        {
            return;
        }

        string? line = text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(line))
        {
            _line.Error = Strings.ServerPasteEmpty;
            return;
        }

        _line.Text = line;
    }

    private async Task ChangeAsync(Func<Task> change)
    {
        if (!CanChange)
        {
            return;
        }

        _busy = true;
        _showError(null);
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
        string line = _line.Text.Trim();
        if (line.Length == 0)
        {
            _line.Error = Strings.ServerLineRequired;
            return;
        }

        if (!RegistrationCode.TrySplitConnection(line, out string url, out string code)
            || !MonitorClient.IsValidServerUrl(url, out string normalized) || RegistrationCode.TryParse(code, out _) is null
            || new Uri(normalized).UserInfo.Length != 0)
        {
            _line.Error = Strings.Format(Strings.ServerLineBad, Example);
            return;
        }

        var hello = _monitor.Status.Hello;
        var server = _monitor.Snapshot?.Server;
        string? current = server?.ServerUrl;
        if (current is not null && !MonitorClient.HaveSameServerUrl(current, normalized)
            && !await Dialogs.Ask(_owner, Strings.Format(DesktopStrings.MonitorSwitchConfirm, DisplayUrl(current) ?? "—", DisplayUrl(normalized)),
                Strings.ServerConnectButton, Strings.ButtonCancel))
        {
            return;
        }

        if (!await IsCurrentAsync(hello, server))
        {
            return;
        }

        var request = new ServerConnectRequest { ServerUrl = normalized, Code = code, ExpectedBindingStamp = server?.BindingStamp };
        var result = await _monitor.RequestAsync(PipeProtocol.Methods.ServerConnect, request,
            IpcJsonContext.Default.ServerConnectRequest, IpcJsonContext.Default.OkResult, retryAfterUnlock: false);
        if (result.Ok)
        {
            EndChangingServer();
            await Dialogs.Show(_owner, Strings.ServerConnectDone);
        }
        else
        {
            _showError(result.Message ?? Strings.ProblemNoAnswer);
        }
    }

    private async Task ResetAsync()
    {
        var hello = _monitor.Status.Hello;
        var server = _monitor.Snapshot?.Server;
        if (server?.ServerUrl is null
            || !await Dialogs.Ask(_owner, Strings.Format(Strings.ServerResetConfirm, server.ServerHost ?? "—"), Strings.Yes, Strings.No)
            || !await IsCurrentAsync(hello, server))
        {
            return;
        }

        var request = new ServerResetRequest { ExpectedBindingStamp = server.BindingStamp };
        var result = await _monitor.RequestAsync(PipeProtocol.Methods.ServerReset, request,
            IpcJsonContext.Default.ServerResetRequest, IpcJsonContext.Default.OkResult, retryAfterUnlock: false);
        if (result.Ok)
        {
            EndChangingServer();
        }
        else
        {
            _showError(result.Message ?? Strings.ProblemNoAnswer);
        }
    }

    private async Task EditPermissionsAsync()
    {
        if (!CustosEdition.IsLinux || _monitor.Status.Hello is not { IsAdmin: true } hello
            || _monitor.Snapshot is not { } initial || !WorkspaceAccess.Supported(initial.Server))
        {
            return;
        }
        if (_allowRemoteEdit is not null && _allowRemoteEdit.On != initial.Settings.AllowRemoteEdit)
        {
            _showError(DesktopStrings.WorkspaceUnsaved);
            return;
        }
        bool SameSession() => _monitor.IsConnected && ReferenceEquals(hello, _monitor.Status.Hello);
        bool Current() => SameSession() && WorkspaceAccess.Current(initial, _monitor.Snapshot);
        if (!await _monitor.EnsureUnlockedAsync())
        {
            return;
        }
        if (!Current())
        {
            _showError(DesktopStrings.WorkspaceStale);
            return;
        }

        string outcome = DesktopStrings.WorkspaceUnverified;
        var editor = new WorkspaceAccessDialog(initial, ApplyAsync);
        if (await editor.ShowAsync(_owner, _monitor))
        {
            EndChangingServer();
            await Dialogs.Show(_owner, outcome);
        }

        Task<AgentSnapshot> ReadAsync() => _monitor.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance,
            IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.AgentSnapshot);

        async Task<bool> ApplyAsync(WorkspaceAccessDialog owner, ServerConnectRequest request)
        {
            if (!Current())
            {
                throw new ServiceUnavailableException(DesktopStrings.WorkspaceStale);
            }
            var review = new WorkspaceReviewDialog(request, WorkspaceAccess.HasGrant(initial.Server));
            if (!await review.ShowAsync(owner) || !await _monitor.EnsureUnlockedAsync())
            {
                return false;
            }
            if (!Current() || !WorkspaceAccess.Current(initial, await ReadAsync()) || !Current())
            {
                throw new ServiceUnavailableException(DesktopStrings.WorkspaceStale);
            }
            // A retry after a password prompt could target a different (even older) running service.
            var result = await _monitor.RequestAsync(PipeProtocol.Methods.ServerConnect, request,
                IpcJsonContext.Default.ServerConnectRequest, IpcJsonContext.Default.OkResult, retryAfterUnlock: false);
            if (!result.Ok)
            {
                throw new ServiceUnavailableException(result.Message ?? Strings.ProblemNoAnswer);
            }
            try
            {
                var server = (await ReadAsync()).Server;
                if (SameSession() && WorkspaceAccess.Applied(request, server))
                {
                    outcome = server.WorkspaceMode == "off" ? DesktopStrings.WorkspaceRevoked : DesktopStrings.WorkspaceSaved;
                }
            }
            catch (Exception ex) when (ex is ServiceUnavailableException or InvalidDataException)
            {
                // The service already accepted the change. Do not silently repeat it.
            }
            return true;
        }
    }

    private async Task<bool> IsCurrentAsync(HelloResult? hello, ServerLinkInfo? previous)
    {
        if (!await _monitor.EnsureUnlockedAsync())
        {
            return false;
        }

        // A service restarted during confirmation may not understand a conditional write.
        if (hello is { IsAdmin: true } && _monitor.IsConnected && ReferenceEquals(hello, _monitor.Status.Hello)
            && previous is not null && _monitor.Snapshot?.Server is { } current
            && MonitorClient.HaveSameServerUrl(current.ServerUrl, previous.ServerUrl)
            && current.WorkspaceChangeStamp == previous.WorkspaceChangeStamp)
        {
            return true;
        }

        _showError(DesktopStrings.MonitorConnectionChanged);
        return false;
    }

    private void ClearLine()
    {
        _line.Text = string.Empty;
        _line.Error = null;
    }

    private static string? DisplayUrl(string? value) => MonitorClient.IsValidServerUrl(value, out string normalized)
        ? new Uri(normalized).GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
        : null;
}
