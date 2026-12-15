using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

/// <summary>Two separate, offline containers. Only the sets and test receipts cross the boundary.</summary>
public sealed class ApplicationRestoreLabTests
{
    private const string Lab = "/tmp/fixture";

    [Fact]
    public void Transfer_wordpress_and_dovecot_between_disposable_servers()
    {
        string? phase = Environment.GetEnvironmentVariable("CUSTOS_APPLICATION_LAB");
        Assert.SkipWhen(string.IsNullOrEmpty(phase), "Run tools/ci-application-restore.sh in CI.");
        Assert.True(phase is "backup" or "restore");
        Assert.False(TestPlace.IsRoot);

        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var platform = new LinuxBackupPlatform(config, new ShadowCopies(DataFolders.PendingShadowsFile));
        var token = TestContext.Current.CancellationToken;
        if (phase == "backup")
        {
            var account = config.SaveCredential(new Credential { User = "copier", Kind = CredentialKinds.Db }, "backup-fixture");
            Backup("wordpress", "site", "shop", account.Id, config, platform, token);
            Backup("dovecot", "config", "mail", account.Id, config, platform, token);
        }
        else
        {
            Restore("wordpress", "shop", ["site"], platform, token);
            Restore("dovecot", "mail", ["config", "mail"], platform, token);
        }
        File.WriteAllText($"{Lab}/{phase}.passed", phase);
    }

    [Fact]
    public void Transfer_nextcloud_with_the_test_only_profile()
    {
        string? phase = Environment.GetEnvironmentVariable("CUSTOS_NEXTCLOUD_LAB");
        Assert.SkipWhen(string.IsNullOrEmpty(phase), "Run the Nextcloud lab with its own catalog.");
        Assert.True(phase is "backup" or "restore");
        Assert.False(TestPlace.IsRoot);

        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var platform = new LinuxBackupPlatform(config, new ShadowCopies(DataFolders.PendingShadowsFile));
        var token = TestContext.Current.CancellationToken;
        const string kind = "nextcloud-lab";
        if (phase == "backup")
        {
            var account = config.SaveCredential(new Credential { User = "copier", Kind = CredentialKinds.Db }, "backup-fixture");
            Backup(kind, "site", "cloud", account.Id, config, platform, token);
        }
        else
        {
            Restore(kind, "cloud", ["config", "data", "custom_apps", "themes"], platform, token);
        }
        File.WriteAllText($"{Lab}/{phase}.passed", phase);
    }

    private static void Backup(string kind, string root, string database, string credentialId, ConfigStore config,
        LinuxBackupPlatform platform, CancellationToken token)
    {
        var kept = new TaskDestination { Path = Directory.CreateDirectory($"/sets/{kind}").FullName };
        var disposable = new TaskDestination { Path = TestPlace.NewFolder(kind) };
        var template = new TaskDefinition
        {
            Name = kind,
            DbServers =
            [
                new TaskDatabaseServer
                {
                    Engine = DbEngines.MariaDb, Host = "127.0.0.1", Port = 14306, BinDir = "/usr/bin",
                    CredentialId = credentialId, AllDatabases = false, Include = [database],
                },
            ],
            Destinations = [kept, disposable],
        };
        var prepared = ApplicationPlanner.Build(kind, $"{Lab}/{root}", template, platform, config.GetCredential, token);
        var task = prepared.Task;
        var reference = ApplicationPolicy.Reference(kind, prepared.Fingerprint, strict: false) with { CredentialId = credentialId };
        task.Application = reference;
        using var gate = new PauseGate();
        var result = new BackupEngine(platform, new MemoryFileStateStore(), new Log()).Run(new BackupRequest
        {
            Task = task, ApprovedTargets = prepared.Targets, ApplicationLinks = prepared.Links, ApplicationPaths = prepared.Paths, ApplicationMounts = prepared.Mounts,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual, StartedAt = DateTimeOffset.UtcNow,
        }, gate, token);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);

        // Delete only from the second copy. The original source and the good destination remain available.
        var victim = Assert.Single(SetCatalog.Scan(disposable.Path, task.Id));
        string CheckVictim() => ApplicationSetCheck.Check(victim.Location, task.Id, reference,
            result.ApplicationManifests[disposable.Id], token);
        Assert.Equal("verified", CheckVictim());
        string file = kind switch
        {
            "wordpress" => "evidence.txt",
            "nextcloud-lab" => "custos-evidence.bin",
            _ => "dovecot.conf",
        };
        File.Delete(Assert.Single(Directory.EnumerateFiles(victim.Location, file, SearchOption.AllDirectories)));
        Assert.Equal("incomplete", CheckVictim());
        // The digest belongs to the source agent. Never read a replacement receipt from the destination.
        File.WriteAllLines($"/receipts/{kind}.receipt", [task.Id, reference.PlanId, result.ApplicationManifests[kept.Id]]);
    }

    private static void Restore(string kind, string database, string[] trees, LinuxBackupPlatform platform, CancellationToken token)
    {
        var receipt = File.ReadAllLines($"/receipts/{kind}.receipt");
        var sets = SetCatalog.Scan($"/sets/{kind}", receipt[0]);
        var set = Assert.Single(sets);
        Assert.Equal("verified", ApplicationSetCheck.Check(set.Location, receipt[0],
            ApplicationPolicy.Reference(kind, receipt[1], strict: false), receipt[2], token));

        string target = TestPlace.NewFolder("restore");
        var restore = new RestoreEngine(new Log()).Run(new RestoreRequest
        {
            Sets = sets, Set = set, TargetFolder = target, Access = new ArchiveAccess(platform.Archives, null),
        }, token);
        Assert.True(restore.Status == RunStatuses.Success, restore.ErrorMessage);
        foreach (string tree in trees)
        {
            Directory.Move(Path.Combine(target, tree), Path.Combine(Lab, tree));
        }

        // The worker imports only this dump. Server accounts are provisioned independently.
        var dump = Assert.Single(set.Header.Databases, d => !d.IsUsers && d.Name == database);
        Assert.True(dump.Ok);
        File.Move(Path.Combine(target, dump.File!), $"{Lab}/{database}.sql");
    }

    private sealed class Log : IRunLog
    {
        public void Write(RunLogLevel level, string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);
    }
}
