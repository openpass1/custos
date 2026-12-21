using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Transfer;

namespace Custos.Core.Tests;

public sealed class WorkspaceDatabaseConfigTests : IDisposable
{
    private const string Author = "server:operator";
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 11, 12, 13, 410, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly ConfigStore _store;

    public WorkspaceDatabaseConfigTests()
    {
        _store = new ConfigStore(_temp.Path, new XorProtector());
        _store.Load();
    }

    public void Dispose() => _temp.Dispose();

    private static TaskDefinition Plan(string engine = DbEngines.PostgreSql) => new()
    {
        Id = "12345678-9abc-4def-bcde-123456789abc",
        WorkspaceDatabaseId = Guid.NewGuid().ToString("N"),
        Name = "Офис", BackupType = BackupTypes.Full,
        DbServers = [new TaskDatabaseServer
        {
            Engine = engine, Host = "localhost", Port = DbEngines.DefaultPort(engine), BinDir = "/usr/bin",
            WorkspaceInstanceId = new string('b', 64), AllDatabases = false, Include = ["Склад", "office_private"],
        }],
        Destinations = [new TaskDestination { Path = "/backup/primary" }, new TaskDestination { Path = "/backup/secondary" }],
        Vss = new() { Enabled = false }, Schedule = new() { CatchUp = false },
        Verify = new() { EveryRuns = 1 }, Retention = new() { Mode = RetentionModes.None },
    };

    private TaskDefinition Save(TaskDefinition task, int? revision = null) =>
        _store.SaveWorkspaceDatabaseTask(task, revision, _store.ConfigRevision, Author, Now, _ => { }).Saved;

    private static JsonElement Json(TaskDefinition task) => JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition);

    [Theory]
    [InlineData(DbEngines.PostgreSql, ArchiveFormats.Zip)]
    [InlineData(DbEngines.MariaDb, ArchiveFormats.None)]
    [InlineData(DbEngines.MySql, ArchiveFormats.Zip)]
    public void Only_the_reviewed_and_stamped_revision_is_published(string engine, string format)
    {
        var original = Plan(engine);
        original.Name = "  Офис  ";
        original.Archive.Format = format;
        long revision = _store.ConfigRevision;
        var preview = _store.PreviewWorkspaceDatabaseTask(original, null, revision);
        Assert.Equal("Офис", preview.Name);
        Assert.Equal("  Офис  ", original.Name);
        Assert.Equal(0, preview.Revision);
        Assert.Null(preview.UpdatedAt);
        Assert.Null(preview.UpdatedBy);
        Assert.Empty(_store.GetTasks());
        Assert.Equal(revision, _store.ConfigRevision);

        JsonElement? approval = null;
        var saved = _store.SaveWorkspaceDatabaseTask(preview, null, revision, Author, Now, stamped =>
        {
            Assert.Empty(_store.GetTasks());
            Assert.Equal(1, stamped.Revision);
            Assert.Equal(Author, stamped.UpdatedBy);
            Assert.Equal(Now.AddMilliseconds(-410), stamped.UpdatedAt);
            approval = Json(stamped);
            stamped.Destinations.Clear();
            preview.DbServers[0].Include.Add("other");
        }).Saved;

        Assert.Equal(approval!.Value.GetRawText(), Json(saved).GetRawText());
        Assert.Equal(original.WorkspaceDatabaseId, approval.Value.GetProperty("workspace_database_id").GetString());
        Assert.Equal(original.DbServers[0].WorkspaceInstanceId,
            approval.Value.GetProperty("db_servers")[0].GetProperty("workspace_instance_id").GetString());
        _store.Load();
        Assert.Empty(_store.Problems);
        Assert.Equal(approval.Value.GetRawText(), Json(Assert.Single(_store.GetTasks())).GetRawText());
        Assert.True(Assert.Throws<ConfigException>(() =>
            _store.SaveWorkspaceDatabaseTask(preview, null, revision, Author, Now, _ => Assert.Fail())).IsConflict);
        saved.Enabled = false;
        var changed = Save(saved, 1);
        Assert.Equal(2, changed.Revision);
        Assert.False(changed.Enabled);
    }

    [Fact]
    public void Failed_permit_write_and_stale_preview_cannot_replace_the_last_approved_task()
    {
        var saved = Save(Plan());
        var edit = saved.Clone();
        edit.Destinations.Clear();
        edit.Destinations.Add(new TaskDestination { Path = "/other" });
        long revision = _store.ConfigRevision;
        Assert.Throws<IOException>(() =>
            _store.SaveWorkspaceDatabaseTask(edit, 1, revision, Author, Now, _ => throw new IOException()));
        Assert.Equal(revision, _store.ConfigRevision);
        Assert.True(Assert.Throws<ConfigException>(() => _store.PreviewWorkspaceDatabaseTask(edit, 0, revision)).IsConflict);
        _store.SaveCredential(new Credential { User = "new" }, "secret");
        Assert.True(Assert.Throws<ConfigException>(() => _store.PreviewWorkspaceDatabaseTask(edit, 1, revision)).IsConflict);
        Assert.True(Assert.Throws<ConfigException>(() =>
            _store.SaveWorkspaceDatabaseTask(edit, 1, revision, Author, Now, _ => Assert.Fail())).IsConflict);
        _store.Load();
        Assert.Equal(Json(saved).GetRawText(), Json(Assert.Single(_store.GetTasks())).GetRawText());
    }

    [Fact]
    public void Rejects_wrong_authority_forged_ids_and_downgrades_on_all_ordinary_routes()
    {
        var task = Plan();
        RejectOrdinary(task);
        var partial = task.Clone();
        partial.WorkspaceDatabaseId = null;
        RejectOrdinary(partial);
        partial = task.Clone();
        partial.DbServers[0].WorkspaceInstanceId = null;
        RejectOrdinary(partial);
        var marker = JsonSerializer.SerializeToElement(false);
        RejectOrdinary(new TaskDefinition { Name = "Projected", ExtensionData = new() { ["WORKSPACE_DATABASE"] = marker } });
        RejectOrdinary(new TaskDefinition
        {
            Name = "Malformed",
            DbServers = [new TaskDatabaseServer { BinDir = "/usr/bin", ExtensionData = new() { ["WorkspaceInstanceId"] = marker } }],
        });
        var saved = Save(task);
        var stripped = new TaskDefinition { Name = "Other", Id = saved.Id };
        RejectOrdinary(stripped, 1);
        var account = new Credential { Kind = CredentialKinds.Db, User = "original" };
        _store.SaveCredential(account, "preserved");
        var secret = new ServerCredential(account.Id, account.Kind, "changed", null, "overwritten");
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(Json(stripped), 1, [secret], Now));
        Assert.Equal("preserved", _store.GetPassword(account.Id));
        stripped.Id = saved.Id.ToUpperInvariant();
        RejectOrdinary(stripped, 1);
        stripped.Id = Guid.Parse(saved.Id).ToString("N");
        RejectOrdinary(stripped);
        stripped.Id = TaskDefinition.NewId();
        stripped.Name = "  ОФИС ";
        RejectOrdinary(stripped);
        Assert.Throws<ConfigException>(() => _store.SetEnabled(saved.Id, false, Author, Now));
        Assert.Throws<ConfigException>(() => _store.DeleteTask(saved.Id));
        Assert.Throws<ConfigException>(() => _store.DeleteTask(saved.Id, allowApplication: true));
        Assert.Throws<ConfigException>(() => _store.DeleteTask(saved.Id.ToUpperInvariant(), allowWorkspaceDatabase: true));
        var reused = saved.Clone();
        reused.Id = TaskDefinition.NewId();
        reused.Name = "Other";
        Assert.Throws<ConfigException>(() => Save(reused));
        reused = saved.Clone();
        reused.WorkspaceDatabaseId = Guid.NewGuid().ToString("N");
        Assert.Throws<ConfigException>(() => Save(reused, 1));
        var application = new TaskDefinition
        {
            Id = saved.Id, Name = "Application", Application = ApplicationPolicy.Reference("wordpress", new string('A', 64), strict: false),
            BackupType = BackupTypes.Full, Destinations = [new TaskDestination { Path = "/backup/application" }],
        };
        Assert.Throws<ConfigException>(() => _store.SaveApplication(application, 1, _store.ConfigRevision, Author, Now));
        Assert.Equal(saved.Id, _store.DeleteTask(saved.Id, allowWorkspaceDatabase: true)!.Id);
        _store.SaveTask(new TaskDefinition { Id = task.Id, Name = "Regular" }, null, Author, Now);
        Assert.Throws<ConfigException>(() => Save(task, 1));
        _store.DeleteTask(task.Id);
        _store.SaveApplication(application, null, _store.ConfigRevision, Author, Now);
        Assert.Throws<ConfigException>(() => Save(task, 1));
    }

    [Fact]
    public void A_rejected_import_is_atomic_and_regular_database_tasks_remain_portable()
    {
        var plain = Plan();
        plain.WorkspaceDatabaseId = null;
        plain.DbServers[0].WorkspaceInstanceId = null;
        var saved = _store.SaveTask(plain, null, Author, Now).Saved;
        var export = TaskExport.Create([saved], [], null, null, null, "receiver", Now);
        Assert.Equal(saved.Id, Assert.Single(TaskExport.Read(TaskExport.Serialize(export)).Tasks).Id);
        Assert.DoesNotContain("workspace_", Json(saved).GetRawText(), StringComparison.Ordinal);

        var managed = Plan();
        managed.Name = "Another";
        managed.Id = TaskDefinition.NewId();
        var user = new Credential { User = "test" };
        Assert.Throws<ConfigException>(() => _store.Import([saved, managed], [(user, "secret")], Author, Now, keepIds: true));
        Assert.Null(_store.GetCredential(user.Id));
        Assert.Equal(saved.Revision, Assert.Single(_store.GetTasks()).Revision);
        Assert.Throws<ExportException>(() => TaskExport.Create([managed], [], null, null, null, "receiver", Now));
        export.Tasks.Add(managed);
        Assert.Throws<ExportException>(() => TaskExport.Serialize(export));
        var forged = JsonSerializer.SerializeToUtf8Bytes(export, ConfigJsonContext.Default.ExportFile);
        Assert.Throws<ExportException>(() => TaskExport.Read(forged));
    }

    [Fact]
    public void The_panel_receives_only_a_non_executable_projection()
    {
        var saved = Save(Plan());
        var snapshot = _store.BuildSnapshot(new LinkState { Overwritten = [Json(saved)] });
        string text = Encoding.UTF8.GetString(snapshot);
        Assert.DoesNotContain(saved.WorkspaceDatabaseId!, text);
        Assert.DoesNotContain(saved.DbServers[0].WorkspaceInstanceId!, text);
        Assert.DoesNotContain("office_private", text);
        Assert.DoesNotContain("/backup", text);
        Assert.DoesNotContain("/usr/bin", text);
        using var document = JsonDocument.Parse(snapshot);
        Assert.Empty(document.RootElement.GetProperty("overwritten").EnumerateArray());
        var view = Assert.Single(document.RootElement.GetProperty("tasks").EnumerateArray());
        Assert.True(view.GetProperty("workspace_database").GetBoolean());
        Assert.False(view.TryGetProperty("workspace_helper", out _));
        Assert.Equal(saved.Id, view.GetProperty("id").GetString());
        Assert.Equal(saved.Name, view.GetProperty("name").GetString());
        Assert.Empty(view.GetProperty("db_servers").EnumerateArray());
        Assert.Empty(view.GetProperty("destinations").EnumerateArray());
        _store.DeleteTask(saved.Id, allowWorkspaceDatabase: true);
        var orphan = saved.Clone();
        orphan.WorkspaceDatabaseId = null;
        using var deleted = JsonDocument.Parse(_store.BuildSnapshot(new LinkState { Overwritten = [Json(orphan), Json(saved)] }));
        Assert.Empty(deleted.RootElement.GetProperty("overwritten").EnumerateArray());
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(view, 1, [], Now));
    }

    [Theory]
    [InlineData("00:00", true)]
    [InlineData("23:00", true)]
    [InlineData("23:59", false)]
    [InlineData("24:00", false)]
    [InlineData("7:00", false)]
    [InlineData(" 7:00", false)]
    public void The_database_policy_checks_the_hour_before_the_general_task_validator(string time, bool valid)
    {
        var task = Plan();
        task.Schedule.Times = [time];
        Assert.Equal(valid, WorkspaceDatabasePolicy.IsTask(task));
    }

    [Fact]
    public void The_panel_can_request_only_a_manual_run_or_a_single_daily_hour_without_catch_up()
    {
        var task = Plan();
        task.Schedule = new() { Type = ScheduleTypes.Manual, Times = [], CatchUp = false };
        var saved = Save(task);
        Assert.Empty(saved.Schedule.Times);
        saved.Schedule = new() { Times = ["23:00"], CatchUp = false };
        Assert.Equal("23:00", Assert.Single(Save(saved, 1).Schedule.Times));
    }

    [Fact]
    public void The_database_endpoint_refuses_unreviewed_side_effects_and_ambiguous_connections()
    {
        Reject(t => t.WorkspaceDatabaseId = new string('A', 32));
        Reject(t => t.WorkspaceDatabaseId = Guid.Empty.ToString("N"));
        Reject(t => t.Id = t.Id.ToUpperInvariant());
        Reject(t => t.Application = ApplicationPolicy.Reference("wordpress", new string('A', 64), strict: false));
        Reject(t => t.Sources.Add(new TaskSource { Path = "/etc" }));
        Reject(t => t.Events.Pre.Add(new()));
        Reject(t => t.Events.Post.Add(new()));
        Reject(t => t.Events.After = AfterActions.Shutdown);
        Reject(t => t.Events.ExtensionData = new() { ["future"] = Json(t) });
        Reject(t => t.Vss.Enabled = true);
        Reject(t => t.Schedule.CatchUp = true);
        Reject(t => t.Schedule.Type = ScheduleTypes.Weekly);
        Reject(t => t.Schedule.Type = ScheduleTypes.Manual);
        Reject(t => t.Schedule.DaysOfWeek.Remove(3));
        Reject(t => t.Schedule.Times = ["12:45"]);
        Reject(t => t.Schedule.Times = ["24:00"]);
        Reject(t => t.Schedule.Times = ["12:00", "13:00"]);
        Reject(t => t.Filters.Include.Add("*.sql"));
        Reject(t => t.ForceFull.EveryRuns = 2);
        Reject(t => t.BackupType = BackupTypes.Incremental);
        Reject(t => t.Archive.Format = ArchiveFormats.SevenZip);
        Reject(t => t.Archive.PasswordCredentialId = TaskDefinition.NewId());
        Reject(t => t.Verify.EveryRuns = 0);
        Reject(t => t.Retention.Mode = RetentionModes.Count);
        Reject(t => t.Retention.MaxAgeDays = 1);
        Reject(t => t.Layout.SeparateFolders = false);
        Reject(t => t.Layout.ShortenIncompatiblePaths = true);
        Reject(t => t.Destinations.Clear());
        Reject(t => t.Destinations = [.. Enumerable.Range(1, 5).Select(i => new TaskDestination { Path = $"/target{i}" })]);
        Reject(t => t.Destinations[0].Kind = DestinationKinds.S3);
        Reject(t => t.Destinations[0].WormDays = 1);
        Reject(t => t.Destinations[0].PartMb = 100);
        Reject(t => t.Destinations[0].Path = "/backup/../other");
        Reject(t => t.Destinations[0].Path = "/backup/{task}");
        Reject(t => t.Destinations[0].Path = "/backup/secondary/child");
        Reject(t => t.Destinations[0].Id = t.Destinations[1].Id);
        Reject(t => t.DbServers.Add(new()));
        Reject(t => t.DbServers[0].Engine = DbEngines.SqlServer);
        Reject(t => t.DbServers[0].Host = "remote.invalid");
        Reject(t => t.DbServers[0].BinDir = "/usr/../tools");
        Reject(t => t.DbServers[0].Port = 0);
        Reject(t => t.DbServers[0].CredentialId = TaskDefinition.NewId());
        Reject(t => t.DbServers[0].WorkspaceInstanceId = new string('F', 64));
        Reject(t => t.DbServers[0].AllDatabases = true);
        Reject(t => t.DbServers[0].Exclude.Add("omitted"));
        Reject(t => t.DbServers[0].Include.Clear());
        Reject(t => t.DbServers[0].Include.Add(""));
        Reject(t => t.DbServers[0].Include.Add("Склад"));
        Reject(t => t.DbServers[0].Include = [.. Enumerable.Range(1, 65).Select(i => $"db{i}")]);
        Reject(t => t.DbServers[0].DirectoryObject = "external");
        Assert.Empty(_store.GetTasks());

        void Reject(Action<TaskDefinition> mutate)
        {
            var task = Plan();
            mutate(task);
            Assert.Throws<ConfigException>(() => _store.PreviewWorkspaceDatabaseTask(task, null, _store.ConfigRevision));
            Assert.Throws<ConfigException>(() =>
                _store.SaveWorkspaceDatabaseTask(task, null, _store.ConfigRevision, Author, Now, _ => Assert.Fail()));
        }
    }

    [Fact]
    public void The_selection_is_case_sensitive_limited_and_excludes_system_databases()
    {
        var task = Plan(DbEngines.MariaDb);
        var server = task.DbServers[0];
        server.Port = 3307;
        Assert.False(WorkspaceDatabasePolicy.IsServer(server));
        server.Port = 3306;
        server.Include = ["Data", "data", .. Enumerable.Range(1, 62).Select(i => $"db{i}")];
        Assert.True(WorkspaceDatabasePolicy.IsServer(server));
        foreach (string name in new[] { "information_schema", "performance_schema", "sys", "MySQL" })
        {
            Assert.False(WorkspaceDatabasePolicy.IsDatabaseName(DbEngines.MySql, name));
            Assert.False(WorkspaceDatabasePolicy.IsDatabaseName(DbEngines.MariaDb, name));
        }
        foreach (string name in new[] { "postgres", "template0", "template1", "line\nbreak", "a\u202eb", "\ufffd",
            "--option", "dbname=other", "postgres://remote", " space", new string('а', 32) })
        {
            Assert.False(WorkspaceDatabasePolicy.IsDatabaseName(DbEngines.PostgreSql, name));
        }
        Assert.True(WorkspaceDatabasePolicy.IsDatabaseName(DbEngines.PostgreSql, new string('a', 63)));
    }

    private void RejectOrdinary(TaskDefinition task, int? revision = null)
    {
        var before = _store.ConfigRevision;
        Assert.Throws<ConfigException>(() => _store.SaveTask(task, revision, Author, Now));
        Assert.Throws<ConfigException>(() => _store.Import([task], [], Author, Now));
        Assert.Throws<ConfigException>(() => _store.Import([task], [], Author, Now, keepIds: true));
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(Json(task), revision ?? 0, [], Now));
        Assert.Equal(before, _store.ConfigRevision);
    }
}
