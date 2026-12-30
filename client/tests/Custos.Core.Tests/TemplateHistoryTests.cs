using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplateHistoryTests : IDisposable
{
    private const string Author = "local:operator";
    private const string Client = "2.0.0";
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 13, 30, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly ECDsa _signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private ConfigStore _store;

    public TemplateHistoryTests() => _store = Open();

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

    private string TasksPath => _temp.Combine(ConfigStore.TasksFileName);
    private TasksFile Read() => JsonSerializer.Deserialize(File.ReadAllBytes(TasksPath), ConfigJsonContext.Default.TasksFile)!;
    private void Rewrite(TasksFile file)
    {
        File.WriteAllBytes(TasksPath, JsonSerializer.SerializeToUtf8Bytes(file, ConfigJsonContext.Default.TasksFile));
        _store = Open();
    }

    private static TemplateDefinition Draft() => TemplateAuthor.Create("Documents",
        [new("docs", SourceKinds.Folder, true), new("notes", SourceKinds.Folder, false)],
        [], new TemplateFilters(["*.txt"], [], []));

    private TrustedTemplate Sign(TemplateDefinition definition, ECDsa? signer = null)
    {
        signer ??= _signer;
        var bytes = TemplatePackage.Sign(TemplateDocument.Write(definition), signer);
        return TemplateReader.Inspect(bytes, Client).Trust(TemplatePackage.Publisher(signer));
    }

    private TaskDefinition Install(TrustedTemplate template)
    {
        var bindings = new TemplateBindings
        {
            Name = "Local files", GlobalRolesConfirmed = true, QuiesceConfirmed = true,
            Sources = [.. template.Definition.Sources.Select(s => new TemplateFileBinding(s.Slot, _temp.Combine(s.Slot)))],
            Destinations = [new() { Path = _temp.Combine("backup") }],
        };
        foreach (var db in template.Definition.Databases)
        {
            var account = _store.SaveCredential(new Credential { Kind = CredentialKinds.Db, User = "reader" }, "private");
            bindings.Databases.Add(new(db.Slot, new()
            {
                Engine = db.Engine, Host = "localhost", Port = 3306, BinDir = _temp.Combine("bin"),
                CredentialId = account.Id, AllDatabases = false, Include = ["reports"],
            }));
        }
        return _store.SaveTemplateTask(template, TemplateRecipient.Bind(template, bindings), _store.ConfigRevision, Author, Now).Saved;
    }

    private TemplateStatusResult Status(TrustedTemplate template) => _store.GetTemplateStatus(template, Client, _store.ConfigRevision);
    private TaskDefinition Edit(TaskDefinition task) => _store.SaveTask(task, task.Revision, Author, Now).Saved;
    private TaskDefinition Preview(TrustedTemplate template, TemplateChangeChoice choice) =>
        _store.PreviewTemplateChange(template, Client, choice, _store.ConfigRevision);
    private TaskDefinition Save(TrustedTemplate template, TemplateChangeChoice choice) =>
        _store.SaveTemplateChange(template, Client, choice, _store.ConfigRevision, Author, Now).Saved;

    [Fact]
    public void Exact_verified_bytes_and_slot_ids_survive_restart_but_never_leave_with_a_task()
    {
        var draft = Draft();
        byte[] source = [.. TemplateDocument.WriteForReview(draft), (byte)'\n'];
        byte[] package = TemplatePackage.Sign(source, _signer);
        byte[] expected = [.. package];
        var trusted = TemplateReader.Inspect(package, Client).Trust(TemplatePackage.Publisher(_signer));
        Array.Clear(package);
        Assert.Equal("new", Status(trusted).State);
        var first = Install(trusted);
        long revision = _store.ConfigRevision;
        _store = Open();
        var repeat = TemplateReader.Inspect(TemplatePackage.Sign(source, _signer), Client).Trust(trusted.Publisher);
        var status = Status(repeat);
        Assert.Equal("installed", status.State);
        Assert.False(status.LocalChanges);
        Assert.Equal(expected, status.CurrentPackage);
        Assert.Null(status.PreviousPackage);
        Assert.Equal(first.Sources[0].Id, status.SlotIds!["docs"]);
        status.SlotIds.Clear();
        Array.Clear(status.CurrentPackage!);
        Assert.Equal(expected, Status(trusted).CurrentPackage);
        Assert.Equal(first.Sources[0].Id, Status(trusted).SlotIds!["docs"]);
        Assert.Throws<TemplateException>(() => Save(repeat, new(first.Id, first.Revision, true, true)));
        Assert.Equal("revision_conflict", Assert.Throws<TemplateException>(() => Status(Sign(draft))).Code);
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal("publisher_changed", Assert.Throws<TemplateException>(() => Status(Sign(draft, stranger))).Code);
        Assert.Equal("incompatible_client", Assert.Throws<TemplateException>(() =>
            _store.GetTemplateStatus(trusted, "1.0", revision)).Code);
        Assert.Equal(revision, _store.ConfigRevision);
        string protectedData = Assert.Single(Read().TemplateHistory!).Value.Data;
        string panel = Encoding.UTF8.GetString(_store.BuildSnapshot(new LinkState()));
        string exported = JsonSerializer.Serialize(Assert.Single(_store.GetExportSelection([first.Id], false).Tasks),
            ConfigJsonContext.Default.TaskDefinition);
        Assert.DoesNotContain(Convert.ToBase64String(expected), File.ReadAllText(TasksPath), StringComparison.Ordinal);
        foreach (string text in new[] { "template_history", protectedData, trusted.Publisher, trusted.Digest })
        {
            Assert.DoesNotContain(text, panel, StringComparison.Ordinal);
            Assert.DoesNotContain(text, exported, StringComparison.Ordinal);
        }
        _store.DeleteTask(first.Id);
        Assert.Empty(Read().TemplateHistory ?? []);
        Assert.Equal("new", Status(trusted).State);
    }

    [Fact]
    public void Panel_commands_cannot_change_a_replaced_template_even_after_local_edits_and_restart()
    {
        var draft = Draft();
        var first = Install(Sign(draft));
        var next = Sign(draft with { Revision = 2, Filters = draft.Filters with { Include = ["*.csv"] } });
        var replaced = Save(next, new(first.Id, first.Revision, false, true));
        var edited = Edit(replaced);
        Assert.Equal(replaced.ImportStamp, edited.ImportStamp);
        _store = Open();
        var installed = _store.GetTask(first.Id)!;
        Assert.Null(Read().ImportedTaskIds); // The template link itself is durable.
        Assert.NotEqual(0, installed.ImportStamp);
        var before = _store.ConfigRevision;
        var payload = JsonSerializer.SerializeToElement(first, ConfigJsonContext.Default.TaskDefinition);
        var secret = new ServerCredential(Guid.NewGuid().ToString(), CredentialKinds.Db, "user", null, "private");
        foreach (int? revision in new int?[] { null, 0, first.Revision, replaced.Revision, edited.Revision + 1 })
        {
            var stale = new ServerTaskRevision(revision);
            Assert.False(stale.Matches(installed));
            Assert.True(Assert.Throws<ConfigException>(() => _store.SetEnabled(first.Id, true, "server:a", Now, stale)).IsConflict);
            Assert.True(Assert.Throws<ConfigException>(() => _store.SetEnabled(first.Id, false, "server:a", Now, stale)).IsConflict);
            Assert.True(Assert.Throws<ConfigException>(() => _store.DeleteTask(first.Id, panelRevision: stale)).IsConflict);
            Assert.True(Assert.Throws<ConfigException>(() => _store.UpsertFromServer(payload, revision ?? 0, [secret], Now)).IsConflict);
        }
        Assert.Empty(_store.GetCredentials());
        Assert.Equal(before, _store.ConfigRevision);
        Assert.False(_store.GetTask(first.Id)!.Enabled);
        Assert.Equal("*.csv", Assert.Single(_store.GetTask(first.Id)!.Filters.Include));

        payload = JsonSerializer.SerializeToElement(installed, ConfigJsonContext.Default.TaskDefinition);
        var saved = _store.UpsertFromServer(payload, installed.Revision, [], Now).Saved;
        Assert.Equal(installed.ImportStamp, saved.ImportStamp);
        var enabled = _store.SetEnabled(first.Id, true, "server:a", Now, new(saved.Revision))!.Saved;
        Assert.True(enabled.Enabled);
        Assert.Equal(enabled.Id, _store.DeleteTask(enabled.Id, panelRevision: new ServerTaskRevision(enabled.Revision))!.Id);
        Assert.Empty(Read().TemplateLinks ?? []);
    }

    [Fact]
    public void Local_identity_encryption_and_later_edits_survive_update_and_one_shot_rollback()
    {
        var draft = Draft();
        var original = Sign(draft);
        var first = Install(original);
        var password = _store.SaveCredential(new Credential { Kind = CredentialKinds.ArchivePassword, User = "Archive" }, "private");
        first.ProfileSid = "S-1-5-21-1234";
        first.Archive = new() { Format = ArchiveFormats.Zip, Encrypt = true, PasswordCredentialId = password.Id };
        first.Name = "Edited";
        first.Enabled = true;
        first.Sources.Reverse();
        first.Filters.Include = ["*.md"];
        var edited = Edit(first);
        var third = Sign(draft with
        {
            Revision = 3, Filters = draft.Filters with { Include = ["*.csv"] },
            Sources = [draft.Sources[0] with { Recursive = false }, draft.Sources[1]],
        });
        var status = Status(third);
        Assert.Equal("update", status.State);
        Assert.True(status.LocalChanges);
        Assert.Equal("include", Assert.Single(status.Conflicts!));
        Assert.Contains("recursive:docs", status.Changes!);
        var change = new TemplateChangeChoice(edited.Id, edited.Revision, false, true, "incoming");
        Assert.Throws<TemplateException>(() => Preview(third, change with { ConflictChoice = "" }));
        Assert.Throws<TemplateException>(() => Save(third, change with { AcceptChanges = false }));
        Assert.Equal("*.md", Assert.Single(Preview(third, change with { ConflictChoice = "local" }).Filters.Include));
        var preview = Preview(third, change);
        Assert.Equal("*.csv", Assert.Single(preview.Filters.Include));
        Assert.False(preview.Enabled);
        Assert.True(Assert.Single(_store.GetTasks()).Enabled);
        preview.Sources.Clear();
        var updated = Save(third, change);
        Assert.Equal(edited.Id, updated.Id);
        Assert.Equal(edited.Revision + 1, updated.Revision);
        Assert.Equal(_store.ConfigRevision, updated.ImportStamp);
        Assert.Equal(edited.Sources.Select(s => s.Id), updated.Sources.Select(s => s.Id));
        Assert.All(updated.Sources, source => Assert.False(source.Recursive));
        Assert.Equal("Edited", updated.Name);
        Assert.False(updated.Enabled);
        Assert.True(updated.Archive.Encrypt);
        Assert.Equal(password.Id, updated.Archive.PasswordCredentialId);
        Assert.Equal(first.ProfileSid, updated.ProfileSid);
        _store = Open();
        Assert.Equal(original.CopyPackage(), Status(third).PreviousPackage);
        updated.Sources[0].Path = _temp.Combine("relocated");
        updated.Destinations[0].Path = _temp.Combine("new-target");
        updated.Schedule = new() { Type = ScheduleTypes.Daily, Times = ["12:34"] };
        updated.Filters.Include = ["*.pdf"];
        var later = Edit(updated);
        _store = Open();
        var undo = Status(third);
        var diff = Assert.Single(undo.Rules!, d => d.Field == "include");
        Assert.Equal("*.csv", Assert.Single(diff.Before));
        Assert.Equal("*.pdf", Assert.Single(diff.Local));
        Assert.Equal("*.md", Assert.Single(diff.Incoming));
        Assert.Equal("include", Assert.Single(undo.Conflicts!));
        var rollback = new TemplateChangeChoice(later.Id, later.Revision, true, true, "incoming");
        Assert.Throws<TemplateException>(() => Save(third, rollback with { ConflictChoice = "" }));
        var restored = Save(third, rollback);
        Assert.Equal(later.Revision + 1, restored.Revision);
        Assert.False(restored.Enabled);
        Assert.True(restored.Sources[1].Recursive);
        Assert.Equal("*.md", Assert.Single(restored.Filters.Include));
        Assert.Equal(later.Sources[0].Path, restored.Sources[0].Path);
        Assert.Equal(later.Destinations[0].Path, restored.Destinations[0].Path);
        Assert.Equal("12:34", Assert.Single(restored.Schedule.Times));
        Assert.Equal(password.Id, restored.Archive.PasswordCredentialId);
        Assert.Equal(first.ProfileSid, restored.ProfileSid);
        _store = Open();
        var active = Status(original);
        Assert.Equal(1, active.Revision);
        Assert.Equal(3, active.MaxRevision);
        Assert.Null(active.PreviousPackage);
        Assert.Throws<TemplateException>(() => Save(original, rollback with { TaskRevision = restored.Revision }));
        Assert.Equal("revision_downgrade", Assert.Throws<TemplateException>(() => Status(Sign(draft with { Revision = 2 }))).Code);
        Assert.Equal("revision_downgrade", Assert.Throws<TemplateException>(() => Status(third)).Code);
        Assert.Equal("update", Status(Sign(draft with { Revision = 4 })).State);
    }

    [Fact]
    public void Wrong_revisions_and_write_failure_leave_both_the_task_and_the_undo_point_untouched()
    {
        var draft = Draft();
        var first = Install(Sign(draft));
        var update = Sign(draft with { Revision = 2 });
        var choice = new TemplateChangeChoice(first.Id, first.Revision, false, true);
        long revision = _store.ConfigRevision;
        Assert.Throws<TemplateException>(() => Preview(update, choice with { ConflictChoice = "local" }));
        Assert.True(Assert.Throws<ConfigException>(() => Save(update, choice with { TaskId = TaskDefinition.NewId() })).IsConflict);
        Assert.True(Assert.Throws<ConfigException>(() => Save(update, choice with { TaskRevision = 0 })).IsConflict);
        Assert.True(Assert.Throws<ConfigException>(() =>
            _store.SaveTemplateChange(update, Client, choice, revision - 1, Author, Now)).IsConflict);
        var before = File.ReadAllBytes(TasksPath);
        Directory.CreateDirectory(TasksPath + ".tmp");
        var failure = Record.Exception(() => Save(update, choice));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Directory.Delete(TasksPath + ".tmp");
        Assert.Equal(before, File.ReadAllBytes(TasksPath));
        Assert.Equal(revision, _store.ConfigRevision);
        Assert.Equal(1, Status(update).MaxRevision);
        Assert.Equal(1, Assert.Single(_store.GetTasks()).Revision);
        _store = Open();
        Assert.Equal(2, Save(update, choice).Revision);
    }

    [Fact]
    public void Missing_corrupt_swapped_and_recovered_history_never_authorizes_an_update()
    {
        var draft = Draft();
        var first = Install(Sign(draft));
        var other = Sign(Draft());
        Install(other);
        var update = Sign(draft with { Revision = 2 });
        var file = Read();
        var records = file.TemplateHistory!;
        string id = draft.Id.ToString();
        var valid = records[id];
        var choice = new TemplateChangeChoice(first.Id, first.Revision, false, true);
        void Check(string state)
        {
            Rewrite(file);
            Assert.Equal(state, Status(update).State);
            Assert.Throws<TemplateException>(() => Preview(update, choice));
            Assert.Throws<TemplateException>(() => Save(update, choice));
        }
        records.Remove(id);
        Check("legacy");
        records[id] = new("not base64");
        Check("incompatible");
        records[id] = records[other.Definition.Id.ToString()];
        Check("incompatible");
        records[id] = valid;
        Rewrite(file);
        Save(update, choice);
        File.WriteAllText(TasksPath, "{");
        _store = Open();
        Assert.NotEmpty(_store.Problems);
        Assert.Equal("incompatible", Status(update).State);
        _store.SaveSettings(_store.GetSettings());
        _store = Open();
        Assert.Equal("incompatible", Status(update).State);
    }

    [Fact]
    public void Broken_history_fields_do_not_revert_local_edits_and_ambiguous_task_ids_are_rejected()
    {
        var draft = Draft();
        var task = Install(Sign(draft));
        var update = Sign(draft with { Revision = 2 });
        task.Name = "Edited after install";
        Edit(task);
        var file = Read();
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(TasksPath))!;
        json["template_history"]![draft.Id.ToString()]!["data"] = 1;
        File.WriteAllText(TasksPath, json.ToJsonString());
        _store = Open();
        Assert.Empty(_store.Problems);
        Assert.Equal(task.Name, Assert.Single(_store.GetTasks()).Name);
        Assert.Equal("incompatible", Status(update).State);
        var duplicate = task.Clone();
        duplicate.Id = Guid.Parse(task.Id).ToString("N");
        file.Tasks.Add(duplicate);
        Rewrite(file);
        Assert.Equal("incompatible", Status(update).State);
    }

    [Fact]
    public void Invalid_local_paths_permissions_and_account_changes_cannot_be_approved()
    {
        var draft = Draft();
        var original = Install(Sign(draft));
        var next = Sign(draft with { Revision = 2 });
        var empty = _store.SaveCredential(new Credential { Kind = CredentialKinds.ArchivePassword, User = "none" }, null);
        var wrong = _store.SaveCredential(new Credential { Kind = CredentialKinds.Db, User = "db" }, "private");
        int revision = original.Revision;
        void Reject(Action<TaskDefinition> modify)
        {
            var task = original.Clone();
            modify(task);
            var edited = _store.SaveTask(task, revision, Author, Now).Saved;
            revision = edited.Revision;
            long stamp = _store.ConfigRevision;
            var choice = new TemplateChangeChoice(task.Id, revision, false, true);
            Assert.True(Record.Exception(() => Preview(next, choice)) is ConfigException or TemplateException);
            Assert.True(Record.Exception(() => Save(next, choice)) is ConfigException or TemplateException);
            Assert.Equal(stamp, _store.ConfigRevision);
        }
        Reject(t => t.Events.Pre.Add(new() { Command = "unsafe" }));
        Reject(t => t.BackupType = BackupTypes.Mirror);
        Reject(t => t.Sources[0].Path = "%USERPROFILE%");
        Reject(t => t.Sources[0].Id = TaskDefinition.NewId());
        Reject(t => t.Destinations[0].Path = "relative");
        Reject(t => t.Destinations[0] = new() { Kind = DestinationKinds.Ftp, Host = "example.org", Path = "/backup", CredentialId = wrong.Id });
        Reject(t => t.Archive = new() { Format = ArchiveFormats.Zip, Encrypt = true, PasswordCredentialId = empty.Id });
    }

    [Fact]
    public void Mixed_task_rechecks_consents_keeps_the_local_database_hint_and_requires_staged_sets()
    {
        var draft = TemplateAuthor.Create("Mixed", [new("docs", SourceKinds.Folder, true)],
            [new("db", DbEngines.MySql)], new TemplateFilters([], [], []));
        var task = Install(Sign(draft));
        var next = Sign(draft with { Revision = 2 });
        task.DbServers[0].DataDir = _temp.Combine("server-data");
        var edited = Edit(task);
        var choice = new TemplateChangeChoice(edited.Id, edited.Revision, false, true,
            QuiesceConfirmed: true, GlobalRolesConfirmed: true);
        Assert.Throws<TemplateException>(() => Preview(next, choice with { QuiesceConfirmed = false }));
        Assert.Throws<TemplateException>(() => Save(next, choice with { GlobalRolesConfirmed = false }));
        var saved = Save(next, choice);
        Assert.Equal(task.DbServers[0].DataDir, saved.DbServers[0].DataDir);
        Assert.Equal(task.DbServers[0].Id, saved.DbServers[0].Id);
        saved.Layout.SeparateFolders = false;
        var changed = Edit(saved);
        Assert.Equal("incompatible", Status(next).State);
        Assert.Throws<TemplateException>(() => Save(next, choice with { Rollback = true, TaskRevision = changed.Revision }));
    }
}
