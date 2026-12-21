using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Linux.Profiles;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

/// <summary>Two separate, offline containers. Only the sets and test receipts cross the boundary.</summary>
public sealed partial class ApplicationRestoreLabTests
{
    private const string SignedSite = "signed-site";
    private const string Lab = "/tmp/fixture";
    private const string CloudSite = Lab + "/www/site";
    private const string CloudData = Lab + "/storage/data";
    private static bool CloudPostgres => Environment.GetEnvironmentVariable("CUSTOS_NEXTCLOUD_PG") == "1";

    [Fact]
    public async Task Transfer_wordpress_and_dovecot_between_disposable_servers()
    {
        string? phase = Environment.GetEnvironmentVariable("CUSTOS_APPLICATION_LAB");
        Assert.SkipWhen(string.IsNullOrEmpty(phase), "Run tools/ci-application-restore.sh in CI.");
        Assert.True(phase is "backup" or "restore");
        Assert.False(TestPlace.IsRoot);
        Assert.False(TestPlace.Installed);
        bool external = Environment.GetEnvironmentVariable("CUSTOS_SIGNED_PROFILE") == "1";
        string site = external ? SignedSite : "wordpress";
        Assert.Null(ProfileCatalog.Resolve(SignedSite));

        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var platform = new LinuxBackupPlatform(config, new ShadowCopies(DataFolders.PendingShadowsFile));
        var token = TestContext.Current.CancellationToken;
        if (phase == "backup")
        {
            var account = await SaveDatabaseAccount(config);
            DetectSiteAndMail(token);
            await Backup(site, "site", "shop", account.Id, config, platform, token, phase: external ? "backup" : null);
            await Backup("dovecot", "config", "mail", account.Id, config, platform, token);
        }
        else
        {
            await RestoreThroughCli(site, platform, token);
            DetectSiteAndMail(token);
        }
        File.WriteAllText($"{Lab}/{phase}.passed", phase);
    }

    private static void DetectSiteAndMail(CancellationToken token)
    {
        var request = new AnalysisRequest([]) { Discover = [Lab + "/site", Lab + "/config"] };
        var inventory = ApplicationInventory.Read(request, null, token);
        var report = inventory.Attach(LinuxInventory.Collect(inventory.WithPaths([]), token));
        Assert.False(report.DatabaseConnectionAttempted);
        Assert.False(report.SnapshotCreated);
        var review = Assert.IsType<ApplicationReview>(report.Applications);
        Assert.False(review.Incomplete);
        Assert.Equal(2, review.Plans.Length);
        Assert.Equal("shop", Assert.Single(review.Plans, p => p.Kind == "wordpress").Database?.Name);
        Assert.Equal("mail", Assert.Single(review.Plans, p => p.Kind == "dovecot").Database?.Name);
        Assert.All(review.Plans, p => Assert.Equal("review", p.State));
    }

    [Fact]
    public async Task Transfer_nextcloud_with_the_builtin_profile()
    {
        string? phase = Environment.GetEnvironmentVariable("CUSTOS_NEXTCLOUD_LAB");
        Assert.SkipWhen(string.IsNullOrEmpty(phase), "Run tools/ci-application-restore.sh nextcloud.");
        Assert.True(phase is "before" or "apps" or "external" or "encryption" or "core-encryption"
            or "storage" or "backup" or "after" or "restore" or "rediscover" or "guard" or "cancel");
        Assert.False(TestPlace.IsRoot);

        var token = TestContext.Current.CancellationToken;
        var config = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        config.Load();
        var platform = new LinuxBackupPlatform(config, new ShadowCopies(DataFolders.PendingShadowsFile));
        const string kind = "nextcloud";
        if (phase == "restore")
        {
            Restore(kind, "cloud", ["config", "data", "custom_apps", "themes"], platform, token);
        }
        else if (phase == "rediscover")
        {
            // The worker has replaced the directories, imported the dump and brought the site online.
            DiscoverNextcloud(live: true, token);
        }
        else
        {
            if (phase is "before" or "backup" or "after")
            {
                DiscoverNextcloud(live: phase != "backup", token);
            }
            string? refusal = phase switch
            {
                "backup" or "guard" or "cancel" => null,
                "apps" => "storage",
                _ => "unavailable",
            };
            var account = await SaveDatabaseAccount(config);
            await Backup(kind, "www/site", "cloud", account.Id, config, platform, token, refusal, phase);
        }
        Assert.False(File.Exists($"{CloudSite}/database.json"));
        File.WriteAllText($"{Lab}/{phase}.passed", phase);
    }

    // A real installation creates its agent identity before the first account is saved.
    // Seeding credentials.json directly would instead simulate a partial restore without agent.key.
    internal static async Task<Credential> SaveDatabaseAccount(ConfigStore config)
    {
        Assert.False(TestPlace.Installed);
        CredentialSaveResult saved;
        await using (var agent = new ServiceFixture())
        {
            await agent.InitializeAsync();
            Assert.True(agent.Hello.IsAdmin);
            Assert.NotNull((await agent.SnapshotAsync()).Server.AgentFingerprint);
            saved = await agent.RequestAsync(PipeProtocol.Methods.CredentialSave,
                new CredentialInput { Credential = new Credential { User = "copier", Kind = CredentialKinds.Db }, Password = "backup-fixture" },
                IpcJsonContext.Default.CredentialInput, IpcJsonContext.Default.CredentialSaveResult);
        }
        config.Load();
        Assert.Empty(config.Problems);
        Assert.Equal("backup-fixture", config.GetPassword(saved.Credential.Id));
        return saved.Credential;
    }

    private static void DiscoverNextcloud(bool live, CancellationToken token)
    {
        Assert.False(File.Exists($"{CloudSite}/database.json"));
        var request = new AnalysisRequest([]) { Discover = [Lab + "/www"] };
        Assert.True(request.IsValid());
        var inventory = ApplicationInventory.Read(request, null, token);
        var report = inventory.Attach(LinuxInventory.Collect(inventory.WithPaths([]), token));
        CheckRedaction(report);
        Assert.False(report.DatabaseConnectionAttempted);
        Assert.False(report.SnapshotCreated);
        var review = Assert.IsType<ApplicationReview>(report.Applications);
        Assert.False(review.Incomplete);
        var plan = Assert.Single(review.Plans);
        Assert.Equal("nextcloud", plan.Kind);
        Assert.Equal(CloudSite, plan.Root);
        Assert.Contains("occ", plan.Evidence!);
        Assert.Contains("version.php", plan.Evidence!);
        Assert.Contains("config/config.php", plan.Evidence!);
        Assert.Contains("nc_review", plan.Issues);
        Assert.Equal(live, plan.Issues.Contains("nc_live", StringComparer.Ordinal));
        Assert.Equal("review", plan.State);
        foreach (string role in new[] { "config", "data", "apps", "custom_apps", "themes" })
        {
            string path = Assert.Single(plan.Paths, p => p.Role == role).Path;
            Assert.Equal(role == "data" ? CloudData : $"{CloudSite}/{role}", path);
            Assert.Equal(path, Assert.Single(report.Storage.Paths, p => p.Path == path).Resolved);
        }
        var db = Assert.IsType<AppDatabase>(plan.Database);
        Assert.Equal(new AppDatabase(CloudPostgres ? "postgresql" : "mysql", "127.0.0.1", CloudPostgres ? 15432 : 14306, "cloud"), db);
        Assert.Equal("no_task", plan.Binding?.Endpoint);
    }

    // The test installation stores its random salt and secret as base64 literals.
    // Never print them or the original report on a failed check.
    private static void CheckRedaction(AnalysisReport report)
    {
        string json = JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport);
        string text = Commands.FormatAnalysis(report);
        string config = File.ReadAllText($"{CloudSite}/config/config.php");
        foreach (string key in new[] { "dbpassword", "passwordsalt", "secret" })
        {
            string prefix = $"'{key}' => '";
            int position = config.IndexOf(prefix, StringComparison.Ordinal);
            Assert.True(position >= 0);
            int start = position + prefix.Length;
            int end = config.IndexOf('\'', start);
            Assert.True(end > start);
            string value = config[start..end];
            if (json.Contains(JsonEncodedText.Encode(value).ToString(), StringComparison.Ordinal)
                || text.Contains(value, StringComparison.Ordinal))
            {
                Assert.Fail($"The report disclosed the value of {key}.");
            }
        }
    }

    private static async Task Backup(string kind, string root, string database, string credentialId, ConfigStore config,
        LinuxBackupPlatform platform, CancellationToken token, string? refusal = null, string? phase = null)
    {
        bool interrupt = phase is "guard" or "cancel";
        bool postgres = kind == "nextcloud" && CloudPostgres;
        var kept = new TaskDestination { Path = refusal is null && !interrupt ? Directory.CreateDirectory($"/sets/{kind}").FullName : TestPlace.NewFolder(kind) };
        var disposable = new TaskDestination { Path = TestPlace.NewFolder(kind) };
        var template = new TaskDefinition
        {
            Name = kind,
            DbServers =
            [
                new TaskDatabaseServer
                {
                    Engine = postgres ? DbEngines.PostgreSql : DbEngines.MariaDb, Host = "127.0.0.1",
                    Port = postgres ? 15432 : 14306, BinDir = postgres ? "/usr/lib/postgresql/15/bin" : "/usr/bin",
                    CredentialId = credentialId, AllDatabases = false, Include = [database],
                },
            ],
            Destinations = [kept, disposable],
        };
        PreparedApplication Plan() => ApplicationPlanner.Build(kind, $"{Lab}/{root}", template, platform, config.GetCredential, token);
        if (refusal is not null)
        {
            Assert.Equal(refusal, Assert.Throws<ApplicationPlanException>(() => Plan()).Reason);
            Assert.All(template.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
            return;
        }
        if (kind == "wordpress")
        {
            await BackupViaAgent(template, kind, $"{Lab}/{root}", "evidence.txt");
            await CheckPanelWizard(template, $"{Lab}/{root}", token);
            return;
        }
        if (phase == "backup")
        {
            if (kind == SignedSite) await InstallSiteProfile();
            // A site may never pick a different DB on an otherwise approved server.
            var server = Assert.Single(template.DbServers);
            server.AllDatabases = true;
            server.Include = [];
            Assert.Equal("database", Assert.Throws<ApplicationPlanException>(() => Plan()).Reason);
            server.AllDatabases = false;
            server.Include = [database, "another"];
            Assert.Equal("database", Assert.Throws<ApplicationPlanException>(() => Plan()).Reason);
            server.Include = [database];
            Assert.All(template.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
            await BackupViaAgent(template, kind, $"{Lab}/{root}", kind == SignedSite ? "evidence.txt" : "custos-evidence.bin");
            return;
        }
        var prepared = Plan();
        var task = prepared.Task;
        var reference = ApplicationPolicy.Reference(kind, prepared.Fingerprint, strict: false) with { CredentialId = credentialId };
        if (kind == "nextcloud")
        {
            Assert.Equal(2, reference.Version);
            Assert.Equal("logical", reference.Capture);
            Assert.Equal(ScheduleTypes.Manual, task.Schedule.Type);
            Assert.False(task.Schedule.CatchUp);
            Assert.NotNull(prepared.Guard);
            string[] expected = [CloudData, $"{CloudSite}/config", $"{CloudSite}/custom_apps", $"{CloudSite}/themes", $"{CloudSite}/version.php"];
            Assert.Equal(expected.Order(StringComparer.Ordinal), task.Sources.Select(s => s.Path).Order(StringComparer.Ordinal));
            Assert.Equal(SourceKinds.File, Assert.Single(task.Sources, s => s.Path == $"{CloudSite}/version.php").Kind);
        }
        task.Application = reference;
        using var gate = new PauseGate();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool interrupted = false;
        void OnProgress(BackupProgress progress)
        {
            if (interrupt && !interrupted && progress.Phase == BackupPhases.Copy)
            {
                interrupted = true;
                if (phase == "cancel")
                {
                    cancel.Cancel();
                    return;
                }
                // A writer could re-enable the site and put the original settings back.
                // Replacing the inode with identical bytes must still invalidate this capture.
                string path = $"{CloudSite}/config/config.php";
                File.Copy(path, path + ".replacement");
                File.Move(path + ".replacement", path, overwrite: true);
            }
        }
        var result = new BackupEngine(platform, new MemoryFileStateStore(), new Log(), OnProgress).Run(new BackupRequest
        {
            Task = task, ApprovedTargets = prepared.Targets, ApplicationLinks = prepared.Links, ApplicationPaths = prepared.Paths, ApplicationMounts = prepared.Mounts,
            ApplicationGuard = prepared.Guard,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual, StartedAt = DateTimeOffset.UtcNow,
        }, gate, cancel.Token);
        if (interrupt)
        {
            Assert.True(interrupted);
            Assert.Equal(phase == "cancel" ? RunStatuses.Aborted : RunStatuses.Error, result.Status);
            if (phase == "guard")
            {
                Assert.Equal(LinuxStrings.AppNcCaptureChanged, result.ErrorMessage);
            }
            Assert.Empty(result.ApplicationManifests);
            Assert.All(task.Destinations, d => Assert.Empty(SetCatalog.Scan(d.Path, task.Id)));
            return;
        }
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);

        // Delete only from the second copy. The original source and the good destination remain available.
        var victim = Assert.Single(SetCatalog.Scan(disposable.Path, task.Id));
        string CheckVictim() => ApplicationSetCheck.Check(victim.Location, task.Id, reference,
            result.ApplicationManifests[disposable.Id], token);
        Assert.Equal("verified", CheckVictim());
        File.Delete(Assert.Single(Directory.EnumerateFiles(victim.Location, "dovecot.conf", SearchOption.AllDirectories)));
        Assert.Equal("incomplete", CheckVictim());
        // The digest belongs to the source agent. Never read a replacement receipt from the destination.
        File.WriteAllLines($"/receipts/{kind}.receipt", [task.Id, reference.PlanId, result.ApplicationManifests[kept.Id]]);
    }

    internal static void ChangeConfigWhileCopying(PreparedApplication prepared, string kind, string config,
        LinuxBackupPlatform platform, CancellationToken token)
    {
        var task = prepared.Task;
        task.Application = ApplicationPolicy.Reference(kind, prepared.Fingerprint, strict: false)
            with { CredentialId = task.DbServers[0].CredentialId };
        using var gate = new PauseGate();
        Assert.NotNull(prepared.Guard);
        prepared.Guard(token);
        bool changed = false;
        var engine = new BackupEngine(platform, new MemoryFileStateStore(), new Log(), progress =>
        {
            if (changed || progress.Phase != BackupPhases.Copy) return;
            changed = true;
            // Put the same bytes back on a new inode before the engine reads this file.
            File.Copy(config, config + ".new");
            File.Move(config + ".new", config, overwrite: true);
        });
        var result = engine.Run(new BackupRequest
        {
            Task = task, ApprovedTargets = prepared.Targets, ApplicationLinks = prepared.Links,
            ApplicationPaths = prepared.Paths, ApplicationMounts = prepared.Mounts, ApplicationGuard = prepared.Guard,
            RunId = Guid.NewGuid().ToString(), Trigger = RunTriggers.Manual, StartedAt = DateTimeOffset.UtcNow,
        }, gate, token);
        Assert.True(changed);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(LinuxStrings.AppStorageChanged, result.ErrorMessage);
        Assert.Empty(result.ApplicationManifests);
        Assert.All(task.Destinations, d => Assert.Empty(SetCatalog.Scan(d.Path, task.Id)));
    }

    private static async Task InstallSiteProfile()
    {
        Assert.False(TestPlace.Installed);
        byte[] source = """
            {"schema":1,"id":"signed-site","revision":1,"name":"Site with required settings",
             "operations":[{"op":"wordpress.config","version":1},{"op":"include.file","version":1,"path":"wp-settings.php"},
                           {"op":"capture.logical","version":1}],
             "restore":{"en":"Verify the page and upload.","ru":"Проверьте страницу и файл."}}
            """u8.ToArray();
        await InstallProfile(SignedSite, source);
    }

    internal static async Task InstallProfile(string kind, byte[] source)
    {
        Assert.False(TestPlace.Installed);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string publisher = Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
        var request = new ProfileRequest("install", Package: SignedProfileTests.Sign(key, source), Trust: publisher);
        await using var agent = new ServiceFixture();
        await agent.InitializeAsync();
        var preview = await Submit(request);
        Assert.Equal("preview", preview.State);
        Assert.Equal(source, preview.Source);
        Assert.Equal("installed", (await Submit(request with { Accept = preview.Approval })).State);
        Assert.Equal(publisher, ProfileCatalog.Resolve(kind)?.Pin.Publisher);

        Task<ProfileResponse> Submit(ProfileRequest value) =>
            agent.RequestAsync(ProfileRequest.Method, value, ProfileJson.Default.ProfileRequest, ProfileJson.Default.ProfileResponse);
    }

    // Only the isolated fixture user belongs to the container's local admin group.
    // Use the ordinary IPC, approval, vault, queue and verification paths for the exported set.
    internal static async Task BackupViaAgent(TaskDefinition template, string kind, string root, string victimName,
        string[]? expectedSources = null)
    {
        Assert.False(TestPlace.Installed);
        template.Enabled = kind != "nextcloud";
        template.Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false };
        template.Name = kind == "wordpress" ? "Сайт магазина" : "Source";
        TaskDefinition saved;
        string? fingerprint;
        var targets = template.Destinations.Select(d => (d.Id, d.Path)).ToArray();
        await using (var first = new ServiceFixture())
        {
            await first.InitializeAsync();
            Assert.True(first.Hello.IsAdmin);
            fingerprint = (await first.SnapshotAsync()).Server.AgentFingerprint;
            Assert.NotNull(fingerprint);
            var source = await first.SaveAsync(template);
            saved = kind == "wordpress" ? await CreateWordPressViaWizard(first, source, root) : await CreateViaCli(first, source);
            Assert.True(saved.Enabled);
            Assert.Equal(ScheduleTypes.Manual, saved.Schedule.Type);
            Assert.Equal(kind == "nextcloud", ApplicationPolicy.RequiresManualApproval(saved.Application));
            Assert.Equal(targets, saved.Destinations.Select(d => (d.Id, d.Path)));
            if (kind is SignedSite or "nextcloud")
            {
                await CheckManualReview(first, source, saved, root, kind);
            }
        }

        async Task<TaskDefinition> CreateViaCli(ServiceFixture first, TaskDefinition source)
        {
            var request = new ApplicationRequest("plan", source.Id, source.Revision)
            {
                Kind = kind, Name = "Transfer", Root = root,
            };
            var preview = await Send(first, request);
            Assert.True(Commands.MatchesApplication(request, source, preview));
            Assert.Equal(targets, preview.Task!.Destinations.Select(d => (d.Id, d.Path)));
            if (expectedSources is not null)
            {
                Assert.Equal(expectedSources.Order(StringComparer.Ordinal),
                    preview.Task.Sources.Select(s => s.Path).Order(StringComparer.Ordinal));
                Assert.Equal(ProfileCatalog.Resolve(kind)!.Pin, preview.Profile);
                Assert.Equal("custoslab", Assert.Single(Assert.Single(preview.Task.DbServers).Include));
            }
            var accept = request with { Accept = preview.PlanId };
            var confirmed = await Send(first, accept);
            Assert.True(Commands.MatchesApplication(accept, source, confirmed));
            return confirmed.Task!;
        }

        await using var agent = new ServiceFixture();
        await agent.InitializeAsync();
        var restarted = await agent.SnapshotAsync();
        Assert.Equal(fingerprint, restarted.Server.AgentFingerprint);
        var loaded = Assert.Single(restarted.Tasks, t => t.Id == saved.Id);
        Assert.Equal(saved.Application, loaded.Application);
        Assert.Equal(targets, loaded.Destinations.Select(d => (d.Id, d.Path)));
        var run = kind == "nextcloud" ? await RunNextcloud(agent, loaded) : await agent.RunAsync(saved.Id);
        Assert.True(run.Status == RunStatuses.Success, run.ErrorMessage);
        var check = new ApplicationRequest("check", saved.Id, saved.Revision);
        var checkedSet = await Send(agent, check);
        Assert.True(Commands.MatchesApplication(check, saved, checkedSet));
        Assert.False(checkedSet.Status!.Remote);
        Assert.Equal(0, Commands.ApplicationExit(checkedSet.Status));
        Assert.Equal(2, checkedSet.Status.Destinations.Count);
        Assert.All(checkedSet.Status.Destinations, d => Assert.Equal("verified", d.State));
        if (ProfileCatalog.Resolve(kind)?.Config?.Storage is not null)
        {
            string file = Path.Combine(root, victimName);
            byte[] original = File.ReadAllBytes(file);
            try
            {
                string change = kind switch
                {
                    "bookstack" => "\nSTORAGE_ATTACHMENT_TYPE=s3\n",
                    "gitea" => "\n[attachment]\nSTORAGE_TYPE=minio\n",
                    "invoice" => "\nDB_HOST1=elsewhere.invalid\n",
                    _ => throw new InvalidOperationException(),
                };
                File.AppendAllText(file, change);
                var blocked = await Send(agent, check);
                Assert.Equal("blocked", blocked.Status!.Readiness);
                Assert.Equal("storage", blocked.Status.Reason);
                Assert.Equal(RunStatuses.Error, (await agent.RunAsync(saved.Id)).Status);
            }
            finally
            {
                File.WriteAllBytes(file, original);
            }
            var restored = await Send(agent, check);
            Assert.Equal(0, Commands.ApplicationExit(restored.Status!));
            Assert.All(restored.Status!.Destinations, d => Assert.Equal("verified", d.State));
            Assert.All(targets, d => Assert.Single(SetCatalog.Scan(d.Path, saved.Id)));
            Assert.Equal(targets, (await agent.SnapshotAsync()).Tasks.Single(t => t.Id == saved.Id)
                .Destinations.Select(d => (d.Id, d.Path)));
        }
        var stored = ApplicationVault.Read(saved)!;
        var receipt = Assert.Single(stored.Receipts, r => r.DestinationId == Guid.Parse(targets[0].Id));
        File.WriteAllLines($"/receipts/{kind}.receipt", [saved.Id, saved.Application!.PlanId, receipt.ManifestSha256]);

        var victim = Assert.Single(SetCatalog.Scan(targets[1].Path, saved.Id));
        File.Delete(Assert.Single(Directory.EnumerateFiles(victim.Location, victimName, SearchOption.AllDirectories)));
        var damaged = (await Send(agent, check)).Status!;
        Assert.Equal(2, Commands.ApplicationExit(damaged));
        Assert.Equal("verified", Assert.Single(damaged.Destinations, d => d.DestinationId == Guid.Parse(targets[0].Id)).State);
        Assert.Equal("incomplete", Assert.Single(damaged.Destinations, d => d.DestinationId == Guid.Parse(targets[1].Id)).State);

        static Task<ApplicationResponse> Send(ServiceFixture service, ApplicationRequest request) =>
            service.RequestAsync(ApplicationRequest.Method, request, ApplicationJson.Default.ApplicationRequest,
                ApplicationJson.Default.ApplicationResponse);
    }

    private static async Task<RunRecord> RunNextcloud(ServiceFixture agent, TaskDefinition task)
    {
        // The ordinary template in this lab is disabled. Neither Run All nor a plain ID is an approval.
        Assert.False((await agent.RequestAsync(PipeProtocol.Methods.RunAll, EmptyRequest.Instance,
            IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.OkResult)).Ok);
        foreach (var approval in new IndividualRunApproval?[]
        {
            null,
            new(task.Revision - 1, task.Application!.PlanId),
            new(task.Revision, new string('0', 64)),
        })
        {
            var answer = await agent.RequestAsync(PipeProtocol.Methods.TaskRun, new TaskRequest { TaskId = task.Id, Approval = approval },
                IpcJsonContext.Default.TaskRequest, IpcJsonContext.Default.OkResult);
            Assert.False(answer.Ok);
            Assert.Equal(LinuxStrings.AppStrictDenied, answer.Message);
        }

        var before = await agent.SnapshotAsync();
        Assert.Null(before.Current);
        Assert.Empty(before.Queue);
        Assert.Null(before.States.Single(s => s.TaskId == task.Id).LastRun);
        Assert.Equal(0, await Commands.RunAsync(["run", task.Id]));
        var complete = await ServiceFixture.WaitAsync(agent.SnapshotAsync, s => s.Current is null && s.Queue.Count == 0
            && s.States.Single(t => t.TaskId == task.Id).LastRun is { Status: not null });
        return complete.States.Single(t => t.TaskId == task.Id).LastRun!;
    }

    private static void Restore(string kind, string database, string[] trees, LinuxBackupPlatform platform, CancellationToken token)
    {
        string target = TestPlace.NewFolder("restore");
        RestoreInto(kind, database, target, Lab, platform, token);
        if (kind == "nextcloud")
        {
            Assert.False(Directory.Exists(Path.Combine(target, "apps")));
            Assert.False(File.Exists(Path.Combine(target, "database.json")));
            File.Move(Path.Combine(target, "version.php"), $"{Lab}/version.php");
        }
        foreach (string tree in trees)
        {
            Directory.Move(Path.Combine(target, tree), Path.Combine(Lab, tree));
        }
    }

    internal static SetManifestHeader RestoreInto(string kind, string database, string target, string output,
        LinuxBackupPlatform platform, CancellationToken token)
    {
        var copy = RestoreVerified(kind, database, target, platform, token);
        File.Move(Path.Combine(target, copy.DumpFile), Path.Combine(output, database + ".sql"));
        return copy.Header;
    }

    private sealed record VerifiedRestore(string Kind, string Database, string Target, SetManifestHeader Header, string DumpFile);

    private static VerifiedRestore RestoreVerified(string kind, string database, string target,
        LinuxBackupPlatform platform, CancellationToken token)
    {
        var receipt = File.ReadAllLines($"/receipts/{kind}.receipt");
        Assert.Equal(3, receipt.Length);
        var sets = SetCatalog.Scan($"/sets/{kind}", receipt[0]);
        var set = Assert.Single(sets);
        Assert.Equal("verified", ApplicationSetCheck.Check(set.Location, receipt[0],
            ApplicationPolicy.Reference(kind, receipt[1], strict: false), receipt[2], token));

        var restore = new RestoreEngine(new Log()).Run(new RestoreRequest
        {
            Sets = sets, Set = set, TargetFolder = target, Access = new ArchiveAccess(platform.Archives, null),
        }, token);
        CheckRestoreTotals(set.Header, restore);

        // The worker imports only this dump. Server accounts are provisioned independently.
        var dump = Assert.Single(set.Header.Databases, d => !d.IsUsers);
        Assert.Equal(database, dump.Name);
        Assert.True(dump.Ok);
        Assert.NotNull(dump.File);
        return new VerifiedRestore(kind, database, target, set.Header, dump.File);
    }

    // Logical application sets contain all files and both database dumps. A generated README is not part of the set.
    private static void CheckRestoreTotals(SetManifestHeader header, RestoreResult result)
    {
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal(0, result.FilesFailed);
        Assert.Equal(0, result.FilesSkipped);
        Assert.Equal(0, result.Warnings);
        Assert.Equal(header.FileCount, result.FilesRestored);
        Assert.Equal(header.SetBytes, result.Bytes);
    }

    private sealed class Log : IRunLog
    {
        public void Write(RunLogLevel level, string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);
    }
}
