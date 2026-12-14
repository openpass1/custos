using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Custos.Core.Model;
using Custos.Linux.Analysis;

namespace Custos.Linux.Tests;

/// <summary>
/// The disposable runner supplies host PIDs from docker top. The analyzer sees only /proc,
/// with no Docker access or database credentials. No inventory or socket paths in test output.
/// </summary>
public sealed class RealDatabaseDiscoveryTests
{
    [Fact]
    public void Isolated_servers_keep_their_own_listeners_and_process_ids()
    {
        string? engine = Environment.GetEnvironmentVariable("CUSTOS_TEST_DISCOVERY_ENGINE");
        Assert.SkipWhen(engine is null, "Run this test in the native database lab.");
        Assert.True(TestPlace.IsRoot, "The host must be able to inspect other users' descriptors.");
        int port = engine switch
        {
            DbEngines.MongoDb => 27017,
            DbEngines.Firebird => 3050,
            DbEngines.SqlServer => 1433,
            DbEngines.Oracle => 1521,
            _ => throw new InvalidOperationException("Unknown test engine."),
        };

        // Docker does not publish these databases. An unrelated local listener must never
        // supply an endpoint for a process in a different network namespace.
        using var host = new TcpListener(IPAddress.Loopback, 0);
        host.Start();
        int hostPort = ((IPEndPoint)host.LocalEndpoint).Port;
        Assert.NotEqual(port, hostPort);

        var inventory = DatabaseDiscovery.Read("/proc", TestContext.Current.CancellationToken);
        var primary = CheckContainer("CUSTOS_TEST_CONTAINER_PIDS");
        if (engine == DbEngines.Firebird)
        {
            // The second server is also listening on 3050, in its own network namespace.
            // Grouping by engine or port alone would lose one of the two.
            var peer = CheckContainer("CUSTOS_TEST_PEER_PIDS");
            Assert.False(primary.Overlaps(peer));
        }

        HashSet<int> CheckContainer(string variable)
        {
            string? pids = Environment.GetEnvironmentVariable(variable);
            Assert.False(string.IsNullOrEmpty(pids), "The runner provided no Docker process ids.");
            var expected = pids.Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToHashSet();
            var candidates = inventory.Candidates.Where(c => expected.Contains(c.ProcessId) && c.Engine == engine).ToArray();
            Assert.NotEmpty(candidates);
            var listeners = candidates.Where(c => c.TcpPorts.Contains(port)).ToArray();
            Assert.NotEmpty(listeners);
            foreach (var candidate in candidates)
            {
                Assert.Equal("isolated", candidate.NetworkScope);
                Assert.Equal("isolated", candidate.MountScope);
                Assert.True(candidate.ContainerRuntime is null or "docker" or "containerd", "Unexpected runtime label.");
                Assert.Equal("unknown", candidate.ApplicationBinding);
                Assert.DoesNotContain(hostPort, candidate.TcpPorts);
            }

            foreach (var listener in listeners)
            {
                string process = Path.Combine("/proc", listener.ProcessId.ToString(CultureInfo.InvariantCulture), "comm");
                string name = File.ReadAllText(process).TrimEnd('\n');
                Assert.True(engine switch
                {
                    DbEngines.MongoDb => name == "mongod",
                    DbEngines.Firebird => name is "firebird" or "fbserver" or "fb_inet_server" or "fb_smp_server",
                    DbEngines.SqlServer => name == "sqlservr",
                    DbEngines.Oracle => name == "tnslsnr" && listener.Role == "listener",
                    _ => false,
                }, "The listening PID must still belong to the database server or Oracle listener.");
            }

            if (engine == DbEngines.Oracle)
            {
                // SQL*Net and the instance may serve different workloads. Never copy a
                // listener's address to a PMON or to an unclassified Oracle process.
                var instances = candidates.Where(c => c.Role is "pmon" or "process").ToArray();
                Assert.NotEmpty(instances);
                foreach (var instance in instances)
                {
                    Assert.Empty(instance.TcpPorts);
                    Assert.Equal("unknown", instance.Endpoints);
                }
            }

            return listeners.Select(c => c.ProcessId).ToHashSet();
        }
    }
}
