using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Text;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static async Task<int> ApplicationAsync(string[] args)
    {
        if (args is ["-h" or "--help" or "help"] or ["plan" or "check", "-h" or "--help"])
        {
            return Done(LinuxStrings.AppTaskHelp);
        }
        if (ParseApplication(args, out bool json) is not { } options)
        {
            return Fail(LinuxStrings.AppTaskHelp);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        var task = await session.FindTaskAsync(options.TaskId).ConfigureAwait(false);
        var replace = options.ReplaceId is { } id ? await session.FindTaskAsync(id).ConfigureAwait(false) : null;
        bool check = options.Action == "check";
        var request = options with
        {
            TaskId = task.Id, Revision = task.Revision, ReplaceId = replace?.Id, ReplaceRevision = replace?.Revision,
        };
        if (!request.IsValid() || check != (task.Application is not null) || replace is { Application: null })
        {
            return Fail(LinuxStrings.AppTaskHelp);
        }

        if (!json)
        {
            Console.WriteLine(check ? LinuxStrings.AppTaskChecking : LinuxStrings.AppTaskConnecting);
        }
        var response = await WithProgramPasswordAsync(session, () => session.RequestAsync(ApplicationRequest.Method,
            request, ApplicationJson.Default.ApplicationRequest, ApplicationJson.Default.ApplicationResponse,
            TimeSpan.FromMinutes(check ? 30 : 2))).ConfigureAwait(false);

        if (!MatchesApplication(request, task, response))
        {
            return Fail(LinuxStrings.AppPlanUnavailable);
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
            else if (++i < args.Length && ValidArgument(args[i]))
            {
                string value = args[i];
                switch (flag)
                {
                    case "--from" when request.TaskId.Length == 0:
                        request = request with { TaskId = value };
                        break;
                    case "--name" when request.Name is null:
                        request = request with { Name = value };
                        break;
                    case "--wordpress" or "--dovecot" when request.Kind is null:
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
        return request.TaskId.Length > 0 && request.ValidOptions() ? request : null;

        static bool ValidArgument(string value) =>
            !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal) && !value.Any(char.IsControl);
    }

    internal static bool MatchesApplication(ApplicationRequest request, TaskDefinition task, ApplicationResponse response) =>
        (request.Action, request.Accept, response.State) switch
        {
            ("check", null, "checked") => response.Task is null && response.Status is { } status
                && ApplicationChecks.Matches(task, status) && status.Destinations.Count == task.Destinations.Count,
            ("plan", null, "preview") => response.Status is null && ApplicationRequest.ValidDigest(response.PlanId)
                && response.Task is { Application: null, Sources.Count: > 0, Destinations.Count: > 0,
                    DbServers: [{ AllDatabases: false, Include.Count: 1 }] } preview && preview.Name == request.Name,
            ("plan", { } plan, "saved") => response.Status is null && response.Task is
                { Application: { Version: 1 } app, Sources.Count: 0, DbServers.Count: 0 } saved
                && app.Kind == request.Kind && app.PlanId == plan && response.PlanId == plan && saved.Name == request.Name
                && Guid.TryParseExact(saved.Id, "D", out var id) && id != Guid.Empty
                && saved.Id != request.TaskId && (request.ReplaceId is null || saved.Id == request.ReplaceId),
            _ => false,
        };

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
        if (response.State == "saved")
        {
            output.AppendLine(LinuxStrings.Format(LinuxStrings.AppTaskSaved, name, plan.Id));
            output.AppendLine("custos run " + plan.Id);
            output.Append("custos application check ").Append(plan.Id);
            return output.ToString();
        }

        string product = request.Kind == "wordpress" ? "WordPress" : "Dovecot";
        output.AppendLine(LinuxStrings.Format(LinuxStrings.AppTaskPreview, product, name));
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

        var db = plan.DbServers.Single();
        output.AppendLine(CultureInfo.InvariantCulture,
            $"{LinuxStrings.AppDb} · {DbEngines.Title(db.Engine)} · {Terminal(DbEngines.Address(db))} · {Terminal(db.Include.Single())}");
        output.AppendLine(DbEngines.IsMySqlFamily(db.Engine) ? LinuxStrings.AppServerAccounts : LinuxStrings.AppClusterGlobals);
        output.AppendLine(LinuxStrings.AppTaskDestinations);
        foreach (var destination in plan.Destinations)
        {
            output.Append("  ").AppendLine(Terminal(destination.Path));
        }
        foreach (string notice in response.Notices ?? [])
        {
            output.AppendLine(CultureInfo.InvariantCulture, $"{LinuxStrings.AppNotice} · {AppWords(notice)}");
        }
        output.AppendLine(request.Remote ? LinuxStrings.AppTaskRemote : LinuxStrings.AppTaskLocal);
        output.AppendLine(LinuxStrings.AppTaskRisk);
        output.AppendLine().AppendLine(LinuxStrings.AppTaskAccept);
        output.Append("--accept ").Append(response.PlanId);
        return output.ToString();
    }

    private static string DescribeApplicationCheck(TaskDefinition task, ApplicationStatus status)
    {
        var output = new StringBuilder();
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
                "database" => LinuxStrings.AppDatabaseError,
                "storage" => LinuxStrings.AppStorageError,
                "approval" => LinuxStrings.AppApprovalError,
                "checking" => LinuxStrings.AppTaskChecking,
                _ => LinuxStrings.AppPlanUnavailable,
            });
        }
        output.AppendLine(status.Remote ? LinuxStrings.AppTaskRemote : LinuxStrings.AppTaskLocal);
        foreach (var item in status.Destinations)
        {
            string path = task.Destinations.First(d => Guid.TryParse(d.Id, out var id) && id == item.DestinationId).Path;
            output.Append(Terminal(path)).Append(" · ").Append(item.State switch
            {
                "verified" => LinuxStrings.AppTaskVerified,
                "missing" => LinuxStrings.AppTaskMissing,
                "incomplete" => LinuxStrings.AppTaskIncomplete,
                "mismatch" => LinuxStrings.AppTaskMismatch,
                _ => item.RunId is null ? LinuxStrings.AppTaskNoRun : LinuxStrings.AppTaskUnverified,
            });
            if (item.RunId is { } run)
            {
                output.Append(" · ").Append(run);
            }
            if (item.CheckedAt is { } checkedAt)
            {
                output.Append(" · ").Append(Time(checkedAt));
            }
            output.AppendLine();
            if (item.VerifiedRunId is { } verified && item.VerifiedAt is { } verifiedAt
                && (item.State != "verified" || verified != item.RunId))
            {
                output.AppendLine(CultureInfo.InvariantCulture, $"  {LinuxStrings.AppTaskLastVerified} · {verified} · {Time(verifiedAt)}");
            }
        }
        output.Append(LinuxStrings.AppTaskNoRestore);
        return output.ToString();
    }
}
