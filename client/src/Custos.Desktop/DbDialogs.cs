using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Gui;

#if CUSTOS_MAC
using Custos.Desktop;
namespace Custos.Mac.Gui;
#else
namespace Custos.Desktop;
#endif

/// <summary>
/// Adds or changes one database server of a task (section 6.2): its kind, the folder of its programs, where it
/// listens, the account, and which databases to dump. «Найти» lists the servers on this computer, «Проверить
/// подключение» lists the databases of the server (DbServerDialog of Custos.exe).
/// </summary>
internal sealed class DbServerDialog : FormDialog
{
    private static readonly string[] Engines = [.. DbEngines.LocalEngines];

    private readonly EditorContext _context;
    private readonly TaskDatabaseServer _original;
    private readonly ChoiceItem _engine = new(DesktopStrings.DbEngine, [.. Engines.Select(DbEngines.Title)], 0, 260);
    private readonly RowItem _programs;
    private readonly NoteItem _help = new(string.Empty);
    private readonly TextItem _file;
    private readonly TextItem _service = new(DesktopStrings.DbService, width: 240);
    private readonly TextItem _directoryObject = new(DesktopStrings.DbDirectoryObject, width: 240) { Help = DesktopStrings.DbDirectoryHelp };
    private readonly TextItem _backupFolder;
    private readonly NoteItem _folderNote = new(DesktopStrings.DbSharedPathHelp);
    private readonly RowItem _endpoint;
    private readonly CheckItem _withoutAccount = new(string.Empty);
    private readonly NoteItem _accountNote = new(string.Empty);
    private readonly RowItem _scope;
    private readonly NoteItem _listNote = new(string.Empty);
    private readonly TextItem _binDir;
    private readonly TextItem _host = new(L(Strings.DbHost), width: 240) { Help = Strings.DbHostHelp };
    private readonly NumberItem _port = new(L(Strings.DbPort), 3306, 1, 65535, 80);
    private readonly TextItem _user = new(L(Strings.DbUser), width: 240);
    private readonly TextItem _password = new(L(Strings.DbPassword), width: 240) { Secret = true };
    private readonly CheckItem _noPassword = new(Strings.DbNoPassword);
    private readonly RadioGroup _choice = new();
    private readonly RadioItem _all;
    private readonly RadioItem _only;
    private readonly CheckListItem _databases = new(150);
    private readonly ButtonItem _test;
    private readonly NoteItem _testResult = new(string.Empty) { IsVisible = false };
    private string? _dataDir;
    private int _connectionVersion;
    private bool _listing;

    public DbServerDialog(EditorContext context, TaskDatabaseServer server, bool isNew)
        : base(isNew ? DesktopStrings.DbAdd : DesktopStrings.DbEdit, 700, sizable: true)
    {
        _context = context;
        _original = server;
#if CUSTOS_MAC
        Closed += (_, _) => _password.Load(string.Empty);
#endif
        _file = new TextItem(DesktopStrings.DbFile)
        {
            ActionIcon = "folder_open",
            ActionTip = Strings.ButtonBrowse,
            Action = BrowseFileAsync,
        };
        _backupFolder = new TextItem(DesktopStrings.DbBackupFolder)
        {
            ActionIcon = "folder_open",
            ActionTip = Strings.ButtonBrowse,
            Action = BrowseBackupFolderAsync,
        };
        _binDir = new TextItem(L(Strings.DbBinDir), width: 330)
        {
            ActionIcon = "folder_open",
            ActionTip = Strings.ButtonBrowse,
            Action = BrowseAsync,
        };
        var find = new ButtonItem("search", Strings.DbFind, FindAsync);
        _all = new RadioItem(_choice, Strings.DbChoiceAll);
        _only = new RadioItem(_choice, Strings.DbChoiceOnly);
        _test = new ButtonItem("network_check", Strings.ButtonTestConnection, TestAsync) { Failed = ex => _testResult.Show(ex.Message, Tone.Error) };

        _programs = new RowItem(_binDir, find);
        _endpoint = new RowItem(_host, _port);
        _scope = new RowItem(_all, _only);
        Items.Add(_engine);
        Items.Add(_programs);
        Items.Add(_help);
        Items.Add(_endpoint);
        Items.Add(_file);
        Items.Add(_service);
        Items.Add(_directoryObject);
        Items.Add(_backupFolder);
        Items.Add(_folderNote);
        Items.Add(_withoutAccount);
        Items.Add(_user);
        Items.Add(_password);
        Items.Add(_noPassword);
        Items.Add(_accountNote);
        Items.Add(_scope);
        Items.Add(_listNote);
        Items.Add(_test);
        Items.Add(_testResult);
        Items.Add(_databases);

        int index = Array.IndexOf(Engines, server.Engine);
        _engine.Load(index >= 0 ? index : 0);
        LoadServer(server);
        _all.OnChange = ChoiceChanged;
        _engine.OnChange = () => LoadServer(Engine == _original.Engine ? _original
            : new TaskDatabaseServer { Engine = Engine, AllDatabases = Engine != DbEngines.Oracle });
        _noPassword.OnChange = UpdateAccount;
        _withoutAccount.OnChange = UpdateAccount;
        foreach (var field in new FieldBase[] { _binDir, _host, _port, _user, _password, _file, _service, _directoryObject, _backupFolder })
        {
            field.OnChange = ConnectionChanged;
        }
    }

    /// <summary>Keep credentials, paths and selections scoped to the engine they belong to.</summary>
    private void LoadServer(TaskDatabaseServer server)
    {
        bool sqlite = Engine == DbEngines.Sqlite;
        bool oracle = Engine == DbEngines.Oracle;
        bool single = DbEngines.IsSingleDatabase(Engine);
        _programs.IsVisible = _endpoint.IsVisible = !sqlite;
        _file.IsVisible = single;
        _file.Label = sqlite ? DesktopStrings.DbFile : DesktopStrings.DbFirebirdPath;
        _service.IsVisible = _directoryObject.IsVisible = oracle;
        _backupFolder.IsVisible = _folderNote.IsVisible = oracle || Engine == DbEngines.SqlServer;
#if CUSTOS_MAC
        _host.Help = null;
#else
        _host.Help = DbEngines.IsSqlDump(Engine) ? Strings.DbHostHelp : null;
#endif
        _help.Text = Engine switch
        {
            DbEngines.Sqlite => DesktopStrings.DbSqliteHelp,
            DbEngines.SqlServer => DesktopStrings.DbSqlServerHelp,
            DbEngines.Oracle => DesktopStrings.DbOracleHelp,
            DbEngines.Firebird => DesktopStrings.DbFirebirdHelp,
            DbEngines.MongoDb => DesktopStrings.DbMongoHelp,
#if CUSTOS_MAC
            _ => MacStrings.DbBinDirHelp,
#else
            _ => CustosEdition.IsLinux ? DesktopStrings.LinuxDbBinDirHelp : Strings.DbBinDirHelp,
#endif
        };
        _test.Text = sqlite ? DesktopStrings.DbTestFile : Strings.ButtonTestConnection;
        _scope.IsVisible = _listNote.IsVisible = !single;
        _all.Title = oracle ? DesktopStrings.DbAllSchemas : Strings.DbChoiceAll;
        _only.Title = oracle ? DesktopStrings.DbOnlySchemas : Strings.DbChoiceOnly;
        _listNote.Text = oracle ? DesktopStrings.DbSchemasNote : DbEngines.IsSqlDump(Engine) ? Strings.DbListNote : DesktopStrings.DbListNote;
        _file.Load(server.DatabasePath);
        _service.Load(server.ServiceName);
        _directoryObject.Load(server.DirectoryObject);
        _backupFolder.Load(server.BackupDirectory);
        _binDir.Load(server.BinDir);
        _host.Load(server.Host);
        _port.Value = server.Port ?? DbEngines.DefaultPort(Engine);
        _withoutAccount.IsVisible = Engine is DbEngines.MongoDb or DbEngines.SqlServer;
        _withoutAccount.Title = Engine == DbEngines.SqlServer ? DesktopStrings.DbIntegratedAuth : DesktopStrings.DbNoCredentials;
        _withoutAccount.Load(_withoutAccount.IsVisible && server.CredentialId is null);
        _user.Load(Credential?.User ?? DefaultUser(Engine));
        _password.Load(string.Empty);
        _password.Reveal = false;
        _password.Error = null;
        _noPassword.Load(DbEngines.IsSqlDump(Engine) && Credential is { HasSecret: false });
        UpdateAccount();
        _dataDir = server.DataDir;
        (server.AllDatabases ? _all : _only).Load();
        _databases.Items.Clear();
        _databases.IsVisible = false;
        if (single)
        {
            return;
        }

        foreach (string name in server.AllDatabases ? server.Exclude : server.Include)
        {
            AddDatabase(name, !server.AllDatabases);
        }
    }

    /// <summary>The server as entered, after OK.</summary>
    public TaskDatabaseServer Server { get; private set; } = new();

    private string Engine => Engines[Math.Max(0, _engine.Selected)];

    private Credential? Credential => Engine == _original.Engine ? _context.FindCredential(_original.CredentialId) : null;

    private bool WithoutAccount => Engine == DbEngines.Sqlite || _withoutAccount.On;

    /// <summary>The password to store: "" for none, null to keep the stored one.</summary>
    private string? Password => _noPassword.On ? string.Empty : _password.Text.Length > 0 ? _password.Text : null;

    private bool UsesLocalLogin => DbEngines.IsSqlDump(Engine) && CustosEdition.IsLinux && Credential is null && Password is null
        && _user.Value == DefaultUser(Engine) && _host.Value is "localhost" or "127.0.0.1" or "::1" or "[::1]";

    protected override Task<bool> OkAsync()
    {
        if (Check() is { } problem)
        {
            ShowError(problem);
            return Task.FromResult(false);
        }

        string? password = Password;
        var server = Build();
        if (WithoutAccount || UsesLocalLogin || Credential is { } existing && _user.Text.Trim() == existing.User
            && (password is null || password.Length == 0 && !existing.HasSecret))
        {
            Server = server;
            return Task.FromResult(true);
        }

        return SaveAccountAsync(server, password);
    }

#if CUSTOS_MAC
    private Task<bool> SaveAccountAsync(TaskDatabaseServer server, string? password)
    {
        if (!_context.CanManageDatabaseAccounts)
        {
            ShowError(MacStrings.DbAdmin);
            return Task.FromResult(false);
        }
        if (password is null)
        {
            _password.Error = Strings.ErrorPasswordRequired;
            return Task.FromResult(false);
        }
        server.CredentialId = _context.DatabaseAccounts.Stage(_user.Text.Trim(), password);
        Server = server;
        return Task.FromResult(true);
    }
#else
    private async Task<bool> SaveAccountAsync(TaskDatabaseServer server, string? password)
    {
        if (Credential is null && password is null)
        {
            _password.Error = Strings.ErrorPasswordRequired;
            return false;
        }

        var credential = new Credential
        {
            Id = Credential?.Id ?? TaskDefinition.NewId(),
            Kind = CredentialKinds.Db,
            User = _user.Text.Trim(),
            ExtensionData = Credential?.ExtensionData,
        };
        var result = await _context.Monitor.RequestAsync(PipeProtocol.Methods.CredentialSave, new CredentialInput { Credential = credential, Password = password },
            IpcJsonContext.Default.CredentialInput, IpcJsonContext.Default.CredentialSaveResult);
        _context.RememberCredential(result.Credential);
        server.CredentialId = result.Credential.Id;
        Server = server;
        _password.Load(string.Empty);
        return true;
    }
#endif

    /// <summary>Shows what the test found; the databases of the server join the list (also used by the pictures).</summary>
    internal void ShowTest(DbTestResult result)
    {
        if (!result.Ok)
        {
            _testResult.Show(Strings.Format(Strings.DbTestFailed, result.Error), Tone.Error);
            return;
        }

        _dataDir = result.DataDir;
        if (DbEngines.IsSingleDatabase(Engine))
        {
            _testResult.Show(Strings.Format(DesktopStrings.DbTestSingle, result.Version), Tone.Ok);
            return;
        }

        var present = _databases.Items.Select(i => (string)i.Tag!).ToHashSet(StringComparer.Ordinal);
        foreach (string name in result.Databases.Where(n => !present.Contains(n)))
        {
            AddDatabase(name, _all.On);
        }

        _testResult.Show(Strings.Format(Engine == DbEngines.Oracle ? DesktopStrings.DbTestSchemas : Strings.DbTestOk, result.Version, result.Databases.Count)
            + (result.DataDir is { } dataDir ? Environment.NewLine + Strings.Format(Strings.DbTestDataDir, dataDir) : string.Empty), Tone.Ok);
    }

    private static string L(string label) => label.TrimEnd(':', ' ');

    private static string DefaultUser(string engine) => engine switch
    {
        DbEngines.PostgreSql => "postgres",
        DbEngines.MySql or DbEngines.MariaDb => "root",
        _ => string.Empty,
    };

    /// <summary>The first connection test must work before the user has selected any databases or schemas.</summary>
    internal string? Check(bool testing = false)
    {
        string? problem = DbProviderSettings.Problem(Build());
        if (problem is not null || Engine == DbEngines.Sqlite)
        {
            return problem;
        }

        return _binDir.Value.Length == 0 ? Strings.ErrorDbBinDirRequired
#if CUSTOS_MAC
            : SourcesPage.PathProblem(_binDir.Value, network: false) is { } invalidPath ? invalidPath
            : _host.Text.Trim().Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? Strings.ErrorDbHostRequired
#else
            : !(CustosEdition.IsLinux ? LinuxEditorPaths.IsLocal(_binDir.Value) : PathVariables.LooksAbsolute(_binDir.Value))
                ? Strings.Format(CustosEdition.IsLinux ? DesktopStrings.LinuxErrorLocalPath : Strings.ErrorPathNotAbsolute, _binDir.Value)
#endif
            : string.IsNullOrWhiteSpace(_host.Text) ? Strings.ErrorDbHostRequired
            : !_port.IsValid ? _port.Range()
            : !WithoutAccount && string.IsNullOrWhiteSpace(_user.Text) ? Strings.ErrorUserRequired
#if CUSTOS_MAC
            : !WithoutAccount && Password is null && (Credential is not { HasSecret: true } previous || _user.Text.Trim() != previous.User)
                ? Strings.ErrorPasswordRequired
#else
            : !WithoutAccount && DbEngines.IsBinary(Engine) && Credential is not { HasSecret: true } && string.IsNullOrEmpty(Password)
                ? Strings.ErrorPasswordRequired
#endif
            : !testing && !DbEngines.IsSingleDatabase(Engine) && _only.On && !_databases.Items.Any(i => i.On)
                ? Engine == DbEngines.Oracle ? DesktopStrings.DbSelectSchema : Strings.ErrorDbNothingChosen
            : null;
    }

    /// <summary>The server from the fields; a new account is set on OK.</summary>
    internal TaskDatabaseServer Build()
    {
        bool sqlite = Engine == DbEngines.Sqlite;
        bool single = DbEngines.IsSingleDatabase(Engine);
        bool original = _original.Engine == Engine;
        bool useDefaultPort = (!original || _original.Port is null) && _port.Value == DbEngines.DefaultPort(Engine);
        var server = new TaskDatabaseServer
        {
            Id = _original.Id,
            Engine = Engine,
            BinDir = sqlite ? string.Empty : _binDir.Value,
            Host = sqlite ? "127.0.0.1" : _host.Text.Trim(),
            Port = sqlite || useDefaultPort ? null : _port.Value,
            DatabasePath = single ? _file.Value : null,
            ServiceName = Engine == DbEngines.Oracle ? _service.Value : null,
            DirectoryObject = Engine == DbEngines.Oracle ? _directoryObject.Value : null,
            BackupDirectory = Engine is DbEngines.SqlServer or DbEngines.Oracle ? _backupFolder.Value : null,
            CredentialId = WithoutAccount ? null : Credential?.Id,
            AllDatabases = single || _all.On,
            DataDir = _dataDir,
            ExtensionData = _original.ExtensionData,
        };
        if (!single)
        {
            server.Exclude = _all.On ? [.. _databases.Items.Where(i => !i.On).Select(i => (string)i.Tag!)]
                : original ? [.. _original.Exclude] : [];
            server.Include = _only.On ? [.. _databases.Items.Where(i => i.On).Select(i => (string)i.Tag!)]
                : original ? [.. _original.Include] : [];
        }

        return server;
    }

    private void AddDatabase(string name, bool ticked)
    {
        _databases.IsVisible = true;
        var item = new CheckItem(name, ticked) { Tag = name };
        item.OnChange = () =>
        {
            // Unticking a database under «Все базы» means a choice of databases: «Только выбранные».
            if (!_listing && _all.On && !item.On)
            {
                _only.On = true;
            }
        };
        _databases.Items.Add(item);
    }

    /// <summary>«Все базы» ticks every database; «Только выбранные» keeps the ticks as they are.</summary>
    private void ChoiceChanged()
    {
        if (!_all.On)
        {
            return;
        }

        _listing = true;
        foreach (var item in _databases.Items)
        {
            item.On = true;
        }

        _listing = false;
    }

    private void ConnectionChanged()
    {
        _connectionVersion++;
        _testResult.Show(null);
        _dataDir = null;
        ShowError(null);
    }

    private void UpdateAccount()
    {
        _user.IsVisible = _password.IsVisible = !WithoutAccount;
        _noPassword.IsVisible = DbEngines.IsSqlDump(Engine);
        _password.IsEnabled = !_noPassword.On;
        if (_noPassword.On || WithoutAccount)
        {
            _password.Load(string.Empty);
        }

        string note = DbEngines.IsSqlDump(Engine) ? Strings.DbAccountNote : string.Empty;
        if (Credential is { HasSecret: true })
        {
#if CUSTOS_MAC
            note = (note + " " + MacStrings.DbKeepPassword).Trim();
#else
            note = (note + " " + Strings.DbKeepPasswordNote).Trim();
#endif
        }

        _accountNote.Show(WithoutAccount ? null : note);
        ConnectionChanged();
    }

    private async Task BrowseFileAsync()
    {
        if (await PickFileAsync(this, _file.Label!, _file.Value) is { } path)
        {
            _file.Text = path;
        }
    }

    private async Task BrowseBackupFolderAsync()
    {
        if (await PickFolderAsync(this, DesktopStrings.DbBackupFolder, _backupFolder.Value) is { } folder)
        {
            _backupFolder.Text = folder;
        }
    }

    private async Task BrowseAsync()
    {
        if (await PickFolderAsync(this, L(Strings.DbBinDir), _binDir.Value) is { } folder)
        {
            _binDir.Text = folder;
        }
    }

    private async Task FindAsync()
    {
        var dialog = new DbFindDialog(_context.Monitor);
        if (!await dialog.ShowAsync(this, _context.Monitor) || dialog.Selected is not { } found)
        {
            return;
        }

        int index = Array.IndexOf(Engines, found.Engine);
        if (index < 0)
        {
            return;
        }

        _engine.Selected = index;
        _binDir.Text = found.BinDir;
        _host.Text = found.Host;
        _port.Value = Math.Clamp(found.Port ?? DbEngines.DefaultPort(found.Engine), 1, 65535);
        ConnectionChanged();
    }

    private async Task TestAsync()
    {
        if (Check(testing: true) is { } problem)
        {
            _testResult.Show(problem, Tone.Error);
            return;
        }

        int version = _connectionVersion;
        var account = WithoutAccount || UsesLocalLogin ? null : new CredentialInput
        {
            Credential = new Credential { Id = Credential?.Id ?? TaskDefinition.NewId(), Kind = CredentialKinds.Db, User = _user.Text.Trim() },
#if CUSTOS_MAC
            Password = Password ?? _context.DatabaseAccounts.Find(Credential?.Id)?.Password,
#else
            Password = Password,
#endif
        };
        _testResult.Show(Strings.TestRunning, Tone.Plain);
        try
        {
            var result = await _context.Monitor.RequestAsync(PipeProtocol.Methods.DatabasesTest, new DbTestRequest
            {
                Server = Build(),
                Credential = account,
                TaskName = _context.TaskName,
                ProfileSid = _context.ProfileSid,
            },
                IpcJsonContext.Default.DbTestRequest, IpcJsonContext.Default.DbTestResult, TimeSpan.FromMinutes(2));
            if (version == _connectionVersion)
            {
                ShowTest(result);
            }
        }
        catch (ServiceUnavailableException ex)
        {
            if (version == _connectionVersion)
            {
                _testResult.Show(ex.Message, Tone.Error);
            }
        }
    }
}

/// <summary>«Найти» of <see cref="DbServerDialog"/>: the database servers and the folders of their programs on this computer.</summary>
internal sealed class DbFindDialog : FormDialog
{
    private readonly ServiceMonitor _monitor;
    private readonly RadioGroup _found = new();
    private readonly NoteItem _status = new(Strings.DbFindRunning);
    private readonly int _first;

    public DbFindDialog(ServiceMonitor monitor)
        : base(Strings.DbFindTitle, 720)
    {
        _monitor = monitor;
        Items.Add(new NoteItem(Strings.DbFindNote));
        Items.Add(_status);
        _first = Items.Count;
        OkButton.IsEnabled = false;
        Opened += (_, _) => Safe.Run(SearchAsync, ex => _status.Show(ex.Message, Tone.Error));
    }

    /// <summary>The server picked, after OK.</summary>
    public DbCandidate? Selected { get; private set; }

    protected override Task<bool> OkAsync()
    {
        Selected = _found.Items.FirstOrDefault(i => i.On)?.Tag as DbCandidate;
        return Task.FromResult(Selected is not null);
    }

    /// <summary>Shows what the service found (also used by the pictures).</summary>
    internal void ShowFound(DbFindResult result)
    {
        while (Items.Count > _first)
        {
            Items.RemoveAt(_first);
        }

        foreach (var server in result.Servers)
        {
            string title = DbEngines.Title(server.Engine) + (server.Version is { Length: > 0 } version ? " " + version : string.Empty);
            string where = server.Running ? $"{title} — {server.Host}:{server.Port}" : title;
            string status = server.Running ? Strings.DbRunning
                : DbEngines.IsBinary(server.Engine) ? DesktopStrings.DbToolsFound : Strings.DbNotRunning;
            string tools = string.IsNullOrWhiteSpace(server.BinDir) ? DesktopStrings.DbToolsMissing : server.BinDir;
            var item = new RadioItem(_found, where, status + " · " + tools,
                on: Items.Count == _first) { Tag = server };
            Items.Add(item);
        }

        _status.Show(result.Servers.Count == 0 ? DesktopStrings.DbFindNothing : null, Tone.Plain);
        OkButton.IsEnabled = result.Servers.Count > 0;
    }

    private async Task SearchAsync()
    {
        _status.Show(Strings.DbFindRunning, Tone.Plain);
        var result = await _monitor.RequestAsync(PipeProtocol.Methods.DatabasesFind, EmptyRequest.Instance,
            IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.DbFindResult, TimeSpan.FromMinutes(2));
        ShowFound(result);
    }
}
