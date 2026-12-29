<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;

/** Only a reference and an allowlisted status cross the boundary. The approved plan stays on Linux. */
final class ApplicationTasks
{
    public const ANALYZE = 'application.analyze';
    public const PROFILE_VERSION = 2;
    private const REMOTE_KINDS = ['wordpress', 'dovecot'];
    private const V1_KINDS = [...self::REMOTE_KINDS, 'carbonio'];
    private const CAPTURES = ['logical', 'lvm'];
    public const REASONS = ['plan_changed', 'database', 'storage', 'unavailable', 'checking', 'approval'];
    public const STATES = ['verified', 'missing', 'incomplete', 'mismatch', 'unknown'];
    private const READINESS = ['ready', 'blocked', 'unknown'];
    private const EMPTY_ID = '00000000-0000-0000-0000-000000000000';
    private const PLAN_ID = '/\A[A-F0-9]{64}\z/';

    public static function version(array $agent): int
    {
        return Agents::isLinux($agent) && (int) ($agent['application_version'] ?? 0) === 1 ? 1 : 0;
    }

    /** Match ProfileReader's ID grammar. The server never loads a profile or interprets its ID as a path. */
    public static function supported(mixed $app): bool
    {
        if (!is_array($app)) {
            return false;
        }
        $kind = $app['kind'] ?? null;
        if (!is_string($kind) || !is_string($app['plan_id'] ?? null) || !preg_match(self::PLAN_ID, $app['plan_id'])) {
            return false;
        }
        return match ($app['version'] ?? null) {
            1 => in_array($kind, self::V1_KINDS, true),
            self::PROFILE_VERSION => strlen($kind) <= 48 && preg_match('/\A[a-z][a-z0-9]*(?:-[a-z0-9]+)*\z/', $kind)
                && !in_array($kind, self::V1_KINDS, true) && in_array($app['capture'] ?? null, self::CAPTURES, true),
            default => false,
        };
    }

    /** Both a board row and a raw task row use this guard, including unrecognised future references. */
    public static function protectedTask(?array $task): bool
    {
        return Workspace::protectedTask($task) || isset($task['def']['application']) || isset(json_decode($task['data'] ?? '{}', true)['application']);
    }

    /** A protected log alone does not identify a backup the desktop client can restore. */
    public static function hasLocalRestoreGuide(array $definition): bool
    {
        return isset($definition['workspace_helper'])
            ? $definition['workspace_helper'] === true && !isset($definition['application']) && !Workspace::databaseReference($definition)
            : self::supported($definition['application'] ?? null) && !Workspace::protectedDefinition($definition);
    }

    /** Viewing a profile does not grant remote control, even with remote=true in a heartbeat. */
    public static function localOnly(?array $task): bool
    {
        $app = $task['def']['application'] ?? json_decode($task['data'] ?? '{}', true)['application'] ?? null;
        return Workspace::protectedTask($task) || $app !== null && (($app['version'] ?? 0) !== 1 || !in_array($app['kind'] ?? null, self::REMOTE_KINDS, true));
    }

    /** A run can arrive after a later task revision or deletion. A missing start can still be matched by task ID. */
    public static function privateRun(Db $db, string $agentId, string $runId, ?string $taskId = null): bool
    {
        return self::protectedTask(self::runTask($db, $agentId, $runId, $taskId));
    }

    /** The executor can start a newly saved task before the first matching configuration snapshot.
     * Revoking the operator's access later must not turn these reports into public logs. */
    public static function savedByWorkspace(Db $db, string $agentId, string $taskId): bool
    {
        return (bool) $db->value("SELECT 1 FROM commands WHERE agent_id = ? AND task_id = ?
            AND kind = 'workspace.application' AND status = 'done' LIMIT 1", [$agentId, $taskId]);
    }

    public static function runTask(Db $db, string $agentId, string $runId, ?string $taskId = null): ?array
    {
        $row = $db->one('SELECT r.task_id, CASE WHEN r.task_revision = t.revision THEN t.data ELSE COALESCE(v.data, t.data) END AS data
            FROM runs r
            LEFT JOIN tasks t ON t.agent_id = r.agent_id AND t.id = r.task_id
            LEFT JOIN task_versions v ON v.agent_id = r.agent_id AND v.task_id = r.task_id AND v.revision = r.task_revision
            WHERE r.agent_id = ? AND r.id = ?', [$agentId, $runId]);
        if ($row === null && $taskId !== null) {
            $row = $db->one('SELECT data FROM tasks WHERE agent_id = ? AND id = ?', [$agentId, $taskId]);
        }
        $taskId = $row['task_id'] ?? $taskId;
        if (!isset($row['data']) && $taskId !== null && self::savedByWorkspace($db, $agentId, $taskId)) {
            return ['def' => ['application' => ['version' => 0]]];
        }
        return $row;
    }

    private static function planId(Input $input): string
    {
        $id = $input->string('plan_id', 64);
        if (!preg_match(self::PLAN_ID, $id)) {
            throw new InvalidInput('application plan_id must be 64 uppercase hexadecimal characters');
        }
        return $id;
    }

    /** Prevent a stray source, script, path, database configuration or diagnostic entering task history. */
    public static function snapshot(Input $task): array
    {
        $application = $task->object('application');
        $version = $application->int('version');
        $profile = $version === self::PROFILE_VERSION;
        $reference = [
            'version' => $version,
            'kind' => $profile ? $application->string('kind', 48) : $application->enum('kind', self::V1_KINDS),
            'plan_id' => self::planId($application),
        ];
        if ($profile) {
            $reference['capture'] = $application->enum('capture', self::CAPTURES);
            if (!self::supported($reference)) {
                throw new InvalidInput('invalid or reserved application profile ID');
            }
        }
        $schedule = $task->object('schedule', true);
        $safe = [
            'id' => $task->uuid('id'), 'name' => $task->string('name'), 'enabled' => $task->bool('enabled'),
            'revision' => $task->int('revision'), 'backup_type' => $task->enum('backup_type', TaskForm::BACKUP_TYPES, true),
            'application' => $reference,
            // Profile destination IDs appear only in the bounded heartbeat report.
            'destinations' => $profile ? [] : array_map(static fn(Input $d) => ['id' => $d->uuid('id')], $task->objects('destinations')),
        ];
        if (($reference['kind'] === 'carbonio' && $version === 1) || ($reference['capture'] ?? null) === 'lvm') {
            // Physical captures cannot run on a timer. Do not invent missed slots from a stale schedule.
            $safe['schedule'] = ['type' => 'manual'];
        } elseif ($schedule !== null) {
            $safe['schedule'] = self::schedule($schedule);
        }
        return $safe;
    }

    /** Only the scheduling fields needed by monitoring may leave a protected task. */
    public static function schedule(Input $schedule): array
    {
        return [
                'type' => $schedule->enum('type', TaskForm::SCHEDULE_TYPES),
                'times' => array_values(array_filter($schedule->list('times'),
                    static fn($t) => is_string($t) && preg_match('/\A\d\d:\d\d\z/', $t))),
                'days_of_week' => array_values(array_filter($schedule->list('days_of_week'), 'is_int')),
                'days_of_month' => array_values(array_filter($schedule->list('days_of_month'), 'is_int')),
                'interval_minutes' => $schedule->int('interval_minutes', true),
                'catch_up' => $schedule->bool('catch_up', true),
        ];
    }

    /** Complete A.4 snapshot. Never store free-form details, even for an authenticated agent. */
    public static function readChecks(Input $in): ?array
    {
        if ($in->raw('application_version') !== 1 || !$in->has('application_checks')) {
            return null;
        }
        if (count($in->list('application_checks')) > 128) {
            throw new InvalidInput('too many application checks');
        }
        $checks = [];
        foreach ($in->objects('application_checks') as $item) {
            $taskId = $item->uuid('task_id');
            if ($taskId === self::EMPTY_ID || isset($checks[$taskId]) || count($item->list('destinations')) > 32) {
                throw new InvalidInput('invalid or duplicate application check or too many destinations');
            }
            $destinations = [];
            foreach ($item->objects('destinations') as $d) {
                $id = $d->uuid('destination_id');
                if ($id === self::EMPTY_ID || isset($destinations[$id])) {
                    throw new InvalidInput('invalid or duplicate application destination');
                }
                $destinations[$id] = [
                    'destination_id' => $id,
                    'state' => $d->enum('state', self::STATES),
                    'checked_at' => $d->time('checked_at', true),
                    'run_id' => $d->uuid('run_id', true),
                    'verified_at' => $d->time('verified_at', true),
                    'verified_run_id' => $d->uuid('verified_run_id', true),
                ];
            }
            $checks[$taskId] = [
                'task_id' => $taskId, 'task_revision' => $item->int('task_revision', false, 1),
                'plan_id' => self::planId($item), 'remote' => $item->bool('remote'),
                'readiness' => $item->enum('readiness', self::READINESS),
                'reason' => $item->enum('reason', self::REASONS, true),
                'checked_at' => $item->time('checked_at', true),
                'destinations' => array_values($destinations),
            ];
            // Older agents only report checks. A local recheck can postdate a newer, interrupted run.
            $attempt = $item->object('last_attempt', true);
            if ($attempt !== null) {
                $runId = $attempt->uuid('run_id');
                if ($runId === self::EMPTY_ID) {
                    throw new InvalidInput('invalid application attempt run_id');
                }
                $checks[$taskId]['last_attempt'] = [
                    'run_id' => $runId,
                    'started_at' => $attempt->time('started_at'),
                    'status' => $attempt->enum('status', ['running', ...Reports::FINAL_STATUSES]),
                ];
            }
        }
        return $checks;
    }

    /** A new task revision, another registration or a downgraded agent cannot reuse an old result. */
    public static function check(array $agent, array $task): ?array
    {
        if (self::version($agent) !== 1 || ($agent['status'] ?? '') !== 'approved'
            || $agent['id'] !== ($task['agent_id'] ?? null) || !empty($task['deleted'])) {
            return null;
        }
        $def = $task['def'] ?? json_decode($task['data'], true);
        if (!isset($def['application'])) {
            return null;
        }
        $app = $def['application'];
        $checks = $agent['application_checks'] ?? [];
        if (is_string($checks)) {
            $checks = json_decode($checks, true);
        }
        $check = $checks[$task['id']] ?? null;
        if (!self::supported($app)
            || ($check['task_id'] ?? null) !== $task['id'] || ($check['task_revision'] ?? null) !== (int) $task['revision']
            || ($check['plan_id'] ?? null) !== $app['plan_id'] || !is_bool($check['remote'] ?? null)
            || !in_array($check['readiness'] ?? null, self::READINESS, true)
            || !in_array($check['reason'] ?? null, [null, ...self::REASONS], true) || !is_array($check['destinations'] ?? null)) {
            return null;
        }
        $ids = array_column($def['destinations'] ?? [], 'id');
        if ($ids !== [] && array_diff(array_column($check['destinations'], 'destination_id'), $ids)) {
            return null;
        }
        if (self::localOnly($task)) {
            $check['remote'] = false;
        }
        return $check;
    }

    /** A historical receipt alone does not establish that the currently inspected set is verified. */
    public static function copyState(array $destination): string
    {
        if ($destination['state'] === 'verified' && (!isset($destination['verified_at'], $destination['verified_run_id'])
            || ($destination['run_id'] ?? null) !== $destination['verified_run_id'])) {
            return 'unknown';
        }
        return $destination['state'];
    }

    /** Count explicit negative observations. Zero requires positive evidence for every known destination. */
    public static function copyIssues(?array $check, array $task): ?int
    {
        $destinations = $check['destinations'] ?? [];
        $states = array_count_values(array_map(self::copyState(...), $destinations));
        $issues = count($destinations) - ($states['verified'] ?? 0) - ($states['unknown'] ?? 0);
        if ($issues > 0) {
            return $issues;
        }
        $expected = array_column($task['def']['destinations'] ?? [], 'id');
        return $destinations !== [] && !isset($states['unknown'])
            && !array_diff($expected, array_column($destinations, 'destination_id')) ? 0 : null;
    }

    public static function canAnalyze(array $agent, ?array $check): bool
    {
        return (int) ($agent['allow_remote_edit'] ?? 0) === 1 && ($check['remote'] ?? false) === true
            && !in_array($check['reason'] ?? null, ['approval', 'checking'], true);
    }

    public static function canRun(array $agent, ?array $check): bool
    {
        return self::canAnalyze($agent, $check) && $check['readiness'] === 'ready';
    }

    public static function bound(string $kind, object $payload): bool
    {
        return $kind === self::ANALYZE || ($kind === 'task.run' && (isset($payload->plan_id) || isset($payload->task_revision)));
    }

    /** Construct the entire wire payload from an approved snapshot, never from arbitrary form data. */
    public static function payload(array $agent, array $task, string $kind): ?array
    {
        $check = self::check($agent, $task);
        $allowed = match ($kind) {
            self::ANALYZE => self::canAnalyze($agent, $check),
            'task.run' => self::canRun($agent, $check),
            default => false,
        };
        return $allowed
            ? ['task_id' => $task['id'], 'task_revision' => (int) $task['revision'], 'plan_id' => $check['plan_id']]
            : null;
    }
}
