using System.Globalization;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class ApplicationPresetTests(ServiceFixture service)
{
    private Task<ApplicationPresetResult> Send(ApplicationPresetRequest request) =>
        service.RequestAsync(ApplicationPresetRequest.Method, request, ApplicationPresetJson.Default.ApplicationPresetRequest,
            ApplicationPresetJson.Default.ApplicationPresetResult);

    private Task<ApplicationWizardResult> Wizard(ApplicationWizardRequest request) =>
        service.RequestAsync(ApplicationWizardRequest.Method, request, ApplicationWizardJson.Default.ApplicationWizardRequest,
            ApplicationWizardJson.Default.ApplicationWizardResult);

    private Task<ApplicationResponse> Plan(ApplicationRequest request) =>
        service.RequestAsync(ApplicationRequest.Method, request, ApplicationJson.Default.ApplicationRequest,
            ApplicationJson.Default.ApplicationResponse);

    internal static ApplicationPresetSpec Spec()
    {
        string tools = TestPlace.NewFolder("preset-tools");
        void Tool(string name, string command)
        {
            string path = Path.Combine(tools, name);
            File.WriteAllText(path, "#!/bin/sh\n" + command + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        Tool("mariadb", "printf '11.4-MariaDB\\tNULL\\t3411\\t0\\nshop\\nmail\\nother\\n'");
        Tool("mariadb-dump", "printf 'SELECT 1;\\n-- Dump completed on 2026-11-01 10:00:00\\n'");
        return new("Local " + Path.GetFileName(tools), DbEngines.MariaDb, "127.0.0.1", 3411, "shop",
            [TestPlace.NewFolder("preset-first"), TestPlace.NewFolder("preset-second")], BinDir: tools);
    }

    [Fact]
    public void Cli_accepts_only_an_exact_loopback_database_and_distinct_fixed_local_folders()
    {
        const string id = "46b80e4a-22bf-46f8-b0ef-e1aace360aaf";
        string[] required = ["add", "--name", "Сайты", "--engine", "mariadb", "--database", "shop", "--port", "3306"];
        string[] complete = [.. required, "--account", id, "--to", "/srv/first"];
        var spec = Assert.IsType<ApplicationPresetSpec>(Commands.ParsePreset([.. complete, "--to", "/srv/second"])?.Spec);
        Assert.Equal(id, spec.AccountId);
        Assert.Equal(["/srv/first", "/srv/second"], spec.Folders);
        Assert.Null(Commands.ParsePreset([.. required, "--to", "/srv/first"]));
        Assert.Null(Commands.ParsePreset([.. required, "--account", id]));
        Assert.Null(Commands.ParsePreset([.. complete, "--password", "private"]));
        Assert.Null(Commands.ParsePreset([.. complete, "--host", "remote.example"]));
        Assert.Null(Commands.ParsePreset([.. complete, "--engine", "postgresql"]));
        Assert.Null(Commands.ParsePreset([.. complete, "--to", "/srv/first/nested"]));
        Assert.Null(Commands.ParsePreset([.. complete, "--to", "/srv/first"]));
        Assert.Null(Commands.ParsePreset([.. complete, "--to", "/srv/{date}"]));
        Assert.Null(Commands.ParsePreset([.. complete, "--to", "/srv/../etc"]));
        Assert.Null(Commands.ParsePreset([.. complete, "--to", "/etc"]));
        Assert.Null(Commands.ParsePreset(["remove", "Сайты"]));
        Assert.Equal(id, Commands.ParsePreset(["remove", id])?.Id);
        Assert.True(Commands.ParseApplication(["plan", "--preset", id, "--wordpress", "/shop", "--name", "Site"], out _)?.Preset);
        Assert.Null(Commands.ParseApplication(["plan", "--preset", id, "--carbonio", "--name", "Mail"], out _));
        Assert.Null(Commands.ParseApplication(["plan", "--preset", id, "--from", id, "--wordpress", "/site", "--name", "Site"], out _));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"action":"add","spec":{"password":"private"}}""",
            ApplicationPresetJson.Default.ApplicationPresetRequest));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"action":"plan","spec":{"folders":["/srv"]}}""",
            ApplicationWizardJson.Default.ApplicationWizardRequest));
        Assert.DoesNotContain("preset", JsonSerializer.Serialize(new ApplicationRequest("check", id, 1),
            ApplicationJson.Default.ApplicationRequest));
    }

    [Fact]
    public void The_encrypted_preset_is_bound_to_the_local_account_tools_and_storage_identity()
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires the isolated test configuration.");
        var config = new ConfigStore(TestPlace.NewFolder("preset-config"), new XorProtector());
        config.Load();
        var account = config.SaveCredential(new() { Kind = CredentialKinds.Db, User = "local-user" }, "fixture-secret");
        var spec = Spec() with { AccountId = account.Id };
        var preset = new ApplicationPreset(TaskDefinition.NewId(), spec, config.ApplicationAccountStamp(account.Id),
            [.. spec.Folders.Select(path => WorkspaceFiles.PresetFolder(path)!)]);
        Assert.True(preset.Current(config));
        ApplicationPresets.Create(preset);
        try
        {
            string path = Path.Combine(DataFolders.Config, "application-presets", preset.Id + ".bin");
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            byte[] encrypted = File.ReadAllBytes(path);
            Assert.Equal(-1, encrypted.AsSpan().IndexOf("shop"u8));
            Assert.Equal(-1, encrypted.AsSpan().IndexOf("fixture-secret"u8));
            Assert.Equal(preset.Digest, ApplicationPresets.Read(preset.Id)!.Digest);
            Assert.NotEqual(preset.Digest, (preset with { Storage = [.. preset.Storage.Reverse()] }).Digest);

            string tool = Path.Combine(spec.BinDir!, "mariadb-dump");
            var mode = File.GetUnixFileMode(tool);
            File.SetUnixFileMode(tool, mode | UnixFileMode.OtherWrite);
            Assert.False(preset.Current(config));
            File.SetUnixFileMode(tool, mode);
            string folder = spec.Folders[1];
            Directory.Move(folder, folder + ".original");
            Directory.CreateDirectory(folder);
            Assert.False(preset.Current(config));
            Directory.Move(folder, folder + ".replacement");
            Directory.Move(folder + ".original", folder);
            Assert.True(preset.Current(config));
            config.SaveCredential(account, "new-fixture-secret");
            Assert.False(preset.Current(config));
            encrypted[^1] ^= 1;
            File.WriteAllBytes(path, encrypted);
            Assert.Null(ApplicationPresets.Read(preset.Id));
        }
        finally
        {
            ApplicationPresets.Revoke(preset.Id);
        }
    }

    [Fact]
    public async Task Admin_checks_storage_and_database_before_registration_and_binds_the_panel_to_the_exact_preset()
    {
        if (!service.Hello.IsAdmin)
        {
            var denied = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(new("list")));
            Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            return;
        }
        Assert.True((await service.SnapshotAsync()).ApplicationPresetSupported);
        var spec = Spec();
        string link = Path.Combine(TestPlace.NewFolder("preset-alias"), "link");
        Directory.CreateSymbolicLink(link, spec.Folders[0]);
        Assert.Equal("storage", (await Send(new("add") { Spec = spec with { Folders = [link] } })).Code);
        Assert.Equal("bad_request", (await Send(new("add") { Spec = spec with { Host = "localhost" } })).Code);
        Assert.Equal("database", (await Send(new("add") { Spec = spec with { Database = "missing" } })).Code);
        Assert.Equal("database", (await Send(new("add") { Spec = spec with { AccountId = TaskDefinition.NewId() } })).Code);
        var added = await Send(new("add") { Spec = spec });
        Assert.True(added.Ok, added.Code);
        var basis = Assert.Single(added.Presets);
        Assert.Equal("duplicate", (await Send(new("add") { Spec = spec })).Code);
        var config = new ConfigStore(TestPlace.NewFolder("preset-grant"), new XorProtector());
        config.Load();
        string source = TestPlace.NewFolder("preset-search");
        WorkspaceGrant Grant(params string[] roots) => Assert.IsType<WorkspaceGrant>(
            WorkspaceFiles.CreateGrant("https://panel.test", "0123456789ABCDEF", [.. roots], false, true));
        Assert.Null(WorkspaceFiles.GrantApplications(Grant(spec.Folders[0]), [basis.Id], [source], config));
        var grant = Assert.IsType<WorkspaceGrant>(WorkspaceFiles.GrantApplications(Grant(spec.Folders), [basis.Name], [source], config));
        Assert.Equal(basis.Id, Assert.Single(grant.Application!.Templates).Id);
        Assert.True(WorkspaceFiles.ApplicationsValid(grant, config));
        Assert.False(grant.Database);
        Assert.False(grant.Helper);
        string json = JsonSerializer.Serialize(grant, MonitorJsonContext.Default.WorkspaceGrant);
        Assert.DoesNotContain("shop", json);
        Assert.DoesNotContain(spec.Host, json);
        Assert.DoesNotContain(spec.BinDir!, json);
        Assert.DoesNotContain(basis.Name, json);
        Assert.True((await Send(new("remove") { Id = basis.Id })).Ok);
        Assert.False(WorkspaceFiles.ApplicationsValid(grant, config));
        var replacement = Assert.Single((await Send(new("add") { Spec = spec })).Presets);
        Assert.NotEqual(basis.Id, replacement.Id);
        Assert.False(WorkspaceFiles.ApplicationsValid(grant, config));
        Assert.True((await Send(new("remove") { Id = replacement.Id })).Ok);
    }

    [Fact]
    public async Task First_backup_requires_no_auxiliary_job_and_revocation_blocks_a_review_and_the_next_run()
    {
        Assert.SkipUnless(service.Hello.IsAdmin, "Application plans require an administrator.");
        var lab = new ApplicationLab();
        var spec = Spec();
        var before = await service.SnapshotAsync();
        var added = await Send(new("add") { Spec = spec });
        Assert.True(added.Ok, added.Code);
        var basis = Assert.Single(added.Presets);
        Assert.Equal(before.ConfigRevision, (await service.SnapshotAsync()).ConfigRevision);
        Assert.DoesNotContain((await service.SnapshotAsync()).Tasks, t => t.Id == basis.Id);
        Assert.Contains(basis, (await Send(new("list"))).Presets);
        var find = new ApplicationWizardRequest { Action = "discover", Roots = [lab.Site] };
        var scan = (await Wizard(find)).Discovery!;
        Assert.Contains(basis, scan.Templates);
        var request = new ApplicationWizardRequest
        {
            Action = "plan", Name = "First " + Path.GetFileName(lab.Root), Root = lab.Site, Kind = "wordpress",
            TemplateId = basis.Id, TemplateRevision = basis.Revision,
        };
        var wrong = (await Wizard(request with { Root = lab.Mail, Kind = "dovecot" })).Plan!;
        Assert.Equal("database", wrong.Blocked);
        Assert.Null(wrong.Confirmation);
        var preview = (await Wizard(request)).Plan!;
        Assert.Null(preview.Blocked);
        Assert.Equal("manual", preview.Schedule);
        Assert.Equal(spec.Folders, preview.Destinations);
        Assert.Equal(spec.Database, preview.Database);
        Assert.DoesNotContain(spec.Host, JsonSerializer.Serialize(preview, ApplicationWizardJson.Default.ApplicationWizardPlan));
        var saved = await Wizard(new() { Action = "save", Confirmation = preview.Confirmation });
        Assert.True(saved.Ok, saved.Code);
        var after = await service.SnapshotAsync();
        Assert.Equal(before.Tasks.Count + 1, after.Tasks.Count);
        Assert.Empty(after.Queue);
        var task = Assert.Single(after.Tasks, t => t.Id == saved.TaskId);
        Assert.Empty(task.DbServers);
        Assert.Empty(task.Sources);
        var approved = Assert.IsType<ApprovedApplication>(ApplicationVault.Read(task));
        Assert.Equal(ApplicationPresets.Read(basis.Id)!.Digest, approved.Input.PresetDigest);
        Assert.NotEqual(approved.Status.PlanId, (approved.Input with { PresetDigest = null }).Sign());
        Assert.Equal(RunStatuses.Success, (await service.RunAsync(task.Id)).Status);
        Assert.All(spec.Folders, folder => Assert.Single(Directory.GetDirectories(folder)));

        var compare = request with { ReplaceId = task.Id, ReplaceRevision = task.Revision };
        var pending = (await Wizard(compare)).Plan!;
        Assert.Contains("unchanged", pending.Changes);
        Assert.True((await Send(new("remove") { Id = basis.Id })).Ok);
        Assert.Equal("changed", (await Wizard(new() { Action = "save", Confirmation = pending.Confirmation })).Code);
        Assert.DoesNotContain(basis, (await Wizard(find)).Discovery!.Templates);
        Assert.Equal("blocked", (await Plan(new("check", task.Id, task.Revision))).Status!.Readiness);
        Assert.Equal(RunStatuses.Error, (await service.RunAsync(task.Id)).Status);
        Assert.All(spec.Folders, folder => Assert.Single(Directory.GetDirectories(folder)));
    }

    [Fact]
    public async Task Cli_approval_and_save_refuse_a_directory_recreated_at_the_same_path()
    {
        Assert.SkipUnless(service.Hello.IsAdmin, "Application plans require an administrator.");
        var lab = new ApplicationLab();
        var spec = Spec();
        var basis = Assert.Single((await Send(new("add") { Spec = spec })).Presets);
        var request = new ApplicationRequest("plan", basis.Id, basis.Revision)
        {
            Kind = "wordpress", Name = "CLI " + Path.GetFileName(lab.Root), Root = lab.Site, Preset = true,
        };
        var preview = await Plan(request);
        Assert.NotNull(preview.PlanId);
        Assert.Equal(spec.Folders, preview.Task!.Destinations.Select(d => d.Path));
        string path = spec.Folders[0];
        Directory.Move(path, path + ".old");
        Directory.CreateDirectory(path);
        await Assert.ThrowsAsync<ServiceRequestException>(() => Plan(request with { Accept = preview.PlanId }));
        Assert.DoesNotContain((await service.SnapshotAsync()).Tasks, t => t.Name == request.Name);
        Assert.Empty(Directory.GetFileSystemEntries(path));
        Assert.True((await Send(new("remove") { Id = basis.Id })).Ok);
    }

    [Theory]
    [InlineData("wordpress", "shop")]
    [InlineData("dovecot", "mail")]
    public async Task Local_preset_slot_is_reviewed_signed_and_preserved_until_explicitly_changed(string kind, string database)
    {
        Assert.SkipUnless(service.Hello.IsAdmin, "Application plans require an administrator.");
        Assert.True((await service.SnapshotAsync()).ApplicationPresetScheduleSupported);
        var lab = new ApplicationLab();
        string root = kind == "wordpress" ? lab.Site : lab.Mail;
        var basis = Assert.Single((await Send(new("add") { Spec = Spec() with { Database = database } })).Presets);
        var find = new ApplicationWizardRequest { Action = "discover", Roots = [root], IncludePresetSchedules = true };
        var scan = (await Wizard(find)).Discovery!;
        Assert.True(Assert.Single(scan.Templates, t => t.Id == basis.Id).CanSchedulePreset);
        var request = new ApplicationWizardRequest
        {
            Action = "plan", Name = "Scheduled " + Path.GetFileName(lab.Root), Root = root, Kind = kind,
            TemplateId = basis.Id, TemplateRevision = basis.Revision,
        };
        foreach (string value in new[] { "2:30", "24:00", "12:60", "01:30,13:30", "01:30 ", "daily", "" })
        {
            Assert.Equal("bad_request", (await Wizard(request with { PresetSchedule = value })).Code);
        }
        foreach (string other in new[] { "nextcloud", "carbonio", "external" })
        {
            Assert.Equal("bad_request", (await Wizard(request with { Kind = other, PresetSchedule = "02:00" })).Code);
        }
        foreach (string boundary in new[] { "00:00", "23:59" })
        {
            Assert.Equal(boundary, (await Wizard(request with { PresetSchedule = boundary })).Plan!.PresetSchedule);
        }
        // Avoid crossing the chosen slot while the service is running.
        string slot = DateTime.Now.AddHours(6).ToString("HH:mm", CultureInfo.InvariantCulture);
        var daily = (await Wizard(request with { PresetSchedule = slot })).Plan!;
        Assert.Null(daily.Blocked);
        Assert.Equal("scheduled", daily.Schedule);
        Assert.Equal(slot, daily.PresetSchedule);
        var save = new ApplicationWizardRequest { Action = "save", Confirmation = daily.Confirmation };
        Assert.Equal("bad_request", (await Wizard(save with { PresetSchedule = "manual" })).Code);
        var saved = await Wizard(save);
        Assert.True(saved.Ok, saved.Code);
        Assert.Equal("expired", (await Wizard(save)).Code);
        var task = Assert.Single((await service.SnapshotAsync()).Tasks, t => t.Id == saved.TaskId);
        Assert.Equal(ScheduleTypes.Daily, task.Schedule.Type);
        Assert.Equal(slot, Assert.Single(task.Schedule.Times));
        Assert.False(task.Schedule.CatchUp);
        var approved = Assert.IsType<ApprovedApplication>(ApplicationVault.Read(task));
        Assert.Equal(slot, Assert.Single(approved.Input.Schedule.Times));
        Assert.NotEqual(approved.Status.PlanId, (approved.Input with { Schedule = new() { Type = ScheduleTypes.Manual } }).Sign());
        Assert.Equal(slot, Assert.Single((await Wizard(find)).Discovery!.Tasks, t => t.Id == task.Id).PresetSchedule);

        var edit = request with { ReplaceId = task.Id, ReplaceRevision = task.Revision };
        var legacy = (await Wizard(edit)).Plan!;
        Assert.Null(legacy.PresetSchedule);
        Assert.Equal("scheduled", legacy.Schedule);
        Assert.Equal("unchanged", Assert.Single(legacy.Changes));
        var manual = (await Wizard(edit with { PresetSchedule = "manual" })).Plan!;
        Assert.Equal("schedule", Assert.Single(manual.Changes));
        Assert.Equal("manual", manual.PresetSchedule);
        Assert.Equal("expired", (await Wizard(save with { Confirmation = legacy.Confirmation })).Code);
        Assert.True((await Wizard(save with { Confirmation = manual.Confirmation })).Ok);
        Assert.Equal(ScheduleTypes.Manual, Assert.Single((await service.SnapshotAsync()).Tasks, t => t.Id == task.Id).Schedule.Type);
        Assert.True((await Send(new("remove") { Id = basis.Id })).Ok);
    }
}
