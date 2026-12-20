using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service.Agent;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class WorkspaceApplicationTests(ServiceFixture service)
{
    private Task<ApplicationWizardResult> Send(ApplicationWizardRequest request) =>
        service.RequestAsync(ApplicationWizardRequest.Method, request, ApplicationWizardJson.Default.ApplicationWizardRequest,
            ApplicationWizardJson.Default.ApplicationWizardResult);

    private async Task<ApplicationWizardRequest> Template(ApplicationLab lab, bool mail = false)
    {
        var request = await ApplicationServiceTests.CreateTemplate(service, lab, mail);
        return new()
        {
            Action = "plan", Name = request.Name, TemplateId = request.TaskId, TemplateRevision = request.Revision,
            Root = request.Root, Kind = request.Kind,
        };
    }

    private Task<ApplicationWizardResult> Save(ApplicationWizardPlan plan) =>
        Send(new() { Action = "save", Confirmation = plan.Confirmation });

    [Fact]
    public async Task Discovery_requires_admin_and_does_not_expose_config_or_arbitrary_directories()
    {
        var lab = new ApplicationLab();
        var find = new ApplicationWizardRequest { Action = "discover", Roots = [lab.Sites, lab.Mail] };
        if (!service.Hello.IsAdmin)
        {
            var denied = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(find));
            Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            return;
        }

        foreach (var invalid in new[]
        {
            find with { OperatorId = new string('b', 64) }, find with { Name = "chosen" },
            find with { Roots = ["/"] }, find with { Roots = ["/srv/../etc"] }, find with { Roots = [null!] },
            find with { Roots = [.. Enumerable.Repeat(lab.Root, 9)] }, find with { Action = "run" },
            new() { Action = "save", Confirmation = new string('f', 64), Root = lab.Root },
        })
        {
            Assert.Equal("bad_request", (await Send(invalid)).Code);
        }
        var result = await Send(find);
        var scan = Assert.IsType<ApplicationWizardDiscovery>(result.Discovery);
        Assert.True(Assert.Single(scan.Sites, s => s.Kind == "wordpress").Ready);
        Assert.True(Assert.Single(scan.Sites, s => s.Kind == "dovecot").Ready);
        var json = JsonSerializer.Serialize(result, ApplicationWizardJson.Default.ApplicationWizardResult);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("127.0.0.1", json);
        Assert.DoesNotContain("test-login", json);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_time_confirmation_preserves_all_targets_and_compares_only_the_original_application(bool mail)
    {
        var lab = new ApplicationLab();
        var select = await Template(lab, mail);
        var template = Assert.Single((await service.SnapshotAsync()).Tasks, t => t.Id == select.TemplateId);
        Assert.Equal("bad_request", (await Send(select with { PresetSchedule = "01:30" })).Code);
        var first = Assert.IsType<ApplicationWizardPlan>((await Send(select)).Plan);
        Assert.Null(first.Blocked);
        Assert.Equal(64, first.Confirmation!.Length);
        Assert.Equal(mail ? "mail" : "shop", first.Database);
        Assert.Equal("mariadb", first.Engine);
        Assert.Equal(template.Destinations.Select(d => d.Path), first.Destinations);
        Assert.Equal("new", Assert.Single(first.Changes));
        var json = JsonSerializer.Serialize(first, ApplicationWizardJson.Default.ApplicationWizardPlan);
        Assert.Contains("\"profile_sha256\"", json);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("127.0.0.1", json);
        Assert.DoesNotContain("test-login", json);
        var fresh = Assert.IsType<ApplicationWizardPlan>((await Send(select)).Plan);
        Assert.NotEqual(first.Confirmation, fresh.Confirmation);
        Assert.Equal("expired", (await Save(first)).Code);
        var saved = await Save(fresh);
        Assert.True(saved.Ok, saved.Code);
        Assert.Equal("expired", (await Save(fresh)).Code);
        var snapshot = await service.SnapshotAsync();
        var task = Assert.Single(snapshot.Tasks, t => t.Id == saved.TaskId);
        Assert.Empty(snapshot.Queue);
        Assert.Null(snapshot.Current);
        Assert.Equal(template.Destinations.Select(d => d.Id), task.Destinations.Select(d => d.Id));
        var approved = Assert.IsType<ApprovedApplication>(ApplicationVault.Read(task));
        Assert.Equal(fresh.Sources, approved.Input.WizardSources);
        Assert.NotEqual(approved.Status.PlanId, (approved.Input with { WizardSources = ["/other"] }).Sign());
        Assert.NotEqual(approved.Status.PlanId, (approved.Input with { WorkspaceRevision = new string('a', 64) }).Sign());

        var update = select with { ReplaceId = saved.TaskId, ReplaceRevision = task.Revision };
        var compare = Assert.IsType<ApplicationWizardPlan>((await Send(update)).Plan);
        Assert.Equal("unchanged", Assert.Single(compare.Changes));
        Assert.Equal(fresh.Sources, compare.PreviousSources);
        Assert.Equal(fresh.ProfileSha256, compare.PreviousProfileSha256);
        Assert.Equal("changed", (await Send(update with { Root = lab.Root })).Code);
        Assert.Equal("changed", (await Send(update with { Kind = mail ? "wordpress" : "dovecot" })).Code);
        var changed = Assert.IsType<ApplicationWizardPlan>((await Send(update with { Name = "Updated " + task.Name })).Plan);
        Assert.Contains("settings", changed.Changes);
        Assert.Equal(saved.TaskId, (await Save(changed)).TaskId);
        Assert.Equal("changed", (await Send(update)).Code);
        var run = await service.RunAsync(saved.TaskId!);
        Assert.True(run.Status == RunStatuses.Success, run.ErrorMessage);
        Assert.All(template.Destinations, d => Assert.Single(Directory.GetDirectories(d.Path)));
    }

    [Fact]
    public async Task Moved_destination_requires_a_new_task_and_a_disappearing_site_keeps_the_old_evidence()
    {
        var lab = new ApplicationLab();
        var select = await Template(lab);
        var preview = Assert.IsType<ApplicationWizardPlan>((await Send(select)).Plan);
        var saved = await Save(preview);
        var snapshot = await service.SnapshotAsync();
        var task = Assert.Single(snapshot.Tasks, t => t.Id == saved.TaskId);
        var edit = select with { ReplaceId = saved.TaskId, ReplaceRevision = task.Revision };
        string marker = Path.Combine(lab.Site, "wp-config.php");
        File.Move(marker, marker + ".off");
        var missing = Assert.IsType<ApplicationWizardPlan>((await Send(edit)).Plan);
        Assert.Equal("unavailable", missing.Blocked);
        Assert.Contains("missing", missing.Changes);
        Assert.Null(missing.Confirmation);
        Assert.Equal(preview.Sources, missing.PreviousSources);
        File.Move(marker + ".off", marker);

        var stale = Assert.IsType<ApplicationWizardPlan>((await Send(edit)).Plan);
        var template = Assert.Single(snapshot.Tasks, t => t.Id == select.TemplateId);
        template.Destinations[0].Path = TestPlace.NewFolder("elsewhere");
        var moved = await service.SaveAsync(template, template.Revision);
        Assert.Equal("changed", (await Save(stale)).Code);
        var refused = Assert.IsType<ApplicationWizardPlan>((await Send(edit with { TemplateRevision = moved.Revision })).Plan);
        Assert.Equal("storage", refused.Blocked);
        Assert.Null(refused.Confirmation);
        var approval = Assert.IsType<ApprovedApplication>(ApplicationVault.Read(task));
        Assert.Equal(preview.Destinations, approval.Input.Destinations.Select(d => d.Path));
    }

    [Theory]
    [InlineData("{\"action\":\"plan\",\"destination\":\"/other\"}")]
    [InlineData("{\"action\":\"save\",\"destinations\":[]}")]
    [InlineData("{\"action\":\"plan\",\"action\":\"save\"}")]
    [InlineData("{\"action\":\"plan\",\"scripts\":[]}")]
    [InlineData("{\"action\":\"plan\",\"templateId\":\"other\"}")]
    public void Strict_wire_format_rejects_unexpected_or_duplicate_properties(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ApplicationWizardJson.Default.ApplicationWizardRequest));
    }
}
