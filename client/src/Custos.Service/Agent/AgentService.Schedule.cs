using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Storage;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    // Serializes queue changes with their durable counterparts and the hand-off to _current.
    // The runner leaves each request visible and cancellable while it waits on updates and checks permissions.
    private readonly Lock _queueGate = new();

    internal TimeProvider ScheduleClock { private get; init; } = TimeProvider.System;

    // A null value means the slot was in the future at startup. A refusal stays until its delete commits.
    private readonly Dictionary<QueuedRun, string?> _waitingForClock = [];

    private static string? MissedOnRestart(TaskDefinition task, ScheduledRun pending, DateTimeOffset now)
    {
        var limit = task.Schedule.CatchUp ? SlotPlanner.CatchUpWindow : SlotPlanner.Grace;
        return !pending.Expired && now - pending.ScheduledFor <= limit ? null
            : Messages.Format(task.Schedule.CatchUp ? Messages.MissedTooOld : Messages.MissedNoCatchUp,
                task.Name, pending.ScheduledFor.ToLocalTime().ToString("g", Messages.FormatCulture));
    }

    private void RecoverScheduledRuns(DateTimeOffset now)
    {
        foreach (var pending in Database.PendingScheduledRuns())
        {
            var task = _config.GetTask(pending.TaskId);
            string? refusal;
            bool expired = false;
            if (task is null)
            {
                refusal = Messages.ConfigTaskGone;
            }
            else if (!pending.Matches(task) || !_lastSlots.TryGetValue(task.Id, out var slot)
                || slot < pending.ScheduledFor || pending.Trigger is not (RunTriggers.Schedule or RunTriggers.CatchUp))
            {
                refusal = Messages.HelperPlanExpired;
            }
            else if (MissedOnRestart(task, pending, now) is { } missed)
            {
                refusal = missed;
                expired = true;
            }
            else
            {
                // Enqueue reconstructs only local scheduling metadata, never a user or a remote approval.
                refusal = Enqueue(task, pending.Trigger, pending.ScheduledFor, null, recovered: pending);
                if (refusal is null && pending.ScheduledFor > now && _queue.Find(task.Id) is { } queued)
                {
                    _waitingForClock.Add(queued, null);
                }
                // The worker starts before the first normal schedule check. Coalesce any later slot
                // missed during downtime while the original accepted run is still in the queue.
                if (refusal is null && SlotPlanner.Check(task.Schedule, slot, now, TimeZoneInfo.Local).Slot is { } later)
                {
                    SetLastSlot(task.Id, later);
                    Log(LogLineLevels.Warning, Messages.Format(Messages.SlotSkippedBusy, task.Name,
                        later.ToLocalTime().ToString("g", Messages.FormatCulture)), task.Id);
                }
            }
            if (refusal is not null)
            {
                string message = Messages.Format(Messages.RemovedFromQueue, task?.Name ?? pending.TaskId, refusal);
                if (TryDatabase(db =>
                {
                    if (expired)
                    {
                        db.MarkScheduledRunExpired(pending);
                    }
                    db.CancelScheduledRun(pending);
                    return true;
                }))
                {
                    Log(LogLineLevels.Warning, message, pending.TaskId);
                }
                else if (expired && task is not null && Enqueue(task, pending.Trigger, pending.ScheduledFor, null, recovered: pending) is null
                    && _queue.Find(task.Id) is { } queued)
                {
                    // Retry the failed cancellation without blocking startup or admitting the expired backup.
                    _waitingForClock.Add(queued, message);
                }
            }
        }
    }

    // The scheduler checks even during a long backup. Once a slot is admitted, time spent in the
    // queue no longer counts against its grace period. A replacement must never inherit this check.
    private void CheckRecoveredSlots(DateTimeOffset now)
    {
        lock (_queueGate)
        {
            foreach (var queued in _waitingForClock.Keys.ToArray())
            {
                CheckRecoveredSlot(queued, now);
            }
        }
    }

    private bool CheckRecoveredSlot(QueuedRun queued, DateTimeOffset now)
    {
        lock (_queueGate)
        {
            if (queued.PendingSlot is not { } pending || !_waitingForClock.TryGetValue(queued, out var refusal))
            {
                return true;
            }
            if (_queue.Find(queued.TaskId) != queued)
            {
                _waitingForClock.Remove(queued);
                return false;
            }
            if (refusal is null)
            {
                if (pending.ScheduledFor > now)
                {
                    return false;
                }
                if (_config.GetTask(pending.TaskId) is { } task && pending.Matches(task)
                    && MissedOnRestart(task, pending, now) is { } reason)
                {
                    refusal = Messages.Format(Messages.RemovedFromQueue, task.Name, reason);
                    _waitingForClock[queued] = refusal;
                }
            }
            if (refusal is not null)
            {
                try
                {
                    Database.MarkScheduledRunExpired(pending);
                    RefuseQueued(queued, refusal);
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                {
                    // Retry only this refusal. Even another clock correction cannot readmit the slot.
                    ServiceLog.DatabaseFailed(logger, ex);
                    return false;
                }
            }
            _waitingForClock.Remove(queued);
            return refusal is null;
        }
    }

    private bool AddQueued(QueuedRun entry, bool recovered)
    {
        lock (_queueGate)
        {
            if (entry.PanelRevision is not null && !PanelRunMatches(entry))
            {
                throw new ConfigException(ServerTaskRevision.Conflict) { IsConflict = true };
            }
            lock (_lock)
            {
                if (_current is not null && SameId(_current.Task.Id, entry.TaskId))
                {
                    return false;
                }
            }

            DiscardChangedSlot(entry.TaskId);
            if (entry.PendingSlot is { } proposed && (_config.GetTask(entry.TaskId) is not { } current || !proposed.Matches(current)))
            {
                return false;
            }
            bool accepted = _queue.TryEnqueue(entry, previous =>
            {
                if (entry.PendingSlot is { } pending)
                {
                    return recovered || Database.QueueScheduledRun(pending);
                }
                if (previous?.PendingSlot is { } replaced)
                {
                    Database.CancelScheduledRun(replaced);
                }
                return true;
            });
#if !CUSTOS_LEGACY
            if (accepted)
            {
                _runGeneration++;
            }
#endif
            if (accepted && !recovered && entry.PendingSlot is { } scheduled)
            {
                lock (_lock)
                {
                    _lastSlots[entry.TaskId] = scheduled.ScheduledFor;
                }
            }
            return accepted;
        }
    }

    // A changed definition must not occupy the only queue position when its next slot comes due.
    // Always use the current definition, even when notifications arrive out of order.
    private void DiscardChangedSlot(string taskId)
    {
        lock (_queueGate)
        {
            if (_queue.Find(taskId) is { } entry
                && ((entry.PanelRevision is not null && !PanelRunMatches(entry))
                    || (entry.PendingSlot is { } pending && (_config.GetTask(taskId) is not { } current || !pending.Matches(current))))
                && RemoveQueued(taskId, expected: entry, invalidated: true))
            {
                Log(LogLineLevels.Warning, Messages.HelperPlanExpired, taskId);
            }
        }
    }

    private bool RemoveQueued(string taskId, long? beforeImport = null, QueuedRun? expected = null, bool invalidated = false)
    {
        lock (_queueGate)
        {
            if (_queue.Find(taskId) is not { } entry || expected is not null && entry != expected
                || beforeImport is not null && entry.ImportStamp >= beforeImport)
            {
                return false;
            }
            if (entry.PendingSlot is { } pending)
            {
                if (invalidated)
                {
                    // A completed edit, import or deletion already invalidated the persisted task binding.
                    // Failure to tidy up must not undo the configuration notification.
                    TryDatabase(db =>
                    {
                        db.CancelScheduledRun(pending);
                        return true;
                    });
                }
                else
                {
                    // Stop must not report success until cancellation survives a restart.
                    Database.CancelScheduledRun(pending);
                }
            }
            return _queue.Remove(taskId);
        }
    }

    private void SkipSlot(TaskDefinition task, DateTimeOffset due)
    {
        lock (_queueGate)
        {
            // A concurrent edit may have reset this task's cursor to a later time.
            if (_config.GetTask(task.Id) is not { Enabled: true } current || current.Revision != task.Revision
                || current.ImportStamp != task.ImportStamp)
            {
                return;
            }
            lock (_lock)
            {
                if (_lastSlots.TryGetValue(task.Id, out var latest) && latest >= due)
                {
                    return;
                }
            }
            SetLastSlot(task.Id, due);
        }
    }

    private void RefuseQueued(QueuedRun entry, string reason)
    {
        if (RemoveQueued(entry.TaskId, expected: entry))
        {
            Log(LogLineLevels.Warning, reason, entry.TaskId);
            PublishSnapshot();
        }
    }

#if CUSTOS_LEGACY
    // The Legacy edition has no helper or workspace permissions to query on the service.
    private static bool CanStartScheduled(TaskDefinition task, QueuedRun queued)
#else
    private bool CanStartScheduled(TaskDefinition task, QueuedRun queued)
#endif
    {
        if (queued.PendingSlot is not { } pending)
        {
            return true;
        }
        if (!pending.Matches(task))
        {
            return false;
        }
#if CUSTOS_LINUX
        if (ConfigStore.IsWorkspaceDatabaseTask(task) && !DatabaseWorkspace.OwnsTask(task, DescribeWorkspace()?.Revision))
        {
            return false;
        }
        if (task.Application is not null && (ApplicationVault.Read(task) is not { } approved
            || approved.Input.WorkspaceRevision is { } revision && WorkspaceApplicationPermission(revision) is null))
        {
            return false;
        }
#else
        if (task.Application is not null || ConfigStore.IsWorkspaceDatabaseTask(task))
        {
            return false;
        }
#endif
#if CUSTOS_LEGACY
        return !ConfigStore.IsSnapshotTask(task);
#else
        return !ConfigStore.IsSnapshotTask(task) || Helper.CanStart(task, queued);
#endif
    }

    private bool PanelRunMatches(QueuedRun queued) => _config.GetTask(queued.TaskId) is { } current
        && current.Revision == queued.PanelRevision && current.ImportStamp == queued.ImportStamp;

    private bool BeginQueued(QueuedRun queued, TaskDefinition task, RunRecord record, ActiveRun active)
    {
        lock (_queueGate)
        {
            if (_stopping.IsCancellationRequested || _queue.Find(task.Id) != queued)
            {
                return false;
            }
            if (queued.PanelRevision is { } revision && (task.Revision != revision || !PanelRunMatches(queued)))
            {
                RefuseQueued(queued, Messages.HelperPlanExpired);
                return false;
            }
            if (queued.PendingSlot is { } pending)
            {
                // The clock may have moved back while waiting for an update or checking permissions.
                if (record.StartedAt < pending.ScheduledFor || pending.ScheduledFor > ScheduleClock.GetUtcNow())
                {
                    return false;
                }
                // SaveRun and removal commit together. This cannot use the best-effort history path.
                if (_config.GetTask(task.Id) is not { } current || !pending.Matches(current)
                    || !Database.StartScheduledRun(pending, record, task))
                {
                    RefuseQueued(queued, Messages.HelperPlanExpired);
                    return false;
                }
            }
            else
            {
                TryDatabase(db =>
                {
                    db.SaveRun(record, applicationTask: task);
                    return true;
                });
            }

            lock (_lock)
            {
                _current = active;
                _queue.Remove(task.Id);
                _sourceVolumeCancel?.Cancel();
            }
            return true;
        }
    }
}
