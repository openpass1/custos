using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Scheduling;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    // Access only from the serialized application worker. A restart, a new preview
    // or a changed configuration invalidates the operator's previous approval.
    private readonly Dictionary<string, WizardTicket> _wizardTickets = new(StringComparer.Ordinal);
    private sealed record WizardTicket(ApplicationWizardRequest Selection, string PlanId, string Token,
        long ConfigRevision, DateTimeOffset Until);
    private sealed record WizardSession(string Owner, string? Revision, DateTimeOffset Until, long ConfigRevision)
    {
        internal ApprovalInput? Review { get; set; }
    }

    private static ApplicationWizardResult WizardError(string code) => new() { Code = code };

    private static int WizardBytes(ApplicationWizardResult result) =>
        JsonSerializer.SerializeToUtf8Bytes(result, ApplicationWizardJson.Default.ApplicationWizardResult).Length;

    private static bool WizardCharacters(string value) => !value.EnumerateRunes().Any(r =>
        Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format);

    internal static bool WizardText(string? value) => value is { Length: > 0 and <= 160 }
        && value.Trim() == value && WizardCharacters(value) && Encoding.UTF8.GetByteCount(value) <= 160;

    internal static bool WizardPath(string? path) => path is { Length: > 1 and <= 1024 }
        && AnalysisRequest.ValidRoot(path) && !path.EndsWith('/') && !path.Contains('\\') && !PathVariables.HasVariables(path)
        && WizardCharacters(path) && Encoding.UTF8.GetByteCount(path) <= 1024;

    private static bool WizardId(string? value) => Guid.TryParseExact(value, "D", out var id)
        && id != Guid.Empty && value == id.ToString("D");

    private static bool WizardHex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static bool WizardDailyTime(string value) => value is { Length: 5 }
        && ScheduleCalculator.ParseTime(value) is { } time && time.ToString(@"hh\:mm", CultureInfo.InvariantCulture) == value;

    private static string? PresetSchedule(ScheduleOptions schedule) => schedule switch
    {
        { Type: ScheduleTypes.Manual, CatchUp: false } => ScheduleTypes.Manual,
        { Type: ScheduleTypes.Daily, Times: [var time], DaysOfWeek: [1, 2, 3, 4, 5, 6, 7], CatchUp: false }
            when WizardDailyTime(time) => time,
        _ => null,
    };

    private static bool ValidWizardRequest(ApplicationWizardRequest request, bool panel)
    {
        if (panel ? !WizardHex(request.OperatorId) : request.OperatorId is not null)
        {
            return false;
        }
        var shape = new ApplicationWizardRequest { Action = request.Action, OperatorId = request.OperatorId };
        return request.Action switch
        {
            "discover" => (request.Roots is null || !panel && request.Roots.Length <= 8 && request.Roots.All(WizardPath))
                && (request.IncludePresetSchedules is null || !panel && request.IncludePresetSchedules == true)
                && request == shape with { Roots = request.Roots, IncludePresetSchedules = request.IncludePresetSchedules },
            "save" => WizardHex(request.Confirmation) && request == shape with { Confirmation = request.Confirmation },
            "plan" => WizardText(request.Name) && WizardId(request.TemplateId) && request.TemplateRevision >= 0
                && WizardPath(request.Root) && ApplicationPolicy.IsValidId(request.Kind)
                && (request.PresetSchedule is null || !panel && ApplicationPolicy.AllowsRemoteProfile(request.Kind)
                    && (request.PresetSchedule == ScheduleTypes.Manual || WizardDailyTime(request.PresetSchedule)))
                && (request.ReplaceId is null ? request.ReplaceRevision is null
                    : WizardId(request.ReplaceId) && request.ReplaceRevision is >= 0 and < int.MaxValue
                        && request.ReplaceId != request.TemplateId)
                && request == shape with
                {
                    Name = request.Name, Kind = request.Kind, Root = request.Root, TemplateId = request.TemplateId,
                    TemplateRevision = request.TemplateRevision, ReplaceId = request.ReplaceId, ReplaceRevision = request.ReplaceRevision,
                    PresetSchedule = request.PresetSchedule,
                },
            _ => false,
        };
    }

    private async Task<JsonElement> HandleWorkspaceApplicationAsync(JsonElement operation, string commandId, string revision,
        DateTimeOffset expires, CancellationToken token)
    {
        static JsonElement Encode(ApplicationWizardResult result) =>
            JsonSerializer.SerializeToElement(result, ApplicationWizardJson.Default.ApplicationWizardResult);
        try
        {
            if (!WizardId(commandId) || operation.ValueKind != JsonValueKind.Object
                || operation.Deserialize(ApplicationWizardJson.Default.ApplicationWizardRequest) is not { } request
                || operation.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Null))
            {
                return Encode(WizardError("bad_request"));
            }
            return Encode(await RunWizardAsync(request, "panel:" + revision + ":" + request.OperatorId,
                revision, expires, token).ConfigureAwait(false));
        }
        catch (JsonException)
        {
            return Encode(WizardError("bad_request"));
        }
    }

    internal Task<ApplicationWizardResult> ApplicationWizardAsync(ApplicationWizardRequest request, string user,
        CancellationToken closing) => RunWizardAsync(request, "local:" + user, null, DateTimeOffset.MaxValue, closing);

    private async Task<ApplicationWizardResult> RunWizardAsync(ApplicationWizardRequest request, string owner,
        string? revision, DateTimeOffset expires, CancellationToken closing)
    {
        if (!ValidWizardRequest(request, revision is not null))
        {
            return WizardError("bad_request");
        }
        try
        {
            return await ApplicationWorkerAsync(token =>
            {
                var session = new WizardSession(owner, revision, expires, _config.ConfigRevision);
                var grant = CheckWizardSession(session, token);
                var now = DateTimeOffset.UtcNow;
                foreach (string key in _wizardTickets.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray())
                {
                    _wizardTickets.Remove(key);
                }
                if (request.Action == "discover")
                {
                    var found = DiscoverApplications(request.Roots ?? [], grant, request.IncludePresetSchedules == true, token);
                    CheckWizardSession(session, token);
                    return found;
                }
                if (request.Action == "save")
                {
                    if (!_wizardTickets.TryGetValue(owner, out var previous) || previous.Token != request.Confirmation)
                    {
                        return WizardError("expired");
                    }
                    _wizardTickets.Remove(owner);
                    if (previous.ConfigRevision != session.ConfigRevision)
                    {
                        return WizardError("changed");
                    }
                    var save = session with { Until = expires < previous.Until ? expires : previous.Until };
                    return ReviewApplication(previous.Selection, save, grant, previous.PlanId, token);
                }

                _wizardTickets.Remove(owner);
                var result = ReviewApplication(request, session, grant, null, token);
                CheckWizardSession(session, token);
                if (WizardBytes(result) > 44 * 1024)
                {
                    _wizardTickets.Remove(owner);
                    return WizardError("too_large");
                }
                return result;
            }, TimeSpan.FromMinutes(1), closing).ConfigureAwait(false);
        }
        catch (ApplicationPlanException ex)
        {
            return WizardError(ex.Reason switch
            {
                "expired" or "not_allowed" or "bad_request" => ex.Reason,
                _ when request.Action == "save" || ex.Reason == "plan_changed" => "changed",
                "storage" or "database" => ex.Reason,
                _ => "unavailable",
            });
        }
        catch (AgentRequestException)
        {
            return WizardError("busy");
        }
        catch (OperationCanceledException) when (!closing.IsCancellationRequested)
        {
            return WizardError("expired");
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException
            or ArgumentException or CryptographicException or JsonException or ProfileException)
        {
            return WizardError("failed");
        }
    }

    private WorkspaceGrant? CheckWizardSession(WizardSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (session.Until <= DateTimeOffset.UtcNow)
        {
            throw new ApplicationPlanException("expired");
        }
        if (_config.ConfigRevision != session.ConfigRevision)
        {
            throw new ApplicationPlanException("plan_changed");
        }
        return session.Revision is null ? null : WorkspaceApplicationPermission(session.Revision)
            ?? throw new ApplicationPlanException("not_allowed");
    }

    internal static bool WizardTemplate(TaskDefinition task, WorkspaceGrant? grant) =>
        task.Application is null && task.Revision >= 0 && WizardId(task.Id) && WizardText(task.Name)
        && task.DbServers.Count is > 0 and <= DatabaseAssessment.MaxSources
        && !ConfigStore.IsSnapshotTask(task) && !ConfigStore.IsWorkspaceDatabaseTask(task)
        && task.Destinations.Count <= 16 && ApplicationTargets.FromLocal(task.Destinations) is { } targets
        && targets.Copy().TrueForAll(d => WizardPath(d.Path))
        && (grant is null || grant.Application!.Templates.Exists(t => t.Id == task.Id && t.Revision == task.Revision));

    private static bool InApplicationRoots(WorkspaceGrant? grant, string path) =>
        grant is null || grant.Application!.Roots.Exists(r => path == r.Path || path.StartsWith(r.Path + "/", StringComparison.Ordinal));

    private static bool AllowedSource(WorkspaceGrant? grant, string path, bool file) =>
        WizardPath(path) && (grant is null || InApplicationRoots(grant, path)
            && WorkspaceFiles.ApplicationVolumeId(grant, file ? Path.GetDirectoryName(path)! : path) is not null);

    // A fresh grant invalidates execution and outstanding confirmations. Only the
    // same registration with unchanged source, storage and template identities
    // may compare an old task to re-approve it. This digest NEVER authorizes a run.
    private string? ReviewScope(WorkspaceGrant? grant) => grant is null ? null
        : DescribeWorkspace(grant with { Nonce = "", Helper = false, Database = false })?.Revision;

    private bool EligibleApproval(ApprovedApplication approval, WorkspaceGrant? grant, string? revision) =>
        approval.Input is { Request: { Root: { } path, Kind: { } kind } request } input
        && (grant is null ? input.WorkspaceRevision is null : revision is not null && input.WorkspaceRevision is not null
            && (input.WorkspaceRevision == revision || input.ReviewScope is { } scope && scope == ReviewScope(grant)))
        && !ProfileCatalog.IsStrict(kind)
        && WizardPath(path) && InApplicationRoots(grant, path) && WizardId(request.TaskId)
        && (input.WizardSources is null || input.WizardSources.All(p => WizardPath(p) && InApplicationRoots(grant, p)));

    private ApplicationWizardResult DiscoverApplications(string[] selected, WorkspaceGrant? grant, bool schedules, CancellationToken token)
    {
        if (grant is not null)
        {
            selected = [.. grant.Application!.Roots.Select(r => r.Path)];
        }
        var roots = ApplicationDiscovery.Roots(selected);
        if (!roots.All(WizardPath))
        {
            return WizardError("not_allowed");
        }
        var discovery = new ApplicationDiscovery(token);
        var findings = discovery.Find(selected);
        bool incomplete = discovery.Warnings.Length != 0;
        var sites = new List<ApplicationWizardSite>();
        foreach (var hit in findings)
        {
            token.ThrowIfCancellationRequested();
            var app = hit.Definition;
            if (sites.Count == 64 || !AllowedSource(grant, app.Root, false)
                || ProfileCatalog.Resolve(app.Kind) is not { IsStrict: false } profile)
            {
                incomplete = true;
                continue;
            }
            sites.Add(new()
            {
                Root = app.Root, Kind = app.Kind, ProfileRevision = profile.Revision, External = profile.Pin.Publisher is not null,
                Ready = !hit.Incomplete && app.Issues.All(i => i is "wp_uploads_default" or "mail_template")
                    && app.Paths.All(p => InApplicationRoots(grant, p.Path)),
            });
        }

        var all = _config.GetTasks();
        var presets = grant is null ? ApplicationPresets.All()
            : grant.Application!.Templates.Select(t => ApplicationPresets.Read(t.Id)).OfType<ApplicationPreset>();
        var choices = presets.Where(p => p.Current(_config)).Select(p => (Task: p.Template(), Preset: true))
            .Concat(all.Select(t => (Task: t, Preset: false)));
        var templates = choices.Where(t => WizardTemplate(t.Task, grant)).Take(65).Select(t => new ApplicationWizardTemplate
        {
            Id = t.Task.Id, Name = t.Task.Name, Revision = t.Task.Revision,
            CanSchedulePreset = schedules && t.Preset ? true : null,
        }).ToList();
        if (templates.Count > 64)
        {
            templates.RemoveAt(64);
            incomplete = true;
        }

        string? revision = grant is null ? null : DescribeWorkspace(grant)?.Revision;
        var tasks = new List<ApplicationWizardTask>();
        foreach (var task in all.Where(t => t.Application is not null))
        {
            token.ThrowIfCancellationRequested();
            if (ApplicationVault.Read(task) is not { } plan || !EligibleApproval(plan, grant, revision)
                || !WizardText(task.Name) || !WizardId(task.Id) || task.Revision == int.MaxValue
                || !templates.Exists(t => t.Id == plan.Input.Request.TaskId))
            {
                continue;
            }
            if (tasks.Count == 64)
            {
                incomplete = true;
                break;
            }
            var req = plan.Input.Request;
            tasks.Add(new()
            {
                Id = task.Id, Name = task.Name, Revision = task.Revision, Root = req.Root!, Kind = req.Kind!, TemplateId = req.TaskId,
                PresetSchedule = schedules && req.Preset && ApplicationPolicy.AllowsRemoteProfile(req.Kind)
                    ? PresetSchedule(plan.Input.Schedule) : null,
            });
        }

        // Fit the signed operation's budget without ever truncating a path or a digest.
        while (true)
        {
            var result = new ApplicationWizardResult
            {
                Ok = true,
                Discovery = new() { Partial = incomplete, Roots = roots, Sites = [.. sites], Tasks = [.. tasks], Templates = [.. templates] },
            };
            if (WizardBytes(result) <= 44 * 1024)
            {
                return result;
            }
            incomplete = true;
            if (tasks.Count > 0)
            {
                tasks.RemoveAt(tasks.Count - 1);
            }
            else if (sites.Count > 0)
            {
                sites.RemoveAt(sites.Count - 1);
            }
            else if (templates.Count > 0)
            {
                templates.RemoveAt(templates.Count - 1);
            }
            else
            {
                return WizardError("too_large");
            }
        }
    }
}
