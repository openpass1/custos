using System.Globalization;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Service.Platform;
using Custos.Linux.Analysis;

namespace Custos.Linux.Tests;

/// <summary>Two private servers started by tools/test-mariadb-ports.sh, with different data under the same names.</summary>
public sealed class DatabasePortTests
{
    [Fact]
    public void Local_database_inspection_backup_and_restore_agree_on_the_instance()
    {
        string? root = Environment.GetEnvironmentVariable("CUSTOS_TEST_MARIADB_PAIR");
        Assert.SkipWhen(string.IsNullOrEmpty(root), "Run tools/test-mariadb-ports.sh to create two temporary servers.");
        var servers = File.ReadAllLines(Path.Combine(root, "ports")).Select(line => new TaskDatabaseServer
        {
            Host = "localhost", Engine = DbEngines.MariaDb, Port = int.Parse(line, CultureInfo.InvariantCulture),
            BinDir = Path.Combine(root, "bin"),
        }).ToList();
        Assert.Equal(2, servers.Count);
        Assert.NotEqual(servers[0].Port, servers[1].Port);
        servers[1].AllDatabases = false;
        servers[1].Include = ["shop", "Shop"];
        var token = TestContext.Current.CancellationToken;
        var inventory = DatabaseDiscovery.Read("/proc", token);
        foreach (var server in servers)
        {
            var match = Assert.Single(inventory.Candidates, c => c.TcpPorts.Contains(server.Port!.Value));
            Assert.Equal(DbEngines.MariaDb, match.Engine);
            Assert.Contains(Path.Combine(root, $"db-{server.Port}.sock"), match.UnixSockets);
            Assert.Equal("unknown", match.ApplicationBinding);
        }

        var platform = new LinuxBackupPlatform(new ConfigStore(DataFolders.Config, new KeyFileProtector()), new ShadowCopies(DataFolders.PendingShadowsFile));
        foreach (var server in servers)
        {
            var info = platform.CreateDbClient(server, null).Inspect(token);
            Assert.Equal(Path.Combine(root, $"data-{server.Port}"), Path.TrimEndingDirectorySeparator(info.DataDir!));
            Assert.True(info.CaseSensitiveNames);
        }

        // The socket itself must work. Accidentally pointing at the other instance must fail before any dump.
        var socket = new DbLocalAccess(Path.Combine(root, $"db-{servers[0].Port}.sock"));
        Assert.Contains("shop", new ProcessDbClient(servers[0], null, local: socket).Inspect(token).Databases);
        var wrong = Assert.Throws<DbException>(() => new ProcessDbClient(servers[1], null, local: socket).Inspect(token));
        Assert.Equal(Messages.Format(Messages.DbSocketPortMismatch, servers[0].Port, servers[1].Port), wrong.Message);

        var task = new TaskDefinition
        {
            Name = "Two instances", DbServers = servers, BackupType = BackupTypes.Full,
            Destinations = [new TaskDestination { Path = TestPlace.NewFolder("backup") }],
            Vss = new VssOptions { Enabled = false }, Verify = new VerifyOptions { EveryRuns = 1 },
        };
        var report = DatabaseAssessment.TaskSources(new AnalysisReport(DateTimeOffset.UtcNow,
            new StorageInventory("found", "selected", [], []), inventory), task, platform, _ => null, true, token);
        Assert.True(report.DatabaseConnectionAttempted);
        Assert.Equal(2, report.Databases.Sources!.Length);
        Assert.All(report.Databases.Sources!, source =>
        {
            Assert.Equal("verified", source.Readiness.Connection);
            Assert.Equal("visible", source.Readiness.Selection);
            Assert.Equal(2, source.Readiness.SelectedCount);
        });

        var log = new Log();
        using var gate = new PauseGate();
        var result = new BackupEngine(platform, new MemoryFileStateStore(), log).Run(new BackupRequest
        {
            Task = task, RunId = Guid.NewGuid().ToString(), Trigger = RunTriggers.Manual, StartedAt = DateTimeOffset.UtcNow,
        }, gate, token);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.Equal(4, result.Databases.Count);
        var sets = SetCatalog.Scan(task.Destinations[0].Path, task.Id);
        var set = Assert.Single(sets);
        string restored = TestPlace.NewFolder("restored");
        var restore = new RestoreEngine(log).Run(new RestoreRequest
        {
            Sets = sets, Set = set, TargetFolder = restored, Access = new ArchiveAccess(platform.Archives, null),
        }, token);
        Assert.True(restore.Status == RunStatuses.Success, restore.ErrorMessage);
        foreach (var server in servers)
        {
            foreach (string name in new[] { "shop", "Shop" })
            {
                var dump = Assert.Single(set.Header.Databases, d => d.Name == name && d.Server == $"localhost:{server.Port}");
                Assert.True(dump.Ok);
                // The script imports the restored SQL through the private socket into an empty database.
                File.Copy(Path.Combine(restored, dump.File!), Path.Combine(root, $"{server.Port}-{name}.sql"));
            }
        }
    }

    private sealed class Log : IRunLog
    {
        public void Write(RunLogLevel level, string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);
    }
}
