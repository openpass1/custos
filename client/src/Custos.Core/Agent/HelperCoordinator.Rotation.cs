#if !CUSTOS_LEGACY
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Agent;

public sealed partial class ConfigStore
{
    internal void WithSnapshotRevision(long expected, Action action)
    {
        lock (_lock)
        {
            CheckConfigRevision(expected);
            action();
        }
    }
}

public sealed partial class HelperCoordinator
{
    private sealed record HeldRotation(string Session, string Ticket, long Revision, long Generation,
        DateTimeOffset Until, BackupEngine.RotationPlan Plan);

    private readonly Dictionary<string, HeldRotation> _rotations = new(StringComparer.Ordinal);

    // This entry point exists only on the admin pipe. The panel and the ordinary run, save
    // and approval endpoints cannot issue a ticket or supply a path for removal.
    public HelperResult Rotate(HelperRequest request, string session, IBackupPlatform platform, IFileStateStore store,
        IRunLog audit, Func<long> idleGeneration, Action<Action> whileIdle, Func<bool> allowed, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(idleGeneration);
        ArgumentNullException.ThrowIfNull(whileIdle);
        ArgumentNullException.ThrowIfNull(allowed);
        try
        {
            void Check()
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(session) || !allowed())
                {
                    throw new ConfigException(Messages.NotAllowed);
                }
            }

            var engine = new BackupEngine(platform, store, audit);
            string id = request.TaskId;
            HeldRotation? held = null;
            lock (_dialogs)
            {
                Check();
                if (request.Action != "rotation-plan")
                {
                    if (!_rotations.TryGetValue(id, out held) || held.Session != session || held.Ticket != request.Confirmation)
                    {
                        throw new ConfigException(Messages.RotationExpired);
                    }
                    // A refusal, expiry or cancellation consumes the ticket as well.
                    _rotations.Remove(id);
                    if (request.Action == "rotation-cancel")
                    {
                        audit.Write(RunLogLevel.Info, Messages.RotationCanceled);
                        return new HelperResult { Ok = true };
                    }
                    if (request.Action != "rotation-remove" || !request.Confirmed || held.Until <= Now
                        || !Guid.TryParseExact(request.RunId, "D", out _) || request.KeepFull != 0)
                    {
                        throw new ConfigException(Messages.RotationExpired);
                    }
                }
                else
                {
                    _rotations.Remove(id);
                }
            }

            long generation = idleGeneration();
            if (generation < 0 || held is not null && held.Generation != generation)
            {
                throw new ConfigException(Messages.HelperBusy);
            }
            long revision = _config.ConfigRevision;
            var task = _config.GetTask(id);
            if (task is not { Retention.Mode: RetentionModes.None, Sources: [{ SnapshotGrantId: { } grantId }] }
                || task.Id != id || request.Task is not null || request.Scope is not null
                || (held is null ? request.BaseRevision != task.Revision || request.KeepFull is < 2 or > BackupEngine.MaxRotationSelections
                    || request.Confirmed || request.RunId != "" || request.Confirmation != "" : held.Revision != revision))
            {
                throw new ConfigException(Messages.RotationExpired);
            }
            SnapshotGrant CurrentGrant() => Permission(task, _registry.Get(grantId));
            var grant = CurrentGrant();

            void Guard(Action apply)
            {
                // Expensive ZIP and tar reads happen outside these locks. Lock in service order
                // and recheck the session, queue, configuration and grant at the commit point.
                lock (_dialogs)
                {
                    whileIdle(() =>
                    {
                        if (idleGeneration() != generation)
                        {
                            throw new ConfigException(Messages.HelperBusy);
                        }
                        _config.WithSnapshotRevision(revision, () =>
                        {
                            Check();
                            if (CurrentGrant().ReviewScope != grant.ReviewScope || held is not null && held.Until <= Now)
                            {
                                throw new ConfigException(Messages.RotationExpired);
                            }
                            apply();
                        });
                    });
                }
            }

            if (held is null)
            {
                var plan = engine.ReviewRotation(task, grant, request.KeepFull, out var view, token);
                var result = new HelperResult { Ok = true, Rotation = view };
                Guard(() =>
                {
                    if (plan is not null && view.CanRemove)
                    {
                        foreach (var old in _rotations.Where(p => p.Value.Until <= Now).Select(p => p.Key).ToList())
                        {
                            _rotations.Remove(old);
                        }
                        if (_rotations.Count >= 64)
                        {
                            throw new ConfigException(Messages.HelperBusy);
                        }
                        result.Confirmation = Guid.NewGuid().ToString("N");
                        _rotations[id] = new HeldRotation(session, result.Confirmation, revision, generation, Now.AddMinutes(5), plan);
                    }
                });
                audit.Write(RunLogLevel.Info, Messages.Format(Messages.RotationReviewed, view.KeepFull,
                    view.Items.Count(i => i.Candidate), view.Reason));
                return result;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            TimeSpan remaining = held.Until - Now;
            if (remaining <= TimeSpan.Zero)
            {
                throw new ConfigException(Messages.RotationExpired);
            }
            deadline.CancelAfter(remaining);
            engine.RemoveRotation(task, grant, held.Plan, request.RunId, Guard, () =>
            {
                if (held.Until <= Now || CurrentGrant().ReviewScope != grant.ReviewScope)
                {
                    throw new ConfigException(Messages.RotationExpired);
                }
                Check();
            }, deadline.Token);
            audit.Write(RunLogLevel.Info, Messages.Format(Messages.RotationRemoved, request.RunId, held.Plan.Keep));
            return new HelperResult { Ok = true };
        }
#pragma warning disable CA1031 // Local file names, server input and credentials must never reach the journal.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            string reason = ex is ConfigException && ex.Message == Messages.HelperBusy ? Messages.HelperBusy : Messages.RotationExpired;
            audit.Write(RunLogLevel.Warning, reason);
            return Error(reason);
        }
    }
}
#endif
