using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class AnalysisTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Desktop_and_service_agree_on_paths_before_an_inventory()
    {
        string[] names = ["/", "/srv/Files ", "/Папка/Новое", "relative", "/srv/../etc", "/a/.", "/srv\tapp", "/x\ny",
            "/" + new string('a', 4095), "/" + new string('a', 4096)];
        foreach (string name in names)
        {
            Assert.Equal(new AnalysisRequest([name]).IsValid(), StorageQuery.ValidPath(name));
        }
    }

    [Fact]
    public void Fresh_report_needs_no_task_and_does_not_read_file_contents()
    {
        string root = TestPlace.NewFolder("inventory");
        string data = Directory.CreateDirectory(Path.Combine(root, "store")).FullName;
        string file = Path.Combine(data, "example");
        File.WriteAllText(file, "private-message");
        string link = Path.Combine(root, "mail");
        Directory.CreateSymbolicLink(link, "store");
        string missing = Path.Combine(root, "missing");
        var report = LinuxInventory.Collect([link, Path.Combine(link, "example"), missing], Token);
        Assert.Equal("found", report.Storage.State);
        var folder = report.Storage.Paths[0];
        Assert.Equal("found", folder.State);
        Assert.Equal(data, folder.Resolved);
        Assert.Equal([link], folder.Links);
        Assert.Contains(report.Storage.Volumes, m => m.MountId == folder.MountId);
        Assert.Equal(file, report.Storage.Paths[1].Resolved);
        Assert.Equal("not_found", report.Storage.Paths[2].State);
        Assert.False(report.SnapshotCreated);
        Assert.False(report.DatabaseConnectionAttempted);
        string json = JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport);
        Assert.DoesNotContain("private-message", json, StringComparison.Ordinal);
        Assert.Contains("\"schema_version\":1", json, StringComparison.Ordinal);
        Assert.Contains(data, Commands.FormatAnalysis(report), StringComparison.Ordinal);
        Assert.Single(Directory.GetFileSystemEntries(data));
        Assert.False(Directory.Exists(missing));
        var overview = LinuxInventory.Collect([], Token);
        Assert.Equal("overview", overview.Storage.Scope);
        Assert.Contains(overview.Storage.Volumes, m => m.MountPoint == "/");
        Assert.Contains(overview.Storage.Paths, p => p.Path == "/var/vmail");
        Assert.Equal("selected", report.Storage.Scope);
    }

    [Fact]
    public void Missing_path_link_cycle_and_remote_mount_are_distinct()
    {
        string dir = TestPlace.NewFolder("links");
        string loop = Path.Combine(dir, "loop");
        Directory.CreateSymbolicLink(loop, "loop");
        string remote = Path.Combine(dir, "remote");
        var table = new MountTable([new(8, 1, "/", "/", "ext4", "/dev/sda1") { MountId = 1 },
            new(0, 7, "/", remote, "nfs", "secret:/volume") { MountId = 2 }]);
        Assert.Equal("link_limit", LinuxInventory.Resolve(loop, table, Token).State);
        Assert.Equal("not_found", LinuxInventory.Resolve(loop + "-gone", table, Token).State);
        var fact = LinuxInventory.Resolve(remote + "/never-traverse", table, Token);
        Assert.Equal("unsupported", fact.State);
        Assert.Equal(2u, fact.MountId);
        Assert.Null(fact.Resolved);
        Assert.Equal("unknown", LinuxInventory.Resolve(dir, new MountTable([]), Token).State);
        Assert.Throws<OperationCanceledException>(() => LinuxInventory.Collect([], new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Free_filesystem_space_is_not_a_snapshot_budget_and_thin_needs_its_own_check()
    {
        const long gib = 1024L * 1024 * 1024;
        var mount = new MountEntry(253, 8, "/", "/mail", "ext4", "/dev/mapper/mail-data");
        var lv = new LogicalVolume("mail", "data", 253, 8, 4 * gib, "-wi-a-----", 0, gib / 256, null);
        var full = Assert.Single(LinuxInventory.Describe([mount], [lv], null));
        Assert.Equal("blocked", full.Snapshot);
        Assert.Equal("vg_space", full.Reason);
        var thin = Assert.Single(LinuxInventory.Describe([mount], [lv with { Attributes = "Vwi-a-tz--", GroupFree = gib }], null));
        Assert.Equal("unknown", thin.Snapshot);
        Assert.Null(thin.GroupFreeBytes);
        Assert.Null(thin.BudgetBytes);
        var absent = Assert.Single(LinuxInventory.Describe([mount], [], "private-output"));
        Assert.Equal("unknown", absent.Snapshot);
        Assert.Equal("lvm_unverified", absent.Reason);
        var plain = Assert.Single(LinuxInventory.Describe([mount with { Source = "/dev/plain", Major = 11111 }], [], null));
        Assert.Equal("unsupported", plain.Snapshot);
    }

    [Fact]
    public void Binds_share_one_budget_and_zfs_subtree_cannot_be_substituted()
    {
        const long gib = 1024L * 1024 * 1024;
        var mount = new MountEntry(253, 1, "/", "/store", "xfs", "/dev/mapper/vg-data");
        var lv = new LogicalVolume("vg", "data", 253, 1, 8 * gib, "-wi-a-----", 4 * gib, gib / 256, null);
        var facts = LinuxInventory.Describe([mount, mount with { Root = "/mail", MountPoint = "/mail" },
            mount with { Minor = 2, MountPoint = "/store/archive", Source = "/dev/mapper/vg-archive" }],
            [lv, lv with { Minor = 2, Name = "archive" }], null);
        Assert.All(facts, v => Assert.InRange(v.BudgetBytes!.Value, gib, 2 * gib));
        Assert.Equal(facts[0].BudgetBytes, facts[1].BudgetBytes);
        Assert.NotEqual(facts[0].Identity, facts[1].Identity);
        var remounted = Assert.Single(LinuxInventory.Describe([mount with { MountId = 987 }], [lv], null));
        Assert.Equal(facts[0].Identity, remounted.Identity);
        var zfs = new MountEntry(0, 8, "/part", "/mail", "zfs", "tank/mail");
        var bind = Assert.Single(LinuxInventory.Describe([zfs], [], null));
        Assert.Equal("blocked", bind.Snapshot);
        Assert.Equal("zfs_bind", bind.Reason);
        var btrfs = Assert.Single(LinuxInventory.Describe([zfs with { FileSystem = "btrfs" }], [], null));
        Assert.NotEqual("eligible", btrfs.Snapshot);
    }

    private static void Server(string proc, string pid, string name, string parent, params string[] inodes)
    {
        string dir = Directory.CreateDirectory(Path.Combine(proc, pid)).FullName;
        if (!Directory.Exists(Path.Combine(proc, "self")))
        {
            DatabaseDiscoveryTests.Namespaces(Path.Combine(proc, "self"));
        }

        DatabaseDiscoveryTests.Namespaces(dir);
        Directory.CreateDirectory(Path.Combine(dir, "fd"));
        File.WriteAllText(Path.Combine(dir, "comm"), name + "\n");
        File.WriteAllText(Path.Combine(dir, "status"), "PPid:\t" + parent + "\n");
        File.WriteAllText(Path.Combine(dir, "cmdline"), "never-report-password");
        foreach (string inode in inodes)
        {
            File.CreateSymbolicLink(Path.Combine(dir, "fd", inode), "socket:[" + inode + "]");
        }
    }

    [Fact]
    public void New_database_candidates_preserve_observed_ports_and_separate_oracle_processes()
    {
        string proc = TestPlace.NewFolder("native-db-facts");
        Server(proc, "1", "sqlservr", "0");
        Server(proc, "2", "sqlservr", "1", "10", "11");
        Server(proc, "3", "firebird", "0", "12");
        Server(proc, "4", "fb_inet_server", "3");
        Server(proc, "5", "mongod", "0", "13");
        Server(proc, "6", "tnslsnr", "0", "14");
        Server(proc, "7", "mongosh", "0");
        Server(proc, "8", "sqlplus", "0");
        Server(proc, "9", "sqlite3", "0");
        var net = Directory.CreateDirectory(Path.Combine(proc, "net")).FullName;
        File.WriteAllText(Path.Combine(net, "tcp"), "header\n0: 0100007F:9CBC addr 0A _ _ _ _ _ 10\n"
            + "1: 0100007F:059A addr 0A _ _ _ _ _ 11\n2: 0100007F:0BEB addr 0A _ _ _ _ _ 12\n"
            + "3: 0100007F:698A addr 0A _ _ _ _ _ 13\n4: 0100007F:05F2 addr 0A _ _ _ _ _ 14\n");
        File.WriteAllText(Path.Combine(net, "tcp6"), "header\n");
        File.WriteAllText(Path.Combine(net, "unix"), "header\n");
        var db = DatabaseDiscovery.Read(proc, Token);
        Assert.Equal("found", db.State);
        Assert.Equal(4, db.Candidates.Length);
        Assert.Equal([1434, 40124], Assert.Single(db.Candidates, c => c.Engine == DbEngines.SqlServer).TcpPorts);
        Assert.Equal([3051], Assert.Single(db.Candidates, c => c.Engine == DbEngines.Firebird).TcpPorts);
        Assert.Equal([27018], Assert.Single(db.Candidates, c => c.Engine == DbEngines.MongoDb).TcpPorts);
        var listener = Assert.Single(db.Candidates, c => c.Engine == DbEngines.Oracle);
        Assert.Equal("listener", listener.Role);
        Assert.Equal([1522], listener.TcpPorts);

        Server(proc, "10", "ora_pmon_SECRET", "0");
        var report = new AnalysisReport(DateTimeOffset.UtcNow, new StorageInventory("found", "overview", [], []),
            DatabaseDiscovery.Read(proc, Token));
        var pmon = Assert.Single(report.Databases.Candidates, c => c.Role == "pmon");
        Assert.Empty(pmon.TcpPorts);
        Assert.Equal("unknown", pmon.Endpoints);
        Assert.False(report.DatabaseConnectionAttempted);
        Assert.Contains("Oracle Net Listener", Commands.FormatAnalysis(report), StringComparison.Ordinal);
        string json = JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport);
        Assert.DoesNotContain("SECRET", json, StringComparison.Ordinal);
        Assert.DoesNotContain("never-report-password", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Binary_engines_do_not_fall_back_to_mysql_local_login()
    {
        foreach (string engine in DbEngines.LocalEngines.Where(DbEngines.IsBinary))
        {
            Assert.Null(DbFinder.LocalAccess(new TaskDatabaseServer { Engine = engine }));
        }

        Assert.Null(DbFinder.ToolFolder(DbEngines.Sqlite));
    }

    [Fact]
    public void Observed_listeners_are_per_process_without_fallback_ports_or_postgres_workers()
    {
        string proc = TestPlace.NewFolder("database-facts");
        Assert.Equal("unknown", DatabaseDiscovery.Read(proc + "/absent", Token).State);
        Assert.Equal("not_found", DatabaseDiscovery.Read(proc, Token).State);
        Server(proc, "1", "mariadbd", "0", "33", "34", "35");
        Server(proc, "2", "mariadbd", "0", "36");
        Server(proc, "3", "postgres", "0", "88");
        Server(proc, "4", "postgres", "3");
        Server(proc, "5", "mysqld", "0");
        var net = Directory.CreateDirectory(Path.Combine(proc, "net")).FullName;
        File.WriteAllText(Path.Combine(net, "tcp"), "header\n0: 0100007F:0CEA addr 0A _ _ _ _ _ 33\n"
            + "1: 0100007F:0CEB addr 0A _ _ _ _ _ 36\n2: 0100007F:0CEC addr 01 _ _ _ _ _ 35\n");
        File.WriteAllText(Path.Combine(net, "tcp6"), "header\n");
        File.WriteAllText(Path.Combine(net, "unix"), "header\nu: 2 0 00010000 0001 01 34 /run/first.sock\n"
            + "u: 2 0 00010000 0001 01 88 /run/.s.PGSQL.5432\nu: 2 0 00010000 0001 01 89 /other.sock\n");
        var db = DatabaseDiscovery.Read(proc, Token);
        Assert.Equal("partial", db.State); // One visible engine has no confirmed endpoint.
        Assert.Equal(4, db.Candidates.Length);
        Assert.Equal([3306], db.Candidates[0].TcpPorts);
        Assert.Equal(["/run/first.sock"], db.Candidates[0].UnixSockets);
        Assert.Equal([3307], db.Candidates[1].TcpPorts);
        Assert.Equal(DbEngines.PostgreSql, db.Candidates[2].Engine);
        Assert.Equal(["/run/.s.PGSQL.5432"], db.Candidates[2].UnixSockets);
        Assert.Empty(db.Candidates[3].TcpPorts);
        Assert.Equal("unknown", db.Candidates[3].Endpoints);
        Assert.All(db.Candidates, c => Assert.Equal("unknown", c.ApplicationBinding));
        File.Delete(Path.Combine(net, "tcp"));
        var partial = DatabaseDiscovery.Read(proc, Token);
        Assert.Equal("partial", partial.State);
        Assert.Empty(partial.Candidates[0].TcpPorts);
    }

    [Fact]
    public async Task Invalid_requests_are_rejected_before_collection()
    {
        Assert.False(new AnalysisRequest(null!).IsValid());
        Assert.False(new AnalysisRequest([null!]).IsValid());
        Assert.False(new AnalysisRequest(Enumerable.Repeat("/", 17).ToArray()).IsValid());
        Assert.False(new AnalysisRequest(["/a/../b"]).IsValid());
        Assert.False(new AnalysisRequest(["/a\0b"]).IsValid());
        Assert.Equal(0, await Commands.RunAsync(["analyze", "--help"]));
        Assert.Equal(1, await Commands.RunAsync(["analyze", "--path", "relative"]));
        Assert.Equal(1, await Commands.RunAsync(["analyze", "--path"]));
        Assert.Equal(1, await Commands.RunAsync(["analyze", "--json", "--json"]));
        Assert.Equal(1, await Commands.RunAsync(["analyze", "--task"]));
        Assert.Equal(1, await Commands.RunAsync(["analyze", "--check-db"]));
        Assert.Equal(1, await Commands.RunAsync(["analyze", "--sqlite", "relative"]));
        Assert.Equal(1, await Commands.RunAsync(["analyze", "--task", "demo", "--sqlite", "/tmp/input"]));
    }
}

[Collection(ServiceGroup.Name)]
public sealed class AnalysisServiceTests(ServiceFixture service)
{
    [Fact]
    public async Task Desktop_storage_query_reuses_local_admin_checks_and_does_not_request_databases()
    {
        var query = new StorageQuery(["/"]);
        var wire = JsonSerializer.Serialize(query, StorageJson.Default.StorageQuery);
        Assert.Equal("{\"paths\":[\"/\"]}", wire);
        var received = JsonSerializer.Deserialize(wire, AnalysisJson.Default.AnalysisRequest);
        Assert.True(received is { CheckDatabases: false, TaskId: null, HasApplications: false, SqliteFile: null } && received.IsValid());
        Task<StorageObservation> Send(StorageQuery request) => service.RequestAsync(StorageQuery.Method,
            request, StorageJson.Default.StorageQuery, StorageJson.Default.StorageObservation);
        if (!service.Hello.IsAdmin)
        {
            var refusal = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(query));
            Assert.Equal(PipeProtocol.Errors.Forbidden, refusal.Code);
            return;
        }
        var selected = await Send(query);
        Assert.True(selected is { Mode: "metadata", SchemaVersion: 1, SnapshotCreated: false, DatabaseConnectionAttempted: false });
        Assert.Equal("selected", selected.Storage.Scope);
        var root = Assert.Single(selected.Storage.Paths);
        Assert.Equal("/", root.Resolved);
        Assert.Contains(selected.Storage.Volumes, volume => volume.MountId == root.MountId);
        var overview = await Send(new StorageQuery([]));
        Assert.Equal("overview", overview.Storage.Scope);
        Assert.Contains(overview.Storage.Volumes, volume => volume.MountPoint == "/");
    }

    [Fact]
    public async Task Report_is_admin_only_and_never_queues_or_edits_a_task()
    {
        var before = await service.SnapshotAsync();
        Task<AnalysisReport> Query(string path) => service.RequestAsync(AnalysisRequest.Method,
            new AnalysisRequest([path]), AnalysisJson.Default.AnalysisRequest, AnalysisJson.Default.AnalysisReport);
        if (!service.Hello.IsAdmin)
        {
            var refusal = await Assert.ThrowsAsync<ServiceRequestException>(() => Query("/"));
            Assert.Equal(PipeProtocol.Errors.Forbidden, refusal.Code);
            return;
        }

        var invalid = await Assert.ThrowsAsync<ServiceRequestException>(() => Query("relative"));
        Assert.Equal(PipeProtocol.Errors.Invalid, invalid.Code);
        var report = await Query("/");
        Assert.Equal("/", Assert.Single(report.Storage.Paths).Resolved);
        var after = await service.SnapshotAsync();
        Assert.Equal(before.Tasks.Select(t => (t.Id, t.Revision)), after.Tasks.Select(t => (t.Id, t.Revision)));
        Assert.Equal(before.States.Select(t => t.LastRun?.RunId), after.States.Select(t => t.LastRun?.RunId));
    }
}
