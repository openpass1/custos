using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private readonly Lock _applicationLock = new();

    private static string ApplicationMessage(string reason) => reason switch
    {
        "approval" => LinuxStrings.AppApprovalError,
        "plan_changed" => LinuxStrings.AppPlanChanged,
        "storage" => LinuxStrings.AppStorageError,
        "database" => LinuxStrings.AppDatabaseError,
        _ => LinuxStrings.AppPlanUnavailable,
    };

    // Serialize catalog changes with the complete preview/accept operation for a task.
    internal Task<ProfileResponse> ProfilesAsync(ProfileRequest request, CancellationToken closing) =>
        ApplicationWorkerAsync(token => InstalledProfiles.Store.Handle(request, token), TimeSpan.FromMinutes(1), closing);

    internal async Task<ApplicationResponse> ApplicationAsync(ApplicationRequest request, string user, CancellationToken closing)
    {
        if (!request.IsValid())
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.AppApprovalError);
        }
        try
        {
            return await ApplicationWorkerAsync(token =>
            {
                string? preset = null;
                var task = request.Destination is { } path ? StrictApplicationPlanner.LocalTemplate(path)
                    : request.Preset ? ApplicationPresets.Resolve(_config, request.TaskId, out preset) ?? throw NotFound()
                    : _config.GetTask(request.TaskId) ?? throw NotFound();
                if (task.Revision != request.Revision || (request.Action != "plan") != (task.Application is not null))
                {
                    throw new ApplicationPlanException("plan_changed");
                }
                if (request.Action == "receipt")
                {
                    return ExportApplicationReceipt(task, Guid.Parse(request.SetRunId!), Guid.Parse(request.DestinationId!));
                }
                return request.Action == "check"
                    ? new ApplicationResponse("checked", Status: CheckApplication(task, remote: false, token))
                    : PlanApplication(request, task, user, token, preset: preset);
            }, request.Action == "check" ? (ProfileCatalog.IsStrict(_config.GetTask(request.TaskId)?.Application?.Kind)
                ? TimeSpan.FromHours(24) : TimeSpan.FromMinutes(25))
                : TimeSpan.FromMinutes(ProfileCatalog.IsStrict(request.Kind) ? 5 : 1), closing).ConfigureAwait(false);
        }
        catch (ApplicationPlanException ex)
        {
            throw new AgentRequestException(ex.Reason == "plan_changed" ? PipeProtocol.Errors.Conflict : PipeProtocol.Errors.Invalid,
                ex.Detail ?? ApplicationMessage(ex.Reason));
        }
        catch (ConfigException ex)
        {
            throw Refused(ex);
        }
        catch (OperationCanceledException) when (!closing.IsCancellationRequested)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Internal, LinuxStrings.AnalyzeTimeout);
        }
    }

    private async Task<T> ApplicationWorkerAsync<T>(Func<CancellationToken, T> action, TimeSpan budget, CancellationToken closing)
    {
        if (Interlocked.CompareExchange(ref _analysisRunning, 1, 0) != 0)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Conflict, LinuxStrings.AnalyzeBusy);
        }

        var limit = CancellationTokenSource.CreateLinkedTokenSource(closing, _stopping);
        limit.CancelAfter(budget);
        var token = limit.Token;
        var worker = Task.Run(() =>
        {
            try
            {
                return action(token);
            }
            finally
            {
                limit.Dispose();
                Volatile.Write(ref _analysisRunning, 0);
            }
        }, CancellationToken.None);
        return await worker.WaitAsync(token).ConfigureAwait(false);
    }

    private ApplicationResponse PlanApplication(ApplicationRequest request, TaskDefinition template, string user, CancellationToken token,
        WizardSession? wizard = null, string? preset = null)
    {
        long revision = _config.ConfigRevision;
        if (request.Preset != (preset is not null)
            || preset is not null && !CurrentPreset(template.Id, preset)
            || preset is null && request.Destination is null && _config.GetTask(template.Id)?.Revision != template.Revision
            || template.DbServers.Count > DatabaseAssessment.MaxSources
            || request.ReplaceId is { } replace && (_config.GetTask(replace) is not { Application: not null } previous
                || previous.Revision != request.ReplaceRevision || ProfileCatalog.IsStrict(previous.Application.Kind) != ProfileCatalog.IsStrict(request.Kind)))
        {
            throw new ApplicationPlanException("plan_changed");
        }
        var profile = ProfileCatalog.Resolve(request.Kind) ?? throw new ApplicationPlanException("unavailable");
        // Freeze the administrator's choice before discovery. Neither discovery nor the
        // resulting mutable task is a source of authority for a destination.
        var targets = ApplicationTargets.FromLocal(template.Destinations) ?? throw new ApplicationPlanException("storage");
        if (wizard is null && request.ReplaceId is { } id && _config.GetTask(id) is { } old
            && ApplicationVault.Read(old) is { } approved
            && (approved.Input.WorkspaceRevision is not null || approved.Input.PresetDigest != preset))
        {
            throw new ApplicationPlanException("approval");
        }
        var prepared = BuildApplication(profile, request, template, token, wizard?.Revision);
        if (preset is not null && !CurrentPreset(template.Id, preset))
        {
            throw new ApplicationPlanException("plan_changed");
        }
        var task = prepared.Task;
        if (!targets.Matches(task.Destinations))
        {
            throw new ApplicationPlanException("plan_changed");
        }
        if (wizard is not null)
        {
            if (task.Sources.Count is < 1 or > 64 || !task.Sources.TrueForAll(s => WizardPath(s.Path))
                || !WizardText(task.DbServers.Single().Include.Single()))
            {
                throw new ApplicationPlanException("unavailable");
            }
            if (!ApplicationPolicy.AllowsRemoteProfile(profile.Id))
            {
                task.Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false };
            }
        }
        task.Name = request.Name!;
        string? credential = task.DbServers.SingleOrDefault()?.CredentialId;
        var input = new ApprovalInput(request with { Accept = null }, prepared.Fingerprint,
            _config.ApplicationAccountStamp(credential), task.Enabled, task.Schedule, targets.Copy())
        {
            Profile = profile.Pin, PresetDigest = preset,
            WizardSources = wizard is null ? null : [.. task.Sources.Select(s => s.Path)],
            WorkspaceRevision = wizard?.Revision,
            ReviewScope = wizard?.Revision is null ? null : ReviewScope(CheckWizardSession(wizard, token)),
        };
        string planId = input.Sign();
        if (revision != _config.ConfigRevision || credential is not null && input.AccountStamp is null
            || request.Accept is not null && request.Accept != planId)
        {
            throw new ApplicationPlanException("plan_changed");
        }
        token.ThrowIfCancellationRequested();
        if (request.Accept is null)
        {
            if (wizard is not null)
            {
                wizard.Review = input;
            }
            return new("preview", planId, task, prepared.Notices, Profile: profile.Pin);
        }

        task.Id = request.ReplaceId ?? TaskDefinition.NewId();
        task.Revision = (request.ReplaceRevision ?? 0) + 1;
        task.Sources.Clear();
        var status = new ApplicationStatus(Guid.Parse(task.Id), task.Revision, planId, request.Remote,
            "ready", null, DateTimeOffset.UtcNow, EmptyDestinations(task));
        var plan = new ApprovedApplication(input, task, status, []);
        var shell = plan.Shell();
        TaskChange change;
        lock (_applicationLock)
        {
            token.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (_queue.Contains(task.Id) || _current is not null && SameId(_current.Task.Id, task.Id))
                {
                    throw new ApplicationPlanException("plan_changed");
                }
            }
            if (request.ReplaceId is { } replacing && _config.GetTask(replacing) is { } prior
                && ApplicationPolicy.IsLogical(prior.Application) && ApplicationVault.Read(prior) is { } previousPlan)
            {
                RetainPreviousReceipts(prior, previousPlan);
            }
            ApplicationVault.Write(shell, plan);
            try
            {
                token.ThrowIfCancellationRequested();
                if (wizard is not null)
                {
                    CheckWizardSession(wizard, token);
                }
                string author = wizard?.Revision is null ? "local:" + user : "panel:application";
                change = _config.SaveApplication(shell, request.ReplaceRevision, revision, author, DateTimeOffset.UtcNow);
            }
            catch
            {
                ApplicationVault.Forget(shell);
                throw;
            }
            if (change.Previous is not null)
            {
                ApplicationVault.Forget(change.Previous);
            }
        }
        return new("saved", planId, OnTaskSaved(change, user), prepared.Notices, Profile: profile.Pin);
    }

    private static List<ApplicationDestination> EmptyDestinations(TaskDefinition task) =>
        [.. task.Destinations.Select(d => new ApplicationDestination(Guid.Parse(d.Id), "unknown", null, null, null, null))];

    private static ApplicationStatus MissingApproval(TaskDefinition task) => new(Guid.Parse(task.Id), task.Revision,
        task.Application!.PlanId, false, "blocked", "approval", null, EmptyDestinations(task));

    // The local history is independent of the encrypted approval. In particular a crash
    // may leave a closed, aborted row and either the old receipts or the new receipts.
    private ApplicationStatus WithApplicationAttempt(ApplicationStatus status, ApplicationAttempt? attempt)
    {
        if (attempt?.Status == ApplicationAttempt.Running)
        {
            // A failed final history write can also leave a row open. Only advertise a live run.
            lock (_lock)
            {
                if (_current is not { } current || !SameId(current.RunId, attempt.RunId.ToString())
                    || !SameId(current.Task.Id, status.TaskId.ToString()) || current.Task.Revision != status.TaskRevision
                    || current.Task.Application?.PlanId != status.PlanId)
                {
                    attempt = null;
                }
            }
        }
        return status with { LastAttempt = attempt };
    }

    private ApplicationStatus LocalApplicationStatus(TaskDefinition task, ApplicationStatus status) =>
        WithApplicationAttempt(status, TryDatabase(db => db.GetLastApplicationAttempts([task]).GetValueOrDefault(task.Id)));

    private ApplicationStatus? ApplicationSummary(TaskDefinition task)
    {
        if (task.Application is null || !Guid.TryParseExact(task.Id, "D", out _)
            || task.Destinations.Any(d => !Guid.TryParseExact(d.Id, "D", out _)))
        {
            return null;
        }
        var plan = ApplicationVault.Read(task);
        if (plan is null)
        {
            return MissingApproval(task);
        }
        // The heartbeat must never perform a filesystem scan. Check the live
        // enrollment here and verify physical identities again on preflight.
        return plan.Input.WorkspaceRevision is { } revision && DescribeWorkspace()?.Revision != revision
            || plan.Input.PresetDigest is { } preset && ApplicationPresets.Read(plan.Input.Request.TaskId)?.Digest != preset
            ? plan.Status with { Readiness = "blocked", Reason = "plan_changed" } : CurrentStatus(plan);
    }

    // Preserve receipts for previously written sets even when a new capture needs approval.
    internal static ApplicationStatus CurrentStatus(ApprovedApplication plan) =>
        ProfileCatalog.Matches(plan.Input.Request.Kind, plan.Input.Profile) ? plan.Status
            : plan.Status with { Readiness = "blocked", Reason = "plan_changed" };

    private Task<ApplicationStatus> AnalyzeApplicationAsync(TaskDefinition task, CancellationToken token) =>
        ApplicationWorkerAsync(t => CheckApplication(task, remote: true, t), TimeSpan.FromMinutes(1), token);

    private void RequireCurrent(TaskDefinition task)
    {
        if (_config.GetTask(task.Id) is not { } current || current.Revision != task.Revision || current.Application != task.Application)
        {
            throw new ApplicationPlanException("plan_changed");
        }
    }

    private PreparedApplication BuildApplication(ApplicationProfile profile, ApplicationRequest request,
        TaskDefinition template, CancellationToken token, string? revision = null)
    {
        void ExactDatabase(PreparedApplication prepared)
        {
            // A case-insensitive server can accept a spelling that the administrator
            // never selected. Compare the literal before even probing the endpoint.
            if (request.Preset && (template.DbServers is not [{ AllDatabases: false, Include: [var allowed] }]
                || prepared.Task.DbServers is not [{ Include: [var selected] }] || allowed != selected))
            {
                throw new ApplicationPlanException("database");
            }
        }
        if (revision is null)
        {
            return profile.IsStrict ? StrictApplicationPlanner.Build(profile, template, token)
                : ApplicationPlanner.Build(profile, request.Root!, template, Platform, _config.GetCredential, token, ExactDatabase);
        }

        WorkspaceGrant Permission()
        {
            var grant = WorkspaceApplicationPermission(revision);
            if (grant is null || profile.IsStrict || request.Root is null || !AllowedSource(grant, request.Root, false)
                || !grant.Application!.Templates.Exists(t => t.Id == request.TaskId && t.Revision == request.Revision))
            {
                throw new ApplicationPlanException("plan_changed");
            }
            return grant;
        }
        void Authorize(PreparedApplication prepared)
        {
            ExactDatabase(prepared);
            var grant = Permission();
            if (prepared.Links.Count != 0 || !prepared.Task.Sources.TrueForAll(s => AllowedSource(grant, s.Path, s.Kind == SourceKinds.File)))
            {
                throw new ApplicationPlanException("outside");
            }
        }

        Permission();
        var result = ApplicationPlanner.Build(profile, request.Root!, template, Platform, _config.GetCredential, token, Authorize);
        return result with
        {
            Guard = cancellation =>
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    Authorize(result);
                }
                catch (ApplicationPlanException)
                {
                    throw new BackupException(Messages.CopyIncomplete);
                }
                result.Guard?.Invoke(cancellation);
            },
        };
    }

    private PreparedApplication RebuildApplication(ApprovedApplication plan, CancellationToken token)
    {
        var input = plan.Input;
        var request = input.Request;
        if (ProfileCatalog.Resolve(request.Kind, input.Profile) is not { } profile || !ProfileCatalog.Matches(request.Kind, input.Profile))
        {
            throw new ApplicationPlanException("plan_changed");
        }
        var credential = plan.Template.DbServers.SingleOrDefault()?.CredentialId;
        if (_config.ApplicationAccountStamp(credential) != input.AccountStamp)
        {
            throw new ApplicationPlanException("database");
        }
        var targets = ApplicationTargets.FromLocal(input.Destinations);
        if (input.Sign() != plan.Status.PlanId || targets is null || !targets.Matches(plan.Template.Destinations)
            || input.PresetDigest is { } preset && !CurrentPreset(request.TaskId, preset))
        {
            throw new ApplicationPlanException("plan_changed");
        }
        PreparedApplication fresh;
        try
        {
            fresh = BuildApplication(profile, request, plan.Template, token, input.WorkspaceRevision);
        }
        catch (ApplicationPlanException ex) when (ex.Reason == "outside")
        {
            throw new ApplicationPlanException("plan_changed");
        }
        if (fresh.Fingerprint != input.Fingerprint || _config.ApplicationAccountStamp(credential) != input.AccountStamp
            || input.WizardSources is { } paths && !paths.SequenceEqual(fresh.Task.Sources.Select(s => s.Path))
            || !targets.Matches(fresh.Task.Destinations) || (fresh.Strict is not null) != profile.IsStrict)
        {
            throw new ApplicationPlanException("plan_changed");
        }
        fresh.Task.Revision = plan.Template.Revision;
        fresh.Task.Application = ApplicationPolicy.Reference(profile.Id, plan.Status.PlanId, profile.IsStrict);
        // Delivery gets fresh objects from the authenticated input, not a path returned by a planner.
        fresh.Task.Destinations = targets.Copy();
        if (input.PresetDigest is not { } digest)
        {
            return fresh with { Targets = targets };
        }
        if (!CurrentPreset(request.TaskId, digest))
        {
            throw new ApplicationPlanException("plan_changed");
        }
        return fresh with
        {
            Targets = targets,
            Guard = cancellation =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (!CurrentPreset(request.TaskId, digest))
                {
                    throw new BackupException(Messages.CopyIncomplete);
                }
                fresh.Guard?.Invoke(cancellation);
            },
        };
    }

    private PreparedApplication PrepareApplicationRun(TaskDefinition task, CancellationToken token)
    {
        RequireCurrent(task);
        var plan = ApplicationVault.Read(task) ?? throw new ApplicationPlanException("approval");
        PreparedApplication prepared;
        try
        {
            if (ApplicationPolicy.IsLogical(task.Application))
            {
                RetainPreviousReceipts(task, plan);
            }
            prepared = RebuildApplication(plan, token);
        }
        catch (ApplicationPlanException ex)
        {
            RecordPreflight(task, ex.Reason, null, token);
            throw;
        }
        RecordPreflight(task, null, null, token);
        return prepared;
    }

    private ApplicationStatus CheckApplication(TaskDefinition task, bool remote, CancellationToken token)
    {
        RequireCurrent(task);
        var plan = ApplicationVault.Read(task);
        if (plan is null && !remote)
        {
            return LocalApplicationStatus(task, MissingApproval(task));
        }
        if (plan is null || remote && (!ApplicationPolicy.CanRemote(task.Application) || !plan.Status.Remote || !_config.GetSettings().AllowRemoteEdit))
        {
            throw new ApplicationPlanException("approval");
        }
        string? reason = null;
        try
        {
            RebuildApplication(plan, token);
        }
        catch (ApplicationPlanException ex)
        {
            reason = ex.Reason;
        }

        // Monitor can ask for a new preflight. Only a local explicit check reads entire backup sets.
        if (!remote)
        {
            foreach (var receipt in plan.Receipts)
            {
                var dest = task.Destinations.Single(d => Guid.Parse(d.Id) == receipt.DestinationId);
                int index = plan.Status.Destinations.FindIndex(d => d.DestinationId == receipt.DestinationId);
                var previous = plan.Status.Destinations[index];
                string directory = Path.Combine(dest.Path, receipt.SetName);
                string state = ProfileCatalog.IsStrict(task.Application!.Kind)
                    ? StrictSet.Check(directory, task.Id, task.Application, receipt.ManifestSha256, token)
                    : ApplicationSetCheck.Check(directory, task.Id, task.Application, receipt.ManifestSha256, token);
                var now = DateTimeOffset.UtcNow;
                plan.Status.Destinations[index] = previous with
                {
                    State = previous.RunId == previous.VerifiedRunId || state != "verified" ? state : "unknown",
                    CheckedAt = now,
                    VerifiedAt = state == "verified" ? now : previous.VerifiedAt,
                };
            }
        }
        token.ThrowIfCancellationRequested();
        if (remote && !_config.GetSettings().AllowRemoteEdit)
        {
            throw new ApplicationPlanException("approval");
        }
        return RecordPreflight(task, reason, remote ? null : plan.Status.Destinations, token);
    }

    private ApplicationStatus RecordPreflight(TaskDefinition task, string? reason, List<ApplicationDestination>? checkedSets,
        CancellationToken token)
    {
        lock (_applicationLock)
        {
            token.ThrowIfCancellationRequested();
            RequireCurrent(task);
            var plan = ApplicationVault.Read(task) ?? throw new ApplicationPlanException("approval");
            var status = plan.Status with
            {
                Readiness = reason is null ? "ready" : "blocked", Reason = reason, CheckedAt = DateTimeOffset.UtcNow,
            };
            // A concurrent backup can finish while re-reading files. Never overwrite its receipts.
            if (checkedSets is not null && status.Destinations.Select(d => d.RunId).SequenceEqual(checkedSets.Select(d => d.RunId)))
            {
                status = status with { Destinations = checkedSets };
            }
            ApplicationVault.Write(task, plan with { Status = status });
            return checkedSets is null ? status : LocalApplicationStatus(task, status);
        }
    }

    private ApplicationResponse ExportApplicationReceipt(TaskDefinition task, Guid runId, Guid destinationId)
    {
        if (ApplicationPolicy.IsLogical(task.Application)
            && TryDatabase(db => db.GetApplicationReceipts(task.Id, runId.ToString())) is { Found: true } row)
        {
            lock (_applicationLock)
            {
                RequireCurrent(task);
                string? digest = null;
                if (row.ProtectedReceipts is { } stored)
                {
                    digest = ApplicationRunReceipts.Read(stored, Guid.Parse(task.Id), runId, destinationId);
                }
                else if (ApplicationVault.Read(task) is { } plan
                    && plan.Status.Destinations.Exists(d => d.DestinationId == destinationId && d.VerifiedRunId == runId))
                {
                    // Pre-upgrade history has no encrypted column. Only the exact last receipt may still exist.
                    digest = plan.Receipts.Find(r => r.DestinationId == destinationId)?.ManifestSha256;
                }
                if (digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit))
                {
                    return new("receipt", ManifestSha256: digest.ToUpperInvariant());
                }
            }
        }
        throw new AgentRequestException(PipeProtocol.Errors.NotFound, LinuxStrings.AppReceiptMissing);
    }

    // A 2.0.0 vault holds one receipt per destination. They can belong to different runs after
    // a partial publication. Preserve only these exact receipts before replacing the vault.
    private void RetainPreviousReceipts(TaskDefinition task, ApprovedApplication plan)
    {
        foreach (var group in plan.Status.Destinations.Where(d => d.VerifiedRunId.HasValue)
            .GroupBy(d => d.VerifiedRunId!.Value))
        {
            string runId = group.Key.ToString();
            if (!TryDatabase(db =>
            {
                if (db.GetApplicationReceipts(task.Id, runId) is not { Found: true, ProtectedReceipts: null })
                {
                    return true;
                }
                var digests = new Dictionary<Guid, string>();
                foreach (var destination in group)
                {
                    var receipt = plan.Receipts.Find(r => r.DestinationId == destination.DestinationId);
                    if (receipt?.ManifestSha256 is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit))
                    {
                        digests.Add(destination.DestinationId, digest);
                    }
                }
                if (digests.Count > 0)
                {
                    string protectedReceipts = new ApplicationRunReceipts(Guid.Parse(task.Id), group.Key, digests).Protect();
                    db.ImportApplicationReceipts(task.Id, runId, protectedReceipts);
                }
                return true;
            }))
            {
                // Do not replace the only remaining independent receipt if its history row cannot be updated.
                throw new ApplicationPlanException("storage", LinuxStrings.AppReceiptImportFailed);
            }
        }
    }

    private string? FinishApplicationRun(TaskDefinition task, BackupResult result, string runId)
    {
        lock (_applicationLock)
        {
            RequireCurrent(task);
            var plan = ApplicationVault.Read(task) ?? throw new ApplicationPlanException("approval");
            var now = DateTimeOffset.UtcNow;
            var id = Guid.Parse(runId);
            var targets = plan.Status.Destinations;
            var manifests = new Dictionary<Guid, string>();
            for (int i = 0; i < targets.Count; i++)
            {
                var previous = targets[i];
                var target = result.Destinations.Find(d => Guid.Parse(d.DestinationId) == previous.DestinationId);
                targets[i] = previous with { State = "unknown", CheckedAt = now, RunId = id };
                if (target is not { Status: RunStatuses.Success })
                {
                    continue;
                }

                // Both delivery paths verify the staged set and pin their manifest independently of the destination.
                if (target.SetName is not { Length: > 0 } name || Path.GetFileName(name) != name || name is "." or ".."
                    || !result.ApplicationManifests.TryGetValue(target.DestinationId, out string? digest))
                {
                    result.Errors++;
                    result.Status = target.Status = RunStatuses.Error;
                    result.ErrorMessage = target.Error = Messages.CopyIncomplete;
                    continue;
                }
                plan.Receipts.RemoveAll(r => r.DestinationId == previous.DestinationId);
                plan.Receipts.Add(new(previous.DestinationId, name, digest));
                targets[i] = targets[i] with { State = "verified", VerifiedAt = now, VerifiedRunId = id };
                manifests.Add(previous.DestinationId, digest);
            }
            ApplicationVault.Write(task, plan);
            return manifests.Count != 0 && ApplicationPolicy.IsLogical(task.Application)
                ? new ApplicationRunReceipts(Guid.Parse(task.Id), id, manifests).Protect() : null;
        }
    }
}
