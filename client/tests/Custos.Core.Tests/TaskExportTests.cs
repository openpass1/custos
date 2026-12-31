using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Agent;
using Custos.Core.Cloud;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Transfer;

namespace Custos.Core.Tests;

/// <summary>
/// Export of tasks to a file and its import on a reinstalled or another computer (section 9a): two configuration
/// stores stand for the old and the new Windows. Nothing here leaves the test folder.
/// </summary>
public sealed class TaskExportTests : IDisposable
{
    private const string ExportPassword = "correct horse battery";
    private const string SharePassword = "share-pw";
    private const string ArchivePassword = "archive-pw";
    private const string DriveToken = "refresh-token-1";

    private static readonly DateTimeOffset Now = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _temp = new();
    private readonly ConfigStore _old;
    private readonly ConfigStore _new;
    private readonly Credential _share;
    private readonly Credential _archive;
    private readonly Credential _db;
    private readonly Credential _key;
    private readonly Credential _drive;
    private readonly Credential _unused;
    private readonly TaskDefinition _docs;
    private readonly TaskDefinition _site;

    public TaskExportTests()
    {
        _old = new ConfigStore(_temp.Combine("old"), new ReversingProtector());
        _old.Load();
        _new = new ConfigStore(_temp.Combine("new"), new ReversingProtector());
        _new.Load();

        _share = _old.SaveCredential(new Credential { User = "backup-user", Domain = "EXAMPLE" }, SharePassword);
        _archive = _old.SaveCredential(new Credential { Kind = CredentialKinds.ArchivePassword, User = "Archive password: Docs" }, ArchivePassword);
        _db = _old.SaveCredential(new Credential { Kind = CredentialKinds.Db, User = "root" }, null);
        _key = _old.CreateSshKey("custos@vps.example.org", "custos@OLD-PC");
        _drive = _old.SaveCloudAccount(null, CredentialKinds.GDrive, "backup@example.org", DriveToken, "own-app");
        _unused = _old.SaveCredential(new Credential { User = "nobody" }, "unused-pw");
        _old.SaveCloudApps(new CloudAppsFile
        {
            Gdrive = new CloudApp { ClientId = "own-app", ClientSecret = "own-secret" },
            Dropbox = new CloudApp { ClientId = "another-app" },
        });

        _docs = _old.SaveTask(new TaskDefinition
        {
            Name = "Docs",
            Sources = [new TaskSource { Path = @"C:\Data" }],
            Destinations = [new TaskDestination { Kind = DestinationKinds.Unc, Path = @"\\nas\backup", CredentialId = _share.Id }],
            DbServers = [new TaskDatabaseServer { Engine = DbEngines.MySql, BinDir = @"C:\db\bin", CredentialId = _db.Id }],
            Archive = new ArchiveOptions { Format = ArchiveFormats.Zip, Encrypt = true, PasswordCredentialId = _archive.Id },
        }, null, "local:a", Now).Saved;
        _site = _old.SaveTask(new TaskDefinition
        {
            Name = "Site",
            Sources = [new TaskSource { Kind = SourceKinds.Ssh, Host = "vps.example.org", User = "custos", CredentialId = _key.Id }],
            Destinations = [new TaskDestination { Kind = DestinationKinds.GDrive, Path = "site", CredentialId = _drive.Id }],
        }, null, "local:a", Now).Saved;
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_file_without_a_password_holds_the_tasks_and_their_accounts_but_no_secrets()
    {
        var file = Export(password: null);
        string json = Encoding.UTF8.GetString(TaskExport.Serialize(file));

        Assert.Null(file.Secrets);
        Assert.Equal([_docs.Id, _site.Id], file.Tasks.Select(t => t.Id));
        Assert.Equal(
            new[] { _share.Id, _archive.Id, _db.Id, _key.Id, _drive.Id }.Order(),
            file.Credentials.Select(c => c.Id).Order());
        Assert.DoesNotContain(_unused.Id, json, StringComparison.Ordinal);
        foreach (string secret in new[] { SharePassword, ArchivePassword, DriveToken, "own-secret", "secret_dpapi" })
        {
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        }

        var read = TaskExport.Read(Encoding.UTF8.GetBytes(json));
        Assert.Equal("OLD-PC", read.Computer);
        Assert.Equal(Now, read.ExportedAt);
        Assert.Equal(_key.PublicKey, read.Credentials.Single(c => c.Id == _key.Id).PublicKey);
    }

    [Fact]
    public void Helper_permissions_and_keys_are_refused_even_when_exporting_directly()
    {
        string grant = Guid.NewGuid().ToString("N");
        var key = _old.CreateSshKey("helper@vps.example.org", "custos2-" + grant);
        var helper = _site.Clone();
        helper.Sources[0].SnapshotGrantId = grant;
        helper.Sources[0].CredentialId = key.Id;
        var credentials = _old.GetCredentials();
        void Reject(TaskDefinition task)
        {
            var error = Assert.Throws<ExportException>(() => TaskExport.Create([_docs, task], credentials,
                _ => throw new InvalidOperationException("Credentials must not be read."), null, ExportPassword, "old", Now));
            Assert.Equal(Messages.HelperLocalOnly, error.Message);
        }

        Reject(helper);
        helper.Sources[0].SnapshotGrantId = null;
        Reject(helper); // A referenced Helper key still belongs to the old machine.
        helper.Sources[0].CredentialId = _key.Id;
        helper.Sources[0].SnapshotGrantId = "";
        Reject(helper); // Even an empty grant is never a Bash task.

        var file = TaskExport.Create([_site], credentials, null, null, null, "old", Now, allAccounts: true);
        var bash = TaskExport.Read(TaskExport.Serialize(file));
        Assert.Equal(_key.Id, Assert.Single(Assert.Single(bash.Tasks).Sources).CredentialId);
        Assert.DoesNotContain(bash.Credentials, account => account.Id == key.Id);

        void RejectFile()
        {
            Assert.Equal(Messages.HelperLocalOnly, Assert.Throws<ExportException>(() => TaskExport.Serialize(file)).Message);
            byte[] incoming = JsonSerializer.SerializeToUtf8Bytes(file, ConfigJsonContext.Default.ExportFile);
            Assert.Equal(Messages.HelperLocalOnly, Assert.Throws<ExportException>(() => TaskExport.Read(incoming)).Message);
        }
        file.Tasks[0].Sources[0].SnapshotGrantId = grant;
        RejectFile();
        file.Tasks[0].Sources[0].SnapshotGrantId = null;
        file.Credentials.Add(key);
        RejectFile();
    }

    [Fact]
    public void The_secrets_open_only_with_the_export_password()
    {
        var file = TaskExport.Read(TaskExport.Serialize(Export(ExportPassword)));
        string json = Encoding.UTF8.GetString(TaskExport.Serialize(file));
        Assert.DoesNotContain(SharePassword, json, StringComparison.Ordinal);
        Assert.DoesNotContain(DriveToken, json, StringComparison.Ordinal);

        var secrets = TaskExport.Open(file, ExportPassword);

        Assert.Equal(SharePassword, secrets.Credentials[_share.Id]);
        Assert.Equal(ArchivePassword, secrets.Credentials[_archive.Id]);
        Assert.Equal(DriveToken, secrets.Credentials[_drive.Id]);
        Assert.Equal(_old.GetPassword(_key.Id), secrets.Credentials[_key.Id]);
        Assert.False(secrets.Credentials.ContainsKey(_db.Id));
        Assert.False(secrets.Credentials.ContainsKey(_unused.Id));

        // Only the own application that issued an exported token goes along.
        Assert.Equal("own-secret", secrets.CloudApps?.Gdrive?.ClientSecret);
        Assert.Null(secrets.CloudApps?.Dropbox);

        var wrong = Assert.Throws<ExportException>(() => TaskExport.Open(file, "wrong password"));
        Assert.True(wrong.IsWrongPassword);
    }

    [Fact]
    public void A_short_export_password_is_refused() =>
        Assert.Throws<ExportException>(() => Export(new string('x', TaskExport.MinPasswordLength - 1)));

    [Fact]
    public void A_changed_secret_part_does_not_open()
    {
        var file = Export(ExportPassword);
        byte[] data = Convert.FromBase64String(file.Secrets!.Data);
        data[3] ^= 1;
        file.Secrets.Data = Convert.ToBase64String(data);

        var error = Assert.Throws<ExportException>(() => TaskExport.Open(file, ExportPassword));
        Assert.True(error.IsWrongPassword);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json at all")]
    [InlineData("{11//\nName=Documents\n//11}")]
    [InlineData("""{"format":"custos-tasks","version":2,"tasks":[]}""")]
    [InlineData("""{"format":"custos-tasks","version":1,"tasks":[{"events":{"pre":[null]}}]}""")]
    [InlineData("""{"format":"custos-tasks","version":1,"tasks":[{"sources":null}]}""")]
    [InlineData("""{"format":"custos-tasks","version":1,"tasks":[{"sources":[{"path":null}]}]}""")]
    [InlineData("""{"format":"custos-tasks","version":1,"tasks":[{"destinations":[{"path":null}]}]}""")]
    [InlineData("""{"format":"custos-tasks","version":1,"tasks":[{"db_servers":[{"bin_dir":null}]}]}""")]
    [InlineData("""{"format":"custos-tasks","version":1,"tasks":[{"id":"a"},{"id":"A"}]}""")]
    [InlineData("""{"format":"custos-tasks","version":1,"credentials":[{"id":"a"},{"id":"A"}]}""")]
    public void Other_files_are_refused(string text) =>
        Assert.Throws<ExportException>(() => TaskExport.Read(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void A_file_whose_task_refers_to_a_missing_account_is_refused()
    {
        var node = JsonNode.Parse(TaskExport.Serialize(Export(password: null)))!;
        var accounts = node["credentials"]!.AsArray();
        accounts.Remove(accounts.First(a => (string?)a!["id"] == _share.Id));

        Assert.Throws<ExportException>(() => TaskExport.Read(Encoding.UTF8.GetBytes(node.ToJsonString())));
    }

    [Fact]
    public void Used_accounts_include_the_archive_password_and_database_servers() =>
        Assert.Equal(new[] { _share.Id, _archive.Id, _db.Id }.Order(), TaskExport.UsedCredentialIds([_docs]).Order());

    [Fact]
    public void With_passwords_a_reinstalled_computer_gets_everything_back()
    {
        var file = TaskExport.Read(TaskExport.Serialize(Export(ExportPassword)));
        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), _new.GetTasks(), _new.GetCredentials());

        Assert.All(plan.Items, i => Assert.Empty(i.Remarks));
        Assert.Empty(plan.AccountsToAsk(plan.Items));

        var build = plan.Build(plan.Items, Empty, Empty, keepEnabled: true);
        Assert.Empty(build.SwitchedOff);
        Assert.True(build.Request.KeepIds);
        Assert.Equal("own-app", build.Request.CloudApps?.Gdrive?.ClientId);
        var changes = Import(_new, build);

        // The same ids: «Restore» finds the sets the tasks made before, retention keeps managing them.
        Assert.All(changes, c => Assert.Null(c.Previous));
        Assert.Equal([_docs.Id, _site.Id], _new.GetTasks().Select(t => t.Id));
        Assert.All(_new.GetTasks(), t => Assert.True(t.Enabled));
        Assert.Equal(SharePassword, _new.GetPassword(_share.Id));
        Assert.Equal(ArchivePassword, _new.GetPassword(_archive.Id));
        Assert.Equal(DriveToken, _new.GetPassword(_drive.Id));
        Assert.Equal("own-app", _new.GetCredential(_drive.Id)!.ClientId);
        Assert.Equal(_old.GetSshKey(_key.Id), _new.GetSshKey(_key.Id));
        Assert.Equal(_key.PublicKey, _new.GetCredential(_key.Id)!.PublicKey);
        Assert.Null(_new.GetPassword(_db.Id));
    }

    [Fact]
    public void Without_passwords_the_import_asks_for_them_and_switches_off_what_still_lacks()
    {
        var file = TaskExport.Read(TaskExport.Serialize(Export(password: null)));
        var plan = new TaskImport(file, null, _new.GetTasks(), _new.GetCredentials());

        Assert.Equal(
            [ImportRemarkCodes.ArchivePasswordMissing, ImportRemarkCodes.PasswordMissing],
            plan.Items[0].Remarks.Select(r => r.Code).Order());
        Assert.Equal(
            [ImportRemarkCodes.CloudMissing, ImportRemarkCodes.SshKeyMissing],
            plan.Items[1].Remarks.Select(r => r.Code).Order());

        // Typed are only passwords; the database account had none, keys and cloud accounts are made again here.
        var asked = plan.AccountsToAsk(plan.Items);
        Assert.Equal(new[] { _share.Id, _archive.Id }.Order(), asked.Select(a => a.Credential.Id).Order());
        Assert.Equal(["Docs"], asked.Single(a => a.Credential.Id == _share.Id).TaskNames);

        var typed = new Dictionary<string, string> { [_share.Id] = SharePassword, [_archive.Id] = string.Empty };
        var build = plan.Build(plan.Items, typed, Empty, keepEnabled: true);
        Assert.Equal(["Docs", "Site"], build.SwitchedOff);
        Import(_new, build);

        Assert.All(_new.GetTasks(), t => Assert.False(t.Enabled));
        Assert.Equal(SharePassword, _new.GetPassword(_share.Id));
        Assert.False(_new.GetCredential(_archive.Id)!.HasSecret);
        Assert.False(_new.GetCredential(_key.Id)!.HasSecret);
        Assert.Equal(_key.PublicKey, _new.GetCredential(_key.Id)!.PublicKey);
        Assert.False(_new.GetCredential(_drive.Id)!.HasSecret);

        // Typed later in the editor, the archive password fills the account the task already points to.
        _new.SaveCredential(_new.GetCredential(_archive.Id)!, ArchivePassword);
        Assert.Equal(ArchivePassword, _new.GetPassword(_archive.Id));
    }

    [Fact]
    public void A_file_not_opened_yet_says_so_instead_of_saying_the_passwords_are_missing()
    {
        var file = TaskExport.Read(TaskExport.Serialize(Export(ExportPassword)));
        var plan = new TaskImport(file, null, _new.GetTasks(), _new.GetCredentials());

        Assert.True(plan.SecretsLocked);
        Assert.All(plan.Items, i => Assert.Equal(ImportRemarkCodes.SecretsLocked, Assert.Single(i.Remarks).Code));

        // Declined, the passwords can still be typed as for a file without them.
        Assert.Equal(new[] { _share.Id, _archive.Id }.Order(), plan.AccountsToAsk(plan.Items).Select(a => a.Credential.Id).Order());

        var opened = new TaskImport(file, TaskExport.Open(file, ExportPassword), _new.GetTasks(), _new.GetCredentials());
        Assert.False(opened.SecretsLocked);
        Assert.All(opened.Items, i => Assert.Empty(i.Remarks));
    }

    [Fact]
    public void With_all_accounts_the_ones_without_a_task_move_too()
    {
        var unusedKey = _old.CreateSshKey("custos@old.example.org", "custos@OLD-PC");
        var file = TaskExport.Read(TaskExport.Serialize(TaskExport.Create(
            [_docs], _old.GetCredentials(), _old.GetPassword, _old.GetCloudApps(), ExportPassword, "OLD-PC", Now, allAccounts: true)));

        // Every account of the settings goes, the Site task's cloud account included; a key or archive password
        // without its task does not.
        Assert.Contains(file.Credentials, c => c.Id == _unused.Id);
        Assert.Contains(file.Credentials, c => c.Id == _drive.Id);
        Assert.DoesNotContain(file.Credentials, c => c.Id == unusedKey.Id || c.Id == _key.Id);

        // Here: one of them is stored already under its own id, as the same user.
        _new.SaveCloudAccount(null, CredentialKinds.GDrive, "BACKUP@example.org", "other-token", "other-app");
        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), _new.GetTasks(), _new.GetCredentials());
        Assert.Equal([_unused.Id], plan.SpareAccounts.Select(c => c.Id));

        Import(_new, plan.Build(plan.Items, Empty, Empty));
        Assert.Null(_new.GetCredential(_unused.Id));

        Import(_new, plan.Build([], Empty, Empty, spare: true));
        Assert.Equal("unused-pw", _new.GetPassword(_unused.Id));
        Assert.Null(_new.GetCredential(_drive.Id));
        Assert.Single(_new.GetCredentials(), c => c.Kind == CredentialKinds.GDrive);
    }

    [Fact]
    public void A_task_that_only_misses_a_typed_password_stays_on_once_it_is_typed()
    {
        var file = TaskExport.Read(TaskExport.Serialize(Export(password: null, _docs)));
        var plan = new TaskImport(file, null, [], []);

        var build = plan.Build(plan.Items, new Dictionary<string, string> { [_share.Id] = SharePassword, [_archive.Id] = ArchivePassword }, Empty,
            keepEnabled: true);

        Assert.Empty(build.SwitchedOff);
        Assert.True(Assert.Single(build.Request.Tasks).Enabled);
    }

    [Fact]
    public void A_task_already_here_is_replaced_and_the_accounts_here_are_kept()
    {
        var file = TaskExport.Read(TaskExport.Serialize(Export(password: null)));
        file.Tasks[0].Comment = "from the file";
        var plan = new TaskImport(file, null, _old.GetTasks(), _old.GetCredentials());

        Assert.All(plan.Items, i => Assert.NotNull(i.Here));
        Assert.All(plan.Items, i => Assert.Equal(ImportRemarkCodes.Replaces, Assert.Single(i.Remarks).Code));
        Assert.Empty(plan.AccountsToAsk(plan.Items));

        var build = plan.Build(plan.Items, Empty, Empty);
        Assert.Empty(build.Request.Credentials);
        Assert.Empty(build.SwitchedOff);
        var changes = Import(_old, build);

        Assert.All(changes, c => Assert.NotNull(c.Previous));
        var tasks = _old.GetTasks();
        Assert.Equal([_docs.Id, _site.Id], tasks.Select(t => t.Id));
        Assert.Equal("from the file", tasks[0].Comment);
        Assert.Equal(2, tasks[0].Revision);
        Assert.Equal(SharePassword, _old.GetPassword(_share.Id));
    }

    [Fact]
    public void An_account_here_without_a_password_takes_the_one_from_the_file()
    {
        _new.Import([], [(_share, null)], "local:b", Now, keepIds: true);
        var file = TaskExport.Read(TaskExport.Serialize(Export(ExportPassword, _docs)));
        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), _new.GetTasks(), _new.GetCredentials());

        Import(_new, plan.Build(plan.Items, Empty, Empty));

        Assert.Equal(SharePassword, _new.GetPassword(_share.Id));
        Assert.Single(_new.GetCredentials(), c => c.Id == _share.Id);
    }

    [Fact]
    public void A_protected_file_cannot_fill_a_different_local_login_with_its_password()
    {
        var local = new Credential { Id = _share.Id, User = "local-user", Domain = _share.Domain };
        _new.Import([], [(local, null)], "local:b", Now, keepIds: true);
        var file = TaskExport.Read(TaskExport.Serialize(Export(ExportPassword, _docs)));
        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), _new.GetTasks(), _new.GetCredentials());
        var build = plan.Build(plan.Items, Empty, Empty, keepEnabled: true);
        Import(_new, build);

        _new.Load();
        Assert.False(_new.GetCredential(local.Id)!.HasSecret);
        Assert.Null(_new.GetPassword(local.Id));
        Assert.False(Assert.Single(_new.GetTasks()).Enabled);
        Assert.DoesNotContain(build.Request.Credentials, c => c.Credential.Id == local.Id);
        Assert.Equal(local.DisplayName, Assert.Single(plan.AccountsToAsk(plan.Items)).Credential.DisplayName);
        Assert.Equal(ArchivePassword, _new.GetPassword(_archive.Id));
    }

    [Fact]
    public void The_service_rejects_an_older_client_supplying_a_different_login_for_a_missing_secret()
    {
        var local = new Credential { Id = _share.Id, User = "local-user", Domain = _share.Domain };
        _new.Import([], [(local, null)], "local:b", Now, keepIds: true);
        long revision = _new.ConfigRevision;
        var error = Assert.Throws<ConfigException>(() => _new.Import([], [(_archive, ArchivePassword), (_share, SharePassword)],
            "local:b", Now, keepIds: true));

        Assert.True(error.IsConflict);
        _new.Load();
        Assert.Equal(revision, _new.ConfigRevision);
        Assert.Null(_new.GetCredential(_archive.Id));
        Assert.Null(_new.GetPassword(local.Id));
    }

    [Fact]
    public void A_different_domain_needs_the_local_password_even_when_the_file_is_open()
    {
        const string typed = "for-the-local-domain";
        var local = new Credential { Id = _share.Id, User = _share.User, Domain = "OTHER" };
        _new.Import([], [(local, null)], "local:b", Now, keepIds: true);
        _new.SaveCredential(new Credential { User = local.User, Domain = local.Domain }, "another-account");
        var file = TaskExport.Read(TaskExport.Serialize(Export(ExportPassword, _docs)));
        var locked = new TaskImport(file, null, [], _new.GetCredentials());
        Assert.Contains(Assert.Single(locked.Items).Remarks, r => r.Code == ImportRemarkCodes.PasswordMissing && r.Argument == local.DisplayName);

        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), [], _new.GetCredentials());
        var ask = Assert.Single(plan.AccountsToAsk(plan.Items));
        Assert.Equal(local.DisplayName, ask.Credential.DisplayName);
        Assert.Null(ask.Similar);
        var build = plan.Build(plan.Items, new Dictionary<string, string> { [ask.Credential.Id] = typed }, Empty, keepEnabled: true);
        var input = Assert.Single(build.Request.Credentials, c => c.Credential.Id == local.Id);
        Assert.Equal(local.DisplayName, input.Credential.DisplayName);
        Assert.Equal(typed, input.Password);
        Import(_new, build);
        Assert.Equal(typed, _new.GetPassword(local.Id));
        Assert.True(Assert.Single(_new.GetTasks()).Enabled);
        Assert.Equal(SharePassword, _old.GetPassword(_share.Id));
    }

    [Fact]
    public void Existing_local_secrets_survive_an_id_collision_without_a_password_prompt()
    {
        var local = new Credential { Id = _share.Id, User = "another-user", Domain = _share.Domain };
        _new.Import([], [(local, "local-secret")], "local:b", Now, keepIds: true);
        var file = Export(ExportPassword, _docs);
        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), [], _new.GetCredentials());
        Assert.Single(Assert.Single(plan.Items).LocalAccounts);
        Assert.Empty(plan.AccountsToAsk(plan.Items));
        var build = plan.Build(plan.Items, Empty, Empty);
        Assert.DoesNotContain(build.Request.Credentials, c => c.Credential.Id == local.Id);
        Import(_new, build);
        Assert.Equal("local-secret", _new.GetPassword(local.Id));
    }

    [Fact]
    public void A_different_ssh_key_or_cloud_app_cannot_receive_the_original_secret()
    {
        var key = new Credential { Id = _key.Id, Kind = _key.Kind, User = _key.User, PublicKey = "another-key" };
        var drive = new Credential { Id = _drive.Id, Kind = _drive.Kind, User = _drive.User, ClientId = "other-app" };
        _new.Import([], [(key, null), (drive, null)], "local:b", Now, keepIds: true);
        var file = Export(ExportPassword, _site);
        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), [], _new.GetCredentials());
        Assert.Equal(2, Assert.Single(plan.Items).LocalAccounts.Count);
        Assert.Empty(plan.AccountsToAsk(plan.Items));
        var typed = new Dictionary<string, string> { [key.Id] = "not-a-key", [drive.Id] = "not-a-token" };
        var build = plan.Build(plan.Items, typed, Empty, keepEnabled: true);
        Assert.Empty(build.Request.Credentials);
        Assert.Null(build.Request.CloudApps);
        Assert.False(Assert.Single(build.Request.Tasks).Enabled);
        Assert.True(Assert.Throws<ConfigException>(() => _new.Import([], [(_drive, DriveToken)], "local:b", Now, keepIds: true)).IsConflict);
        Assert.True(Assert.Throws<ConfigException>(() => _new.Import([], [(_key, _old.GetPassword(_key.Id))], "local:b", Now, keepIds: true)).IsConflict);
        Assert.Null(_new.GetPassword(key.Id));
        Assert.Null(_new.GetPassword(drive.Id));
    }

    [Fact]
    public void A_case_sensitive_server_login_cannot_receive_the_secret_of_a_similar_login()
    {
        var incoming = new Credential { Kind = CredentialKinds.Sftp, User = "Backup", HasSecret = true };
        var local = new Credential { Kind = incoming.Kind, Id = incoming.Id, User = "backup" };
        _new.Import([], [(local, null)], "local:b", Now, keepIds: true);
        var task = new TaskDefinition
        {
            Name = "Files", Destinations = [new TaskDestination { Kind = DestinationKinds.Sftp, CredentialId = incoming.Id }],
        };
        var file = TaskExport.Create([task], [incoming], _ => SharePassword, null, ExportPassword, "OLD-PC", Now);
        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), [], _new.GetCredentials());
        Assert.Equal(local.User, Assert.Single(plan.AccountsToAsk(plan.Items)).Credential.User);
        var build = plan.Build(plan.Items, Empty, Empty, keepEnabled: true);
        Assert.Empty(build.Request.Credentials);
        Assert.False(Assert.Single(build.Request.Tasks).Enabled);
        Assert.True(Assert.Throws<ConfigException>(() => _new.Import([], [(incoming, SharePassword)], "local:b", Now, keepIds: true)).IsConflict);
        Assert.Null(_new.GetPassword(local.Id));
    }

    [Fact]
    public void Old_clients_omitting_credentials_cannot_bind_an_sftp_task_to_a_stored_ftp_password()
    {
        var incoming = new Credential { Kind = CredentialKinds.Sftp, User = "backup" };
        var local = new Credential { Kind = CredentialKinds.Ftp, Id = incoming.Id, User = incoming.User };
        _new.Import([], [(local, "ftp-secret")], "local:b", Now, keepIds: true);
        var task = new TaskDefinition
        {
            Name = "Files", Sources = [new TaskSource { Path = "/srv/files" }],
            Destinations = [new TaskDestination { Kind = DestinationKinds.Sftp, Host = "test.invalid", Path = "/backup", CredentialId = incoming.Id }],
        };
        var file = TaskExport.Create([task], [incoming], null, null, null, "OLD-PC", Now);
        var plan = new TaskImport(file, null, [], _new.GetCredentials());
        Assert.True(Assert.Single(plan.Items).IncompatibleAccount);
        Assert.Throws<ExportException>(() => plan.Build(plan.Items, Empty, Empty));
        Assert.True(Assert.Throws<ConfigException>(() => _new.Import([task], [], "local:b", Now, keepIds: true)).IsConflict);
        Assert.Empty(_new.GetTasks());
        Assert.Equal("ftp-secret", _new.GetPassword(local.Id));

        // FTP and FTPS deliberately share a credential kind.
        task.Destinations[0].Kind = DestinationKinds.Ftps;
        Assert.Single(_new.Import([task], [], "local:b", Now, keepIds: true));
    }

    [Fact]
    public void A_cleared_public_secret_flag_cannot_bypass_the_login_check()
    {
        var file = Export(ExportPassword, _docs);
        var incoming = file.Credentials.Single(c => c.Id == _share.Id);
        incoming.HasSecret = false;
        var local = new Credential { Id = incoming.Id, User = "local-user" };
        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), [], [local]);
        Assert.Equal(local.DisplayName, Assert.Single(plan.AccountsToAsk(plan.Items)).Credential.DisplayName);
        var build = plan.Build(plan.Items, Empty, Empty, keepEnabled: true);
        Assert.DoesNotContain(build.Request.Credentials, c => c.Credential.Id == local.Id);
        Assert.False(Assert.Single(build.Request.Tasks).Enabled);
    }

    [Fact]
    public void The_review_and_password_prompt_show_the_actual_local_login_when_the_id_matches()
    {
        var local = new Credential { Id = _share.Id, User = "local-user", Domain = "LOCAL" };
        _new.Import([], [(local, null)], "local:b", Now, keepIds: true);
        var plan = new TaskImport(Export(null, _docs), null, _new.GetTasks(), _new.GetCredentials());
        var item = Assert.Single(plan.Items);
        var collision = Assert.Single(item.LocalAccounts);
        Assert.Equal(_share.DisplayName, collision.Incoming.DisplayName);
        Assert.Equal(local.DisplayName, collision.Local.DisplayName);
        var prompt = plan.AccountsToAsk(plan.Items).Single(c => c.Credential.Id == _share.Id);
        Assert.Equal(local.DisplayName, prompt.Credential.DisplayName);
        Assert.Contains(item.Remarks, remark => remark.Argument == local.DisplayName);
        Import(_new, plan.Build(plan.Items, new Dictionary<string, string> { [local.Id] = SharePassword }, Empty));
        Assert.Equal(local.DisplayName, _new.GetCredential(local.Id)?.DisplayName);
        Assert.Equal(SharePassword, _new.GetPassword(local.Id));
    }

    [Fact]
    public void A_similar_account_here_can_be_used_instead_of_typing_a_password()
    {
        var here = _new.SaveCredential(new Credential { User = "BACKUP-USER", Domain = "example" }, "stored-pw");
        var file = TaskExport.Read(TaskExport.Serialize(Export(password: null, _docs)));
        var plan = new TaskImport(file, null, _new.GetTasks(), _new.GetCredentials());

        var share = plan.AccountsToAsk(plan.Items).Single(a => a.Credential.Id == _share.Id);
        Assert.Equal(here.Id, share.Similar?.Id);
        Assert.Null(plan.AccountsToAsk(plan.Items).Single(a => a.Credential.Id == _archive.Id).Similar);

        var build = plan.Build(plan.Items, new Dictionary<string, string> { [_archive.Id] = ArchivePassword },
            new Dictionary<string, string> { [_share.Id] = here.Id }, keepEnabled: true);
        Import(_new, build);

        Assert.Equal(here.Id, _new.GetTasks().Single().Destinations[0].CredentialId);
        Assert.DoesNotContain(_new.GetCredentials(), c => c.Id == _share.Id);
        Assert.True(_new.GetTasks().Single().Enabled);
    }

    [Fact]
    public void A_selected_local_account_can_share_its_id_with_an_unrelated_account_of_an_unselected_task()
    {
        var local = new Credential { Id = _drive.Id, User = _share.User, Domain = _share.Domain };
        _new.Import([], [(local, "stored-pw")], "local:b", Now, keepIds: true);
        var plan = new TaskImport(Export(null), null, [], _new.GetCredentials());
        var selected = plan.Items.Where(i => i.Task.Id == _docs.Id).ToList();
        var share = plan.AccountsToAsk(selected).Single(a => a.Credential.Id == _share.Id);
        Assert.Equal(local.Id, share.Similar?.Id);
        Assert.Contains(plan.Items, i => i.Task.Id == _site.Id && i.IncompatibleAccount);

        var build = plan.Build(selected, new Dictionary<string, string> { [_archive.Id] = ArchivePassword },
            new Dictionary<string, string> { [_share.Id] = local.Id }, keepEnabled: true);
        Import(_new, build);

        Assert.Equal(local.Id, Assert.Single(_new.GetTasks()).Destinations[0].CredentialId);
        Assert.Equal("stored-pw", _new.GetPassword(local.Id));
        Assert.DoesNotContain(_new.GetCredentials(), c => c.Id == _share.Id);
    }

    [Fact]
    public void Without_keeping_ids_an_import_never_replaces_anything()
    {
        var changes = _old.Import([_docs], [], "local:a", Now);

        Assert.NotEqual(_docs.Id, Assert.Single(changes).Saved.Id);
        Assert.Equal(3, _old.GetTasks().Count);
        Assert.Throws<ConfigException>(() => _old.Import([], [(_share, "x")], "local:a", Now));
    }

    [Fact]
    public void The_password_protects_secrets_but_the_task_can_be_read_and_edited_before_import()
    {
        _docs.Comment = "private-note";
        _docs.Events.Pre.Add(new TaskEvent { Command = "program-name", Args = "private-argument" });
        var file = Export(ExportPassword, _docs);
        string json = Encoding.UTF8.GetString(TaskExport.Serialize(file));
        foreach (string marker in new[] { _docs.Comment, "program-name", "private-argument", _share.User, "OLD-PC" })
        {
            Assert.Contains(marker, json, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(SharePassword, json, StringComparison.Ordinal);

        var changed = TaskExport.Read(Encoding.UTF8.GetBytes(json.Replace("program-name", "edited-command", StringComparison.Ordinal)));
        var secrets = TaskExport.Open(changed, ExportPassword);
        var plan = new TaskImport(changed, secrets, [], []);
        var build = plan.Build(plan.Items, Empty, Empty);
        var task = Assert.Single(build.Request.Tasks);
        Assert.False(task.Enabled);
        Assert.Equal("edited-command", Assert.Single(task.Events.Pre).Command);
        Assert.True(changed.Tasks[0].Enabled);
        Assert.True(Assert.Single(plan.Build(plan.Items, Empty, Empty, keepEnabled: true).Request.Tasks).Enabled);
        changed.Tasks[0].Enabled = false;
        Assert.False(Assert.Single(plan.Build(plan.Items, Empty, Empty, keepEnabled: true).Request.Tasks).Enabled);
    }

    [Fact]
    public void A_cloud_app_is_only_moved_with_its_selected_account()
    {
        var file = TaskExport.Create([_docs], _old.GetCredentials(), _old.GetPassword, _old.GetCloudApps(),
            ExportPassword, "OLD-PC", Now, allAccounts: true);
        var plan = new TaskImport(file, TaskExport.Open(file, ExportPassword), [], []);
        var ordinary = plan.Build(plan.Items, Empty, Empty).Request;
        Assert.Null(ordinary.CloudApps);
        Assert.DoesNotContain(ordinary.Credentials, c => c.Credential.Id == _drive.Id);
        var whole = plan.Build(plan.Items, Empty, Empty, spare: true).Request;
        Assert.Equal("own-secret", whole.CloudApps?.Gdrive?.ClientSecret);
        Assert.Contains(whole.Credentials, c => c.Credential.Id == _drive.Id && c.Password == DriveToken);
    }

    [Fact]
    public void A_stale_review_cannot_overwrite_a_local_edit_or_export_other_accounts()
    {
        long revision = _old.ConfigRevision;
        var plan = new TaskImport(Export(null), null, _old.GetTasks(), _old.GetCredentials(), revision);
        var build = plan.Build(plan.Items, Empty, Empty);
        Assert.Equal(revision, build.Request.ExpectedConfigRevision);
        _docs.Comment = "local edit";
        _old.SaveTask(_docs, _docs.Revision, "local:a", Now);
        Assert.True(Assert.Throws<ConfigException>(() => Import(_old, build)).IsConflict);
        Assert.True(Assert.Throws<ConfigException>(() => _old.GetExportSelection([_docs.Id], true, revision)).IsConflict);
        Assert.Equal(_docs.Comment, _old.GetTask(_docs.Id)?.Comment);
        Assert.Single(_old.GetExportSelection([_docs.Id], false, _old.ConfigRevision).Tasks);
    }

    [Fact]
    public void The_queue_stamp_changes_only_on_import_and_stays_out_of_the_file_and_pipe()
    {
        var plan = new TaskImport(Export(null), null, _old.GetTasks(), _old.GetCredentials(), _old.ConfigRevision);
        var queued = new QueuedRun { TaskId = _docs.Id, Trigger = RunTriggers.Manual, ImportStamp = _docs.ImportStamp };
        Import(_old, plan.Build(plan.Items, Empty, Empty));
        var replaced = _old.GetTask(_docs.Id)!;
        Assert.False(replaced.Enabled);
        Assert.NotEqual(queued.ImportStamp, replaced.ImportStamp);
        var queue = new PendingRuns();
        Assert.True(queue.TryEnqueue(queued));
        Assert.True(queue.Remove(replaced.Id, beforeImport: replaced.ImportStamp));
        Assert.True(queue.TryEnqueue(queued));
        var fresh = new QueuedRun { TaskId = replaced.Id, Trigger = RunTriggers.Manual, ImportStamp = replaced.ImportStamp };
        Assert.True(queue.TryEnqueue(fresh));
        Assert.False(queue.Remove(replaced.Id, beforeImport: replaced.ImportStamp));
        Assert.False(queue.TryEnqueue(queued));
        Assert.Same(fresh, queue.TryDequeue(_ => 0));
        Assert.Equal(0, queue.Count);
        Assert.Equal(replaced.ImportStamp, _old.GetTasks()[0].ImportStamp);
        var edited = _old.SaveTask(replaced, replaced.Revision, "local:a", Now).Saved;
        Assert.Equal(replaced.ImportStamp, edited.ImportStamp);
        Assert.DoesNotContain("import_stamp", Encoding.UTF8.GetString(TaskExport.Serialize(Export(null))), StringComparison.Ordinal);
        var wire = JsonSerializer.Serialize(new AgentSnapshot { Tasks = [edited], Queue = [queued] }, IpcJsonContext.Default.AgentSnapshot);
        Assert.DoesNotContain("import_stamp", wire, StringComparison.Ordinal);
    }

    [Fact]
    public void Reimport_after_deletion_does_not_reuse_the_revision_or_send_the_local_import_marker()
    {
        var task = new TaskDefinition { Name = "Files", Enabled = false };
        var payload = JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition);
        var first = _new.UpsertFromServer(payload, 47, [], Now).Saved;
        string path = _temp.Combine("new", ConfigStore.TasksFileName);
        Assert.DoesNotContain("imported_task_ids", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.NotNull(_new.DeleteTask(first.Id));
        _new.Load();
        var replaced = Assert.Single(_new.Import([task], [], "local:b", Now, keepIds: true)).Saved;
        Assert.Equal(first.Id, replaced.Id);
        Assert.True(replaced.Revision > first.Revision);
        _new.SaveSettings(_new.GetSettings());
        _new.Load();
        var reloaded = _new.GetTask(first.Id)!;
        Assert.False(new ServerTaskRevision(null).Matches(reloaded));
        Assert.False(new ServerTaskRevision(first.Revision).Matches(reloaded));
        Assert.True(new ServerTaskRevision(replaced.Revision).Matches(reloaded));
        Assert.True(Assert.Throws<ConfigException>(() => _new.UpsertFromServer(payload, first.Revision, [], Now)).IsConflict);
        Assert.Contains("imported_task_ids", File.ReadAllText(path), StringComparison.Ordinal);
        var wire = JsonSerializer.Serialize(new AgentSnapshot { Tasks = [reloaded] }, IpcJsonContext.Default.AgentSnapshot);
        var export = JsonSerializer.Serialize(Assert.Single(_new.GetExportSelection([first.Id], false).Tasks),
            ConfigJsonContext.Default.TaskDefinition);
        foreach (string output in new[] { wire, export, Encoding.UTF8.GetString(_new.BuildSnapshot(new LinkState())) })
        {
            Assert.DoesNotContain("imported_task_ids", output, StringComparison.Ordinal);
            Assert.DoesNotContain("deleted_task_revisions", output, StringComparison.Ordinal);
            Assert.DoesNotContain("import_stamp", output, StringComparison.Ordinal);
        }
        Assert.NotNull(_new.DeleteTask(first.Id));
        Assert.DoesNotContain("imported_task_ids", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void Reimport_cannot_wrap_to_an_old_revision()
    {
        var task = new TaskDefinition { Name = "Files", Enabled = false };
        var payload = JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition);
        var last = _new.UpsertFromServer(payload, int.MaxValue - 1, [], Now).Saved;
        Assert.Equal(int.MaxValue, last.Revision);
        Assert.True(Assert.Throws<ConfigException>(() => _new.Import([task], [], "local:b", Now, keepIds: true)).IsConflict);
        Assert.NotNull(_new.DeleteTask(last.Id));
        _new.Load();
        task.Id = task.Id.ToUpperInvariant();
        Assert.True(Assert.Throws<ConfigException>(() => _new.Import([task], [], "local:b", Now, keepIds: true)).IsConflict);
        Assert.Empty(_new.GetTasks());
        var other = new TaskDefinition { Name = "Other", Enabled = false };
        Assert.Single(_new.Import([other], [], "local:b", Now, keepIds: true));
    }

    [Fact]
    public void Revision_is_optional_on_the_pipe()
    {
        var ipc = IpcJsonContext.Default;
        Assert.Null(JsonSerializer.Deserialize("{}", ipc.TasksImportRequest)!.ExpectedConfigRevision);
        Assert.Null(JsonSerializer.Deserialize("{}", ipc.TasksExportRequest)!.ExpectedConfigRevision);
        Assert.DoesNotContain("expected_config_revision", JsonSerializer.Serialize(new TasksImportRequest(), ipc.TasksImportRequest), StringComparison.Ordinal);
        var request = new TasksExportRequest { ExpectedConfigRevision = 0 };
        Assert.Equal(0L, JsonSerializer.Deserialize(JsonSerializer.Serialize(request, ipc.TasksExportRequest), ipc.TasksExportRequest)!.ExpectedConfigRevision);
    }

    private static readonly Dictionary<string, string> Empty = [];

    private ExportFile Export(string? password, params TaskDefinition[] tasks) => TaskExport.Create(
        tasks.Length == 0 ? _old.GetTasks() : tasks,
        _old.GetCredentials(),
        password is null ? null : _old.GetPassword,
        password is null ? null : _old.GetCloudApps(),
        password,
        "OLD-PC",
        Now);

    private static List<TaskChange> Import(ConfigStore store, ImportBuild build) =>
        store.Import(build.Request.Tasks, [.. build.Request.Credentials.Select(c => (c.Credential, c.Password))], "local:b", Now,
            keepIds: build.Request.KeepIds, expectedConfigRevision: build.Request.ExpectedConfigRevision);

    private sealed class ReversingProtector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => [.. data.Reverse()];

        public byte[] Unprotect(byte[] data) => [.. data.Reverse()];
    }
}
