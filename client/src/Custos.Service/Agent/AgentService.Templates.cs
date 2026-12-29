#if !CUSTOS_MAC && !CUSTOS_LEGACY
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    // One instance per authenticated pipe. No lookup by a global token, no credentials or private keys in the plan.
    internal sealed class TemplateSession
    {
        private sealed record Plan(TrustedTemplate Template, TaskDefinition Task, TemplateChangeChoice? Change, long Revision, string User,
            string Selection, string Confirmation, long ReviewedAt);

        private readonly Lock _gate = new();
        private long _generation;
        private CancellationTokenSource? _checking;
        private Plan? _review;

        public void Invalidate()
        {
            lock (_gate)
            {
                _review = null;
                ++_generation;
                // Signal cancellation synchronously. A native I/O callback may take time to finish.
                _ = _checking?.CancelAsync();
            }
        }

        // PipeServer has already authenticated the caller. Recheck the unlock before returning local details
        // and before committing, since password.lock and another session's settings may change during a scan.
        public PipeMessage Handle(AgentService service, string version, string user, long id, PipeMessage message,
            Func<bool> unlocked, CancellationToken closing)
        {
            Plan? previous;
            long generation;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(closing, service._stopping);
            lock (_gate)
            {
                if (_checking is not null)
                {
                    throw Changed();
                }
                _checking = lifetime;
                previous = _review;
                _review = null; // Every attempt consumes the previous plan, even bad input.
                generation = ++_generation;
            }
            try
            {
                lifetime.CancelAfter(TimeSpan.FromMinutes(5));
                var token = lifetime.Token;
                token.ThrowIfCancellationRequested();
                var json = IpcJsonContext.Default;
                if (message.Method == PipeProtocol.Methods.TemplateStatus)
                {
                    // This lookup consumes any older review on the connection. It never
                    // opens a bound resource, even for an installed or incompatible task.
                    var request = message.GetData(json.TemplateStatusRequest);
                    var template = TemplateReader.Inspect(request.Package, version).Trust(request.ExpectedPublisher);
                    var status = service._config.GetTemplateStatus(template, version, request.ConfigRevision);
                    lock (_gate)
                    {
                        CheckSession(service, request.ConfigRevision, generation, unlocked, token);
                        return PipeMessage.Success(id, status, json.TemplateStatusResult);
                    }
                }
                if (message.Method == PipeProtocol.Methods.TemplatePreview)
                {
                    var request = message.GetData(json.TemplatePreviewRequest);
                    var template = TemplateReader.Inspect(request.Package, version).Trust(request.ExpectedPublisher);
                    // Updates and rollbacks always use the installed task's bindings.
                    // An invalid change must never fall back to a new installation.
                    var task = request.Change is { } choice
                        ? service.PrepareTemplateChange(template, version, choice, request.ConfigRevision)
                        : service._config.PreviewTemplateTask(template, TemplateRecipient.Bind(template, request.Bindings),
                            request.ConfigRevision);
                    lock (_gate)
                    {
                        CheckSession(service, request.ConfigRevision, generation, unlocked, token);
                    }
                    TemplatePaths.ValidateLocal(task, token);
                    var (result, selection) = service.CheckBoundTask(task, request.ConfigRevision, token);
                    if (request.Change is not null)
                    {
                        service.RequireTemplateIdle(task.Id);
                    }
                    lock (_gate)
                    {
                        CheckSession(service, request.ConfigRevision, generation, unlocked, token);
                        if (result.Confirmation is not null && selection.Length != 0 && !string.IsNullOrWhiteSpace(result.Text))
                        {
                            string confirmation = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                            _review = new Plan(template, task, request.Change, request.ConfigRevision, user, selection, confirmation,
                                Stopwatch.GetTimestamp());
                            result = result with { Confirmation = confirmation };
                        }
                        else
                        {
                            result = result with { Confirmation = null };
                        }
                        return PipeMessage.Success(id, result, json.TemplatePreviewResult);
                    }
                }

                if (message.Method != PipeProtocol.Methods.TemplateApply || previous is null || previous.User != user
                    || previous.Confirmation != message.GetData(json.TemplateApplyRequest).Confirmation || Expired(previous))
                {
                    throw Changed();
                }
                lock (_gate)
                {
                    CheckSession(service, previous.Revision, generation, unlocked, token);
                }
                // The interface can supply only a confirmation. Reuse the service's own immutable inputs and
                // detached task. Rescan the full selection, including names omitted from the bounded report.
                var checkedTask = previous.Change is { } changeChoice
                    ? service.PrepareTemplateChange(previous.Template, version, changeChoice, previous.Revision)
                    : service._config.PreviewTemplateTask(previous.Template, previous.Task, previous.Revision);
                var taskType = ConfigJsonContext.Default.TaskDefinition;
                if (previous.Task.ImportStamp != checkedTask.ImportStamp ||
                    JsonSerializer.Serialize(previous.Task, taskType) != JsonSerializer.Serialize(checkedTask, taskType))
                {
                    throw Changed();
                }
                TemplatePaths.ValidateLocal(checkedTask, token);
                var (recheck, current) = service.CheckBoundTask(checkedTask, previous.Revision, token);
                if (recheck.Confirmation is null || current != previous.Selection)
                {
                    throw Changed();
                }
                var change = Commit(service, version, previous, checkedTask, generation, unlocked, token);
                service.SkipInitialSourceCheck(change.Saved);
                var saved = service.OnTaskSaved(change, user);
                return PipeMessage.Success(id, new TaskSaveResult { Task = saved }, json.TaskSaveResult);
            }
            catch (ConfigException ex)
            {
                throw Refused(ex);
            }
            catch (TemplateException ex)
            {
                if (message.Method == PipeProtocol.Methods.TemplateApply)
                {
                    throw Changed();
                }
                string problem = ex.Code switch
                {
                    "publisher_changed" => Messages.TemplateAnotherPublisher,
                    "revision_conflict" => Messages.TemplateRevisionConflict,
                    "revision_downgrade" => Messages.TemplateRevisionDowngrade,
                    "invalid_package" or "untrusted_publisher" or "invalid_signature" or "incompatible_client"
                        or "unsupported_schema" or "unsupported_capability" => Messages.TemplateNotTrusted,
                    _ => Messages.TemplateBindingsInvalid,
                };
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, problem);
            }
            catch (OperationCanceledException) when (!closing.IsCancellationRequested)
            {
                if (!unlocked())
                {
                    throw new AgentRequestException(PipeProtocol.Errors.PasswordRequired, Messages.PasswordRequired);
                }
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.TemplateCheckUnavailable);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or BackupException or NotSupportedException or OverflowException or System.Security.SecurityException)
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.TemplateCheckUnavailable);
            }
            finally
            {
                lock (_gate)
                {
                    _checking = null;
                }
            }
        }

        private TaskChange Commit(AgentService service, string version, Plan plan, TaskDefinition checkedTask,
            long generation, Func<bool> unlocked, CancellationToken token)
        {
            void VerifyApproval()
            {
                CheckSession(service, plan.Revision, generation, unlocked, token);
                if (Expired(plan))
                {
                    throw Changed();
                }
            }

            if (plan.Change is not { } choice)
            {
                lock (_gate)
                {
                    VerifyApproval();
                    return service._config.SaveTemplateTask(plan.Template, checkedTask, plan.Revision,
                        "local:" + plan.User, DateTimeOffset.UtcNow);
                }
            }

            // Same order as AddQueued and BeginQueued. No path or database probes
            // while holding the run queue. A concurrent run or test wins the race.
            lock (service._queueGate)
            lock (service._lock)
            lock (_gate)
            {
                VerifyApproval();
                service.CheckTemplateIdleLocked(checkedTask.Id);
                var change = service._config.SaveTemplateChange(plan.Template, version, choice, plan.Revision,
                    "local:" + plan.User, DateTimeOffset.UtcNow);
                // Discard the previous revision's cached preview before SkipInitialSourceCheck.
                // Otherwise TryAdd fails and OnTaskSaved silently starts a third probe.
                service._sourceVolumes.Remove(checkedTask.Id);
                return change;
            }
        }

        private void CheckSession(AgentService service, long revision, long generation, Func<bool> unlocked,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!unlocked())
            {
                throw new AgentRequestException(PipeProtocol.Errors.PasswordRequired, Messages.PasswordRequired);
            }
            if (generation != _generation || service._config.ConfigRevision != revision)
            {
                throw Changed();
            }
        }

        private static bool Expired(Plan plan) => Stopwatch.GetElapsedTime(plan.ReviewedAt) >= TimeSpan.FromMinutes(10);
        private static AgentRequestException Changed() => new(PipeProtocol.Errors.Conflict, Messages.TemplateChanged);
    }

    private TaskDefinition PrepareTemplateChange(TrustedTemplate template, string version, TemplateChangeChoice choice,
        long revision)
    {
        if (!choice.AcceptChanges)
        {
            throw new TemplateException("invalid_choice");
        }
        var task = _config.PreviewTemplateChange(template, version, choice, revision);
        RequireTemplateIdle(task.Id);
        return task;
    }

    private void RequireTemplateIdle(string taskId)
    {
        lock (_queueGate)
        lock (_lock)
        {
            CheckTemplateIdleLocked(taskId);
        }
    }

    private void CheckTemplateIdleLocked(string taskId)
    {
        if (_current is { } run && SameId(run.Task.Id, taskId) || _queue.Contains(taskId)
            || _sourceVolumeCurrent is { } scan && SameId(scan.Task.Id, taskId)
            || _sourceVolumes.TryGetValue(taskId, out var work) && work.Manual && work.Info.Queued)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.TemplateChangeBusy);
        }
    }

    private (TemplatePreviewResult Result, string Selection) CheckBoundTask(TaskDefinition task, long revision,
        CancellationToken token) => _config.WithTemplateAccounts(revision, () =>
    {
        var result = CheckTemplateTask(task, token, out string digest);
        return (result, digest);
    }, token);
}
#endif
