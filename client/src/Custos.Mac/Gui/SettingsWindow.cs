using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Updates;
using Custos.Gui;
using Custos.Desktop;

namespace Custos.Mac.Gui;

/// <summary>
/// The settings of the service (section 6.10) in pages: the look and the language, the monitoring site, updates,
/// logs, accounts, rights. Only administrators change them; others see them.
/// </summary>
internal sealed class SettingsWindow : Window
{
    private static readonly string[] Languages = ["auto", "ru", "en"];
    private const double ChoiceWidth = 215;
    private const double LabelWidth = 160;

    private readonly ServiceMonitor _monitor;
    private readonly bool _isAdmin;
    private AgentSettings _initialSettings;
    private string _initialChannel;
    private readonly ComboBox _interfaceLanguage;
    private readonly ComboBox _channel;
    private readonly ComboBox _theme;
    private readonly ComboBox _color;
    private readonly ComboBox _language;
    private readonly ComboBox _priority;
    private readonly NumericUpDown _logDays;
    private readonly NumericUpDown _historyDays;
    private readonly ComboBox _logLevel;
    private readonly CheckBox _debugLogging;
    private readonly CheckBox _checkUpdates;
    private readonly CheckBox _allowAll;
    private readonly CheckBox _allowRemoteEdit;
    private readonly TextBlock _updateState = Ui.Note(string.Empty);
    private readonly TextBlock _checkHelp = Ui.Note(Strings.Format(MacStrings.CheckUpdatesHelp, CustosInfo.GitHubRepository));
    private readonly TextBlock _passwordState = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ListBox _accounts = Ui.List(220);
    private readonly TextBlock _error = Ui.Error();
    private readonly Button _updateNow;
    private readonly Button _checkNow;
    private readonly Control _channelRow;
    private readonly Button _editAccount;
    private readonly Button _deleteAccount;
    private bool _checking;
    private List<Credential> _accountList = [];

    public SettingsWindow(ServiceMonitor monitor)
    {
        _monitor = monitor;
        _isAdmin = monitor.Status.Hello?.IsAdmin == true;
        var settings = monitor.Snapshot?.Settings ?? new AgentSettings();
        _initialSettings = settings;
        _initialChannel = ProgramReleases.NormalizeChannel(settings.ProgramUpdateChannel);
        Title = Strings.SettingsTitle;
        Width = 900;
        Height = 640;
        MinWidth = 680;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ScreenFit.Keep(this);

        _theme = Ui.Choice([(Themes.Auto, MacStrings.ThemeAuto), (Themes.Light, Strings.ThemeLight), (Themes.Dark, Strings.ThemeDark)], settings.Theme, ChoiceWidth);
        // The colour belongs to this user, not to the service: it is kept in ui.json and changes as soon as it is picked.
        _color = Ui.Choice(Palettes.Ids.Select(id => (id, Palettes.Title(id))), Palettes.Current, ChoiceWidth);
        _color.SelectionChanged += (_, _) => Palettes.Choose(Ui.Read(_color));
        _interfaceLanguage = Ui.Choice([("auto", Strings.LanguageAuto), ("en", "English"), ("ru", "Русский")], UiState.Load().InterfaceLanguage, ChoiceWidth);
        _language = Ui.Choice([("auto", Strings.LanguageAuto), ("ru", Strings.LanguageRussian), ("en", Strings.LanguageEnglish)],
            Languages.Contains(settings.Language) ? settings.Language : "auto", ChoiceWidth);
        _priority = Ui.Choice([("low", Strings.PriorityLow), ("normal", Strings.PriorityNormal)], settings.ProcessPriority, ChoiceWidth);
        _logDays = Ui.Number(settings.LogRetentionDays, 1, 3650);
        _historyDays = Ui.Number(settings.HistoryRetentionDays, 1, 3650);
        _logLevel = Ui.Choice([(LogLevels.Summary, Strings.LogLevelSummary), (LogLevels.Files, Strings.LogLevelFiles)], settings.DefaultLogLevel, ChoiceWidth);
        _debugLogging = Ui.Check(Strings.DebugLogging, settings.DebugLogging);
        _checkUpdates = Ui.Check(Strings.CheckUpdates, settings.CheckUpdates);
        _allowAll = Ui.Check(Strings.AllowAllUsersEdit, settings.AllowAllUsersEdit);

        _channel = Ui.Choice([(ProgramReleases.StableChannel, MacStrings.UpdateStable),
            (ProgramReleases.PreviewChannel, MacStrings.UpdatePreview)], _initialChannel, 190);
        _channelRow = Ui.Row(MacStrings.UpdateChannel, _channel, MacStrings.UpdateChannelHelp);
        _channel.SelectionChanged += (_, _) => ShowUpdateState();
        _allowRemoteEdit = Ui.Check(Strings.AllowRemoteEdit, settings.AllowRemoteEdit);
        var server = new MonitorSettings(this, monitor, Ui.Row(string.Empty, _allowRemoteEdit, Strings.AllowRemoteEditHelp));
        _checkNow = Ui.Tonal("update", Strings.UpdatesCheckNow, () => { });
        _checkNow.OnClick(CheckUpdatesAsync, ShowError);
        _updateNow = Ui.Filled(Strings.UpdateInstall, () => { });
        _updateNow.OnClick(UpdateAsync, ShowError);
        var setPassword = Ui.Tonal("password", Strings.ProgramPasswordSetButton, () => { });
        setPassword.OnClick(SetPasswordAsync, ShowError);
        var removePassword = Ui.Text(Strings.ProgramPasswordRemoveButton, () => { });
        removePassword.OnClick(RemovePasswordAsync, ShowError);
        var addAccount = Ui.Tonal("person_add", Strings.ButtonAddAccount, () => { });
        addAccount.OnClick(AddAccountAsync, ShowError);
        var snapshot = Ui.Tonal("lan", DesktopStrings.SnapshotManage, () => { });
        snapshot.OnClick(() => SnapshotSourceDialog.OpenAsync(this, monitor, manage: true), ShowError);
        snapshot.IsVisible = _isAdmin;
        _editAccount = Ui.Text(Strings.ButtonEdit, () => { });
        _editAccount.OnClick(EditAccountAsync, ShowError);
        _deleteAccount = Ui.Text(Strings.ButtonRemove, () => { });
        _deleteAccount.OnClick(DeleteAccountAsync, ShowError);

        string sevenZip = monitor.Snapshot?.SevenZipProblem is { } problem ? Strings.Format(MacStrings.SevenZipProblem, problem)
            : Strings.Format(MacStrings.SevenZipVersion, monitor.Snapshot?.SevenZipVersion ?? "?");
        var pages = new (string Title, string Icon, Control View)[]
        {
            (Strings.SettingsLook, "palette", Ui.Page(
                Ui.Title(Strings.SettingsLook),
                Ui.Row(Strings.ThemeLabel, _theme, MacStrings.ThemeHelp, LabelWidth),
                Ui.Row(MacStrings.ColorLabel, _color, MacStrings.ColorHelp, LabelWidth),
                Ui.Row(MacStrings.InterfaceLanguage, _interfaceLanguage, labelWidth: LabelWidth),
                Ui.Row(Strings.ServiceLanguage, _language, MacStrings.ServiceLanguageHelp, LabelWidth),
                Ui.Row(Strings.CopyPriority, _priority, Strings.CopyPriorityHelp, LabelWidth))),
            (Strings.SettingsServer, "cloud", server.View),
            (Strings.SettingsUpdates, "update", Ui.Page(
                Ui.Title(Strings.SettingsUpdates),
                _checkUpdates,
                _channelRow,
                _checkHelp,
                _updateState,
                Ui.Actions(_checkNow, _updateNow),
                Ui.Heading(Strings.Settings7Zip),
                Ui.Note(sevenZip))),
            (Strings.SettingsLogs, "receipt_long", Ui.Page(
                Ui.Title(Strings.SettingsLogs),
                Ui.Row(Strings.LogRetention, _logDays, MacStrings.LogRetentionHelp, LabelWidth),
                Ui.Row(Strings.HistoryRetention, _historyDays, Strings.HistoryRetentionHelp, LabelWidth),
                Ui.Row(Strings.DefaultLogLevel, _logLevel, Strings.DefaultLogLevelHelp, LabelWidth),
                _debugLogging,
                Ui.Note(Strings.DebugLoggingHelp))),
            (MacStrings.SettingsAccounts, "key", Ui.Page(
                Ui.Title(Strings.SettingsAccounts),
                Ui.Note(MacStrings.SettingsAccountsNote),
                _accounts,
                Ui.Actions(addAccount, _editAccount, _deleteAccount),
                snapshot)),
            (Strings.SettingsRights, "shield", Ui.Page(
                Ui.Title(Strings.SettingsRights),
                _allowAll,
                Ui.Note(MacStrings.AllowAllUsersEditHelp),
                Ui.Heading(Strings.ProgramPasswordLabel.TrimEnd(':', ' ')),
                Ui.Note(MacStrings.ProgramPasswordHelp),
                Ui.Actions(_passwordState, setPassword, removePassword),
                Ui.Note(_isAdmin ? string.Empty : Strings.SettingsRightsAdminOnly))),
        };

        var view = new ContentControl();
        var nav = new ListBox
        {
            Theme = Ui.Theme("NavList"),
            ItemsSource = pages.Select(p => new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Margin = new Thickness(12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Icon { Kind = p.Icon, Size = 20, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = p.Title, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center },
                },
            }).ToList(),
            Width = 210,
            Margin = new Thickness(8, 10, 0, 8),
        };
        nav.SelectionChanged += (_, _) => view.Content = nav.SelectedIndex >= 0 ? pages[nav.SelectedIndex].View : null;

        var save = Ui.Save();
        save.OnClick(() => SaveAsync(save), ShowError);
        var bottom = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(20, 8, 12, 10),
            Children =
            {
                new StackPanel { Children = { Ui.Note(_isAdmin ? string.Empty : MacStrings.ServiceSettingsReadOnly), _error } },
                Ui.Horizontal(Ui.Outlined(Strings.ButtonCancel, Close), save),
            },
        };
        Grid.SetColumn(bottom.Children[1], 1);
        var dock = new DockPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        DockPanel.SetDock(nav, Dock.Left);
        dock.Children.Add(bottom);
        dock.Children.Add(nav);
        dock.Children.Add(new Border { Classes = { "pane" }, Margin = new Thickness(8, 8, 8, 8), Child = view });
        Content = dock;
        nav.SelectedIndex = 0;

        foreach (var control in new Control[] { _theme, _language, _priority, _logDays, _historyDays, _logLevel, _debugLogging, _allowAll, _allowRemoteEdit,
            setPassword, removePassword, addAccount })
        {
            control.IsEnabled = _isAdmin;
        }

        _accounts.SelectionChanged += (_, _) => ShowAccountActions();
        _accounts.DoubleTapped += (_, _) => Safe.Run(EditAccountAsync, ShowError);
        monitor.SnapshotChanged += OnSnapshot;
        monitor.StatusChanged += OnSnapshot;
        Closed += (_, _) =>
        {
            monitor.SnapshotChanged -= OnSnapshot;
            monitor.StatusChanged -= OnSnapshot;
        };
        ShowState();
    }

    public bool InterfaceLanguageChanged { get; private set; }

    private void OnSnapshot(object? sender, EventArgs e) => ShowState();

    private void ShowError(Exception ex) => Ui.Show(_error, ex.Message);

    private void ShowState()
    {
        var snapshot = _monitor.Snapshot;
        ShowUpdateState();

        _passwordState.Text = snapshot?.ProgramPasswordSet == true ? Strings.ProgramPasswordIsSet : Strings.ProgramPasswordNotSet;

        string? selected = SelectedAccount?.Id;
        _accountList = (snapshot?.Credentials ?? []).Where(c => c.Kind != CredentialKinds.ArchivePassword && c.Kind != CredentialKinds.SshKey)
            .OrderBy(c => c.Kind, StringComparer.Ordinal).ThenBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        _accounts.ItemsSource = _accountList.Select(c => $"{KindTitle(c.Kind)} — {c.DisplayName}").ToList();
        _accounts.SelectedIndex = _accountList.FindIndex(c => string.Equals(c.Id, selected, StringComparison.OrdinalIgnoreCase));
        ShowAccountActions();
    }

    private Credential? SelectedAccount => _accounts.SelectedIndex is >= 0 and var index && index < _accountList.Count
        ? _accountList[index] : null;

    private void ShowAccountActions()
    {
        var account = SelectedAccount;
        bool canManage = _isAdmin && _monitor.IsConnected;
        _editAccount.IsEnabled = canManage && account is not null && account.Kind != CredentialKinds.Db;
        _editAccount.Content = account is not null && CredentialKinds.IsCloud(account.Kind) ? MacStrings.ReconnectAccount : Strings.ButtonEdit;
        _deleteAccount.IsEnabled = canManage && account is not null;
    }

    private void ShowUpdateState()
    {
        var update = _monitor.Snapshot?.ProgramUpdate ?? new ProgramUpdateInfo();
        bool canManage = _isAdmin && _monitor.IsConnected && !update.ManagedBySite;
        _channelRow.IsVisible = update.Channel is not null;
        _checkUpdates.IsVisible = _checkHelp.IsVisible = _checkNow.IsVisible = !update.ManagedBySite;
        _channel.IsEnabled = canManage && !update.Installing;
        _checkUpdates.IsEnabled = canManage;
        bool dirtyChannel = _channelRow.IsVisible && Ui.Read(_channel) != _initialChannel;
        _updateState.Text = update.ManagedBySite ? Strings.UpdatesManagedBySite
            : dirtyChannel ? MacStrings.UpdateSaveChannel
            : !update.Checking ? Strings.UpdatesOff
            : update.CheckedAt is null ? Strings.UpdatesNever
            : Strings.Format(Strings.UpdatesLastCheck, update.CheckedAt.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                update.Error ?? (update.Latest is null ? Strings.UpdatesNone
                    : update.Prerelease ? Strings.Format(MacStrings.UpdatePreviewAvailable, update.Latest)
                    : update.Available ? Strings.Format(Strings.UpdatesAvailable, update.Latest) : Strings.Format(Strings.UpdatesLatest, update.Latest)));
        _checkNow.IsEnabled = canManage && !_checking && !dirtyChannel && !update.Installing;
        _updateNow.IsVisible = update.Available && !dirtyChannel;
        _updateNow.IsEnabled = canManage && !update.Installing;
    }

    private static string KindTitle(string kind) => kind switch
    {
        CredentialKinds.Windows => MacStrings.AccountKindSmb,
        CredentialKinds.Ftp => Strings.AccountKindFtp,
        CredentialKinds.Sftp => Strings.AccountKindSftp,
        CredentialKinds.WebDav => Strings.AccountKindWebDav,
        CredentialKinds.S3 => Strings.AccountKindS3,
        CredentialKinds.GDrive => Strings.AccountKindGDrive,
        CredentialKinds.YaDisk => Strings.AccountKindYaDisk,
        CredentialKinds.Dropbox => Strings.AccountKindDropbox,
        CredentialKinds.Db => Strings.PageDatabases,
        _ => kind,
    };

    /// <summary>The settings as the service sent them, to change without touching the snapshot.</summary>
    private static AgentSettings Copy(AgentSettings settings) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(settings, ConfigJsonContext.Default.AgentSettings), ConfigJsonContext.Default.AgentSettings)!;

    private async Task SaveAsync(Button save)
    {
        Ui.Show(_error, null);
        save.IsEnabled = false;
        try
        {
            if (_isAdmin && !await SaveServiceSettingsAsync())
            {
                return;
            }

            var state = UiState.Load();
            string? choice = Ui.Read(_interfaceLanguage);
            if (choice is not ("en" or "ru"))
            {
                choice = null;
            }

            if (choice != state.InterfaceLanguage)
            {
                state.InterfaceLanguage = choice;
                if (!state.TrySave())
                {
                    Ui.Show(_error, MacStrings.InterfaceLanguageSaveFailed);
                    return;
                }

                InterfaceLanguageChanged = true;
            }

            Close();
        }
        finally
        {
            save.IsEnabled = true;
        }
    }

    private async Task<bool> SaveServiceSettingsAsync()
    {
        var current = _monitor.Snapshot?.Settings ?? _initialSettings;
        var settings = Copy(current);
        settings.Theme = Edited(Ui.Read(_theme), _initialSettings.Theme, current.Theme);
        settings.Language = Edited(Ui.Read(_language), _initialSettings.Language, current.Language);
        settings.ProcessPriority = Edited(Ui.Read(_priority), _initialSettings.ProcessPriority, current.ProcessPriority);
        settings.LogRetentionDays = Edited(Ui.Read(_logDays), _initialSettings.LogRetentionDays, current.LogRetentionDays);
        settings.HistoryRetentionDays = Edited(Ui.Read(_historyDays), _initialSettings.HistoryRetentionDays, current.HistoryRetentionDays);
        settings.DefaultLogLevel = Edited(Ui.Read(_logLevel), _initialSettings.DefaultLogLevel, current.DefaultLogLevel);
        settings.DebugLogging = Edited(Ui.Read(_debugLogging), _initialSettings.DebugLogging, current.DebugLogging);
        settings.CheckUpdates = Edited(Ui.Read(_checkUpdates), _initialSettings.CheckUpdates, current.CheckUpdates);
        settings.AllowAllUsersEdit = Edited(Ui.Read(_allowAll), _initialSettings.AllowAllUsersEdit, current.AllowAllUsersEdit);
        settings.AllowRemoteEdit = Edited(Ui.Read(_allowRemoteEdit), _initialSettings.AllowRemoteEdit, current.AllowRemoteEdit);
        if (settings.Theme != current.Theme || settings.Language != current.Language || settings.LogRetentionDays != current.LogRetentionDays
            || settings.HistoryRetentionDays != current.HistoryRetentionDays || settings.DefaultLogLevel != current.DefaultLogLevel
            || settings.DebugLogging != current.DebugLogging || settings.ProcessPriority != current.ProcessPriority
            || settings.CheckUpdates != current.CheckUpdates || settings.AllowAllUsersEdit != current.AllowAllUsersEdit
            || settings.AllowRemoteEdit != current.AllowRemoteEdit)
        {
            var result = await _monitor.RequestAsync(PipeProtocol.Methods.SettingsSave, new SettingsSaveRequest { Settings = settings },
                IpcJsonContext.Default.SettingsSaveRequest, IpcJsonContext.Default.OkResult);
            if (!result.Ok)
            {
                Ui.Show(_error, result.Message ?? Strings.ProblemNoAnswer);
                return false;
            }

            _initialSettings = settings;
        }

        string channel = Ui.Read(_channel);
        if (!_channelRow.IsVisible || channel == _initialChannel)
        {
            return true;
        }

        var changed = await _monitor.RequestAsync(PipeProtocol.Methods.ProgramChannelSet, new ProgramChannelRequest { Channel = channel },
            IpcJsonContext.Default.ProgramChannelRequest, IpcJsonContext.Default.OkResult);
        if (!changed.Ok)
        {
            Ui.Show(_error, changed.Message ?? Strings.ProblemNoAnswer);
            return false;
        }

        _initialChannel = channel;
        ShowUpdateState();
        return true;
    }

    private static T Edited<T>(T selected, T initial, T current) =>
        EqualityComparer<T>.Default.Equals(selected, initial) ? current : selected;

    private async Task CheckUpdatesAsync()
    {
        _checking = true;
        ShowUpdateState();
        try
        {
            await _monitor.RequestAsync(PipeProtocol.Methods.ProgramCheck, EmptyRequest.Instance, IpcJsonContext.Default.EmptyRequest,
                IpcJsonContext.Default.ProgramUpdateInfo, TimeSpan.FromMinutes(1));
        }
        finally
        {
            _checking = false;
            ShowUpdateState();
        }
    }

    private async Task UpdateAsync()
    {
        var update = _monitor.Snapshot?.ProgramUpdate;
        if (update?.Latest is not { } latest || !await Dialogs.Ask(this, Strings.Format(MacStrings.UpdateAsk, latest), Strings.UpdateInstall))
        {
            return;
        }

        var result = await _monitor.RequestAsync(PipeProtocol.Methods.ProgramUpdate, EmptyRequest.Instance, IpcJsonContext.Default.EmptyRequest,
            IpcJsonContext.Default.OkResult, TimeSpan.FromMinutes(15));
        if (result.Message is { } message)
        {
            await Dialogs.Show(this, message);
        }
    }

    private async Task SetPasswordAsync()
    {
        if (await Dialogs.NewPassword(this, Strings.PasswordSetTitle, Strings.Format(Strings.PasswordSetNote, ProgramPassword.MinLength),
            ProgramPassword.MinLength) is not { } password)
        {
            return;
        }

        await _monitor.RequestAsync(PipeProtocol.Methods.PasswordSet, new PasswordRequest { Password = password },
            IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult);
        await Dialogs.Show(this, Strings.ProgramPasswordSaved);
    }

    private async Task RemovePasswordAsync()
    {
        if (_monitor.Snapshot?.ProgramPasswordSet != true || !await Dialogs.Ask(this, Strings.ProgramPasswordRemoveConfirm, Strings.ProgramPasswordRemoveButton))
        {
            return;
        }

        await _monitor.RequestAsync(PipeProtocol.Methods.PasswordSet, new PasswordRequest { Password = null },
            IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult);
        await Dialogs.Show(this, Strings.ProgramPasswordRemoved);
    }

    private async Task AddAccountAsync()
    {
        if (!_isAdmin || !await _monitor.EnsureUnlockedAsync())
        {
            return;
        }

        var kind = Ui.Choice([(CredentialKinds.Windows, MacStrings.AccountKindSmb), (CredentialKinds.Sftp, Strings.AccountKindSftp),
            (CredentialKinds.Ftp, Strings.AccountKindFtp), (CredentialKinds.WebDav, Strings.AccountKindWebDav), (CredentialKinds.S3, Strings.AccountKindS3),
            (CredentialKinds.GDrive, Strings.AccountKindGDrive), (CredentialKinds.YaDisk, Strings.AccountKindYaDisk), (CredentialKinds.Dropbox, Strings.AccountKindDropbox)],
            CredentialKinds.Windows, 320);
        var dialog = new DialogWindow(Strings.AccountAddTitle);
        dialog.Body.Children.Add(Ui.Row(Strings.AccountKind, kind, labelWidth: 120));
        dialog.AddButton(Strings.ButtonCancel, () => dialog.Close(null));
        dialog.AddButton(Strings.ButtonOk, () => dialog.Close(Ui.Read(kind)), main: true);
        if (await dialog.ShowDialog<string?>(this) is { } chosen)
        {
            await Dialogs.EditAccount(this, _monitor, chosen, null);
        }
    }

    private async Task EditAccountAsync()
    {
        if (!_isAdmin || SelectedAccount is not { } account || account.Kind == CredentialKinds.Db)
        {
            return;
        }

        await Dialogs.EditAccount(this, _monitor, account.Kind, account);
    }

    private async Task DeleteAccountAsync()
    {
        if (!_isAdmin || SelectedAccount is not { } account)
        {
            return;
        }

        if (await Dialogs.Ask(this, Strings.Format(Strings.ConfirmDeleteAccount, account.DisplayName), Strings.ButtonRemove))
        {
            await _monitor.RequestAsync(PipeProtocol.Methods.CredentialDelete, new CredentialRequest { CredentialId = account.Id },
                IpcJsonContext.Default.CredentialRequest, IpcJsonContext.Default.OkResult);
        }
    }
}
