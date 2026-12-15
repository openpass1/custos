using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service.Platform;
using Microsoft.Data.Sqlite;

namespace Custos.Linux.Tests;

[Collection("Application planner")]
public sealed class DatabaseAssessmentTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static AnalysisReport Empty => new(DateTimeOffset.UtcNow, new StorageInventory("found", "selected", [], []),
        new DatabaseInventory("not_found", []));

    [Fact]
    public void The_service_never_accepts_a_connection_string_command_or_password_from_analysis()
    {
        string id = TaskDefinition.NewId();
        Assert.True(new AnalysisRequest([]) { TaskId = id, Revision = 1, CheckDatabases = true }.IsValid());
        Assert.False(new AnalysisRequest([]) { CheckDatabases = true }.IsValid());
        Assert.False(new AnalysisRequest([]) { TaskId = id }.IsValid());
        Assert.False(new AnalysisRequest([]) { TaskId = "host:3306", Revision = 1 }.IsValid());
        Assert.False(new AnalysisRequest([]) { TaskId = id, Revision = -1 }.IsValid());
        Assert.False(new AnalysisRequest([]) { TaskId = id, Revision = 1, SqliteFile = "/tmp/example" }.IsValid());
        Assert.False(new AnalysisRequest([]) { SqliteFile = "relative.db" }.IsValid());
        Assert.False(new AnalysisRequest([]) { SqliteFile = "/a/../b" }.IsValid());
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"paths":[],"password":"secret"}""", AnalysisJson.Default.AnalysisRequest));
    }

    [Fact]
    public void Only_the_requested_connection_is_inspected_and_a_failed_source_does_not_hide_the_next()
    {
        string bin = TestPlace.NewFolder("mongo-tools");
        foreach (string tool in new[] { "mongodump", "mongosh" })
        {
            string file = Path.Combine(bin, tool);
            File.WriteAllText(file, "not a real program");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        var credential = new Credential { Kind = CredentialKinds.Db, User = "private-user", HasSecret = true };
        var task = new TaskDefinition
        {
            Name = "Private name", Revision = 23,
            DbServers =
            [
                new() { Engine = DbEngines.MongoDb, Host = "one", BinDir = bin, CredentialId = credential.Id },
                new() { Engine = DbEngines.MongoDb, Host = "two", BinDir = bin, CredentialId = credential.Id,
                    AllDatabases = false, Include = ["private-data", "absent"] },
                new() { Engine = DbEngines.MongoDb, Host = "three", BinDir = bin, CredentialId = "missing" },
            ],
        };
        var platform = new ProbePlatform();
        Credential? Account(string id) => id == credential.Id ? credential : null;
        var passive = DatabaseAssessment.TaskSources(Empty, task, platform, Account, false, Token);
        Assert.Equal(0, platform.SecretsRead);
        Assert.False(passive.DatabaseConnectionAttempted);
        Assert.All(passive.Databases.Sources!, s => Assert.Equal("not_checked", s.Readiness.Connection));

        var report = DatabaseAssessment.TaskSources(Empty, task, platform, Account, true, Token);
        Assert.Equal(2, platform.SecretsRead);
        Assert.Equal("database_check", report.Mode);
        Assert.True(report.DatabaseConnectionAttempted);
        Assert.Equal(23, report.Databases.TaskRevision);
        Assert.Equal("not_found", report.Databases.State);
        var sources = report.Databases.Sources!;
        Assert.Equal(3, sources.Length);
        Assert.Equal("failed", sources[0].Readiness.Connection);
        Assert.Equal("verified", sources[1].Readiness.Connection);
        Assert.Equal("8.0.4", sources[1].Readiness.ServerVersion);
        Assert.Equal("missing", sources[1].Readiness.Selection);
        Assert.Equal(1, sources[1].Readiness.SelectedCount);
        Assert.Equal("missing_credentials", sources[2].Readiness.Configuration);
        Assert.Equal("blocked", sources[2].Readiness.Connection);
        Assert.All(sources, s =>
        {
            Assert.Equal("not_checked", s.Readiness.ExportPermission);
            Assert.Equal("not_checked", s.Readiness.Restore);
        });
        string json = JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport);
        Assert.DoesNotContain("private", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private", Commands.FormatAnalysis(report), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(credential.Id, json, StringComparison.Ordinal);
        Assert.Equal("missing", task.DbServers[2].CredentialId);
        Assert.Throws<OperationCanceledException>(() => DatabaseAssessment.TaskSources(Empty, task, platform, Account,
            true, new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData(DbEngines.SqlServer)]
    [InlineData(DbEngines.Oracle)]
    public void Server_staging_needs_an_existing_local_directory_and_does_not_test_write_access(string engine)
    {
        string stage = TestPlace.NewFolder("stage");
        var server = new TaskDatabaseServer { Engine = engine, BinDir = stage, BackupDirectory = stage,
            ServiceName = "PDB1", DirectoryObject = "CUSTOS_DIR", CredentialId = "account" };
        var account = new Credential { Kind = CredentialKinds.Db, User = "operator", HasSecret = true };
        var mounts = LinuxInventory.ReadMountTable(Token);
        var facts = DatabaseAssessment.Metadata(server, account, mounts, Token);
        Assert.Equal("agent_only", facts.Staging);
        Assert.True(facts.FreeBytes > 0);
        Assert.Empty(Directory.GetFileSystemEntries(stage));
        server.BackupDirectory = Path.Combine(stage, "missing");
        Assert.Equal("not_found", DatabaseAssessment.Metadata(server, account, mounts, Token).Staging);
        Assert.Empty(Directory.GetFileSystemEntries(stage));
        File.WriteAllText(server.BackupDirectory, "not a directory");
        Assert.Equal("invalid", DatabaseAssessment.Metadata(server, account, mounts, Token).Staging);
        var remote = new MountTable([new(8, 1, "/", "/", "ext4", "/dev/a"), new(8, 2, "/", stage, "nfs", "remote")]);
        Assert.Equal("unsupported", DatabaseAssessment.Metadata(server, account, remote, Token).Staging);
    }

    [Fact]
    public void A_sqlite_path_is_never_opened_until_requested_on_a_saved_source()
    {
        string folder = TestPlace.NewFolder("sqlite");
        string path = Path.Combine(folder, "local.db");
        var missing = DatabaseAssessment.FileSource(Empty, path, Token);
        Assert.Equal("not_found", Assert.Single(missing.Databases.Sources!).Readiness.Configuration);
        Assert.False(File.Exists(path));
        File.WriteAllText(path, "not a database");
        var passive = DatabaseAssessment.FileSource(Empty, path, Token);
        var file = Assert.Single(passive.Databases.Sources!).Readiness;
        Assert.Equal("file_found", file.Configuration);
        Assert.Equal("embedded", file.Tools.State);
        Assert.Equal("not_checked", file.Connection);
        var task = new TaskDefinition { DbServers = [new() { Engine = DbEngines.Sqlite, DatabasePath = path }] };
        AnalysisReport Check() => DatabaseAssessment.TaskSources(Empty, task, new LocalBackupPlatform(), _ => null, true, Token);
        Assert.Equal("failed", Assert.Single(Check().Databases.Sources!).Readiness.Connection);
        Assert.Equal("not a database", File.ReadAllText(path));
        task.DbServers[0].DatabasePath = CreateDatabase(folder);
        var verified = Assert.Single(Check().Databases.Sources!).Readiness;
        Assert.Equal("verified", verified.Connection);
        Assert.Equal("visible", verified.Selection);
        Assert.Equal(1, verified.SelectedCount);
        Assert.Equal("not_checked", verified.ExportPermission);
    }

    internal static string CreateDatabase(string folder)
    {
        string db = Path.Combine(folder, "new.sqlite");
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        conn.Open();
        using var command = conn.CreateCommand();
        command.CommandText = "CREATE TABLE tickets(id INTEGER PRIMARY KEY)";
        command.ExecuteNonQuery();
        return db;
    }

    [Fact]
    public void Selection_respects_case_exclusions_and_system_databases()
    {
        var facts = new DatabaseReadiness(new("found", "", null));
        var server = new TaskDatabaseServer { Engine = DbEngines.MariaDb, Exclude = ["shop"] };
        var info = new DbServerInfo("11.4", ["shop", "Shop", "mysql"], null);
        Assert.Equal("empty", DatabaseAssessment.Selection(facts, server, info).Selection);
        var distinct = DatabaseAssessment.Selection(facts, server, info with { CaseSensitiveNames = true });
        Assert.Equal("visible", distinct.Selection);
        Assert.Equal(1, distinct.SelectedCount);
        server.AllDatabases = false;
        server.Include = ["mysql"];
        Assert.Equal("visible", DatabaseAssessment.Selection(facts, server, info).Selection);
        server.Engine = DbEngines.Oracle;
        server.Include = ["SHOP"];
        Assert.Equal("missing", DatabaseAssessment.Selection(facts, server, info).Selection);
    }

    private sealed class ProbePlatform : LocalBackupPlatform
    {
        public int SecretsRead { get; private set; }

        public override DbAccount GetDbAccount(string credentialId)
        {
            SecretsRead++;
            return new("private-user", "private-password");
        }

        public override IDbClient CreateDbClient(TaskDatabaseServer server, DbAccount? account) => new Probe(server.Host);
    }

    private sealed class Probe(string host) : IDbClient
    {
        public DbServerInfo Inspect(CancellationToken cancellationToken) => host == "one"
            ? throw new DbException("private-error")
            : new("8.0.4-private-banner", ["admin", "local", "private-data"], "/private-directory");

        public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No backup permitted.");
    }
}

[Collection(ServiceGroup.Name)]
public sealed class SavedAnalysisTests(ServiceFixture service)
{
    [Fact]
    public async Task Admin_can_check_only_a_saved_revision_without_starting_a_backup()
    {
        var request = new AnalysisRequest([]) { TaskId = TaskDefinition.NewId(), Revision = 1, CheckDatabases = true };
        Task<AnalysisReport> Query(AnalysisRequest input) => service.RequestAsync(AnalysisRequest.Method,
            input, AnalysisJson.Default.AnalysisRequest, AnalysisJson.Default.AnalysisReport);
        if (!service.Hello.IsAdmin)
        {
            var denied = await Assert.ThrowsAsync<ServiceRequestException>(() => Query(request));
            Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            return;
        }

        string path = DatabaseAssessmentTests.CreateDatabase(TestPlace.NewFolder("saved-db"));
        string destination = TestPlace.NewFolder("untouched");
        var task = await service.SaveAsync(new TaskDefinition
        {
            Name = "Readiness test", Enabled = false,
            DbServers = [new() { Engine = DbEngines.Sqlite, DatabasePath = path }],
            Destinations = [new() { Path = destination }],
        });
        request = request with { TaskId = task.Id, Revision = task.Revision };
        var stale = await Assert.ThrowsAsync<ServiceRequestException>(() => Query(request with { Revision = task.Revision + 1 }));
        Assert.Equal(PipeProtocol.Errors.Conflict, stale.Code);
        var passive = await Query(request with { CheckDatabases = false });
        Assert.False(passive.DatabaseConnectionAttempted);
        var active = await Query(request);
        Assert.True(active.DatabaseConnectionAttempted);
        Assert.Equal("verified", Assert.Single(active.Databases.Sources!).Readiness.Connection);
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        var snapshot = await service.SnapshotAsync();
        Assert.Equal(task.Revision, Assert.Single(snapshot.Tasks, t => t.Id == task.Id).Revision);
        Assert.Null(Assert.Single(snapshot.States, s => s.TaskId == task.Id).LastRun);
    }
}
