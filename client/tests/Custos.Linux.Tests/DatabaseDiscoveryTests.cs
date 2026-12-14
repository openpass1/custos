using System.Globalization;
using System.Text.Json;
using Custos.Core.Model;
using Custos.Linux.Analysis;

namespace Custos.Linux.Tests;

public sealed class DatabaseDiscoveryTests
{
    private readonly string _proc = TestPlace.NewFolder("scoped-databases");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public DatabaseDiscoveryTests() => Namespaces(Path.Combine(_proc, "self"));

    internal static void Namespaces(string dir, int? network = 701, int? mount = 702)
    {
        string ns = Directory.CreateDirectory(Path.Combine(dir, "ns")).FullName;
        if (network.HasValue)
        {
            File.CreateSymbolicLink(Path.Combine(ns, "net"), $"net:[{network}]");
        }

        if (mount.HasValue)
        {
            File.CreateSymbolicLink(Path.Combine(ns, "mnt"), $"mnt:[{mount}]");
        }
    }

    private string Server(int pid, string comm, int? network = 701, int? mount = 702, string? cgroup = null)
    {
        string dir = Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture));
        Namespaces(dir, network, mount);
        Directory.CreateDirectory(Path.Combine(dir, "fd"));
        File.WriteAllText(Path.Combine(dir, "comm"), comm + "\n");
        File.WriteAllText(Path.Combine(dir, "status"), "PPid:\t0\n");
        File.WriteAllText(Path.Combine(dir, "cgroup"), cgroup ?? "0::/\n");
        File.CreateSymbolicLink(Path.Combine(dir, "fd", "5"), "socket:[85]");
        File.CreateSymbolicLink(Path.Combine(dir, "fd", "6"), "socket:[86]");
        return dir;
    }

    private static void Tables(string root, int port, string path)
    {
        string net = Directory.CreateDirectory(Path.Combine(root, "net")).FullName;
        File.WriteAllText(Path.Combine(net, "tcp"), $"header\n0: 0100007F:{port:X4} addr 0A _ _ _ _ _ 85\n");
        File.WriteAllText(Path.Combine(net, "tcp6"), "header\n1: 00000000000000000000000000000000:0CEA addr 0A _ _ _ _ _ 87\n");
        File.WriteAllText(Path.Combine(net, "unix"), $"header\nu: 2 0 00010000 0001 01 86 {path}\n");
    }

    [Fact]
    public void Exited_servers_waiting_to_be_reaped_are_not_live_candidates()
    {
        Tables(_proc, 5432, "/run/pg");
        string old = Server(1, "postgres");
        string dead = Server(2, "mongod");
        File.WriteAllText(Path.Combine(old, "status"), "Name:\tpostgres\nState:\tZ (zombie)\nPPid:\t0\n");
        File.WriteAllText(Path.Combine(dead, "status"), "State:\tX (dead)\nPPid:\t0\n");
        Assert.Equal("not_found", DatabaseDiscovery.Read(_proc, Token).State);

        string active = Server(3, "postgres");
        File.WriteAllText(Path.Combine(active, "status"), "State:\tS (sleeping)\nPPid:\t0\n");
        var db = DatabaseDiscovery.Read(_proc, Token);
        Assert.Equal("found", db.State);
        Assert.Equal(3, Assert.Single(db.Candidates).ProcessId);
    }

    [Fact]
    public void Same_inode_in_different_networks_does_not_cross_and_mount_scope_is_independent()
    {
        Tables(_proc, 5410, "/run/host");
        Server(1, "postmaster");
        string container = Server(2, "mongod", network: 811, mount: 812, cgroup: "0::/system.slice/docker-privateXYZ.scope");
        Tables(container, 27018, "/run/inside");
        Server(3, "firebird", mount: 813, cgroup: "0::/lxc.payload.12345");
        string sameNetwork = Server(4, "sqlservr", network: 811);
        File.CreateSymbolicLink(Path.Combine(sameNetwork, "fd", "7"), "socket:[87]");

        var db = DatabaseDiscovery.Read(_proc, Token);
        Assert.Equal("found", db.State);
        Assert.Equal(4, db.Candidates.Length);
        Assert.Equal("host", db.Candidates[0].NetworkScope);
        Assert.Equal("host", db.Candidates[0].MountScope);
        Assert.Equal([5410], db.Candidates[0].TcpPorts);
        Assert.Equal(["/run/host"], db.Candidates[0].UnixSockets);
        Assert.Equal("isolated", db.Candidates[1].NetworkScope);
        Assert.Equal("isolated", db.Candidates[1].MountScope);
        Assert.Equal([27018], db.Candidates[1].TcpPorts);
        Assert.Equal(["/run/inside"], db.Candidates[1].UnixSockets);
        Assert.Equal("docker", db.Candidates[1].ContainerRuntime);
        Assert.Equal("host", db.Candidates[2].NetworkScope);
        Assert.Equal("isolated", db.Candidates[2].MountScope);
        Assert.Equal("lxc", db.Candidates[2].ContainerRuntime);
        Assert.Equal("isolated", db.Candidates[3].NetworkScope);
        Assert.Equal("host", db.Candidates[3].MountScope);
        Assert.Equal([3306, 27018], db.Candidates[3].TcpPorts);
        var report = new AnalysisReport(DateTimeOffset.UnixEpoch, new StorageInventory("found", "overview", [], []), db);
        string json = JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport);
        Assert.DoesNotContain("privateXYZ", json, StringComparison.Ordinal);
        Assert.DoesNotContain("12345", json, StringComparison.Ordinal);
        Assert.DoesNotContain("net:[", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0::/docker/1234", "docker")]
    [InlineData("0::/user.slice/libpod-abcd.scope", "podman")]
    [InlineData("0::/kubepods.slice/kubepods-besteffort.slice/docker-private.scope", "kubernetes")]
    [InlineData("12:cpu,cpuacct:/kubepods/besteffort/private", "kubernetes")]
    [InlineData("0::/lxc/101/system.slice", "lxc")]
    [InlineData("0::/system.slice/docker.service/notpodman", null)]
    [InlineData("0::/personal-docker-123.scope/privatelxc", null)]
    public void Cgroup_gives_only_a_hint_and_does_not_decide_namespace_membership(string cgroup, string? hint)
    {
        Tables(_proc, 3307, "/run/example");
        Server(1, "mysqld", cgroup: cgroup);
        var candidate = Assert.Single(DatabaseDiscovery.Read(_proc, Token).Candidates);
        Assert.Equal(hint, candidate.ContainerRuntime);
        Assert.Equal("host", candidate.NetworkScope);
        Assert.Equal("host", candidate.MountScope);
    }

    [Fact]
    public void Missing_namespaces_or_inaccessible_tables_never_fall_back_to_host_sockets()
    {
        Tables(_proc, 3307, "/run/local");
        Server(1, "mongod", network: null);
        Server(2, "mariadbd", network: 812);
        Server(3, "mysqld", mount: null);
        Server(4, "postgres");
        var db = DatabaseDiscovery.Read(_proc, Token);
        Assert.Equal("partial", db.State);
        Assert.Equal(4, db.Candidates.Length);
        Assert.Equal("unknown", db.Candidates[0].NetworkScope);
        Assert.Equal("isolated", db.Candidates[1].NetworkScope);
        Assert.All(db.Candidates.Take(2), c =>
        {
            Assert.Equal("unknown", c.Endpoints);
            Assert.Empty(c.TcpPorts);
            Assert.Empty(c.UnixSockets);
        });
        Assert.Equal("unknown", db.Candidates[2].MountScope);
        Assert.Equal([3307], db.Candidates[3].TcpPorts);
    }

    [Fact]
    public void Foreign_network_budget_never_uses_a_host_endpoint_or_prevents_the_host_scan()
    {
        for (int i = 1; i <= 17; i++)
        {
            Tables(Server(i, "mongod", network: 800 + i), 20000 + i, "/run/isolated");
        }

        Server(18, "mariadbd");
        Tables(_proc, 3307, "/run/host");
        var db = DatabaseDiscovery.Read(_proc, Token);
        Assert.Equal("partial", db.State);
        Assert.Equal(18, db.Candidates.Length);
        Assert.Equal([20016], db.Candidates[15].TcpPorts);
        Assert.Empty(db.Candidates[16].TcpPorts);
        Assert.Empty(db.Candidates[16].UnixSockets);
        Assert.Equal("unknown", db.Candidates[16].Endpoints);
        Assert.Equal([3307], db.Candidates[17].TcpPorts);
    }

    [Fact]
    public void Inaccessible_pid_does_not_hide_a_second_process_in_the_same_namespace()
    {
        Server(1, "mongod", network: 805);
        Tables(Server(2, "mongod", network: 805), 27021, "/run/visible");
        var db = DatabaseDiscovery.Read(_proc, Token);
        Assert.Equal("partial", db.State);
        Assert.Empty(db.Candidates[0].TcpPorts);
        Assert.Equal([27021], db.Candidates[1].TcpPorts);
    }

    [Fact]
    public void Oversize_or_control_bearing_metadata_is_discarded_without_losing_valid_ports()
    {
        Tables(_proc, 27018, "/tmp/mongo\u202Esecret");
        string dir = Server(1, "mongod", cgroup: "0::/docker/" + new string('x', 17000));
        File.CreateSymbolicLink(Path.Combine(dir, "fd", "9"), "socket:[89]");
        File.AppendAllText(Path.Combine(_proc, "net", "unix"), "u: 2 0 00010000 0001 01 89 /" + new string('x', 120) + "\n");
        var candidate = Assert.Single(DatabaseDiscovery.Read(_proc, Token).Candidates);
        Assert.Equal([27018], candidate.TcpPorts);
        Assert.Empty(candidate.UnixSockets);
        Assert.Null(candidate.ContainerRuntime);
        Assert.Throws<OperationCanceledException>(() => DatabaseDiscovery.Read(_proc, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Generic_oracle_processes_are_hints_without_listener_or_instance_inference()
    {
        Tables(_proc, 1522, "/run/tns");
        for (int i = 1; i < 80; i++)
        {
            Server(i, "oracle");
        }

        Server(80, "oracle", mount: 809);
        Server(81, "tnslsnr");
        Server(82, "mongos");
        Server(83, "fbguard");
        var db = DatabaseDiscovery.Read(_proc, Token);
        Assert.Equal("partial", db.State);
        Assert.Equal(3, db.Candidates.Length);
        Assert.All(db.Candidates.Take(2), c =>
        {
            Assert.Equal(DbEngines.Oracle, c.Engine);
            Assert.Equal("process", c.Role);
            Assert.Empty(c.TcpPorts);
            Assert.Empty(c.UnixSockets);
        });
        Assert.Equal("listener", db.Candidates[2].Role);
        Assert.Equal([1522], db.Candidates[2].TcpPorts);
    }
}
