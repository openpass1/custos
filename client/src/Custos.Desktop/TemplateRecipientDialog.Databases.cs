using System.Globalization;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop;

internal sealed partial class TemplateRecipientDialog
{
    // The signed engine cannot be changed here. A fresh DTO carries only the local values for that engine.
    private void AddDatabase(TemplateDatabase slot)
    {
        string engine = slot.Engine;
        Items.Add(new InfoItem("database", slot.Slot, DbEngines.Title(engine)));
        if (engine == DbEngines.Sqlite)
        {
            var file = DatabasePathField(DesktopStrings.DbFile, folder: false);
            Items.Add(file);
            Items.Add(new NoteItem(DesktopStrings.DbSqliteHelp));
            _databases.Add(() =>
            {
                file.Error = LocalDatabasePathError(file.Text);
                if (!HasAccess || file.HasError)
                {
                    return null;
                }
                return new TemplateDatabaseBinding(slot.Slot, new TaskDatabaseServer
                {
                    Id = string.Empty, Engine = engine, DatabasePath = file.Text, AllDatabases = true,
                });
            });
            return;
        }

        var programs = DatabasePathField(Strings.DbBinDir.TrimEnd(':'), folder: true);
        var host = new TextItem(Strings.DbHost.TrimEnd(':'), width: 240) { Placeholder = "127.0.0.1" };
        var port = new NumberItem(Strings.DbPort.TrimEnd(':'), DbEngines.DefaultPort(engine), 1, 65535, 90);
        Items.Add(programs);
        Items.Add(new RowItem(host, port));
        string? help = engine switch
        {
            DbEngines.Firebird => DesktopStrings.DbFirebirdHelp,
            DbEngines.SqlServer => DesktopStrings.DbSqlServerHelp,
            DbEngines.Oracle => DesktopStrings.DbOracleHelp,
            DbEngines.MongoDb => DesktopStrings.DbMongoHelp,
            _ => null,
        };
        if (help is not null)
        {
            Items.Add(new NoteItem(help));
        }

        TextItem? service = null;
        TextItem? directory = null;
        TextItem? staging = null;
        if (engine == DbEngines.Oracle)
        {
            service = new TextItem(DesktopStrings.DbService);
            directory = new TextItem(DesktopStrings.DbDirectoryObject) { Help = DesktopStrings.DbDirectoryHelp };
            Items.Add(service);
            Items.Add(directory);
        }
        if (engine is DbEngines.SqlServer or DbEngines.Oracle)
        {
            staging = DatabasePathField(DesktopStrings.DbBackupFolder, folder: true);
            Items.Add(staging);
            Items.Add(new NoteItem(DesktopStrings.DbSharedPathHelp));
        }

        var account = new AccountPicker(_context, () => this, Strings.ColumnAccount);
        account.SetKind(CredentialKinds.Db, noneText: null);
        account.SelectionChanged += () => account.Choice.Error = null;
        var row = new RowItem(account.Choice, AccountButton(account, CredentialKinds.Db));
        CheckItem? withoutAccount = engine switch
        {
            DbEngines.SqlServer => new CheckItem(DesktopStrings.DbIntegratedAuth),
            DbEngines.MongoDb => new CheckItem(DesktopStrings.DbNoCredentials),
            _ when CustosEdition.IsLinux && DbEngines.IsSqlDump(engine) => new CheckItem(DesktopStrings.TemplateDatabaseLocal),
            _ => null,
        };
        if (withoutAccount is not null)
        {
            withoutAccount.OnChange = () =>
            {
                row.IsEnabled = !withoutAccount.On;
                account.Choice.Error = null;
                host.Error = null;
            };
            Items.Add(withoutAccount);
        }
        Items.Add(row);

        bool single = engine == DbEngines.Firebird;
        var selection = single ? new TextItem(DesktopStrings.DbFirebirdPath)
            : new TextItem(engine == DbEngines.Oracle ? DesktopStrings.DbSchemas : Strings.PageDatabases) { Multiline = true, Lines = 3 };
        Items.Add(selection);
        if (!single)
        {
            Items.Add(new NoteItem(DesktopStrings.TemplateDatabaseList));
        }
        _databases.Add(Read);

        TemplateDatabaseBinding? Read()
        {
            if (!HasAccess)
            {
                return null;
            }
            programs.Error = LocalDatabasePathError(programs.Text);
            host.Error = Uri.CheckHostName(host.Text) == UriHostNameType.Unknown
                || host.Text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '@' or '/' or '\\' or '=' or ';')
                ? DesktopStrings.TemplateDatabaseHost : null;
            port.Error = ushort.TryParse(port.Text, NumberStyles.None, CultureInfo.InvariantCulture, out ushort number)
                && number > 0 ? null : port.Range();
            if (staging is not null)
            {
                staging.Error = LocalDatabasePathError(staging.Text);
            }
            if (service is not null && directory is not null)
            {
                service.Error = service.Text.Length is 0 or > 255 || service.Text.Any(c =>
                    !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-' or '$' or '#')) ? Messages.DbOracleService : null;
                directory.Error = directory.Text.Length is 0 or > 128 || !char.IsAsciiLetter(directory.Text[0])
                    || directory.Text.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '$' or '#')) ? Messages.DbOracleService : null;
            }

            bool useLocal = withoutAccount?.On == true;
            string? id = useLocal ? null : account.SelectedId;
            // An account changed in another window must not silently stand in for the one displayed here.
            int index = account.Choice.Selected;
            account.Choice.Error = !useLocal && (string.IsNullOrWhiteSpace(id) || index < 0 || index >= account.Choice.Options.Count
                || _context.FindCredential(id) is not { Kind: CredentialKinds.Db } credential
                || credential.DisplayName != account.Choice.Options[index] || string.IsNullOrWhiteSpace(credential.User)
                || DbEngines.IsBinary(engine) && !credential.HasSecret)
                ? DesktopStrings.TemplateDatabaseAccount : null;
            if (useLocal && DbEngines.IsSqlDump(engine)
                && (!(host.Text.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Text is "127.0.0.1" or "::1" or "[::1]")
                    || DbEngines.IsMySqlFamily(engine) && number != DbEngines.DefaultPort(engine)))
            {
                host.Error = DesktopStrings.TemplateDatabaseLoopback;
            }

            var names = new List<string>();
            if (single)
            {
                selection.Error = selection.Text.Length == 0 || selection.Text != selection.Text.Trim()
                    || selection.Text.Any(char.IsControl) ? Messages.DbFirebirdSource : null;
            }
            else
            {
                names.AddRange(selection.Text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries));
                selection.Error = names.Count == 0 || names.Any(name => name != name.Trim() || name.Any(c => char.IsControl(c) || c is '*' or '?'))
                    || names.Distinct(StringComparer.Ordinal).Count() != names.Count ? DesktopStrings.TemplateDatabaseNames : null;
                if (!selection.HasError && DbEngines.IsSqlDump(engine) && names.Find(name => name.StartsWith('-')) is { } unsupported)
                {
                    selection.Error = Messages.Format(Messages.DbNameUnsupported, TransferReview.Literal(unsupported));
                }
            }
            if (programs.HasError || host.HasError || port.HasError || service?.HasError == true || directory?.HasError == true
                || staging?.HasError == true || account.Choice.HasError || selection.HasError)
            {
                return null;
            }
            var server = new TaskDatabaseServer
            {
                Id = string.Empty, Engine = engine, BinDir = programs.Text, Host = host.Text, Port = number,
                DatabasePath = single ? selection.Text : null, CredentialId = id,
                ServiceName = service?.Text, DirectoryObject = directory?.Text, BackupDirectory = staging?.Text,
                AllDatabases = single, Include = names,
            };
            if (DbProviderSettings.Problem(server) is { } invalid)
            {
                host.Error = invalid;
                return null;
            }
            return new TemplateDatabaseBinding(slot.Slot, server);
        }
    }

    private ButtonItem AccountButton(AccountPicker account, string kind)
    {
        return new ButtonItem("person_add", Strings.ButtonAddAccount, async () =>
        {
            // Separate, explicit creation via the account dialog. Never edit or replace the selected account.
            if (Busy || !HasAccess)
            {
                return;
            }
            Busy = true;
            Scroll.IsEnabled = Back.IsEnabled = false;
            try
            {
                if (await UnlockAsync() && await _context.AddCredentialAsync(this, kind) is { } saved && HasAccess)
                {
                    account.SelectedId = saved.Id;
                    account.Choice.Error = null;
                }
            }
            finally
            {
                Scroll.IsEnabled = Back.IsEnabled = true;
                Busy = false;
            }
        })
        {
            Failed = _ => account.Choice.Error = kind == CredentialKinds.Db
                ? DesktopStrings.TemplateDatabaseAccount : Strings.ErrorAccountRequired,
        };
    }

    private TextItem DatabasePathField(string label, bool folder)
    {
        TextItem field = null!;
        field = new TextItem(label)
        {
            ActionIcon = "folder_open",
            ActionTip = Strings.ButtonBrowse,
            Action = async () =>
            {
                string? start = LocalDatabasePathError(field.Text) is null ? field.Text : null;
                if (HasAccess && await PickBindingAsync(label, folder, start) is { } path && HasAccess && Items.Contains(field))
                {
                    field.Text = path;
                }
            },
        };
        return field;
    }

    private static string? LocalDatabasePathError(string path) =>
        !Path.IsPathFullyQualified(path) || path != path.Trim() || path.StartsWith("//", StringComparison.Ordinal)
        || BackupEngine.IsNetworkPath(path) || PathVariables.HasVariables(path)
        || path.Any(c => char.IsControl(c) || c is '%' or '*' or '?')
        || path.Replace('\\', '/').Split('/').Any(part => part is "." or ".." or "~"
            || part.EndsWith('.') || part.EndsWith(' ') || part.TrimEnd('$').Contains('$', StringComparison.Ordinal))
            ? DesktopStrings.TemplateDatabasePath : null;
}
