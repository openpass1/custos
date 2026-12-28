using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Text;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static async Task<int> ApplicationAsync(string[] args)
    {
        if (args is ["-h" or "--help" or "help"] or ["plan" or "check" or "inspect", "-h" or "--help"])
        {
            return Done(string.Join(Environment.NewLine + Environment.NewLine,
                LinuxStrings.AppTaskHelp, LinuxStrings.AppPresetHelp, LinuxStrings.AppReceiptHelp));
        }
        if (args is ["receipt", "-h" or "--help" or "help"])
        {
            return Done(LinuxStrings.AppReceiptHelp);
        }
        if (args is ["preset", .. var presetArgs])
        {
            return await ApplicationPresetAsync(presetArgs).ConfigureAwait(false);
        }
        if (args is ["inspect", "--carbonio", "--check-layout"])
        {
            return CheckCarbonioLayout();
        }
        if (args is ["inspect", "--carbonio"])
        {
            return InspectCarbonio();
        }
        if (ParseApplication(args, out bool json) is not { } options)
        {
            return Fail(args is ["receipt", ..] ? LinuxStrings.AppReceiptHelp : LinuxStrings.AppTaskHelp);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        bool receipt = options.Action == "receipt";
        if (receipt && !session.Hello.IsAdmin)
        {
            return Fail(LinuxStrings.CliForbidden);
        }
        var task = options.Preset ? new TaskDefinition { Id = options.TaskId, Revision = 1 }
            : options.Destination is null ? await session.FindTaskAsync(options.TaskId).ConfigureAwait(false)
            : new TaskDefinition { Id = "", Revision = 0 };
        var replace = options.ReplaceId is { } id ? await session.FindTaskAsync(id).ConfigureAwait(false) : null;
        bool check = options.Action == "check";
        var request = options with
        {
            TaskId = task.Id, Revision = task.Revision, ReplaceId = replace?.Id, ReplaceRevision = replace?.Revision,
        };
        if (receipt && !ApplicationPolicy.IsLogical(task.Application))
        {
            return Fail(LinuxStrings.AppReceiptMissing);
        }
        if (!request.IsValid() || (check || receipt) != (task.Application is not null) || replace is { Application: null })
        {
            return Fail(LinuxStrings.AppTaskHelp);
        }

        if (!json && !receipt)
        {
            Console.WriteLine((check, ProfileCatalog.IsStrict(request.Kind ?? task.Application?.Kind)) switch
            {
                (true, true) => LinuxStrings.AppStrictChecking,
                (false, true) => LinuxStrings.AppStrictPlanning,
                (true, _) => LinuxStrings.AppTaskChecking,
                _ => LinuxStrings.AppTaskConnecting,
            });
        }
        var response = await WithProgramPasswordAsync(session, () => session.RequestAsync(ApplicationRequest.Method,
            request, ApplicationJson.Default.ApplicationRequest, ApplicationJson.Default.ApplicationResponse,
            check && ProfileCatalog.IsStrict(task.Application?.Kind) ? TimeSpan.FromMinutes(1445)
                : TimeSpan.FromMinutes(check ? 30 : ProfileCatalog.IsStrict(request.Kind) ? 6 : 2))).ConfigureAwait(false);

        if (!MatchesApplication(request, task, response))
        {
            return Fail(LinuxStrings.AppPlanUnavailable);
        }
        if (receipt)
        {
            return Done(response.ManifestSha256!);
        }
        Console.WriteLine(json ? ApplicationOutput.Serialize(response)
            : DescribeApplication(request, task, response));
        return response.Status is { } status ? ApplicationExit(status) : 0;
    }

    // Task references may still be names here. Pin both IDs and revisions before sending anything to the agent.
    internal static ApplicationRequest? ParseApplication(string[] args, out bool json)
    {
        json = false;
        if (args is ["check", _] or ["check", _, "--json"])
        {
            json = args.Length == 3;
            return ValidArgument(args[1]) ? new("check", args[1], 0) : null;
        }
        if (args is ["receipt", _, "--set", _, "--destination", _]
            or ["receipt", _, "--destination", _, "--set", _])
        {
            var receipt = new ApplicationRequest("receipt", args[1], 0)
            {
                SetRunId = args[2] == "--set" ? args[3] : args[5],
                DestinationId = args[2] == "--set" ? args[5] : args[3],
            };
            return ValidArgument(args[1]) && receipt.ValidOptions() ? receipt : null;
        }
        if (args is not ["plan", ..])
        {
            return null;
        }

        var request = new ApplicationRequest("plan", "", 0);
        for (int i = 1; i < args.Length; i++)
        {
            string flag = args[i];
            if (flag == "--json" && !json)
            {
                json = true;
            }
            else if (flag == "--monitor" && !request.Remote)
            {
                request = request with { Remote = true };
            }
            else if (flag == "--carbonio" && request.Kind is null)
            {
                request = request with { Kind = "carbonio" };
            }
            else if (++i < args.Length && ValidArgument(args[i]))
            {
                string value = args[i];
                switch (flag)
                {
                    case "--preset" when request.TaskId.Length == 0 && ApplicationPreset.ValidId(value):
                        request = request with { TaskId = value, Preset = true };
                        break;
                    case "--from" when request.TaskId.Length == 0:
                        request = request with { TaskId = value };
                        break;
                    case "--to" when request.Destination is null:
                        request = request with { Destination = value };
                        break;
                    case "--name" when request.Name is null:
                        request = request with { Name = value };
                        break;
                    case "--profile" when request.Kind is null:
                        request = request with { Kind = value };
                        break;
                    case "--root" when request.Root is null:
                        request = request with { Root = value };
                        break;
                    case "--wordpress" or "--dovecot" when request.Kind is null && request.Root is null:
                        request = request with { Kind = flag[2..], Root = value };
                        break;
                    case "--replace" when request.ReplaceId is null:
                        request = request with { ReplaceId = value };
                        break;
                    case "--accept" when request.Accept is null:
                        request = request with { Accept = value.ToUpperInvariant() };
                        break;
                    default:
                        return null;
                }
            }
            else
            {
                return null;
            }
        }
        return (request.TaskId.Length > 0 || request.Destination is not null) && request.ValidOptions() ? request : null;

        static bool ValidArgument(string value) =>
            !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal) && !value.Any(char.IsControl);
    }

    internal static bool MatchesApplication(ApplicationRequest request, TaskDefinition task, ApplicationResponse response) =>
        (request.Action, request.Accept, response.State) switch
        {
            ("receipt", null, "receipt") => ApplicationPolicy.IsLogical(task.Application)
                && response is { Task: null, PlanId: null, Status: null, Profile: null, Notices: null }
                && ApplicationRequest.ValidDigest(response.ManifestSha256),
            _ when response.ManifestSha256 is not null => false,
            ("check", null, "checked") => response.Task is null && ApplicationChecks.Matches(task, response.Status),
            ("plan", null, "preview") => response.Status is null && ApplicationRequest.ValidDigest(response.PlanId)
                && response.Task is { Application: null, Sources.Count: > 0, Destinations.Count: > 0 } preview && preview.Name == request.Name
                && (ProfileCatalog.Find(request.Kind) is not null ? ProfileCatalog.Matches(request.Kind, response.Profile)
                    : ProfileCatalog.IsExternalPin(request.Kind, response.Profile) && !request.Remote && request.Destination is null)
                && (ProfileCatalog.IsStrict(request.Kind) ? IsStrictTask(preview)
                    : preview.DbServers is [{ AllDatabases: false, Include.Count: 1 }]),
            ("plan", { } plan, "saved") => response.Status is null && response.Task is
                { Application: { } app, Sources.Count: 0, DbServers.Count: 0 } saved
                && app.Kind == request.Kind && app.PlanId == plan && response.PlanId == plan && saved.Name == request.Name
                && (ProfileCatalog.Find(app.Kind) is not null
                    || ProfileCatalog.IsExternalPin(app.Kind, response.Profile) && !request.Remote && request.Destination is null)
                && (ProfileCatalog.IsStrict(app.Kind) ? ApplicationPolicy.IsStrict(app) && IsStrictTask(saved) : ApplicationPolicy.IsLogical(app))
                && Guid.TryParseExact(saved.Id, "D", out var id) && id != Guid.Empty
                && saved.Id != request.TaskId && (request.ReplaceId is null || saved.Id == request.ReplaceId),
            _ => false,
        };

    private static bool IsStrictTask(TaskDefinition task) => task is
        { Enabled: true, Schedule: { Type: ScheduleTypes.Manual, CatchUp: false }, DbServers.Count: 0, Destinations.Count: > 0 };

    internal static int ApplicationExit(ApplicationStatus status) =>
        status.Readiness == "ready" && status.Reason is null && status.Destinations.Count != 0
            && (status.Destinations.All(d => d.State == "verified" && d.RunId is not null && d.RunId == d.VerifiedRunId && d.VerifiedAt is not null)
                || status.Destinations.All(d => d.State == "unknown" && d.RunId is null && d.VerifiedRunId is null)) ? 0 : 2;

    // Keep the IPC contract intact. The CLI report omits account references and arbitrary fields
    // carried through from the original schedule, even when a caller redirects JSON into a file.
    internal static class ApplicationOutput
    {
        private static readonly JsonSerializerOptions Options = new(ApplicationJson.Default.Options)
        {
            TypeInfoResolver = ApplicationJson.Default.WithAddedModifier(type =>
            {
                for (int i = type.Properties.Count - 1; i >= 0; i--)
                {
                    var property = type.Properties[i];
                    if (property.IsExtensionData || property.Name is "credential_id" or "password_credential_id" or "updated_by")
                    {
                        type.Properties.RemoveAt(i);
                    }
                }
            }),
        };

        internal static string Serialize(ApplicationResponse response) => JsonSerializer.Serialize(response,
            Options.GetTypeInfo<ApplicationResponse>());
    }

    internal static string DescribeApplication(ApplicationRequest request, TaskDefinition task, ApplicationResponse response)
    {
        if (response.Status is { } status)
        {
            return DescribeApplicationCheck(task, status);
        }

        var output = new StringBuilder();
        var plan = response.Task!;
        string name = Terminal(plan.Name);
        bool strict = ProfileCatalog.IsStrict(request.Kind);
        bool offline = ProfileCatalog.Find(request.Kind)?.Discovery == ProfileStep.NextcloudConfig;
        if (response.State == "saved")
        {
            output.AppendLine(LinuxStrings.Format(LinuxStrings.AppTaskSaved, name, plan.Id));
            if (strict || offline)
            {
                output.AppendLine(LinuxStrings.AppStrictManual);
            }
            if (offline)
            {
                output.AppendLine(LinuxStrings.AppNcResume);
            }
            string command = strict || offline ? "sudo custos " : "custos ";
            output.Append(command).Append("run ").AppendLine(plan.Id);
            output.Append(command).Append("application check ").Append(plan.Id);
            return output.ToString();
        }

        string idLabel = request.Kind ?? throw new ArgumentOutOfRangeException(nameof(request));
        output.AppendLine(LinuxStrings.Format(LinuxStrings.AppTaskPreview, Terminal(ProfileCatalog.Find(idLabel)?.Name ?? idLabel), name));
        if (response.Profile is { } pin)
        {
            output.AppendLine(LinuxStrings.Format(LinuxStrings.ProfileApproval, idLabel, pin.Revision, pin.Sha256));
            if (pin.Publisher is { } publisher)
            {
                output.AppendLine(CultureInfo.InvariantCulture, $"{LinuxStrings.ProfilePublisher} · {Terminal(publisher)}");
            }
        }
        if (request.ReplaceId is { } id)
        {
            output.AppendLine(LinuxStrings.Format(LinuxStrings.AppTaskReplace, id, request.ReplaceRevision));
        }
        string enabled = plan.Enabled ? LinuxStrings.AppTaskEnabled : LinuxStrings.AppTaskDisabled;
        output.AppendLine(LinuxStrings.Format(LinuxStrings.AppTaskSchedule, Terminal(TaskDescriber.ScheduleWithCatchUp(plan.Schedule)) + " · " + enabled));
        output.AppendLine(LinuxStrings.AppTaskSources);
        foreach (var source in plan.Sources)
        {
            output.Append("  ").AppendLine(Terminal(source.Path));
        }

        if (!strict)
        {
            var db = plan.DbServers.Single();
            output.AppendLine(CultureInfo.InvariantCulture,
                $"{LinuxStrings.AppDb} · {DbEngines.Title(db.Engine)} · {Terminal(DbEngines.Address(db))} · {Terminal(db.Include.Single())}");
            output.AppendLine(DbEngines.IsMySqlFamily(db.Engine) ? LinuxStrings.AppServerAccounts : LinuxStrings.AppClusterGlobals);
        }
        output.AppendLine(LinuxStrings.AppTaskDestinations);
        foreach (var destination in plan.Destinations)
        {
            output.Append("  ").AppendLine(Terminal(destination.Path));
        }
        foreach (string notice in response.Notices ?? [])
        {
            output.AppendLine(CultureInfo.InvariantCulture, $"{LinuxStrings.AppNotice} · {(strict ? Terminal(notice) : AppWords(notice))}");
        }
        if (strict)
        {
            output.AppendLine(LinuxStrings.AppStrictManual);
            output.AppendLine(LinuxStrings.AppStrictRisk);
        }
        else
        {
            output.AppendLine(offline ? LinuxStrings.AppStrictManual : request.Remote ? LinuxStrings.AppTaskRemote : LinuxStrings.AppTaskLocal);
            output.AppendLine(LinuxStrings.AppTaskRisk);
        }
        output.AppendLine().AppendLine(LinuxStrings.AppTaskAccept);
        output.Append("--accept ").Append(response.PlanId);
        return output.ToString();
    }

    private static string DescribeApplicationCheck(TaskDefinition task, ApplicationStatus status)
    {
        var output = new StringBuilder();
        bool strict = ProfileCatalog.IsStrict(task.Application?.Kind);
        if (status.LastAttempt is { } attempt)
        {
            string result = Words.Status(attempt.Status == ApplicationAttempt.Running ? null : attempt.Status);
            output.AppendLine(CultureInfo.InvariantCulture,
                $"{LinuxStrings.AppTaskLastAttempt} · {Time(attempt.StartedAt)} · {result} · {attempt.RunId}");
            if (attempt.Status == RunStatuses.Aborted)
            {
                output.AppendLine(LinuxStrings.AppTaskInterrupted);
            }
        }
        output.Append(Terminal(task.Name)).Append(" · ").Append(status.Readiness switch
        {
            "ready" => LinuxStrings.AppTaskReady,
            "blocked" => LinuxStrings.AppTaskBlocked,
            _ => LinuxStrings.AppTaskUnknown,
        });
        if (status.CheckedAt is { } at)
        {
            output.Append(" · ").Append(Time(at));
        }
        output.AppendLine();
        if (status.Reason is { } reason)
        {
            output.AppendLine(reason switch
            {
                "plan_changed" => LinuxStrings.AppPlanChanged,
                "database" when strict => LinuxStrings.AppStrictDatabaseError,
                "storage" when strict => LinuxStrings.AppStrictStorageError,
                "checking" when strict => LinuxStrings.AppStrictChecking,
                "unavailable" when strict => LinuxStrings.AppStrictInventoryError,
                "database" => LinuxStrings.AppDatabaseError,
                "storage" => LinuxStrings.AppStorageError,
                "approval" => LinuxStrings.AppApprovalError,
                "checking" => LinuxStrings.AppTaskChecking,
                _ => LinuxStrings.AppPlanUnavailable,
            });
        }
        output.AppendLine(ApplicationPolicy.RequiresManualApproval(task.Application) ? LinuxStrings.AppStrictManual
            : status.Remote ? LinuxStrings.AppTaskRemote : LinuxStrings.AppTaskLocal);
        if (ProfileCatalog.Find(task.Application?.Kind)?.Discovery == ProfileStep.NextcloudConfig)
        {
            output.AppendLine(LinuxStrings.AppNcResume);
        }
        foreach (var item in status.Destinations)
        {
            string path = task.Destinations.First(d => Guid.TryParse(d.Id, out var id) && id == item.DestinationId).Path;
            output.Append(Terminal(path)).Append(" · ").Append(item.State switch
            {
                "verified" => LinuxStrings.AppTaskVerified,
                "missing" => LinuxStrings.AppTaskMissing,
                "incomplete" => LinuxStrings.AppTaskIncomplete,
                "mismatch" => LinuxStrings.AppTaskMismatch,
                _ when status.LastAttempt is not null && item.VerifiedRunId is null => LinuxStrings.AppTaskNoVerifiedSet,
                _ => item.RunId is null ? LinuxStrings.AppTaskNoRun : LinuxStrings.AppTaskUnverified,
            });
            if (item.RunId is { } run)
            {
                output.Append(" · ").Append(run);
            }
            if (item.CheckedAt is { } checkedAt)
            {
                output.Append(" · ").Append(LinuxStrings.Format(LinuxStrings.AppTaskCheckTime, Time(checkedAt)));
            }
            output.AppendLine();
            if (item.VerifiedRunId is { } verified && item.VerifiedAt is { } verifiedAt
                && (item.State != "verified" || verified != item.RunId))
            {
                output.AppendLine(CultureInfo.InvariantCulture, $"  {LinuxStrings.AppTaskLastVerified} · {verified} · {LinuxStrings.Format(LinuxStrings.AppTaskCheckTime, Time(verifiedAt))}");
            }
            if (status.LastAttempt is { } latest && item.VerifiedRunId is { } known && known != latest.RunId)
            {
                output.AppendLine("  " + LinuxStrings.AppTaskDifferentRun);
            }
        }
        output.Append(LinuxStrings.AppTaskNoRestore);
        return output.ToString();
    }
}
