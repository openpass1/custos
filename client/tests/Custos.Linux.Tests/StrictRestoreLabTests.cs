using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

/// <summary>Exercise a real, online physical backup. No dump, original service or data volume is available at restore.</summary>
[Collection(ApplicationRestartGroup.Name)]
public sealed class StrictRestoreLabTests
{
    [Fact]
    public async Task Recover_files_mariadb_postgresql_and_ldap_from_the_same_snapshot()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_STRICT_LAB") == "1", "Run tools/ci-strict-restore.sh in CI.");
        Assert.True(Disks.CanLvm);
        string destination = TestPlace.NewFolder("strict-archive");
        File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var approval = InterruptedSnapshotTests.CreatePlan(destination);
        string runId = TaskDefinition.NewId();
        string digest;
        string setName;
        string archive;

        using (var disk = new Disks.LvmVolume(2048, 1024))
        {
            string source = Directory.CreateDirectory(Path.Combine(disk.MountPoint, "set")).FullName;
            Disks.Run("chown", "20000:20000", source);
            using var live = new Server(source);
            live.Check("seed");
            var mount = MountTable.Read().At(disk.MountPoint);
            Assert.NotNull(mount);
            var origin = Lvm.Get(disk.Group, "data");
            Assert.NotNull(origin);
            var plan = Assert.Single(SnapshotPlan.Describe([mount], [origin], null));
            Assert.True(plan.CanSnapshot, plan.Problem);

            bool changed = false;
            var strict = new StrictCapturePlan(plan, StrictLvmSnapshot.OriginUuid(origin), ["/set"],
                ["MariaDB", "PostgreSQL", "OpenLDAP", "files"], (snapshot, _) =>
                {
                    // Advance all four live stores after capture but before the first byte is archived.
                    live.Check("advance");
                    Assert.Equal("after", File.ReadAllText(Path.Combine(source, "mail")));
                    Assert.Equal("before", File.ReadAllText(Path.Combine(snapshot, "set", "mail")));
                    changed = true;
                });

            var task = approval.Shell();
            var app = task.Application!;
            var views = new Dictionary<string, IReadOnlyList<SourceMount>>(StringComparer.Ordinal)
            {
                [destination] = SourceMounts.Read(destination, MountTable.Read()),
            };
            var prepared = new PreparedApplication(task, app.PlanId, new Dictionary<string, string>(StringComparer.Ordinal), [],
                new Dictionary<string, string>(StringComparer.Ordinal), views, ApplicationTargets.FromLocal(task.Destinations)!, strict);
            var log = new StrictApplicationTests.Journal();
            var result = await StrictApplicationRun.CaptureAndDeliverAsync(prepared, runId, log, _ => { },
                path => StrictApplicationRun.SameMount(prepared, path, MountTable.Read()), TestContext.Current.CancellationToken);
            Assert.True(result.Status == RunStatuses.Success, string.Join("\n", log.Lines));
            Assert.True(changed);
            setName = Assert.IsType<string>(result.SetName);
            string set = Path.Combine(destination, setName);
            digest = Assert.Single(result.ApplicationManifests).Value;
            Assert.Equal("verified", StrictSet.Check(set, task.Id, app, digest,
                TestContext.Current.CancellationToken));
            archive = Path.Combine(set, StrictSet.ArchiveName);
            Assert.Equal(["data"], disk.Volumes());
        }

        // The source volume is gone. A saved receipt can still verify the interrupted run.
        await InterruptedSnapshotTests.CheckAfterRestart(approval, runId, setName, digest);
        string restored = TestPlace.NewFolder("strict-restored");
        Disks.Run("tar", "--numeric-owner", "--acls", "--xattrs", "-xzf", archive, "-C", restored);
        using var recovery = new Server(Path.Combine(restored, "set"));
        recovery.Check("restore");
    }

    private sealed class Server : IDisposable
    {
        private readonly string _name = "custos-strict-" + Guid.NewGuid().ToString("N");

        public Server(string directory)
        {
            Disks.Run("docker", "run", "--detach", "--rm", "--name", _name, "--network", "none",
                "--cap-drop=ALL", "--security-opt=no-new-privileges", "--user", "20000:20000",
                "--ulimit", "nofile=4096:4096", "--pids-limit=256", "--memory=768m",
                "--mount", $"type=bind,src={directory},dst=/set",
                "custos-strict-restore", "sleep", "360");
        }

        public void Check(string phase)
        {
            string output = Disks.Run("docker", "exec", _name, "python3", "/worker.py", phase);
            Assert.Equal("verified " + phase, output.Trim());
        }

        public void Dispose() => Disks.Run("docker", "rm", "--force", _name);
    }
}
