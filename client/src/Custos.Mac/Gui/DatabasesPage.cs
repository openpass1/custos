using Avalonia.Controls;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Desktop;
using Custos.Gui;

namespace Custos.Mac.Gui;

/// <summary>Ordinary database sources. The Helper and application plans own their own database selection.</summary>
internal sealed class DatabasesPage : EditorPage
{
    private readonly List<TaskDatabaseServer> _servers;
    private readonly ListBox _list = Ui.List(220);
    private readonly TextBlock _note = Ui.Note(string.Empty);
    private readonly Button _add;
    private readonly Button _edit;
    private readonly Button _remove;
    private readonly bool _managed;

    public DatabasesPage(EditorContext context)
        : base(context)
    {
        _servers = [.. context.Task.DbServers];
        _managed = context.Task.Application is not null || ConfigStore.IsWorkspaceDatabaseTask(context.Task);
        _add = Ui.Tonal("add", DesktopStrings.DbAdd, () => { });
        _add.OnClick(() => EditAsync(null), ex => Ui.Show(_note, ex.Message));
        _edit = Ui.Text(Strings.ButtonEdit, () => { });
        _edit.OnClick(() => EditAsync(Selected), ex => Ui.Show(_note, ex.Message));
        _remove = Ui.Text(Strings.ButtonRemove, Remove);
        View = Ui.Page(Ui.Title(Title), Ui.Note(DesktopStrings.DatabasesNote), _list,
            Ui.Actions(_add, _edit, _remove), _note);
        _list.SelectionChanged += (_, _) => UpdateButtons();
        context.SourcesChanged += (_, _) => UpdateButtons();
        Fill(0);
    }

    public override string Title => Strings.PageDatabases;

    public override string Icon => "lan";

    public override Control View { get; }

    private TaskDatabaseServer? Selected => _list.SelectedIndex is >= 0 and var index && index < _servers.Count ? _servers[index] : null;

    private string? Restriction => _managed ? MacStrings.DbManaged
        : Context.HasSnapshotSource ? DesktopStrings.SnapshotNoDatabases
        : Context.HasRemoteSource ? Messages.RemoteNoDbServers : null;

    private bool AccountReadOnly(TaskDatabaseServer server) => server.CredentialId is not null && !Context.CanManageDatabaseAccounts;

    private string? Problem(TaskDatabaseServer server) =>
        !DbEngines.IsKnown(server.Engine) ? Messages.Format(Messages.DbEngineUnknown, server.Engine)
        : server.CredentialId is { } id && Context.FindCredential(id) is not { Kind: CredentialKinds.Db } ? MacStrings.DbAccountMissing
        : null;

    public override string? Check() => _managed || _servers.Count > 0 && Restriction is not null
        ? Restriction : _servers.Select(Problem).FirstOrDefault(problem => problem is not null);

    public override void Save(TaskDefinition task) => task.DbServers = [.. _servers];

    private void Fill(int index)
    {
        _list.ItemsSource = _servers.Select(Describe.Database).ToList();
        _list.SelectedIndex = Math.Min(index, _servers.Count - 1);
        Context.DatabaseAccounts.KeepOnly(_servers);
        Context.SetDatabases(_servers.Count > 0);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        bool readOnly = Selected is { } item && AccountReadOnly(item);
        var problem = readOnly ? MacStrings.DbAdmin : Selected is { } selected ? Problem(selected) : null;
        _add.IsEnabled = Restriction is null;
        _edit.IsEnabled = _add.IsEnabled && Selected is not null && problem is null;
        _remove.IsEnabled = !_managed && !readOnly && Selected is not null;
        Ui.Show(_note, Restriction ?? problem);
    }

    private async Task EditAsync(TaskDatabaseServer? previous)
    {
        if (Restriction is not null || previous is not null && (AccountReadOnly(previous) || Problem(previous) is not null))
        {
            return;
        }
        var dialog = new DbServerDialog(Context, previous ?? new TaskDatabaseServer(), isNew: previous is null);
        if (!await dialog.ShowAsync(Context.Window, Context.Monitor))
        {
            return;
        }

        int index = previous is null ? _servers.Count : _servers.IndexOf(previous);
        if (previous is null)
        {
            _servers.Add(dialog.Server);
        }
        else
        {
            _servers[index] = dialog.Server;
        }
        Fill(index);
    }

    private void Remove()
    {
        if (!_managed && Selected is { } server && !AccountReadOnly(server))
        {
            int index = _list.SelectedIndex;
            _servers.Remove(server);
            Fill(index);
        }
    }
}

/// <summary>
/// Keep new passwords only in the open editor until Save. Existing credentials can belong to other tasks,
/// so a changed login or password gets a new ID. A retry after a failed task save reuses the same ID.
/// </summary>
internal sealed class DatabaseAccounts
{
    private readonly Dictionary<string, CredentialInput> _accounts = new(StringComparer.OrdinalIgnoreCase);

    public string Stage(string user, string password)
    {
        var credential = new Credential { Kind = CredentialKinds.Db, User = user, HasSecret = password.Length > 0 };
        _accounts.Add(credential.Id, new CredentialInput { Credential = credential, Password = password });
        return credential.Id;
    }

    public CredentialInput? Find(string? id) => id is null ? null : _accounts.GetValueOrDefault(id);

    public void KeepOnly(List<TaskDatabaseServer> servers)
    {
        foreach (string id in _accounts.Keys.Where(id => !servers.Any(s => Describe.SameId(s.CredentialId, id))).ToArray())
        {
            _accounts[id].Password = null;
            _accounts.Remove(id);
        }
    }

    public async Task SaveAsync(List<TaskDatabaseServer> servers, Func<CredentialInput, Task<CredentialSaveResult>> save)
    {
        KeepOnly(servers);
        foreach (var input in _accounts.Values)
        {
            if (input.Password is not null)
            {
                var saved = await save(input);
                input.Credential = saved.Credential;
                input.Password = null;
            }
        }
    }

    public void Clear() => KeepOnly([]);
}
