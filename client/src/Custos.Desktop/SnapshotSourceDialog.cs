using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Gui;

#if CUSTOS_MAC
using Custos.Desktop;
namespace Custos.Mac.Gui;
#else
namespace Custos.Desktop;
#endif

/// <summary>Desktop asks the local executor for public metadata. No SSH keys, scripts from the
/// remote machine or destination credentials are exchanged by the connection editor.</summary>
internal static class SnapshotWorkspace
{
    internal static async Task<HelperResult> SendAsync(ServiceMonitor monitor, HelperRequest request)
    {
        var result = await monitor.RequestAsync(PipeProtocol.Methods.HelperWorkspace, request,
            IpcJsonContext.Default.HelperRequest, IpcJsonContext.Default.HelperResult, TimeSpan.FromMinutes(2));
        if (!result.Ok)
        {
            throw new ServiceUnavailableException(string.IsNullOrWhiteSpace(result.Error) ? Messages.SnapshotRequired : result.Error);
        }
        return result;
    }

    internal static async Task<TaskDefinition?> SaveAsync(EditorContext context, TaskDefinition task, int? revision)
    {
        if (task.Sources is not [{ SnapshotGrantId: { } grant }] || context.Monitor.Status.Hello?.IsAdmin != true)
        {
            throw new ServiceUnavailableException(Messages.SnapshotRequired);
        }
        var plan = await SendAsync(context.Monitor, new HelperRequest
        {
            Action = "plan", ConnectionId = grant, Task = task, BaseRevision = revision,
        });
        if (!await SnapshotDecisionDialog.Plan(context, plan).ShowAsync(context.Owner, context.Monitor))
        {
            return null;
        }
        // Only the executor's single-use reference can commit the exact plan displayed above.
        var confirmed = await SendAsync(context.Monitor, new HelperRequest { Action = "save", Confirmation = plan.Confirmation });
        return confirmed.Task ?? throw new ServiceUnavailableException(Messages.SnapshotRequired);
    }

    internal static async Task RetryAsync(Window window, ServiceMonitor monitor, TaskDefinition task, Action<string> snack)
    {
        var result = await SendAsync(monitor, new HelperRequest { Action = "review", TaskId = task.Id });
        if (!await SnapshotDecisionDialog.Review(task, result).ShowAsync(window, monitor))
        {
            return;
        }
        await SendAsync(monitor, new HelperRequest
        {
            Action = "approve", TaskId = task.Id, Confirmation = result.Confirmation,
        });
        // Never run the current selection: it may have changed during the review.
        var run = await monitor.RequestAsync(PipeProtocol.Methods.TaskRun, new TaskRequest { TaskId = task.Id },
            IpcJsonContext.Default.TaskRequest, IpcJsonContext.Default.OkResult);
        snack(run.Ok ? DesktopStrings.SnapshotQueued : run.Message ?? DesktopStrings.SnapshotRetryFailed);
    }

    internal static async Task<bool> CheckSourceAsync(Window owner, ServiceMonitor monitor, string taskId)
    {
        if (monitor.Snapshot?.Tasks.FirstOrDefault(t => Describe.SameId(t.Id, taskId))?.Sources
            is not [{ SnapshotGrantId: { } grant }])
        {
            return false;
        }
        var result = await SendAsync(monitor, new HelperRequest { Action = "check", ConnectionId = grant });
        if (result.Connection is not { Confirmed: true } connection || connection.Id != grant)
        {
            throw new ServiceUnavailableException(Messages.SnapshotRequired);
        }
        var details = Details(connection);
        await Dialogs.Show(owner, string.Join(Environment.NewLine, DesktopStrings.SnapshotCheckOnly, details.Title, details.Detail));
        return true;
    }

    internal static Task<TasksExportRequest?> ExportAsync(Window window, AgentSnapshot snapshot) =>
        SelectExportAsync(snapshot,
            text => Dialogs.Ask(window, text, DesktopStrings.SnapshotExportOthers, title: Strings.ExportTitle),
            text => Dialogs.Show(window, text, Strings.ExportTitle));

    internal static async Task<TasksExportRequest?> SelectExportAsync(AgentSnapshot snapshot,
        Func<string, Task<bool>> confirm, Func<string, Task> notify)
    {
        if (snapshot.Tasks.Count == 0)
        {
            await notify(Messages.ExportNoTasks);
            return null;
        }

        var portable = new List<string>();
        int helpers = 0, databases = 0, applications = 0;
        foreach (var task in snapshot.Tasks)
        {
            if (ConfigStore.IsSnapshotTask(task))
            {
                helpers++;
            }
            else if (ConfigStore.IsWorkspaceDatabaseTask(task))
            {
                databases++;
            }
            else if (task.Application is not null)
            {
                applications++;
            }
            else
            {
                portable.Add(task.Id);
            }
        }

        // An empty list means all tasks at execution time, including those added while the dialog was open.
        if (portable.Count == snapshot.Tasks.Count)
        {
            return new TasksExportRequest { TaskIds = portable, AllAccounts = true };
        }

        var lines = new List<string> { DesktopStrings.SnapshotExportNote };
        if (helpers > 0)
        {
            lines.Add(Strings.Format(DesktopStrings.SnapshotExportHelper, helpers));
        }
        if (databases > 0)
        {
            lines.Add(Strings.Format(DesktopStrings.SnapshotExportDatabase, databases));
        }
        if (applications > 0)
        {
            lines.Add(Strings.Format(DesktopStrings.SnapshotExportApplication, applications));
        }
        lines.Add(string.Empty);
        if (portable.Count == 0)
        {
            lines.Add(DesktopStrings.SnapshotExportNone);
            await notify(string.Join(Environment.NewLine, lines));
            return null;
        }

        lines.Add(Strings.Format(DesktopStrings.SnapshotExportConfirm, portable.Count));
        return await confirm(string.Join(Environment.NewLine, lines))
            ? new TasksExportRequest { TaskIds = portable, AllAccounts = false } : null;
    }

    // Display filenames literally, including any direction or newline control characters.
    internal static string Literal(string value)
    {
        var text = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                text.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
            else
            {
                text.Append(c);
            }
        }
        return text.ToString();
    }

    internal static string Selection(string root, SnapshotScope? scope) =>
        scope is null ? Literal(root) : SnapshotScopeForm.Summary(scope);

    internal static string Address(HelperConnection connection) =>
        string.Create(CultureInfo.InvariantCulture, $"{Literal(connection.Host)} · SSH {connection.Port} · {Selection(connection.Root, connection.Scope)}");

    internal static InfoItem Details(HelperConnection connection) =>
        new("dns", Address(connection), string.Join(Environment.NewLine, connection.User, connection.HostKeySha256,
            Strings.Format(DesktopStrings.SnapshotVolume, Literal(connection.Mount), connection.FileSystem, Describe.Time(connection.CheckedUtc))));
}

/// <summary>One read permission. The old Bash source uses its own dialog and never receives these requests.</summary>
internal sealed class SnapshotSourceDialog : FormDialog
{
    private enum Step { Sources, Prepare, Probe, Confirm, Check, Attach }

    private readonly Func<HelperRequest, Task<HelperResult>> _send;
    private readonly List<HelperConnection> _connections;
    private readonly ChoiceItem _choice = new(DesktopStrings.SnapshotPermission, [], width: 400);
    private readonly TextItem _host = new(Strings.RemoteHost.TrimEnd(':'), width: 240);
    private readonly NumberItem _port = new(Strings.RemotePort.TrimEnd(':'), 22, 1, 65535, 90);
    private readonly SnapshotScopeForm _selection = new();
    private readonly TextItem _key = new(DesktopStrings.SnapshotPublisher);
    private readonly TextItem _version = new(DesktopStrings.SnapshotVersion, new HelperRequest().Release, 160);
    private readonly NumberItem _reserve = new(DesktopStrings.SnapshotReserve, 1024, 16, 1048576, 160);
    private readonly NumberItem _timeout = new(DesktopStrings.SnapshotTimeout, 1800, 10, 3600, 160);
    private readonly CheckItem _offline = new(DesktopStrings.SnapshotOffline);
    private readonly CheckItem _trust = new(DesktopStrings.SnapshotTrust);
    private readonly Button _back;
    private readonly string? _sourceId;
    private readonly string? _migration;
    private readonly CheckItem _migrationConsent = new(DesktopStrings.SnapshotMigrationConsent);
    private string? _reviewedGrant;
    private readonly bool _manage;
    private HelperRequest? _request;
    private HelperConnection? _connection;
    private string? _fingerprint;
    private Step _step;

    internal SnapshotSourceDialog(List<HelperConnection> connections, TaskSource? source, Func<HelperRequest, Task<HelperResult>> send,
        bool manage = false)
        : base(DesktopStrings.SnapshotTitle, 680, sizable: true)
    {
        _send = send;
        _connections = connections;
        _manage = manage;
        if (source is { SnapshotGrantId: null })
        {
            _migration = _selection.Prefill(source) + Environment.NewLine + DesktopStrings.SnapshotMigration;
            if (!string.IsNullOrWhiteSpace(source.OfficeIp))
            {
                _migration += Environment.NewLine + DesktopStrings.SnapshotMigrationIp;
                _migrationConsent = new CheckItem(DesktopStrings.SnapshotMigrationIpConsent);
            }
            _host.Load(source.Host);
            _port.Value = source.Port ?? 22;
        }
        else
        {
            _sourceId = source?.Id;
        }

        _back = AddButton(DesktopStrings.SnapshotBack, () =>
        {
            if (!Busy)
            {
                Choose();
            }
            return Task.CompletedTask;
        });
        _choice.OnChange = Choose;
        Refresh(manage ? connections.FirstOrDefault()?.Id : source?.SnapshotGrantId);
    }

    internal HelperConnection? Selected { get; private set; }

    internal TaskSource? Source { get; private set; }

    internal static async Task<SnapshotSourceDialog?> OpenAsync(Window owner, ServiceMonitor monitor, TaskSource? source = null,
        bool manage = false)
    {
        if (monitor.Status.Hello?.IsAdmin != true)
        {
            await Dialogs.Show(owner, Strings.ToolAdminsOnly);
            return null;
        }

        HelperResult list;
        try
        {
            list = await SnapshotWorkspace.SendAsync(monitor, new HelperRequest { Action = "list" });
        }
        catch (ServiceUnavailableException ex)
        {
            await Dialogs.Show(owner, DesktopStrings.SnapshotUnavailable + Environment.NewLine + ex.Message);
            return null;
        }
        var dialog = new SnapshotSourceDialog(list.Connections, source, request => SnapshotWorkspace.SendAsync(monitor, request), manage);
        return await dialog.ShowAsync(owner, monitor) ? dialog : null;
    }

    private void Refresh(string? id)
    {
        _choice.Options = [DesktopStrings.SnapshotNew, .. _connections.Select(c => SnapshotWorkspace.Address(c) + " · " + c.User)];
        _choice.Load(1 + _connections.FindIndex(c => c.Id == id));
        Choose();
    }

    private void Choose()
    {
        _request = null;
        _connection = _choice.Selected > 0 ? _connections[_choice.Selected - 1] : null;
        _fingerprint = null;
        _trust.Load(false);
        var selected = _connection;
        Start(selected is null ? Step.Sources : selected.Confirmed ? Step.Check : Step.Probe,
            selected is null ? DesktopStrings.SnapshotToPackage : Strings.ButtonTestAccess, back: false);
        if (_migration is not null)
        {
            Items.Add(new NoteItem(_migration, Tone.Warning));
        }
        if (_connections.Count > 0)
        {
            Items.Add(_choice);
        }

        if (selected is not null)
        {
            Items.Add(new InfoItem("dns", SnapshotWorkspace.Address(selected), selected.User));
            SnapshotScopeForm.Show(Items, selected.Scope);
            if (selected.ManagedByPanel)
            {
                Items.Add(new NoteItem(DesktopStrings.SnapshotPanelLimit, Tone.Caution));
            }
            Items.Add(new NoteItem(selected.Confirmed ? Strings.Format(Strings.RemoteHostKeyPinned, selected.HostKeySha256)
                : DesktopStrings.SnapshotPending));
            if (selected.Confirmed)
            {
                AddWordPressCheck(selected);
            }
            Items.Add(new ButtonItem(null, DesktopStrings.SnapshotRevoke, () => RevokeAsync(selected), ButtonLook.Outlined)
                { Failed = ex => ShowError(ex.Message) });
            return;
        }

        Items.Add(new RowItem(_host, _port));
        _selection.AddTo(Items);
    }

    private void AddWordPressCheck(HelperConnection connection)
    {
        var summary = new NoteItem("") { IsVisible = false };
        Items.Add(new ButtonItem(null, DesktopStrings.SnapshotInspectWordPress, async () =>
        {
            if (Busy)
            {
                return;
            }
            Busy = true;
            Scroll.IsEnabled = false;
            ShowError(null);
            summary.IsVisible = false;
            try
            {
                var reply = await _send(new HelperRequest { Action = "inspect", ConnectionId = connection.Id });
                summary.Text = InspectionSummary(connection, reply);
                summary.IsVisible = true;
            }
            finally
            {
                Busy = false;
                Scroll.IsEnabled = true;
            }
        }, ButtonLook.Outlined) { Failed = ex => ShowError(ex.Message) });
        Items.Add(summary);
    }

    internal static string InspectionSummary(HelperConnection connection, HelperResult reply)
    {
        var scope = connection.Scope;
        string[] roots = scope?.Roots ?? [connection.Root];
        if (!reply.Ok || reply.Connection is not { Confirmed: true } current || current.Id != connection.Id
            || current.HostKeySha256 != connection.HostKeySha256 || current.Root != connection.Root
            || !SameScope(scope, current.Scope) || reply.Applications is not { } rows || rows.Length != roots.Length)
        {
            throw new ServiceUnavailableException(DesktopStrings.SnapshotScopeMismatch);
        }
        List<string> lines = [DesktopStrings.SnapshotWpHint];
        if (scope?.Engine == "sqlite")
        {
            lines.Add(DesktopStrings.SnapshotWpSqlite);
        }
        for (int i = 0; i < roots.Length; i++)
        {
            var row = rows[i];
            string result = row.State switch
            {
                "missing" => DesktopStrings.SnapshotWpMissing,
                "excluded" => DesktopStrings.SnapshotWpExcluded,
                "outside" => DesktopStrings.SnapshotWpOutside,
                "database" => DesktopStrings.SnapshotWpDatabase,
                "unapproved" => DesktopStrings.SnapshotWpUnapproved,
                "matched" when scope is { Engine: "mysql" or "mariadb" } && row.DatabaseIndex >= 0
                    && row.DatabaseIndex < scope.Databases.Length => Strings.Format(DesktopStrings.SnapshotWpMatched,
                        scope.Engine == "mysql" ? "MySQL" : "MariaDB", SnapshotWorkspace.Literal(scope.Databases[row.DatabaseIndex]))
                        + (row.DefaultUploads ? " " + DesktopStrings.SnapshotWpDefault : ""),
                _ => DesktopStrings.SnapshotWpUnsafe,
            };
            lines.Add(SnapshotWorkspace.Literal(roots[i]) + " — " + result);
        }
        return string.Join(Environment.NewLine, lines);
    }

    private void Package()
    {
        if (!_port.IsValid || string.IsNullOrWhiteSpace(_host.Text))
        {
            ShowError(!_port.IsValid ? _port.Range() : Messages.ConfigSshHostRequired);
            return;
        }
        if (_selection.Read(out string root, out var scope) is { } problem)
        {
            ShowError(problem);
            return;
        }
        _request = new HelperRequest
        {
            Action = "prepare", Host = _host.Text.Trim(), Port = _port.Value, Root = root, Scope = scope,
        };
        Start(Step.Prepare, DesktopStrings.SnapshotPrepare);
        Items.Add(new InfoItem("dns", _request.Host + " · SSH " + _port.Text, SnapshotWorkspace.Selection(root, scope)));
        SnapshotScopeForm.Show(Items, scope);
        MigrationReview(scope);
        Items.Add(new HeadingItem(DesktopStrings.SnapshotPackage));
        Items.Add(new NoteItem(DesktopStrings.SnapshotIssuerHint));
        Items.Add(_key);
        Items.Add(_version);
        Items.Add(_reserve);
        Items.Add(_timeout);
        Items.Add(_offline);
    }

    // Review the actual lists before issuing a new permission, or before attaching a reused one.
    private void MigrationReview(SnapshotScope? scope)
    {
        if (_migration is null)
        {
            return;
        }
        string note = _migration;
        if (scope is not { Databases.Length: > 0 })
        {
            note += Environment.NewLine + DesktopStrings.SnapshotMigrationNoDb;
        }
        else if (DbEngines.IsSqlDump(scope.Engine))
        {
            note += Environment.NewLine + DesktopStrings.SnapshotMigrationAccounts;
        }
        _migrationConsent.Load(false);
        Items.Add(new NoteItem(note, Tone.Warning));
        Items.Add(_migrationConsent);
    }

    private void Start(Step step, string button, bool back = true)
    {
        Items.Clear();
        Scroll.Offset = default;
        ShowError(null);
        _step = step;
        OkButton.Content = button;
        _back.Content = step == Step.Prepare ? DesktopStrings.SnapshotEditSelection : DesktopStrings.SnapshotBack;
        _back.IsVisible = back;
    }

    private async Task RevokeAsync(HelperConnection connection)
    {
        if (Busy || !await Dialogs.Ask(this, Strings.Format(DesktopStrings.SnapshotRevokeAsk,
            SnapshotWorkspace.Address(connection), connection.User), DesktopStrings.SnapshotRevoke))
        {
            return;
        }
        Busy = true;
        Scroll.IsEnabled = false;
        try
        {
            await _send(new HelperRequest { Action = "revoke", ConnectionId = connection.Id });
            _connections.Remove(connection);
            Refresh(null);
            Items.Insert(0, new NoteItem(Strings.Format(DesktopStrings.SnapshotRevoked, connection.User), Tone.Caution));
        }
        finally
        {
            Busy = false;
            Scroll.IsEnabled = true;
        }
    }

    protected override async Task<bool> OkAsync()
    {
        Scroll.IsEnabled = false;
        try
        {
            if (_step == Step.Sources)
            {
                Package();
                return false;
            }
            if (_step == Step.Prepare)
            {
                await PrepareAsync();
                return false;
            }

            var connection = _connection ?? throw new ServiceUnavailableException(Messages.SnapshotRequired);
            if (_step == Step.Probe)
            {
                var probe = await _send(new HelperRequest { Action = "probe", ConnectionId = connection.Id });
                if (string.IsNullOrWhiteSpace(probe.HostKeySha256))
                {
                    throw new ServiceUnavailableException(Messages.SnapshotRequired);
                }
                _fingerprint = probe.HostKeySha256;
                Start(Step.Confirm, DesktopStrings.SnapshotPin);
                Items.Add(new NoteItem(DesktopStrings.SnapshotCompare, Tone.Warning));
                Items.Add(new InfoItem("key", SnapshotWorkspace.Address(connection), _fingerprint));
                Items.Add(_trust);
                return false;
            }
            if (_step is Step.Confirm or Step.Check)
            {
                bool confirm = _step == Step.Confirm;
                if (confirm && (!_trust.On || _fingerprint is null))
                {
                    ShowError(DesktopStrings.SnapshotConsent);
                    return false;
                }
                string pin = confirm ? _fingerprint! : connection.HostKeySha256;
                if (confirm)
                {
                    // Confirm consumes the challenge, even when the subsequent access check fails.
                    // A retry must fetch and verify a fresh fingerprint, never replay the old one.
                    Choose();
                }
                var result = await _send(new HelperRequest
                {
                    Action = confirm ? "confirm" : "check", ConnectionId = connection.Id, HostKeySha256 = confirm ? pin : "",
                });
                if (result.Connection is not { Confirmed: true, CheckedUtc: not null } authorized
                    || authorized.Id != connection.Id || authorized.HostKeySha256 != pin
                    || authorized.Host != connection.Host || authorized.Root != connection.Root || authorized.Port != connection.Port
                    || authorized.User != connection.User || authorized.CredentialId != connection.CredentialId
                    || !SameScope(connection.Scope, authorized.Scope))
                {
                    throw new ServiceUnavailableException(DesktopStrings.SnapshotScopeMismatch);
                }
                _connection = _connections[_choice.Selected - 1] = authorized;
                Start(Step.Attach, _manage ? Strings.ButtonClose : DesktopStrings.SnapshotAttach);
                Items.Add(new NoteItem(DesktopStrings.SnapshotChecked, Tone.Ok));
                Items.Add(SnapshotWorkspace.Details(authorized));
                SnapshotScopeForm.Show(Items, authorized.Scope);
                AddWordPressCheck(authorized);
                Items.Add(new NoteItem(DesktopStrings.SnapshotRules));
                if (_migration is null || authorized.ManagedByPanel)
                {
                    Items.Add(new NoteItem(authorized.ManagedByPanel ? DesktopStrings.SnapshotPanelLimit
                        : _manage ? DesktopStrings.SnapshotManaged : DesktopStrings.SnapshotNext));
                }
                if (_reviewedGrant != authorized.Id)
                {
                    MigrationReview(authorized.Scope);
                }
                return false;
            }

            if (_migration is not null && _reviewedGrant != connection.Id && !_migrationConsent.On)
            {
                ShowError(DesktopStrings.SnapshotConsent);
                return false;
            }
            if (!_manage)
            {
                Source = connection.ToSource();
                Source.Id = _sourceId ?? Source.Id;
            }
            Selected = connection;
            return true;
        }
        finally
        {
            Scroll.IsEnabled = true;
        }
    }

    private static bool SameScope(SnapshotScope? expected, SnapshotScope? actual) =>
        expected is null ? actual is null : expected.SameAs(actual);

    private async Task PrepareAsync()
    {
        if (_migration is not null && !_migrationConsent.On)
        {
            ShowError(DesktopStrings.SnapshotConsent);
            return;
        }
        foreach (var number in new[] { _reserve, _timeout })
        {
            if (!number.IsValid)
            {
                number.Error = number.Range();
                return;
            }
        }
        string key = _key.Text.Trim();
        if (key.Length != 64 || !key.All(Uri.IsHexDigit))
        {
            _key.Error = DesktopStrings.SnapshotIssuerHint;
            return;
        }
        var request = _request ?? throw new ServiceUnavailableException(Messages.SnapshotRequired);
        request.Release = _version.Text.Trim();
        request.SigningKeySha256 = key;
        request.Offline = _offline.On;
        request.ReserveMiB = _reserve.Value;
        request.TimeoutSeconds = _timeout.Value;
        var result = await _send(request);
        // An older service could have ignored an extended selection. Never expose a partial install block.
        if (result.Connection is not { Confirmed: false } pending || string.IsNullOrWhiteSpace(result.InstallBlock)
            || pending.Host != request.Host || pending.Root != request.Root || pending.Port != request.Port
            || !SameScope(request.Scope, pending.Scope))
        {
            throw new ServiceUnavailableException(DesktopStrings.SnapshotScopeMismatch);
        }
        _connections.Add(pending);
        _reviewedGrant = pending.Id;
        Refresh(pending.Id);
        Start(Step.Probe, Strings.ButtonTestConnection);
        Items.Add(new InfoItem("dns", SnapshotWorkspace.Address(pending), pending.User));
        Items.Add(new NoteItem(DesktopStrings.SnapshotInstall));
        if (request.Offline)
        {
            Items.Add(new NoteItem(Strings.Format(DesktopStrings.SnapshotFiles, request.Release)));
        }

        string block = result.InstallBlock;
        var status = new NoteItem(string.Empty) { IsVisible = false };
        Items.Add(new TextItem(null, block) { Multiline = true, Lines = 6, Mono = true, ReadOnly = true });
        Items.Add(new RowItem(
            new ButtonItem("content_copy", Strings.ButtonCopy, async () =>
            {
                await CopyAsync(this, block);
                status.Show(Strings.RemoteCopied, Tone.Ok);
            }, ButtonLook.Outlined) { Failed = ex => ShowError(ex.Message) },
            new ButtonItem("save", Strings.ButtonSaveAs, async () =>
            {
                if (await PickSaveFileAsync(this, Strings.ButtonSaveAs, "custos-helper-2-install.sh", "sh") is { } path)
                {
                    await File.WriteAllTextAsync(path, block.ReplaceLineEndings("\n"), new UTF8Encoding(false));
                    status.Show(path, Tone.Ok);
                }
            }, ButtonLook.Outlined) { Failed = ex => ShowError(ex.Message) }));
        Items.Add(status);
    }
}
