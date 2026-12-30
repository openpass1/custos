using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Linux.Profiles;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private int _monitorApplicationRunning;

    // Heartbeats read bounded, previously computed summaries. Scanning the filesystem is an explicit action.
    private List<ApplicationStatus> HeartbeatApplicationChecks(long configRevision)
    {
        var reports = new List<ApplicationStatus>();
        var tasks = _config.GetApplicationTasks();
        // Read attempts and receipts on the same side of any local publication. This does
        // not wait for a backup or verification to finish and does not open backup sets.
        lock (_applicationLock)
        {
            var attempts = TryDatabase(db => db.GetLastApplicationAttempts(tasks));
            foreach (var task in tasks)
            {
                if (ApplicationSummary(task) is { } status && ApplicationChecks.Matches(task, status))
                {
                    reports.Add(WithApplicationAttempt(status, attempts?.GetValueOrDefault(task.Id)));
                }
            }
        }
        return _config.ConfigRevision == configRevision ? reports : [];
    }

    private static ApplicationCommandReference? ApplicationCommand(MonitorCommand command) =>
        command.ExpiresAt is { } until && command.ApplicationBinding is { } binding
        && ApplicationChecks.TryRead(command.Payload, out var id, out int revision, out string plan)
            ? new ApplicationCommandReference(id, revision, plan, binding, until) : null;

    private bool CanStartRemoteApplication(TaskDefinition task, QueuedRun queued) =>
        task.Application is not null && queued.ApplicationCommand is { } reference
        && CanUseApplication(task, CommandKinds.TaskRun, reference);

    private bool CanUseApplication(TaskDefinition task, string kind, ApplicationCommandReference reference) =>
        ApplicationPolicy.CanRemote(task.Application) && ProfileCatalog.Find(task.Application?.Kind) is { IsStrict: false }
        && reference.ExpiresAt > DateTimeOffset.UtcNow && reference.ExpiresAt <= DateTimeOffset.UtcNow + ApplicationChecks.Lifetime
        && CanUseApplicationBinding(reference.Binding)
        && ApplicationSummary(task) is { } status && ApplicationChecks.Matches(task, status)
        && ApplicationChecks.Allows(status, kind, reference.TaskId, reference.TaskRevision, reference.PlanId);

    private bool CanUseApplicationBinding(string? binding) =>
        binding is not null && _link?.ApplicationBinding == binding && _linkStore?.Get().Status == ServerLinkStates.Approved
        && _config.GetSettings().AllowRemoteEdit;

    private async Task<CommandOutcome?> RemoteAnalyzeAsync(MonitorCommand command, CancellationToken cancellationToken)
    {
        var rejected = new CommandOutcome(CommandStatuses.Rejected, null);
        if (Interlocked.CompareExchange(ref _monitorApplicationRunning, 1, 0) != 0)
        {
            return rejected;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ApplicationCommand(command) is not { } reference || TaskOf(command) is not { Application: not null } task
                || !CanUseApplication(task, command.Kind, reference))
            {
                return rejected;
            }

            var remaining = reference.ExpiresAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return rejected;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(remaining);
            var result = await AnalyzeApplicationAsync(task, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (!CanUseApplicationBinding(command.ApplicationBinding) || _config.GetTask(task.Id) is not { } current
                || current.Revision != task.Revision || current.Application != task.Application)
            {
                return rejected;
            }

            // A completed check that discovered a blocked plan still succeeded. A backup is a separate command.
            return ApplicationChecks.Matches(task, result) ? CommandOutcome.Done() : new CommandOutcome(CommandStatuses.Failed, null);
        }
        finally
        {
            Interlocked.Exchange(ref _monitorApplicationRunning, 0);
        }
    }
}
