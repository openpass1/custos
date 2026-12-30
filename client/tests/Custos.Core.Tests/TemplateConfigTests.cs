using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplateConfigTests : IDisposable
{
    private const string Author = "local:operator";
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 13, 30, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly ECDsa _signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ConfigStore _store;

    public TemplateConfigTests() => _store = Open();

    public void Dispose()
    {
        _signer.Dispose();
        _temp.Dispose();
    }

    private ConfigStore Open()
    {
        var store = new ConfigStore(_temp.Path, new XorProtector());
        store.Load();
        return store;
    }

    private TrustedTemplate Trust(TemplateDefinition? definition = null, ECDsa? signer = null)
    {
        definition ??= TemplateAuthor.Create("Documents", [new("docs", SourceKinds.Folder, true)], [],
            new TemplateFilters(["*.txt"], ["*.tmp"], ["cache"]));
        signer ??= _signer;
        var package = TemplatePackage.Sign(TemplateDocument.Write(definition), signer);
        return TemplatePackage.Inspect(package, new Version(2, 0, 0)).Trust(TemplatePackage.Publisher(signer));
    }

    private TaskDefinition Plan(TrustedTemplate template) => TemplateRecipient.Bind(template, new TemplateBindings
    {
        Name = "Local documents",
        Sources = [new("docs", _temp.Combine("Documents"))],
        Destinations = [new() { Path = _temp.Combine("Backup") }],
    });

    private TasksFile ReadTasks() => JsonSerializer.Deserialize(
        File.ReadAllBytes(_temp.Combine(ConfigStore.TasksFileName)), ConfigJsonContext.Default.TasksFile)!;

    [Fact]
    public void A_check_cannot_read_a_replacement_password_under_the_same_local_ID()
    {
        var token = TestContext.Current.CancellationToken;
        var account = _store.SaveCredential(new Credential { User = "operator" }, "initial");
        long revision = _store.ConfigRevision;
        var mismatch = Assert.Throws<ConfigException>(() => _store.WithTemplateAccounts(revision, () =>
        {
            Assert.Equal("operator", _store.GetCredential(account.Id)?.User);
            _store.SaveCredential(account, "replacement");
            Assert.Throws<ConfigException>(() => _store.GetCredential(account.Id));
            Assert.Throws<ConfigException>(() => _store.GetCloudApps());
            return _store.GetPassword(account.Id);
        }, token));
        Assert.True(mismatch.IsConflict);
        Assert.Equal("replacement", _store.GetPassword(account.Id));
    }

    [Fact]
    public async Task Token_refresh_in_a_worker_is_allowed_but_cannot_overwrite_a_different_account()
    {
        var token = TestContext.Current.CancellationToken;
        var drive = _store.SaveCloudAccount(null, CredentialKinds.YaDisk, "documents", "first", "app");
        long revision = _store.ConfigRevision;
        var refreshed = await Task.Run(() => _store.WithTemplateAccounts(revision, () =>
        {
            // Probes use a separate execution context. The caller must see its own legitimate refresh.
            Parallel.Invoke(new ParallelOptions { CancellationToken = token },
                () => _store.UpdateCloudToken(drive.Id, "second"));
            return _store.GetPassword(drive.Id);
        }, token), token);
        Assert.Equal("second", refreshed);
        Assert.Equal(revision, _store.ConfigRevision);
        var mismatch = Assert.Throws<ConfigException>(() => _store.WithTemplateAccounts(revision, () =>
        {
            _store.SaveCloudAccount(drive.Id, drive.Kind, "other user", "third", "app");
            _store.UpdateCloudToken(drive.Id, "stale");
            return true;
        }, token));
        Assert.True(mismatch.IsConflict);
        Assert.Equal("third", _store.GetPassword(drive.Id));
    }

    [Fact]
    public void Cancelling_a_preview_keeps_an_already_rotated_token_for_the_same_cloud_account()
    {
        var drive = _store.SaveCloudAccount(null, CredentialKinds.YaDisk, "documents", "first", "app");
        long revision = _store.ConfigRevision;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Assert.ThrowsAny<OperationCanceledException>(() => _store.WithTemplateAccounts(revision, () =>
        {
            source.Cancel();
            _store.UpdateCloudToken(drive.Id, "replacement");
            return true;
        }, source.Token));
        Assert.Equal("replacement", _store.GetPassword(drive.Id));
        Assert.Equal(revision, _store.ConfigRevision);
        Assert.Empty(_store.GetTasks());
    }

    [Fact]
    public void Preview_is_detached_and_only_the_local_file_keeps_the_original_installation()
    {
        var trusted = Trust();
        var task = Plan(trusted);
        long revision = _store.ConfigRevision;
        var preview = _store.PreviewTemplateTask(trusted, task, revision);
        Assert.False(preview.Enabled);
        Assert.Equal(0, preview.Revision);
        Assert.Equal(revision, _store.ConfigRevision);
        Assert.Empty(_store.GetTasks());
        Assert.False(File.Exists(_temp.Combine(ConfigStore.TasksFileName)));
        task.Filters.Include.Clear();
        var change = _store.SaveTemplateTask(trusted, preview, revision, Author, Now);
        Assert.Null(change.Previous);
        Assert.False(change.Saved.Enabled);
        Assert.Equal(1, change.Saved.Revision);
        Assert.Equal(Author, change.Saved.UpdatedBy);
        Assert.Equal(Now, change.Saved.UpdatedAt);
        Assert.Equal(revision + 1, _store.ConfigRevision);
        Assert.False(preview.Enabled);
        Assert.Equal(0, preview.Revision);
        preview.Filters.Include.Clear();
        Assert.Equal("*.txt", Assert.Single(change.Saved.Filters.Include));

        var record = new TemplateTaskLink(trusted.Definition.Id, trusted.Publisher, trusted.Digest,
            trusted.Definition.Revision, change.Saved.Id, change.Saved.Revision);
        Assert.Equal(record, Assert.Single(ReadTasks().TemplateLinks!));
        change.Saved.Name = "Edited";
        var edited = _store.SaveTask(change.Saved, change.Saved.Revision, Author, Now).Saved;
        _store.SetEnabled(edited.Id, true, Author, Now, new(edited.Revision));
        _store.SaveSettings(_store.GetSettings());
        var reloaded = Open();
        Assert.Empty(reloaded.Problems);
        Assert.Equal(record, Assert.Single(ReadTasks().TemplateLinks!));
        var taskForExport = Assert.Single(reloaded.GetExportSelection([edited.Id], false).Tasks);
        Assert.True(taskForExport.Enabled);
        Assert.Equal(3, taskForExport.Revision);
        Assert.Equal("Edited", taskForExport.Name);
        string exported = JsonSerializer.Serialize(taskForExport, ConfigJsonContext.Default.TaskDefinition);
        string panel = Encoding.UTF8.GetString(reloaded.BuildSnapshot(new LinkState()));
        foreach (string value in new[] { "template_links", trusted.Publisher, trusted.Digest, trusted.Definition.Id.ToString() })
        {
            Assert.DoesNotContain(value, exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(value, panel, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Reinstall_revision_change_and_publisher_change_are_blocked_until_the_linked_task_is_deleted()
    {
        var original = Trust();
        var trusted = Trust(original.Definition with { Revision = 2 });
        var first = _store.SaveTemplateTask(trusted, Plan(trusted), _store.ConfigRevision, Author, Now).Saved;
        var other = Trust();
        var second = _store.SaveTemplateTask(other, Plan(other), _store.ConfigRevision, Author, Now).Saved;
        _store.DeleteTask(second.Id);
        var reloaded = Open();
        long revision = reloaded.ConfigRevision;
        foreach (var duplicate in new[] { trusted, original, Trust(trusted.Definition with { Revision = 3 }),
            Trust(trusted.Definition with { Title = "Other title" }) })
        {
            var task = Plan(duplicate);
            Assert.NotEqual(first.Id, task.Id);
            Assert.True(Assert.Throws<ConfigException>(() => reloaded.PreviewTemplateTask(duplicate, task, revision)).IsConflict);
            Assert.True(Assert.Throws<ConfigException>(() => reloaded.SaveTemplateTask(duplicate, task, revision, Author, Now)).IsConflict);
        }
        using var anotherSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var changed = Trust(trusted.Definition, anotherSigner);
        Assert.Equal("publisher_changed", Assert.Throws<TemplateException>(() =>
            reloaded.PreviewTemplateTask(changed, Plan(changed), revision)).Code);
        Assert.Equal("publisher_changed", Assert.Throws<TemplateException>(() =>
            reloaded.SaveTemplateTask(changed, Plan(changed), revision, Author, Now)).Code);
        Assert.Equal(revision, reloaded.ConfigRevision);
        Assert.Equal(first.Id, Assert.Single(reloaded.GetTasks()).Id);
        Assert.Equal(2, Assert.Single(ReadTasks().TemplateLinks!).Revision);

        reloaded.DeleteTask(first.Id);
        Assert.Empty(ReadTasks().TemplateLinks ?? []);
        var fresh = Open();
        var installed = fresh.SaveTemplateTask(trusted, Plan(trusted), fresh.ConfigRevision, Author, Now);
        Assert.NotEqual(first.Id, installed.Saved.Id);
        Assert.Equal(installed.Saved.Id, Assert.Single(ReadTasks().TemplateLinks!).TaskId);
    }

    [Fact]
    public void Stale_review_and_failed_file_replacement_publish_neither_task_nor_link()
    {
        var trusted = Trust();
        long revision = _store.ConfigRevision;
        var preview = _store.PreviewTemplateTask(trusted, Plan(trusted), revision);
        _store.SaveCredential(new Credential { User = "operator" }, null);
        Assert.True(Assert.Throws<ConfigException>(() => _store.PreviewTemplateTask(trusted, preview, revision)).IsConflict);
        Assert.True(Assert.Throws<ConfigException>(() => _store.SaveTemplateTask(trusted, preview, revision, Author, Now)).IsConflict);

        revision = _store.ConfigRevision;
        string blocked = _temp.Combine(ConfigStore.TasksFileName + ".tmp");
        Directory.CreateDirectory(blocked);
        var error = Record.Exception(() => _store.SaveTemplateTask(trusted, preview, revision, Author, Now));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Directory.Delete(blocked);
        Assert.Equal(revision, _store.ConfigRevision);
        Assert.Empty(_store.GetTasks());
        Assert.Empty(Open().GetTasks());
        Assert.Empty(ReadTasks().TemplateLinks ?? []);
        Assert.Equal(preview.Id, _store.SaveTemplateTask(trusted, preview, revision, Author, Now).Saved.Id);
    }

    [Fact]
    public void Both_paths_require_a_fresh_disabled_ordinary_task_and_an_unmodified_valid_plan()
    {
        var trusted = Trust();
        var task = Plan(trusted);
        var existing = _store.SaveTask(new TaskDefinition { Name = "Existing", Enabled = false }, null, Author, Now).Saved;
        long revision = _store.ConfigRevision;
        void Reject(Action<TaskDefinition> edit)
        {
            var draft = task.Clone();
            edit(draft);
            Assert.Throws<ConfigException>(() => _store.PreviewTemplateTask(trusted, draft, revision));
            Assert.Throws<ConfigException>(() => _store.SaveTemplateTask(trusted, draft, revision, Author, Now));
            Assert.Equal(revision, _store.ConfigRevision);
        }

        Reject(t => t.Id = Guid.Empty.ToString());
        Reject(t => t.Id = trusted.Definition.Id.ToString());
        Reject(t => t.Id = existing.Id);
        Reject(t => t.Enabled = true);
        Reject(t => t.Revision = 1);
        Reject(t => t.Events.Pre.Add(new() { Command = "program" }));
        Reject(t => t.Events.Post.Add(new() { Command = "program" }));
        Reject(t => t.Events.After = AfterActions.Shutdown);
        Reject(t => t.Application = new ApplicationReference("wordpress", "plan"));
        Reject(t => t.WorkspaceDatabaseId = "plan");
        Reject(t => t.Sources[0].SnapshotGrantId = "grant");
        Reject(t => t.Sources[0].Recursive = false);
        Reject(t => t.Filters.Exclude.Clear());
        Reject(t => t.Filters.SkipSystem = false);
        Reject(t => t.Destinations.Clear());
        Reject(t => t.Destinations.Add(new() { Id = t.Destinations[0].Id, Path = _temp.Combine("Backup2") }));
        Reject(t => t.Copy.ReadRetries = 20);
        Reject(t => t.Schedule = new() { Type = ScheduleTypes.Weekly, DaysOfWeek = [] });
        Reject(t => { t.Layout.SeparateFolders = false; t.Destinations[0].WormDays = 1; });
        Assert.Equal(existing.Id, Assert.Single(_store.GetTasks()).Id);
        Assert.Empty(ReadTasks().TemplateLinks ?? []);
    }

    [Fact]
    public void Network_sources_sql_dumps_and_destinations_each_require_their_own_account_kind()
    {
        string Account(string kind) => _store.SaveCredential(new Credential { Kind = kind, User = "reader" }, "secret").Id;
        string share = Account(CredentialKinds.Windows);
        string db = Account(CredentialKinds.Db);
        string ftp = Account(CredentialKinds.Ftp);
        var trusted = Trust(TemplateAuthor.Create("Documents", [new("docs", SourceKinds.Folder, true)],
            [new("db", DbEngines.MySql)], new TemplateFilters([], [], [])));
        var task = TemplateRecipient.Bind(trusted, new TemplateBindings
        {
            Name = "Mixed", QuiesceConfirmed = true, GlobalRolesConfirmed = true,
            Sources = [new("docs", @"\\host\share", share)],
            Databases = [new("db", new()
            {
                Engine = DbEngines.MySql, Host = "localhost", Port = 3306, BinDir = _temp.Combine("bin"),
                CredentialId = db, AllDatabases = false, Include = ["sales"],
            })],
            Destinations = [new() { Kind = DestinationKinds.Ftp, Host = "files.example.org", Path = "/backup", Port = 21, CredentialId = ftp }],
        });
        long revision = _store.ConfigRevision;
        void Reject(Action<TaskDefinition> edit)
        {
            var draft = task.Clone();
            edit(draft);
            Assert.Throws<ConfigException>(() => _store.PreviewTemplateTask(trusted, draft, revision));
            Assert.Throws<ConfigException>(() => _store.SaveTemplateTask(trusted, draft, revision, Author, Now));
        }
        Reject(t => t.Sources[0].CredentialId = ftp);
        Reject(t => t.DbServers[0].CredentialId = share);
        Reject(t => t.Destinations[0].CredentialId = db);
        Reject(t => t.Destinations[0].CredentialId = TaskDefinition.NewId());
        Reject(t => t.DbServers[0].Engine = DbEngines.PostgreSql);
        Reject(t => t.Schedule.CatchUp = true);
        var preview = _store.PreviewTemplateTask(trusted, task, revision);
        var saved = _store.SaveTemplateTask(trusted, preview, revision, Author, Now).Saved;
        Assert.False(saved.Enabled);
        Assert.Equal(share, Assert.Single(saved.Sources).CredentialId);
        Assert.Equal(db, Assert.Single(saved.DbServers).CredentialId);
        Assert.Equal(ftp, Assert.Single(saved.Destinations).CredentialId);
    }
}
