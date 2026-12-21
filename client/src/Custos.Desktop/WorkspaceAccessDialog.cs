using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Custos.Core.Ipc;
using Custos.Core.Monitor;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>Local Linux enrollment. Nothing is sent until the user has reviewed the entire replacement.</summary>
internal sealed class WorkspaceAccessDialog : FormDialog
{
    private readonly AgentSnapshot _initial;
    private readonly Func<WorkspaceAccessDialog, ServerConnectRequest, Task<bool>> _apply;
    private readonly TextItem _line;
    private readonly CheckItem _revoke = new(DesktopStrings.WorkspaceRevoke);
    private readonly TextItem _folders;
    private readonly CheckItem _helper = new(DesktopStrings.WorkspaceHelper);
    private readonly CheckItem _database = new(DesktopStrings.WorkspaceDatabase);
    private readonly CheckItem _cloud = new(DesktopStrings.WorkspaceCloud);
    private readonly CheckItem _applications = new(DesktopStrings.WorkspaceApplications);
    private readonly TextItem _roots;
    private readonly TextItem _templates = Tasks(DesktopStrings.WorkspaceAppTemplates);
    private readonly CheckItem _sftp = new(DesktopStrings.WorkspaceSftp);
    private readonly TextItem _sftpTasks = Tasks(DesktopStrings.WorkspaceSftpTasks);
    private readonly NoteItem _scope = new(DesktopStrings.WorkspaceScope);
    private readonly HeadingItem _extra = new(DesktopStrings.WorkspaceExtra);
    private readonly NoteItem _revocation = new(DesktopStrings.WorkspaceRestoreControl);
    private readonly NoteItem _replacement = new(DesktopStrings.WorkspaceReplace, Tone.Caution);

    internal WorkspaceAccessDialog(AgentSnapshot initial, Func<WorkspaceAccessDialog, ServerConnectRequest, Task<bool>> apply)
        : base(DesktopStrings.WorkspacePermissions, 720, sizable: true)
    {
        _initial = initial;
        _apply = apply;
        _line = new TextItem(Strings.ServerLineLabel.TrimEnd(':', ' '))
        {
            Secret = true, Help = DesktopStrings.WorkspacePaste, Placeholder = "https://…#…#…",
            ActionIcon = "content_paste", ActionTip = Strings.ServerPasteTip, Action = PasteAsync,
        };
        _folders = Folders(DesktopStrings.WorkspaceStorage, false);
        _roots = Folders(DesktopStrings.WorkspaceAppRoots, true);
        _revoke.IsVisible = WorkspaceAccess.HasGrant(initial.Server);
        _revoke.OnChange = _applications.OnChange = _sftp.OnChange = Refresh;
        Items.Add(new NoteItem(WorkspaceAccess.Summary(initial.Server)));
        Items.Add(_line);
        Items.Add(_replacement);
        if (!initial.Settings.AllowRemoteEdit)
        {
            Items.Add(new NoteItem(DesktopStrings.WorkspaceNeedEdit));
        }
        foreach (var item in new FormItem[] { _revoke, _revocation, _scope, _folders, _extra, _helper,
            _database, _cloud, _applications, _roots, _templates, _sftp, _sftpTasks })
        {
            Items.Add(item);
        }
        OkButton.Content = DesktopStrings.WorkspaceReview;
        Closed += (_, _) => _line.Text = string.Empty;
        Refresh();
    }

    private void Refresh()
    {
        bool editing = !_revoke.On && _initial.Settings.AllowRemoteEdit;
        _replacement.IsVisible = editing && _revoke.IsVisible;
        _revocation.IsVisible = _revoke.On;
        _scope.IsVisible = _folders.IsVisible = _extra.IsVisible = editing;
        _helper.IsVisible = _database.IsVisible = _cloud.IsVisible = _applications.IsVisible = _sftp.IsVisible = editing;
        _roots.IsVisible = _templates.IsVisible = editing && _applications.On;
        _sftpTasks.IsVisible = editing && _sftp.On;
        AllowOk = WorkspaceAccess.Supported(_initial.Server) && (editing || _revoke.IsVisible && _revoke.On);
        ShowError(null);
    }

    private async Task PasteAsync()
    {
        string? text = Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
        if (IsVisible && !Busy)
        {
            _line.Reveal = false;
            _line.Text = text?.Trim() ?? string.Empty;
            _line.Error = _line.Text.Length == 0 ? Strings.ServerPasteEmpty : null;
        }
    }

    private static TextItem Tasks(string title) => new(title)
    {
        Multiline = true, Lines = 2, Indent = 28, Placeholder = DesktopStrings.WorkspaceTasksHint,
    };

    private TextItem Folders(string title, bool sources) => new(title)
    {
        Multiline = true, Lines = 2, Indent = sources ? 28 : 0, Placeholder = DesktopStrings.WorkspacePathHint,
        ActionIcon = "folder_open", ActionTip = Strings.ButtonBrowse,
        Action = async () =>
        {
            var picked = await PickFoldersAsync(this, title, null, multiple: true);
            if (picked.Count == 0 || !IsVisible || Busy)
            {
                return;
            }
            var field = sources ? _roots : _folders;
            // Do not turn a single path containing a newline into two permissions.
            if (Lines(field).Length + picked.Count > 8 || picked.Any(p =>
                !(sources ? WorkspaceInputs.ValidApplicationRoot(p) : WorkspaceInputs.ValidPath(p))))
            {
                field.Error = DesktopStrings.WorkspaceInvalidSelection;
                return;
            }
            field.Text = string.Join(Environment.NewLine, Lines(field).Concat(picked));
        },
    };

    // Preserve literal spaces. Trimming a line could grant access to a different object.
    private static string[] Lines(TextItem item) => item.Text.Replace("\r\n", "\n", StringComparison.Ordinal)
        .Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static bool ReadPaths(TextItem field, List<string> result, List<string>? storage = null)
    {
        var lines = Lines(field);
        if (lines.Length is < 1 or > 8 || lines.Any(path =>
            !(storage is null ? WorkspaceInputs.ValidPath(path) : WorkspaceInputs.ValidApplicationRoot(path))))
        {
            field.Error = DesktopStrings.WorkspaceInvalidPath;
            return false;
        }
        foreach (string path in lines)
        {
            if (result.Exists(other => WorkspaceInputs.Overlap(path, other))
                || storage?.Exists(other => WorkspaceInputs.Overlap(path, other)) == true)
            {
                field.Error = DesktopStrings.WorkspaceOverlap;
                return false;
            }
            result.Add(path);
        }
        return true;
    }

    private static bool ReadTasks(TextItem field, List<string> result)
    {
        var lines = Lines(field);
        foreach (string line in lines)
        {
            if (lines.Length > 8 || WorkspaceInputs.ApplicationSelector(line) is not { } selector || result.Contains(selector))
            {
                field.Error = DesktopStrings.WorkspaceInvalidTask;
                return false;
            }
            result.Add(selector);
        }
        if (result.Count > 0)
        {
            return true;
        }
        field.Error = DesktopStrings.WorkspaceInvalidTask;
        return false;
    }

    // The failed field may be above the visible part of a long form.
    private bool ShowInvalidField()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var input = Scroll.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(box =>
                box.IsEffectivelyVisible && box.DataContext is TextItem { HasError: true });
            input?.Focus();
            input?.BringIntoView();
        });
        return false;
    }

    protected override async Task<bool> OkAsync()
    {
        foreach (var field in Items.OfType<TextItem>())
        {
            field.Error = null;
        }
        _line.Reveal = false;
        if (!WorkspaceInputs.ValidConnectionLine(_line.Text) || !RegistrationCode.TrySplitConnection(_line.Text, out string url, out string code)
            || !MonitorClient.IsValidServerUrl(url, out string normalized) || !normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || new Uri(normalized).UserInfo.Length != 0 || RegistrationCode.TryParse(code, out _)?.Fingerprint is not { } fingerprint)
        {
            _line.Error = DesktopStrings.WorkspaceLineBad;
            return ShowInvalidField();
        }
        var server = _initial.Server;
        if ((server.ServerUrl is not null && !MonitorClient.HaveSameServerUrl(server.ServerUrl, normalized))
            || (server.ServerFingerprint is { } pinned && fingerprint != MonitorCrypto.NormalizeFingerprint(pinned)))
        {
            _line.Error = DesktopStrings.WorkspaceOtherPanel;
            return ShowInvalidField();
        }

        // All lists are present, including when revoking. A plain reconnect omits them entirely.
        var request = new ServerConnectRequest
        {
            ServerUrl = normalized, Code = code, ExpectedWorkspaceChangeStamp = server.WorkspaceChangeStamp,
            WorkspaceRoots = [], WorkspaceApplications = [], ApplicationRoots = [], WorkspaceSftpTasks = [],
            WorkspaceHelper = !_revoke.On && _helper.On ? true : null,
            WorkspaceDatabase = !_revoke.On && _database.On, WorkspaceCloud = !_revoke.On && _cloud.On,
        };
        if (!_revoke.On && (!ReadPaths(_folders, request.WorkspaceRoots)
            || (_applications.On && (!ReadPaths(_roots, request.ApplicationRoots, request.WorkspaceRoots)
                || !ReadTasks(_templates, request.WorkspaceApplications)))
            || (_sftp.On && !ReadTasks(_sftpTasks, request.WorkspaceSftpTasks))))
        {
            return ShowInvalidField();
        }
        Scroll.IsEnabled = false;
        try
        {
            return await _apply(this, request);
        }
        catch (InvalidDataException)
        {
            ShowError(DesktopStrings.WorkspaceUnverified);
            return false;
        }
        finally
        {
            Scroll.IsEnabled = true;
        }
    }
}

internal sealed class WorkspaceReviewDialog : FormDialog
{
    private readonly CheckItem _consent = new(DesktopStrings.WorkspaceConfirmed);

    internal WorkspaceReviewDialog(ServerConnectRequest request, bool replace)
        : base(DesktopStrings.WorkspaceReview, 680, sizable: true)
    {
        bool revoke = request.WorkspaceRoots is { Count: 0 };
        string fingerprint = RegistrationCode.TryParse(request.Code, out _)!.Fingerprint!;
        var panel = new Uri(request.ServerUrl);
        Items.Add(new LabelItem(panel.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped), strong: true));
        Items.Add(new LabelItem(Strings.Format(DesktopStrings.WorkspaceKey,
            string.Join('-', Enumerable.Range(0, 4).Select(i => fingerprint.Substring(i * 4, 4))))));
        Items.Add(new NoteItem(DesktopStrings.WorkspaceConfirm));
        if (revoke)
        {
            Items.Add(new NoteItem(DesktopStrings.WorkspaceRevokeWarning, Tone.Caution));
            Items.Add(new NoteItem(DesktopStrings.WorkspaceRestoreControl));
        }
        else
        {
            if (replace)
            {
                Items.Add(new NoteItem(DesktopStrings.WorkspaceGrantWarning, Tone.Caution));
            }
            Group(DesktopStrings.WorkspacePermissions, WorkspaceAccess.Permissions(
                request.WorkspaceHelper == true, request.WorkspaceDatabase == true, request.WorkspaceCloud == true,
                request.WorkspaceApplications is { Count: > 0 }, request.WorkspaceSftpTasks is { Count: > 0 }));
            Group(DesktopStrings.WorkspaceStorage, request.WorkspaceRoots!);
            Group(DesktopStrings.WorkspaceAppRoots, request.ApplicationRoots!);
            Group(DesktopStrings.WorkspaceAppTemplates, request.WorkspaceApplications!);
            Group(DesktopStrings.WorkspaceSftpTasks, request.WorkspaceSftpTasks!);
        }
        Items.Add(_consent);
        AllowOk = false;
        _consent.OnChange = () => AllowOk = _consent.On;
        OkButton.Content = revoke ? DesktopStrings.WorkspaceReviewRevoke
            : replace ? DesktopStrings.WorkspaceReviewReplace : DesktopStrings.WorkspaceReviewGrant;
    }

    private void Group(string title, IEnumerable<string> values)
    {
        string lines = string.Join(Environment.NewLine, values);
        if (lines.Length != 0)
        {
            Items.Add(new LabelItem(title, strong: true));
            Items.Add(new LabelItem(lines));
        }
    }

    protected override Task<bool> OkAsync() => Task.FromResult(_consent.On);
}
