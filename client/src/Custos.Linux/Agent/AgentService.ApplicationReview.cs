using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    // Review and save use the very same planner as the local CLI. The wire object
    // is a projection for display, never deserialized back into a task definition.
    private ApplicationWizardResult ReviewApplication(ApplicationWizardRequest selection, WizardSession session,
        WorkspaceGrant? grant, string? accept, CancellationToken token)
    {
        if (grant is not null && !grant.Application!.Templates.Exists(t => t.Id == selection.TemplateId && t.Revision == selection.TemplateRevision)
            || ApplicationPresets.Resolve(_config, selection.TemplateId!, out var preset) is not { } template
            || template.Id != selection.TemplateId
            || template.Revision != selection.TemplateRevision || !WizardTemplate(template, grant))
        {
            return WizardError("changed");
        }
        var request = new ApplicationRequest("plan", template.Id, template.Revision)
        {
            Kind = selection.Kind, Root = selection.Root, Name = selection.Name, Accept = accept, Preset = preset is not null,
            ReplaceId = selection.ReplaceId, ReplaceRevision = selection.ReplaceRevision,
            Remote = grant is not null && ApplicationPolicy.AllowsRemoteProfile(selection.Kind),
        };
        if (!request.IsValid() || !InApplicationRoots(grant, request.Root!))
        {
            return WizardError("bad_request");
        }
        var targets = ApplicationTargets.FromLocal(template.Destinations)!;
        ApprovedApplication? previous = null;
        if (selection.ReplaceId is { } id)
        {
            var task = _config.GetTask(id);
            if (task is not { Application: not null } || task.Id != id || task.Revision != selection.ReplaceRevision
                || (previous = ApplicationVault.Read(task)) is null || !EligibleApproval(previous, grant, session.Revision)
                || previous.Input.Request is not { } old || old.Kind != request.Kind || old.Root != request.Root
                || old.TaskId != template.Id || previous.Input.PresetDigest != preset)
            {
                return WizardError("changed");
            }
        }

        var profile = ProfileCatalog.Resolve(request.Kind);
        if (profile is { IsStrict: true } || (profile?.Pin ?? previous?.Input.Profile) is not { } pin)
        {
            return WizardError(accept is null ? "unavailable" : "changed");
        }
        // A preset has no schedule of its own. Only local operators can give
        // a logical WordPress or Dovecot task a daily slot. Keep an existing
        // approval's slot if a previous Desktop version asks for a new review.
        if (selection.PresetSchedule is { } selected)
        {
            if (grant is not null || preset is null || !ApplicationPolicy.AllowsRemoteProfile(request.Kind))
            {
                return WizardError("bad_request");
            }
            if (selected != ScheduleTypes.Manual)
            {
                template.Schedule = new() { Type = ScheduleTypes.Daily, Times = [selected], CatchUp = false };
            }
        }
        else if (preset is not null && grant is null && previous is not null)
        {
            template.Schedule = previous.Input.Schedule;
        }
        var oldDb = previous?.Template.DbServers.SingleOrDefault();
        bool manual = !ApplicationPolicy.AllowsRemoteProfile(request.Kind);
        var view = new ApplicationWizardPlan
        {
            Name = request.Name!, Kind = request.Kind!, Root = request.Root!,
            ProfileRevision = pin.Revision, ProfileSha256 = pin.Sha256, External = pin.Publisher is not null,
            Manual = manual, Enabled = request.Kind == "nextcloud" || template.Enabled,
            Schedule = manual || template.Schedule.Type == ScheduleTypes.Manual ? "manual" : "scheduled",
            PresetSchedule = selection.PresetSchedule is null ? null : PresetSchedule(template.Schedule),
            Destinations = [.. targets.Copy().Select(d => d.Path)],
            PreviousSources = previous?.Input.WizardSources,
            PreviousProfileRevision = previous?.Input.Profile?.Revision,
            PreviousProfileSha256 = previous?.Input.Profile?.Sha256,
            PreviousDatabase = oldDb?.Include.SingleOrDefault(), PreviousEngine = oldDb?.Engine,
        };

        ApplicationWizardResult Block(string reason, string change)
        {
            if (accept is not null)
            {
                return WizardError("changed");
            }
            return new() { Ok = true, Plan = view with { Blocked = reason, Changes = [change] } };
        }
        if (previous is not null && !targets.Matches(previous.Input.Destinations))
        {
            return Block("storage", "storage");
        }
        if (profile is null || !AllowedSource(grant, request.Root!, false))
        {
            return Block("unavailable", "missing");
        }

        // A controller may select only a current candidate of the documented
        // bounded discovery, never an arbitrary descendant of a permitted root.
        string[] roots = grant is null ? [request.Root!] : [.. grant.Application!.Roots.Select(r => r.Path)];
        var match = new ApplicationDiscovery(token).Find(roots).FirstOrDefault(hit =>
            hit.Definition.Kind == request.Kind && hit.Definition.Root == request.Root);
        if (match is null)
        {
            return Block("unavailable", "missing");
        }
        if (!match.Definition.Paths.All(p => InApplicationRoots(grant, p.Path)))
        {
            return Block("outside", "sources");
        }

        ApplicationResponse response;
        try
        {
            string actor = session.Revision is null ? session.Owner["local:".Length..] : ServerUser;
            response = PlanApplication(request, template, actor, token, session, preset);
        }
        catch (ApplicationPlanException ex) when (accept is null)
        {
            return ex.Reason switch
            {
                "database" => Block("database", "database"),
                "storage" => Block("storage", "storage"),
                "plan_changed" => Block("changed", "settings"),
                "outside" => Block("outside", "sources"),
                _ => Block("unavailable", "settings"),
            };
        }
        if (accept is not null)
        {
            return new() { Ok = true, TaskId = response.Task!.Id };
        }

        if (_wizardTickets.Count >= 128)
        {
            return WizardError("busy");
        }
        var input = session.Review!;
        var db = response.Task!.DbServers.Single();
        string confirmation = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        view = view with
        {
            Enabled = input.Enabled, Schedule = input.Schedule.Type == ScheduleTypes.Manual ? "manual" : "scheduled",
            PresetSchedule = selection.PresetSchedule is null ? null : PresetSchedule(input.Schedule),
            Sources = input.WizardSources!, Database = db.Include.Single(), Engine = db.Engine, Confirmation = confirmation,
        };
        _wizardTickets[session.Owner] = new(selection, response.PlanId!, confirmation, session.ConfigRevision,
            DateTimeOffset.UtcNow.AddMinutes(5));
        return new() { Ok = true, Plan = view with { Changes = ApplicationChanges(previous, input, view) } };
    }

    private static string[] ApplicationChanges(ApprovedApplication? previous, ApprovalInput input, ApplicationWizardPlan plan)
    {
        if (previous is null)
        {
            return ["new"];
        }

        var old = previous.Input;
        var changes = new List<string>();
        if (input.Profile != old.Profile)
        {
            changes.Add("profile");
        }
        if (old.WizardSources is { } sources && !plan.Sources.SequenceEqual(sources))
        {
            changes.Add("sources");
        }
        if (plan.Engine != plan.PreviousEngine || plan.Database != plan.PreviousDatabase || old.AccountStamp != input.AccountStamp)
        {
            changes.Add("database");
        }
        if (old.Enabled != input.Enabled || JsonSerializer.Serialize(old.Schedule, ApprovalJson.Default.ScheduleOptions)
            != JsonSerializer.Serialize(input.Schedule, ApprovalJson.Default.ScheduleOptions))
        {
            changes.Add("schedule");
        }
        if (old.Request.Name != input.Request.Name || old.Request.Remote != input.Request.Remote
            || old.WorkspaceRevision != input.WorkspaceRevision
            || changes.Count == 0 && (input.Fingerprint != old.Fingerprint || old.WizardSources is null))
        {
            changes.Add("settings");
        }
        return changes.Count == 0 ? ["unchanged"] : [.. changes];
    }
}
