using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Model;

namespace Custos.Core.Monitor;

/// <summary>Latest local preflight, independent of the last backup and its verification.</summary>
public sealed record ApplicationStatus(Guid TaskId, int TaskRevision, string PlanId, bool Remote, string Readiness,
    string? Reason, DateTimeOffset? CheckedAt, List<ApplicationDestination> Destinations)
{
    // Supplied on read, independently of the preflight and the last receipt at each destination.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApplicationAttempt? LastAttempt { get; init; }
}

/// <summary>Last recorded set result and last verified backup at one destination. Either can predate LastAttempt.</summary>
public sealed record ApplicationDestination(Guid DestinationId, string State, DateTimeOffset? CheckedAt, Guid? RunId,
    DateTimeOffset? VerifiedAt, Guid? VerifiedRunId);

/// <summary>Wire limits and the only input accepted by application.analyze.</summary>
public static class ApplicationChecks
{
    public const int MaxTasks = 128;
    public const int MaxDestinations = 32;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public static bool TryRead(JsonElement payload, out Guid taskId, out int revision, out string planId)
    {
        taskId = default;
        revision = 0;
        planId = string.Empty;
        if (payload.ValueKind != JsonValueKind.Object || payload.EnumerateObject().Count() != 3
            || !payload.TryGetProperty("task_id", out var id) || id.ValueKind != JsonValueKind.String
            || !id.TryGetGuid(out taskId) || taskId == Guid.Empty
            || !payload.TryGetProperty("task_revision", out var rev) || rev.ValueKind != JsonValueKind.Number
            || !rev.TryGetInt32(out revision) || revision <= 0
            || !payload.TryGetProperty("plan_id", out var plan) || plan.ValueKind != JsonValueKind.String
            || plan.GetString() is not { } value || !ApplicationPolicy.IsPlanId(value))
        {
            return false;
        }

        planId = value;
        return true;
    }

    /// <summary>Bind the request to exactly the task revision and plan advertised in this heartbeat.</summary>
    internal static bool Offered(HeartbeatBody beat, MonitorCommand command) =>
        beat.ApplicationVersion == 1 && beat.ApplicationChecks is { } checks
        && TryRead(command.Payload, out var id, out int revision, out string plan)
        && checks.Any(s => Allows(s, command.Kind, id, revision, plan));

    public static bool Allows(ApplicationStatus? status, string kind, Guid taskId, int revision, string planId) =>
        status is { Remote: true, Reason: not ("checking" or "approval") }
        && status.TaskId == taskId && status.TaskRevision == revision && status.PlanId == planId
        && (kind == CommandKinds.ApplicationAnalyze || (kind == CommandKinds.TaskRun && status.Readiness == "ready"));

    internal static bool IsStrict(ApplicationReference? reference) => ApplicationPolicy.IsStrict(reference);

    /// <summary>Only publish closed status codes and IDs belonging to the current local revision.</summary>
    public static bool Matches(TaskDefinition task, ApplicationStatus? status)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Application is { } app && status is not null
            && (status.Remote ? ApplicationPolicy.CanRemote(app) : ApplicationPolicy.IsLogical(app) || IsStrict(app))
            && status.PlanId == app.PlanId && status.TaskRevision == task.Revision && task.Revision > 0
            && Guid.TryParseExact(task.Id, "D", out var id) && id != Guid.Empty && status.TaskId == id
            && status.Readiness is "ready" or "blocked" or "unknown"
            && (status.LastAttempt is null || status.LastAttempt.IsValid())
            && status.Reason is null or "plan_changed" or "database" or "storage" or "unavailable" or "checking" or "approval"
            && status.Destinations is { Count: > 0 and <= MaxDestinations } && status.Destinations.Count == task.Destinations.Count
            && status.Destinations.All(d => d is { State: "verified" or "missing" or "incomplete" or "mismatch" or "unknown" }
                && d.DestinationId != Guid.Empty && task.Destinations.Any(t => Guid.TryParseExact(t.Id, "D", out var dest) && dest == d.DestinationId))
            && status.Destinations.Select(d => d.DestinationId).Distinct().Count() == status.Destinations.Count;
    }
}
