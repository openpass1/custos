using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;

namespace Custos.Core.Tests;

public sealed class ApplicationPolicyTests
{
    private static readonly string Plan = new('A', 64);

    [Theory]
    [InlineData("carbonio", true)]
    [InlineData("archive", true)]
    [InlineData("nextcloud", false)]
    public void Only_an_individual_admin_run_of_the_selected_revision_and_plan_is_accepted(string kind, bool strict)
    {
        var task = Shell(ApplicationPolicy.Reference(kind, Plan, strict));
        task.Revision = 8;
        var old = new TaskRequest { TaskId = task.Id };
        Assert.False(old.MatchesRun(task, isAdmin: true));
        Assert.Null(TaskRequest.ForRun(task, individual: false));
        var request = Assert.IsType<TaskRequest>(TaskRequest.ForRun(task, individual: true));
        var json = JsonSerializer.Serialize(request, IpcJsonContext.Default.TaskRequest);
        var received = JsonSerializer.Deserialize(json, IpcJsonContext.Default.TaskRequest)!;
        Assert.False(received.MatchesRun(task, isAdmin: false));
        Assert.True(received.MatchesRun(task, isAdmin: true));
        task.Revision++;
        Assert.False(received.MatchesRun(task, isAdmin: true));
        task.Revision--;
        task.Application = task.Application! with { PlanId = new string('B', 64) };
        Assert.False(received.MatchesRun(task, isAdmin: true));
        task.Application = null;
        Assert.False(received.MatchesRun(task, isAdmin: true));
        Assert.True(old.MatchesRun(task, isAdmin: false));
    }

    [Theory]
    [InlineData("wordpress")]
    [InlineData("dovecot")]
    [InlineData("bookstack")]
    public void Ordinary_runs_keep_the_task_id_only_contract(string kind)
    {
        var task = Shell(ApplicationPolicy.Reference(kind, Plan, strict: false));
        var request = Assert.IsType<TaskRequest>(TaskRequest.ForRun(task, individual: false));
        Assert.True(request.MatchesRun(task, isAdmin: false));
        Assert.Single(JsonSerializer.SerializeToElement(request, IpcJsonContext.Default.TaskRequest).EnumerateObject());
        task.Application = ApplicationPolicy.Reference("nextcloud", Plan, strict: false);
        Assert.False(request.MatchesRun(task, isAdmin: true));
    }

    [Theory]
    [InlineData("wordpress", false, 1, null, true)]
    [InlineData("dovecot", false, 1, null, true)]
    [InlineData("carbonio", true, 1, null, false)]
    [InlineData("wiki-2", false, 2, "logical", false)]
    [InlineData("mail-v2", true, 2, "lvm", false)]
    public void Reference_survives_local_storage_and_only_original_logical_profiles_can_offer_remote_actions(
        string kind, bool strict, int version, string? capture, bool remote)
    {
        var reference = ApplicationPolicy.Reference(kind, Plan, strict);
        Assert.Equal(version, reference.Version);
        Assert.Equal(capture, reference.Capture);
        Assert.Equal(strict, ApplicationPolicy.IsStrict(reference));
        Assert.Equal(!strict, ApplicationPolicy.IsLogical(reference));
        Assert.Equal(!strict, ApplicationSetCheck.Supported(reference));
        Assert.Equal(remote, ApplicationPolicy.CanRemote(reference));

        using var temp = new TempFolder();
        var store = new ConfigStore(temp.Path, new XorProtector());
        store.Load();
        var saved = store.SaveApplication(Shell(reference), null, store.ConfigRevision, "local:admin", DateTimeOffset.UtcNow).Saved;
        store.Load();
        Assert.Equal(reference, store.GetTask(saved.Id)!.Application);
        var marker = JsonSerializer.SerializeToElement(saved, ConfigJsonContext.Default.TaskDefinition).GetProperty("application");
        Assert.Equal(capture is not null, marker.TryGetProperty("capture", out _));

        var destination = new ApplicationDestination(Guid.Parse(saved.Destinations[0].Id), "unknown", null, null, null, null);
        var status = new ApplicationStatus(Guid.Parse(saved.Id), saved.Revision, Plan, false, "ready", null, null, [destination]);
        Assert.True(ApplicationChecks.Matches(saved, status));
        Assert.Equal(remote, ApplicationChecks.Matches(saved, status with { Remote = true }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a--b")]
    [InlineData("-a")]
    [InlineData("a-")]
    [InlineData("7domain")]
    [InlineData("App")]
    [InlineData("профиль")]
    [InlineData("a.b")]
    [InlineData("a_b")]
    [InlineData("a/b")]
    public void Identifiers_are_bounded_lowercase_ASCII(string? id)
    {
        Assert.False(ApplicationPolicy.IsValidId(id));
        Assert.False(ApplicationPolicy.IsValidId(new string('a', 49)));
        Assert.True(ApplicationPolicy.IsValidId(new string('z', 48)));
        Assert.True(ApplicationPolicy.IsValidId("x"));
        Assert.False(ApplicationPolicy.IsLogical(new ApplicationReference(id!, Plan, 2) { Capture = "logical" }));
    }

    [Fact]
    public void The_factory_rejects_conflicting_fixed_captures_and_bad_plan_ids()
    {
        Assert.Throws<ArgumentException>(() => ApplicationPolicy.Reference("dovecot", Plan, true));
        Assert.Throws<ArgumentException>(() => ApplicationPolicy.Reference("wordpress", Plan, true));
        Assert.Throws<ArgumentException>(() => ApplicationPolicy.Reference("carbonio", Plan, false));
        Assert.Throws<ArgumentException>(() => ApplicationPolicy.Reference("invalid-id-", Plan, false));
        Assert.Throws<ArgumentException>(() => ApplicationPolicy.Reference("wiki", new string('a', 64), false));
        Assert.False(ApplicationPolicy.IsStrict(new("carbonio", "bad")));
        Assert.False(ApplicationPolicy.IsLogical(new("wordpress", new string('F', 63))));
        Assert.False(ApplicationPolicy.IsStrict(ApplicationPolicy.Reference("mail", Plan, true) with { CredentialId = "local" }));
    }

    [Theory]
    [InlineData("carbonio", 1, "logical")]
    [InlineData("wordpress", 1, "lvm")]
    [InlineData("wordpress", 1, "logical")]
    [InlineData("dovecot", 2, "logical")]
    [InlineData("wordpress", 2, "lvm")]
    [InlineData("carbonio", 2, "logical")]
    [InlineData("carbonio", 2, "lvm")]
    [InlineData("mail", 1, null)]
    [InlineData("mail", 2, null)]
    [InlineData("mail", 2, "agent")]
    [InlineData("mail", 3, "logical")]
    public void Unsupported_references_cannot_be_saved_or_advertised(string kind, int version, string? capture)
    {
        var reference = new ApplicationReference(kind, Plan, version) { Capture = capture };
        Assert.False(ApplicationPolicy.IsStrict(reference));
        Assert.False(ApplicationPolicy.IsLogical(reference));
        Assert.False(ApplicationPolicy.CanRemote(reference));
        using var temp = new TempFolder();
        var store = new ConfigStore(temp.Path, new XorProtector());
        store.Load();
        Assert.Throws<ConfigException>(() =>
            store.SaveApplication(Shell(reference), null, store.ConfigRevision, "local:admin", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_new_physical_profile_cannot_change_capture_or_relax_snapshot_and_schedule_requirements()
    {
        using var temp = new TempFolder();
        var store = new ConfigStore(temp.Path, new XorProtector());
        store.Load();
        var shell = Shell(ApplicationPolicy.Reference("mail", Plan, strict: true));
        var saved = Save(shell, null);
        var replacement = saved.Clone();
        replacement.Application = ApplicationPolicy.Reference("mail", Plan, strict: false);
        Assert.Throws<ConfigException>(() => Save(replacement, saved.Revision));
        replacement = saved.Clone();
        replacement.Vss.Enabled = false;
        Assert.Throws<ConfigException>(() => Save(replacement, saved.Revision));
        replacement = saved.Clone();
        replacement.Vss.OnFailure = VssFailureActions.Continue;
        Assert.Throws<ConfigException>(() => Save(replacement, saved.Revision));
        replacement = saved.Clone();
        replacement.Schedule.CatchUp = true;
        Assert.Throws<ConfigException>(() => Save(replacement, saved.Revision));
        replacement = saved.Clone();
        replacement.Schedule.Type = ScheduleTypes.Daily;
        Assert.Throws<ConfigException>(() => Save(replacement, saved.Revision));
        Assert.Equal(saved.Revision, store.GetTask(saved.Id)!.Revision);

        TaskDefinition Save(TaskDefinition task, int? revision) =>
            store.SaveApplication(task, revision, store.ConfigRevision, "local:admin", DateTimeOffset.UtcNow).Saved;
    }

    [Theory]
    [InlineData("pre")]
    [InlineData("post")]
    [InlineData("host")]
    [InlineData("unapproved-path")]
    [InlineData("ambiguous-target")]
    public void The_local_shell_cannot_store_execution_hooks_or_unapproved_delivery_options(string option)
    {
        using var temp = new TempFolder();
        var store = new ConfigStore(temp.Path, new XorProtector());
        store.Load();
        var task = Shell(ApplicationPolicy.Reference("site", Plan, false));
        switch (option)
        {
            case "pre": task.Events.Pre.Add(new TaskEvent()); break;
            case "post": task.Events.Post.Add(new TaskEvent()); break;
            case "host": task.Destinations[0].Host = "other.example.test"; break;
            case "unapproved-path": task.Destinations[0].Path += "/"; break;
            case "ambiguous-target": task.Destinations.Add(new TaskDestination { Path = task.Destinations[0].Path }); break;
        }
        Assert.Throws<ConfigException>(() =>
            store.SaveApplication(task, null, store.ConfigRevision, "local:admin", DateTimeOffset.UtcNow));
        Assert.Empty(store.GetTasks());
    }

    [Theory]
    [InlineData("wordpress")]
    [InlineData("new-site")]
    public void The_logical_manifest_round_trips_the_capture_without_the_local_account(string kind)
    {
        var reference = ApplicationPolicy.Reference(kind, Plan, strict: false);
        var header = new SetManifestHeader
        {
            TaskId = "t", RunId = "run", Application = reference with { CredentialId = "local-only" },
        };
        using var stream = new MemoryStream();
        SetManifest.Write(stream, header, []);
        string json = Encoding.UTF8.GetString(stream.ToArray());
        Assert.DoesNotContain("local-only", json, StringComparison.Ordinal);
        Assert.Equal(reference.Version == 2, json.Contains("\"capture\"", StringComparison.Ordinal));
        stream.Position = 0;
        Assert.Equal(reference, SetManifest.ReadHeader(stream).Application);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"capture\":\"lvm\"")]
    [InlineData(",\"capture\":null")]
    [InlineData(",\"capture\":\"lvm\",\"capture\":\"logical\"")]
    [InlineData(",\"capture\":\"logical\",\"credential_id\":\"local-only\"")]
    public void A_logical_manifest_cannot_downgrade_or_hide_an_ambiguous_marker(string extra)
    {
        string json = $$"""
            {"format":"custos-set","format_version":1,"task_id":"t","run_id":"run",
             "application":{"kind":"mail","version":2,"plan_id":"{{Plan}}"{{extra}}},"files":[]}
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        Assert.Throws<InvalidDataException>(() => SetManifest.ReadHeader(stream));
    }

    [Fact]
    public void A_v2_logical_copy_verifies_only_under_its_own_profile_and_capture_mode()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && !CustosEdition.IsLegacy, "Linux application sets");
        using var temp = new TempFolder();
        var token = TestContext.Current.CancellationToken;
        temp.WriteFile("source/site.txt", "data", DateTime.UtcNow);
        string source = temp.Combine("source");
        string target = temp.Combine("backup");
        var reference = ApplicationPolicy.Reference("wiki", Plan, strict: false);
        var task = Shell(reference);
        task.Destinations[0].Path = target;
        task.Sources = [new TaskSource { Path = source }];
        task.DbServers = [new TaskDatabaseServer { BinDir = temp.Path, AllDatabases = false, Include = ["site"] }];
        task.Filters = new TaskFilters { Exclude = [], SkipSystem = false, SkipTemp = false };
        task.Vss.Enabled = false;
        task.Archive.Format = ArchiveFormats.None;
        var db = new FakeDbClient(DbEngines.MySql);
        db.Databases.Add("site");
        SourceMount[] mounts = [new("/", "local", "test")];
        var platform = new TestPlatform { SourceVolumes = _ => mounts, DbClients = (_, _) => db };
        using var pause = new PauseGate();
        var result = new BackupEngine(platform, new MemoryFileStateStore(), new TestLog()).Run(new BackupRequest
        {
            Task = task, RunId = Guid.NewGuid().ToString(), Trigger = RunTriggers.Manual, StartedAt = DateTimeOffset.UtcNow,
            ApprovedTargets = ApplicationTargets.FromLocal(task.Destinations),
            ApplicationPaths = new Dictionary<string, string>(StringComparer.Ordinal) { [source] = SourceKinds.Folder },
            ApplicationMounts = new Dictionary<string, IReadOnlyList<SourceMount>>(StringComparer.Ordinal)
            {
                [source] = mounts, [target] = mounts,
            },
        }, pause, token);

        Assert.Equal(RunStatuses.Success, result.Status);
        string hash = Assert.Single(result.ApplicationManifests).Value;
        var set = Assert.Single(SetCatalog.Scan(target, task.Id));
        Assert.Equal(reference, set.Header.Application);
        Assert.Equal("verified", ApplicationSetCheck.Check(set.Location, task.Id, reference, hash, token));
        Assert.Equal("mismatch", ApplicationSetCheck.Check(set.Location, task.Id, reference with { Kind = "other" }, hash, token));
        Assert.Equal("unknown", ApplicationSetCheck.Check(set.Location, task.Id, reference with { Capture = "lvm" }, hash, token));
    }

    private static TaskDefinition Shell(ApplicationReference reference) => new()
    {
        Name = "Example",
        BackupType = BackupTypes.Full,
        Application = reference,
        Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false },
        Vss = new() { Enabled = true, OnFailure = VssFailureActions.Abort },
        Destinations = [new TaskDestination { Path = "/backup/test" }],
    };
}
