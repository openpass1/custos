using System.Text;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Gui;
using static Custos.Desktop.SnapshotWorkspace;

namespace Custos.Desktop;

internal sealed partial class ApplicationWizardDialog
{
    private readonly EditorContext? _presetContext;
    private readonly Func<ApplicationPresetRequest, Task<ApplicationPresetResult>>? _addPreset;
    private ApplicationWizardTemplate? _newPreset;

    private void PresetPage(EditorContext context, Func<ApplicationPresetRequest, Task<ApplicationPresetResult>> send)
    {
        string[] engines = [DbEngines.MariaDb, DbEngines.MySql, DbEngines.PostgreSql];
        var name = new TextItem(DesktopStrings.ApplicationPresetName);
        var engine = new ChoiceItem(DesktopStrings.DbEngine, [.. engines.Select(DbEngines.Title)], width: 185);
        var host = new ChoiceItem(Strings.DbHost.TrimEnd(':', ' '), ["127.0.0.1", "::1"], width: 150);
        var port = new NumberItem(Strings.DbPort.TrimEnd(':', ' '), 3306, 1, 65535, 100);
        var database = new TextItem(DesktopStrings.ApplicationDb);
        var account = new AccountPicker(context, () => this, Strings.ColumnAccount);
        account.SetKind(CredentialKinds.Db, Strings.AccountNone);
        engine.OnChange = () =>
        {
            port.Value = DbEngines.DefaultPort(engines[engine.Selected]);
            account.Choice.Error = null;
        };
        account.SelectionChanged += () => account.Choice.Error = null;
        port.OnChange = () => account.Choice.Error = null;
        var folders = new TextItem(Strings.PageDestinations) { Multiline = true, Lines = 3 };
        var pick = new ButtonItem("folder_open", Strings.ButtonBrowse, async () =>
        {
            var selected = await PickFoldersAsync(this, Strings.PageDestinations, null, multiple: true);
            if (selected.Count > 0)
            {
                if (selected.Count > 16 || selected.Any(path => path.Any(char.IsControl)))
                {
                    folders.Error = DesktopStrings.ApplicationPresetFolders;
                    return;
                }
                folders.Text = string.Join(Environment.NewLine, selected);
            }
        });
        Page(DesktopStrings.ApplicationPresetAdd, DesktopStrings.ApplicationPresetSave, Add, Search,
            new NoteItem(DesktopStrings.ApplicationPresetInfo), name, engine, new RowItem(host, port), database,
            account.Row, new NoteItem(DesktopStrings.ApplicationPresetAccount), folders, pick,
            new NoteItem(DesktopStrings.ApplicationPresetFolders));
        OkButton.IsDefault = false;

        async Task<bool> Add()
        {
            string type = engines[engine.Selected];
            string title = name.Text.Trim();
            name.Error = title.Length == 0 ? Strings.ErrorNameRequired
                : title.Any(char.IsControl) || Encoding.UTF8.GetByteCount(title) > 160 || title.StartsWith('-')
                    || Guid.TryParse(title, out _) ? DesktopStrings.ApplicationInvalidName : null;
            database.Error = WorkspaceDatabasePolicy.IsDatabaseName(type, database.Text)
                && database.Text.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.')
                ? null : DesktopStrings.ApplicationPresetDatabase;
            account.Choice.Error = account.SelectedId is null && (type == DbEngines.PostgreSql || port.Value == DbEngines.DefaultPort(type))
                ? DesktopStrings.ApplicationPresetChooseAccount : null;
            string[] paths = folders.Text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.TrimEnd('/')).ToArray();
            folders.Error = paths.Length is 0 or > 16 || paths.Distinct(StringComparer.Ordinal).Count() != paths.Length
                || paths.Any(path => !path.StartsWith('/') || path.Contains("//", StringComparison.Ordinal)
                    || path.Split('/').Any(piece => piece is "." or "..") || path.Any(char.IsControl)
                    || PathVariables.HasVariables(path) || Encoding.UTF8.GetByteCount(path) > 1024)
                ? DesktopStrings.ApplicationPresetFolders : null;
            if (name.HasError || database.HasError || account.Choice.HasError || folders.HasError || !port.IsValid)
            {
                return false;
            }
            var input = new ApplicationPresetSpec(title, type, host.Selected == 0 ? "127.0.0.1" : "::1",
                port.Value, database.Text, paths, account.SelectedId);
            try
            {
                var result = await send(new("add") { Spec = input });
                if (result is { Ok: true, Presets: [var saved] } && saved.Name == title && Guid.TryParseExact(saved.Id, "D", out _))
                {
                    _newPreset = saved;
                    Search();
                }
                else if (result.Code == "duplicate")
                {
                    name.Error = DesktopStrings.ApplicationPresetDuplicate;
                }
                else
                {
                    Problem(result.Code);
                }
            }
            catch (PasswordNotTypedException)
            {
                Problem("password");
            }
            catch (ServiceUnavailableException)
            {
                Problem("unavailable");
            }
            return false;
        }
    }
}
