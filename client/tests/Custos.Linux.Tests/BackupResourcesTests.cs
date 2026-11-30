using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class BackupResourcesTests
{
    [Fact]
    public void The_linux_backup_engine_applies_the_resource_plan_when_writing_7z()
    {
        bool have7z = File.Exists(Path.Combine(AppContext.BaseDirectory, "7z.so"));
        if (!have7z && Environment.GetEnvironmentVariable("CUSTOS_REQUIRE_7Z") == "1")
        {
            Assert.Fail("7z.so is required but missing from the test output.");
        }

        Assert.SkipUnless(have7z, "7z.so is not next to the tests (build it with linux/build-native-linux.sh).");
        string root = TestPlace.NewFolder("compression-backup");
        var (source, destination) = ServiceTests.Folders("compression-backup");
        var task = ServiceTests.NewTask("Linux compression", source, destination);
        task.Archive.Format = ArchiveFormats.SevenZip;
        task.Archive.Level = 5;
        task.Archive.SevenZipThreads = 1;
        task.Archive.SevenZipDictionaryBytes = 2 * 1024 * 1024;
        var platform = new LinuxBackupPlatform(new ConfigStore(root, new KeyFileProtector()),
            new ShadowCopies(Path.Combine(root, "snapshots.json")));
        var now = DateTimeOffset.UtcNow;
        using var log = RunLogFile.Create(root, task.Name, "test-plan", now);
        using var pause = new PauseGate();
        var result = new BackupEngine(platform, new MemoryFileStateStore(), log).Run(new BackupRequest
        {
            Task = task,
            RunId = "test-plan",
            Trigger = RunTriggers.Manual,
            StartedAt = now,
            DebugLogging = true,
        }, pause, TestContext.Current.CancellationToken);

        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.Single(Directory.GetFiles(destination, "*.7z", SearchOption.AllDirectories));
        string text = File.ReadAllText(log.Path);
        Assert.Contains("7-Zip memory plan:", text, StringComparison.Ordinal);
        Assert.Contains("dictionary_bytes=2097152, thread_limit=1", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Compression_uses_available_physical_memory_and_the_tightest_cgroup_ancestor()
    {
        string root = TestPlace.NewFolder("compression-memory");
        string meminfo = Path.Combine(root, "meminfo");
        string cgroup = Path.Combine(root, "cgroup");
        string mountinfo = Path.Combine(root, "mountinfo");
        string mount = Path.Combine(root, "cgroup fs");
        string parent = Path.Combine(mount, "system.slice");
        string service = Path.Combine(parent, "custos.service");
        Directory.CreateDirectory(service);
        File.WriteAllText(meminfo, "MemFree:  4096 kB\nMemAvailable:  8192 kB\nSwapFree:  65536 kB\n");
        File.WriteAllText(cgroup, "0::/services/system.slice/custos.service\n");
        File.WriteAllText(mountinfo, $"28 20 0:44 /services {mount.Replace(" ", "\\040", StringComparison.Ordinal)} rw - cgroup2 cgroup rw\n");
        File.WriteAllText(Path.Combine(mount, "memory.max"), "max\n");
        File.WriteAllText(Path.Combine(mount, "memory.current"), "9000000\n");
        File.WriteAllText(Path.Combine(parent, "memory.max"), "8000000\n");
        File.WriteAllText(Path.Combine(parent, "memory.current"), "6000000\n");
        File.WriteAllText(Path.Combine(service, "memory.max"), "6000000\n");
        File.WriteAllText(Path.Combine(service, "memory.current"), "3000000\n");

        var resources = LinuxBackupResources.ReadCompressionMemory(meminfo, cgroup, mountinfo);
        Assert.NotNull(resources);
        Assert.Equal(8192L * 1024, resources.Value.AvailablePhysicalBytes);
        Assert.Equal(2000000L, resources.Value.AvailableLimitBytes);

        File.WriteAllText(Path.Combine(parent, "memory.current"), "8000001\n");
        Assert.Equal(0L, LinuxBackupResources.ReadCompressionMemory(meminfo, cgroup, mountinfo)?.AvailableLimitBytes);
    }

    [Fact]
    public void Compression_finds_the_legacy_memory_controller_and_respects_the_hierarchy_mode()
    {
        string root = TestPlace.NewFolder("legacy-compression-memory");
        string cgroup = Path.Combine(root, "cgroup");
        string mountinfo = Path.Combine(root, "mountinfo");
        string service = Path.Combine(root, "memory", "custos");
        Directory.CreateDirectory(service);
        File.WriteAllText(cgroup, "0::/\n2:memory:/custos\n3:cpu,cpuacct:/custos\n");
        File.WriteAllText(mountinfo, $"28 20 0:44 / {root}/memory rw - cgroup cgroup rw,memory\n"
            + $"29 20 0:45 / {root}/cpu rw - cgroup cgroup rw,cpu,cpuacct\n");
        File.WriteAllText(Path.Combine(root, "memory", "memory.use_hierarchy"), "0\n");
        File.WriteAllText(Path.Combine(root, "memory", "memory.limit_in_bytes"), "8000000\n");
        File.WriteAllText(Path.Combine(root, "memory", "memory.usage_in_bytes"), "7000000\n");
        File.WriteAllText(Path.Combine(service, "memory.limit_in_bytes"), "8000000\n");
        File.WriteAllText(Path.Combine(service, "memory.usage_in_bytes"), "4000000\n");

        Assert.Equal(4000000L, LinuxBackupResources.ReadCgroupMemory(cgroup, mountinfo));
        File.WriteAllText(Path.Combine(root, "memory", "memory.use_hierarchy"), "1\n");
        Assert.Equal(1000000L, LinuxBackupResources.ReadCgroupMemory(cgroup, mountinfo));
    }

    [Fact]
    public void Physical_cores_are_counted_with_affinity_smt_and_cpu_quota()
    {
        string root = TestPlace.NewFolder("compression-cores");
        string status = Path.Combine(root, "status");
        File.WriteAllText(status, "Cpus_allowed_list:\t0,2-3,6\n");
        AddCpu(0, "0,4");
        AddCpu(1, "1,5");
        AddCpu(2, "2,6");
        AddCpu(3, "3,7", "thread_siblings_list");
        AddCpu(6, "2,6");

        Assert.Equal(3, LinuxBackupResources.ReadPhysicalCores(status, root, processorCount: 4));
        Assert.Equal(2, LinuxBackupResources.ReadPhysicalCores(status, root, processorCount: 2));
        File.WriteAllText(status, "Cpus_allowed_list:\t0,2-3,5-6\n");
        Assert.Null(LinuxBackupResources.ReadPhysicalCores(status, root, processorCount: 4));

        void AddCpu(int number, string siblings, string file = "core_cpus_list")
        {
            string topology = Path.Combine(root, $"cpu{number}", "topology");
            Directory.CreateDirectory(topology);
            File.WriteAllText(Path.Combine(topology, file), siblings + "\n");
        }
    }
}
