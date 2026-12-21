using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Cloud;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;

namespace Custos.Core.Tests;

public sealed class SnapshotConfigTests : IDisposable
{
    private const string Author = "local:admin";
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, 350, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly ConfigStore _store;
    private readonly Credential _key;
    private readonly TaskDefinition _task;

    public SnapshotConfigTests()
    {
        _store = new ConfigStore(_temp.Path, new XorProtector());
        _store.Load();
        string id = Guid.NewGuid().ToString("N");
        string user = SnapshotSetup.LoginName(id);
        const string host = "linux.invalid";
        _key = _store.CreateSshKey(user + "@" + host, "custos2-" + id);
        var connection = new HelperConnection
        {
            Id = id, Host = host, Port = 2222, User = user, CredentialId = _key.Id,
            HostKeySha256 = SshKeys.Fingerprint([1, 2, 3]),
        };
        _task = new TaskDefinition
        {
            Name = "  Snapshot  ", BackupType = BackupTypes.Full,
            Filters = new() { Exclude = [], SkipSystem = false, SkipTemp = false },
            Sources = [connection.ToSource()],
            Destinations = [new TaskDestination { Path = "/backup/private" }],
            Verify = new() { EveryRuns = 1 },
            Retention = new() { Mode = RetentionModes.None },
        };
    }

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void Approval_sees_the_exact_persisted_task_and_no_mutable_aliases(string format)
    {
        _task.Archive.Format = format;
        _task.Copy.ReadRetries = 23;
        long revision = _store.ConfigRevision;
        var preview = _store.PreviewSnapshotTask(_task, null, revision);
        Assert.Equal("Snapshot", preview.Name);
        Assert.Equal(5, preview.Copy.ReadRetries);
        Assert.Equal(23, _task.Copy.ReadRetries);
        Assert.Equal(0, preview.Revision);
        Assert.Null(preview.UpdatedAt);
        Assert.Null(preview.UpdatedBy);
        Assert.Empty(_store.GetTasks());
        Assert.Equal(revision, _store.ConfigRevision);

        JsonElement? approved = null;
        var change = _store.SaveSnapshotTask(preview, null, revision, Author, Now, task =>
        {
            Assert.Empty(_store.GetTasks());
            Assert.Equal(1, task.Revision);
            Assert.Equal(Author, task.UpdatedBy);
            Assert.Equal(Now.AddMilliseconds(-350), task.UpdatedAt);
            approved = Json(task);
            task.Destinations.Clear();
            preview.Sources.Clear();
        });
        Assert.Null(change.Previous);
        Assert.Equal(approved!.Value.GetRawText(), Json(change.Saved).GetRawText());
        _store.Load();
        Assert.Empty(_store.Problems);
        Assert.Equal(approved.Value.GetRawText(), Json(Assert.Single(_store.GetTasks())).GetRawText());
        Assert.Equal(revision + 1, _store.ConfigRevision);

        var edit = change.Saved;
        edit.Enabled = false;
        var update = Save(edit, edit.Revision);
        Assert.Equal(2, update.Saved.Revision);
        Assert.True(update.Previous!.Enabled);
        Assert.False(update.Saved.Enabled);

        var another = _task.Clone();
        another.Id = TaskDefinition.NewId();
        another.Name = "Another approved task";
        Assert.Equal(_key.Id, Save(another).Saved.Sources.Single().CredentialId);
        Assert.Equal(2, _store.GetTasks().Count);
    }

    [Fact]
    public void Stale_or_failed_approval_never_publishes_the_task()
    {
        long revision = _store.ConfigRevision;
        var preview = _store.PreviewSnapshotTask(_task, null, revision);
        _store.SaveCredential(new Credential { User = "another" }, null);
        Assert.True(Assert.Throws<ConfigException>(() => _store.PreviewSnapshotTask(preview, null, revision)).IsConflict);
        Assert.True(Assert.Throws<ConfigException>(() =>
            _store.SaveSnapshotTask(preview, null, revision, Author, Now, _ => Assert.Fail())).IsConflict);
        Assert.Throws<IOException>(() =>
            _store.SaveSnapshotTask(preview, null, _store.ConfigRevision, Author, Now, _ => throw new IOException()));
        _store.Load();
        Assert.Empty(_store.GetTasks());
        Save(preview);
        Assert.True(Assert.Throws<ConfigException>(() => _store.PreviewSnapshotTask(preview, 0, _store.ConfigRevision)).IsConflict);
        Assert.True(Assert.Throws<ConfigException>(() =>
            _store.SaveSnapshotTask(preview, 0, _store.ConfigRevision, Author, Now, _ => Assert.Fail())).IsConflict);
    }

    [Fact]
    public void Approval_cannot_expand_the_source_or_omit_snapshot_safeguards()
    {
        var old = _store.CreateSshKey("custos@old.invalid", "custos@PC");
        Reject(t => t.Sources[0].CredentialId = old.Id);
        Reject(t => t.Sources[0].SnapshotGrantId = Guid.NewGuid().ToString("N"));
        Reject(t => t.Sources[0].SnapshotGrantId = null);
        Reject(t => t.Sources[0].Host = "another.invalid");
        Reject(t => t.Sources[0].HostKeySha256 = null);
        Reject(t => t.Sources[0].Path = "/etc");
        Reject(t => t.Sources[0].Databases = new());
        Reject(t => t.Sources[0].Helper = new());
        Reject(t => t.Sources[0].SpeedLimitKbps = 10);
        Reject(t => t.Sources.Add(new TaskSource { Path = "/etc" }));
        Reject(t => t.DbServers.Add(new()));
        Reject(t => t.Filters.SkipTemp = true);
        Reject(t => t.Filters.Exclude.Add("*.log"));
        Reject(t => t.Events.Post.Add(new()));
        Reject(t => t.Events.After = AfterActions.Shutdown);
        Reject(t => t.BackupType = BackupTypes.Incremental);
        Reject(t => t.Archive.Format = ArchiveFormats.SevenZip);
        Reject(t => t.Verify.EveryRuns = 0);
        Reject(t => t.Retention.Mode = RetentionModes.Count);
        Reject(t => t.Destinations[0].CredentialId = _key.Id);
        Reject(t => t.Destinations[0].Path = "/home/%USERPROFILE%");
        Reject(t => t.Archive.PasswordCredentialId = _key.Id);
        Reject(t => t.Application = Reference());
        Assert.Empty(_store.GetTasks());

        void Reject(Action<TaskDefinition> mutate)
        {
            var task = _task.Clone();
            mutate(task);
            Assert.Throws<ConfigException>(() => _store.PreviewSnapshotTask(task, null, _store.ConfigRevision));
            Assert.Throws<ConfigException>(() =>
                _store.SaveSnapshotTask(task, null, _store.ConfigRevision, Author, Now, _ => Assert.Fail()));
        }
    }

    [Fact]
    public void Ordinary_writers_cannot_create_convert_downgrade_or_reuse_a_snapshot_key()
    {
        OrdinaryWritersReject(_task, null);
        var stripped = _task.Clone();
        stripped.Sources[0].SnapshotGrantId = null;
        OrdinaryWritersReject(stripped, null);
        var disguised = new TaskDefinition { Name = "Local", Sources = [new TaskSource { SnapshotGrantId = "" }] };
        OrdinaryWritersReject(disguised, null);
        disguised.Sources.Clear();
        disguised.Archive.PasswordCredentialId = _key.Id;
        OrdinaryWritersReject(disguised, null);

        var saved = Save(_task).Saved;
        var replacement = new TaskDefinition { Id = saved.Id, Name = "Ordinary" };
        OrdinaryWritersReject(replacement, saved.Revision);
        replacement.Id = Guid.Parse(saved.Id).ToString("N");
        OrdinaryWritersReject(replacement, null);
        Assert.Throws<ConfigException>(() => _store.SetEnabled(saved.Id, false, "server:site", Now));
        Assert.Throws<ConfigException>(() => _store.DeleteTask(saved.Id));
        Assert.Throws<ConfigException>(() => _store.SaveApplication(Application(saved.Id), 1, _store.ConfigRevision, Author, Now));
        Assert.Equal(saved.Id, _store.DeleteTask(saved.Id, allowApplication: true)!.Id);
        OrdinaryWritersReject(stripped, null);

        var ordinary = _store.SaveTask(new TaskDefinition { Id = saved.Id, Name = "Another" }, null, Author, Now);
        Assert.Throws<ConfigException>(() => Save(saved, ordinary.Saved.Revision));
        _store.DeleteTask(saved.Id);
        var app = _store.SaveApplication(Application(saved.Id), null, _store.ConfigRevision, Author, Now);
        Assert.Throws<ConfigException>(() => Save(saved, app.Saved.Revision));
    }

    [Fact]
    public void Export_rechecks_protected_tasks_and_all_accounts_after_the_dialog_was_opened()
    {
        var saved = _store.SaveTask(new TaskDefinition { Name = "Ordinary" }, null, Author, Now).Saved;
        string[] selected = [saved.Id];
        Assert.Equal(saved.Id, Assert.Single(_store.GetExportSelection(selected, allAccounts: true).Tasks).Id);
        Assert.Throws<ConfigException>(() => _store.GetExportSelection([saved.Id, TaskDefinition.NewId()], false));

        var application = _store.SaveApplication(Application(TaskDefinition.NewId()), null, _store.ConfigRevision, Author, Now).Saved;
        Assert.Throws<ConfigException>(() => _store.GetExportSelection([], false));
        Assert.Throws<ConfigException>(() => _store.GetExportSelection([application.Id], false));
        Assert.Throws<ConfigException>(() => _store.GetExportSelection(selected, allAccounts: true));
        Assert.Equal(saved.Id, Assert.Single(_store.GetExportSelection(selected, allAccounts: false).Tasks).Id);

        var helper = Save(_task).Saved;
        Assert.Throws<ConfigException>(() => _store.GetExportSelection([helper.Id], false));
        Assert.Equal(saved.Id, Assert.Single(_store.GetExportSelection(selected, allAccounts: false).Tasks).Id);
    }

    [Fact]
    public void Snapshot_secrets_cannot_be_exported_relabelled_injected_or_redirected_from_the_server()
    {
        Assert.True(_store.IsSnapshotKey(_key.Id));
        Assert.Equal(SshKeys.SeedLength, _store.GetSshKey(_key.Id).Length);
        Assert.Throws<ConfigException>(() => _store.GetPassword(_key.Id));
        var old = _store.CreateSshKey("custos@old.invalid", "custos@PC");
        Assert.False(_store.IsSnapshotKey(old.Id));
        Assert.NotNull(_store.GetPassword(old.Id));
        var changed = _store.GetCredential(_key.Id)!;
        changed.PublicKey = old.PublicKey;
        changed.Kind = CredentialKinds.Windows;
        Assert.Throws<ConfigException>(() => _store.SaveCredential(changed, null));
        Assert.Throws<ConfigException>(() => _store.Import([], [(_key, "reuse")], Author, Now, keepIds: true));
        var forged = _store.GetCredential(_key.Id)!;
        forged.Id = TaskDefinition.NewId();
        Assert.Throws<ConfigException>(() => _store.Import([], [(forged, "reuse")], Author, Now, keepIds: true));

        var nas = _store.SaveCredential(new Credential { User = "backup", Kind = CredentialKinds.Sftp }, "secret");
        _task.Destinations[0] = new TaskDestination { Kind = DestinationKinds.Sftp, Host = "nas.invalid", Path = "/private", CredentialId = nas.Id };
        var shared = _store.SaveTask(new TaskDefinition { Name = "Existing", Destinations = _task.Clone().Destinations }, null, Author, Now).Saved;
        Save(_task);
        Assert.Throws<ConfigException>(() => _store.SaveCredential(nas, "different"));
        Assert.Throws<ConfigException>(() => _store.Import([], [(nas, "different")], Author, Now, keepIds: true));
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(Json(shared), shared.Revision,
            [new(nas.Id, nas.Kind, nas.User, null, "different")], Now));
        Assert.Equal("secret", _store.GetPassword(nas.Id));
        shared.Name = "Renamed";
        shared = _store.UpsertFromServer(Json(shared), shared.Revision, [], Now).Saved;
        shared.Destinations[0].Host = "other.invalid";
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(Json(shared), shared.Revision, [], Now));
        Assert.Equal("nas.invalid", _store.GetTask(shared.Id)!.Destinations[0].Host);
    }

    [Fact]
    public void Refused_import_writes_neither_an_unrelated_account_nor_its_own_cloud_app()
    {
        var saved = Save(_task).Saved;
        var unrelated = new Credential { User = "unrelated" };
        var apps = new CloudAppsFile { Gdrive = new CloudApp { ClientId = "from-file" } };
        var plain = new TaskDefinition { Name = "Unrelated" };
        var downgrade = new TaskDefinition { Id = saved.Id, Name = "Replaced" };
        Assert.Throws<ConfigException>(() =>
            _store.Import([plain, downgrade], [(unrelated, "secret")], Author, Now, keepIds: true, cloudApps: apps));
        _store.Load();
        Assert.Null(_store.GetCloudApps().Gdrive);
        Assert.Null(_store.GetCredential(unrelated.Id));
        Assert.Equal(saved.Id, Assert.Single(_store.GetTasks()).Id);

        _store.Import([plain], [(unrelated, "secret")], Author, Now, keepIds: true, cloudApps: apps);
        Assert.Equal("from-file", _store.GetCloudApps().Gdrive?.ClientId);
        Assert.Equal("secret", _store.GetPassword(unrelated.Id));
    }

    [Fact]
    public void An_approved_cloud_account_can_refresh_but_cannot_be_replaced()
    {
        var account = _store.SaveCloudAccount(null, CredentialKinds.YaDisk, "backup", "token", "app");
        _task.Destinations[0] = new TaskDestination { Kind = DestinationKinds.YaDisk, Path = "/backup", CredentialId = account.Id };
        Save(_task);
        Assert.Throws<ConfigException>(() =>
            _store.SaveCloudAccount(account.Id, account.Kind, "another", "different", "app"));
        Assert.Equal("token", _store.GetPassword(account.Id));
        _store.UpdateCloudToken(account.Id, "refreshed");
        Assert.Equal("refreshed", _store.GetPassword(account.Id));
    }

    [Fact]
    public void Monitoring_gets_only_the_helper_marker_and_public_task_summary()
    {
        var task = Save(_task).Saved;
        var snapshot = _store.BuildSnapshot(new LinkState { Overwritten = [Json(task)] });
        string text = Encoding.UTF8.GetString(snapshot);
        Assert.DoesNotContain(_key.Id, text);
        Assert.DoesNotContain(task.Sources[0].SnapshotGrantId!, text);
        Assert.DoesNotContain("linux.invalid", text);
        Assert.DoesNotContain("/backup/private", text);
        using var document = JsonDocument.Parse(snapshot);
        var root = document.RootElement;
        Assert.Empty(root.GetProperty("credentials").EnumerateArray());
        Assert.Empty(root.GetProperty("overwritten").EnumerateArray());
        var view = Assert.Single(root.GetProperty("tasks").EnumerateArray());
        Assert.True(view.GetProperty("workspace_helper").GetBoolean());
        Assert.Equal(task.Id, view.GetProperty("id").GetString());
        Assert.Equal(task.Name, view.GetProperty("name").GetString());
        Assert.Empty(view.GetProperty("sources").EnumerateArray());
        Assert.Empty(view.GetProperty("destinations").EnumerateArray());
        _store.DeleteTask(task.Id, allowApplication: true);
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(view, 1, [], Now));
    }

    private void OrdinaryWritersReject(TaskDefinition task, int? revision)
    {
        long before = _store.ConfigRevision;
        Assert.Throws<ConfigException>(() => _store.SaveTask(task, revision, Author, Now));
        Assert.Throws<ConfigException>(() => _store.Import([task], [], Author, Now, keepIds: true));
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(Json(task), revision ?? 0, [], Now));
        Assert.Equal(before, _store.ConfigRevision);
    }

    private TaskChange Save(TaskDefinition task, int? revision = null) =>
        _store.SaveSnapshotTask(task, revision, _store.ConfigRevision, Author, Now, _ => { });

    private static JsonElement Json(TaskDefinition task) => JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition);

    private static ApplicationReference Reference() => ApplicationPolicy.Reference("wordpress", new string('A', 64), strict: false);

    private static TaskDefinition Application(string id) => new()
    {
        Id = id, Name = "Application", Application = Reference(), BackupType = BackupTypes.Full,
        Destinations = [new TaskDestination { Path = "/backup/app" }],
    };
}
