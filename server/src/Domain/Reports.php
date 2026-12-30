<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;

/**
 * Reports from agents: runs (A.5) with their database dumps, logs on request (A.7) and storage inventory (A.8).
 */
final class Reports
{
    public const BACKUP_TYPES = ['full', 'incremental', 'differential', 'mirror'];
    public const TRIGGERS = ['schedule', 'catch_up', 'manual', 'remote'];
    public const PHASES = ['pre_events', 'vss', 'scan', 'copy', 'verify', 'retention', 'post_events'];
    public const FINAL_STATUSES = ['success', 'warning', 'error', 'aborted'];
    public const MAX_LOG_TAIL = 1024 * 1024;
    /**
     * A.5 records start, finish and receipt to the second. When none of those distinguishes
     * two runs, keep the worse outcome visible. A UUID only breaks ties between equal outcomes.
     * Use the same order for incidents, the task cache and the operator's run history.
     */
    public const LATEST_SQL = 'r.started_at DESC, ' . self::TIE_SQL;
    // Only a summary pruned before migration 029 may lack a finish in this comparison.
    // An equal start does not prove a newly received report supersedes that summary.
    public const SUMMARY_SQL = 'r.started_at DESC, (r.finished_at IS NULL) DESC, ' . self::TIE_SQL;
    private const TIE_SQL = "r.finished_at DESC, r.received_at DESC,
        CASE r.status WHEN 'error' THEN 3 WHEN 'warning' THEN 2 WHEN 'aborted' THEN 1 ELSE 0 END DESC, r.id DESC";

    /**
     * Existing A.5 rows can have an error without the optional ok flag. Match SetCatalog: null and "" mean
     * no error. Use JSON_TABLE for ordinality only, avoiding scalar JSON null conversion before MySQL 8.0.21.
     */
    public const DUMP_FAILED_SQL = <<<'SQL'
        (r.db_dumps IS NOT NULL AND (JSON_CONTAINS(r.db_dumps, '{"ok":false}') OR EXISTS (
            SELECT 1 FROM JSON_TABLE(COALESCE(r.db_dumps, '[]'), '$[*]' COLUMNS (idx FOR ORDINALITY)) dmp
            WHERE JSON_TYPE(JSON_EXTRACT(r.db_dumps, CONCAT('$[', dmp.idx - 1, '].error'))) = 'STRING'
                AND OCTET_LENGTH(JSON_UNQUOTE(JSON_EXTRACT(r.db_dumps, CONCAT('$[', dmp.idx - 1, '].error')))) > 0
        )))
        SQL;

    public function __construct(private readonly Db $db, private readonly Tasks $tasks, private readonly Monitor $monitor)
    {
    }

    /** runs/start. Idempotent by run_id. */
    public function start(string $agentId, Input $in): void
    {
        $runId = $in->uuid('run_id');
        $taskId = $in->uuid('task_id');
        $trigger = $in->enum('trigger', self::TRIGGERS);
        $scheduledFor = $in->time('scheduled_for', true);
        if ($scheduledFor === null && in_array($trigger, ['schedule', 'catch_up'], true)) {
            throw new InvalidInput("scheduled_for is required for trigger $trigger");
        }
        $row = [
            'task_revision' => $in->int('task_revision', true),
            'backup_type' => $in->enum('backup_type', self::BACKUP_TYPES),
            'trigger_type' => $trigger,
            'scheduled_for' => $scheduledFor,
            'started_at' => $in->time('started_at'),
        ];
        $this->db->transaction(function () use ($agentId, $runId, $taskId, $row) {
            $existing = $this->ownRun($agentId, $runId, $taskId);
            if ($existing !== null) {
                return;
            }
            $this->db->exec(
                "INSERT INTO runs (id, agent_id, task_id, task_revision, backup_type, trigger_type, scheduled_for, started_at, status, received_at)
                 VALUES (?, ?, ?, ?, ?, ?, ?, ?, 'running', ?)",
                [$runId, $agentId, $taskId, $row['task_revision'], $row['backup_type'], $row['trigger_type'],
                 $row['scheduled_for'], $row['started_at'], Time::now()]
            );
            $this->monitor->runStarted($agentId, $taskId, $runId, $row['scheduled_for'], time());
        });
    }

    /** runs/progress: one row per agent with the latest progress of its current run. */
    public function progress(string $agentId, Input $in): void
    {
        $runId = $in->uuid('run_id');
        $file = $in->string('current_file', 4096, true);
        $values = [
            $agentId,
            $runId,
            $in->enum('phase', self::PHASES),
            $in->number('percent', true, 0, 100),
            $in->int('files_done', true),
            $in->int('files_total', true),
            $in->int('bytes_done', true),
            $in->int('bytes_total', true),
            $in->int('speed_bps', true),
            $in->int('eta_s', true),
            $file !== null && ApplicationTasks::privateRun($this->db, $agentId, $runId) ? null : $file,
            Time::now(),
        ];
        $this->db->exec(
            'REPLACE INTO run_progress (agent_id, run_id, phase, percent, files_done, files_total, bytes_done, bytes_total,
                                        speed_bps, eta_s, current_file, updated_at)
             VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
            array_map(fn($v) => is_float($v) ? (string) $v : $v, $values)
        );
    }

    /** runs/finish. Idempotent by run_id: a repeated finish of a finished run changes nothing. */
    public function finish(string $agentId, Input $in): void
    {
        $runId = $in->uuid('run_id');
        $taskId = $in->uuid('task_id');
        $finishedAt = $in->time('finished_at');
        $definition = ApplicationTasks::runTask($this->db, $agentId, $runId, $taskId);
        $private = ApplicationTasks::protectedTask($definition);
        $database = Workspace::databaseTask($definition);
        $verify = $in->object('verify', true);
        $retention = $in->object('retention', true);
        if ($private) {
            // Keep verification counts and flags, never the set names, diagnostics or command output.
            $verify = $verify === null ? null : new Input([
                'performed' => $verify->bool('performed', true), 'ok' => $verify->bool('ok', true),
                'scope' => $verify->enum('scope', ['new', 'stored'], true),
                'sets_checked' => $verify->int('sets_checked', true), 'failed_sets' => [],
            ]);
            $retention = $retention === null ? null : new Input(['deleted_sets' => $retention->int('deleted_sets', true)]);
        }
        $fields = [
            'status' => $in->enum('status', self::FINAL_STATUSES),
            'source_files' => $in->int('source_files', true),
            'source_bytes' => $in->int('source_bytes', true),
            'files_processed' => $in->int('files_processed', true),
            'bytes_written' => $in->int('bytes_written', true),
            'errors' => $in->int('errors', true),
            'warnings' => $in->int('warnings', true),
            'error_message' => $private
                ? ($database && WorkspaceDatabase::messageKey($in->raw('error_message')) ? $in->raw('error_message') : null)
                : $in->string('error_message', 65535, true),
            'verify' => self::json($verify),
            'retention' => self::json($retention),
            'db_dumps' => $private && !$database ? null : self::dumps($in, $database),
            'log_tail' => $private ? null : $in->string('log_tail', self::MAX_LOG_TAIL, true),
        ];
        $destinations = [];
        foreach ($in->objects('destinations') as $d) {
            $destinations[$d->uuid('destination_id')] = [
                $private ? $d->enum('status', self::FINAL_STATUSES) : $d->code('status'),
                $private ? ($database ? self::position($d->raw('set_name'), 4) : null) : $d->string('set_name', 255, true),
                $d->int('bytes', true),
                $private ? null : $d->string('error', 65535, true),
            ];
        }
        $log = $private ? null : self::decodeLog($in, 'log_gz_b64', true);

        $this->db->transaction(function () use ($agentId, $runId, $taskId, $finishedAt, $fields, $destinations, $log) {
            $existing = $this->ownRun($agentId, $runId, $taskId);
            if ($existing !== null && $existing['finished']) {
                return;
            }
            if ($existing === null) {
                // The start report never arrived; keep the run anyway, with the finish time as its start.
                $this->db->exec(
                    "INSERT INTO runs (id, agent_id, task_id, started_at, status, received_at) VALUES (?, ?, ?, ?, 'running', ?)",
                    [$runId, $agentId, $taskId, $finishedAt, Time::now()]
                );
                $startedAt = $finishedAt;
            } else {
                $startedAt = $existing['started_at'];
            }
            $duration = max(0, Time::unix($finishedAt) - Time::unix($startedAt));
            $this->db->exec(
                'UPDATE runs SET finished_at = ?, duration_s = ?, status = ?, source_files = ?, source_bytes = ?, files_processed = ?,
                                 bytes_written = ?, errors = ?, warnings = ?, error_message = ?, verify = ?, retention = ?, db_dumps = ?,
                                 log_tail = ?
                 WHERE id = ?',
                [$finishedAt, $existing === null ? null : $duration, ...array_values($fields), $runId]
            );
            foreach ($destinations as $destinationId => $d) {
                $this->db->exec(
                    'REPLACE INTO run_destinations (run_id, destination_id, status, set_name, bytes, error) VALUES (?, ?, ?, ?, ?, ?)',
                    [$runId, $destinationId, ...$d]
                );
            }
            if ($log !== null) {
                $this->storeLog($runId, $log, 'finish');
            }
            $this->db->exec('DELETE FROM run_progress WHERE agent_id = ? AND run_id = ?', [$agentId, $runId]);
            $this->monitor->runFinished($runId, time());
            $this->tasks->refreshRunCache($agentId, $taskId);
            $failedDestinations = array_diff(array_column($destinations, 0), ['success']);
            if ($destinations !== [] && ($fields['db_dumps'] !== null || $failedDestinations !== [])) {
                InventoryFailures::fromRuns($this->db, [$runId]);
            }
        });
    }

    /** runs/{run_id}/log: the full log sent in answer to log.fetch. */
    public function log(string $agentId, string $runId, Input $in): void
    {
        if (!preg_match('/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i', $runId)) {
            throw new InvalidInput('run id in the path must be a UUID');
        }
        $runId = strtolower($runId);
        $log = self::decodeLog($in, 'log_gz_b64', false);
        $owner = $this->db->value('SELECT agent_id FROM runs WHERE id = ?', [$runId]);
        if ($owner !== $agentId) {
            throw new InvalidInput("run $runId is not known for this agent");
        }
        if (ApplicationTasks::privateRun($this->db, $agentId, $runId)) {
            throw new InvalidInput('application logs stay on the agent');
        }
        $this->storeLog($runId, $log, 'fetch');
    }

    /**
     * inventory: free space history and the sets that are in each destination now; from CUSTOS for Linux also whether
     * the volumes of the sources can have snapshots (Snapshots).
     */
    public function inventory(string $agentId, Input $in): void
    {
        $snapshots = Snapshots::read($in);
        $destinations = [];
        foreach ($in->objects('destinations') as $d) {
            $sets = [];
            foreach ($d->objects('sets') as $s) {
                $sets[] = [
                    $s->string('name'),
                    $s->code('type', true),
                    $s->time('time', true),
                    $s->int('bytes', true),
                    $s->time('verified_at', true),
                    $s->bool('verify_ok', true),
                    $s->bool('incomplete', true),
                ];
            }
            $destinations[] = [
                'task_id' => $d->uuid('task_id'),
                'task_revision' => $d->int('task_revision', true),
                'destination_id' => $d->uuid('destination_id'),
                'kind' => $d->code('kind'),
                'path' => $d->string('path', 1024, true),
                'total_bytes' => $d->int('total_bytes', true),
                'free_bytes' => $d->int('free_bytes', true),
                'sets' => $sets,
            ];
        }
        $now = Time::now();
        $this->db->transaction(function () use ($agentId, $destinations, $now) {
            $definitions = [];
            foreach ($destinations as $d) {
                // An asynchronous scan of the old location can arrive after an edit, even in the same second.
                // Keep fresh inventory for other tasks in the same report. Older clients omit task_revision.
                $taskId = $d['task_id'];
                if (!isset($definitions[$taskId])) {
                    $task = $this->db->one('SELECT revision, data, deleted FROM tasks WHERE agent_id = ? AND id = ? FOR UPDATE',
                        [$agentId, $taskId]);
                    $data = json_decode((string) ($task['data'] ?? ''), true);
                    $application = isset($data['application'])
                        || ($task === null && ApplicationTasks::savedByWorkspace($this->db, $agentId, $taskId));
                    if (!empty($task['deleted'])) {
                        $data = $task = null;
                    }
                    $configured = [];
                    foreach ((array) ($data['destinations'] ?? []) as $dest) {
                        if (is_array($dest) && is_string($dest['id'] ?? null)) {
                            $configured[strtolower($dest['id'])] = $dest;
                        }
                    }
                    $definitions[$taskId] = ['application' => $application, 'revision' => (int) ($task['revision'] ?? -1), 'destinations' => $configured];
                }
                $definition = $definitions[$taskId];
                if ($definition['application']) {
                    continue;
                }
                $dest = $definition['destinations'][$d['destination_id']] ?? null;
                if ($d['task_revision'] !== null && ($d['task_revision'] !== $definition['revision'] || $dest === null)) {
                    continue;
                }
                if ($dest !== null && !StorageLocation::matchesReport($dest, $d['kind'], $d['path'])) {
                    continue;
                }
                $location = $dest !== null ? StorageLocation::inventoryKey($dest) : null;
                // A newer manifest claim can replace an A.8 omission, but cannot retract an A.5 failure.
                // Read the current rows under lock, including evidence saved concurrently by cleanup.
                $incomplete = $failed = [];
                if ($location !== null && $d['sets'] !== []) {
                    foreach ($this->db->all(
                        'SELECT name, set_type, set_time, bytes, incomplete, report_failed FROM storage_sets
                         WHERE agent_id = ? AND task_id = ? AND destination_id = ? AND location_key = ? FOR UPDATE',
                        [$agentId, $taskId, $d['destination_id'], $location]
                    ) as $old) {
                        if ((!$old['incomplete'] && !$old['report_failed']) || !isset($old['set_time'], $old['set_type'], $old['bytes'])) {
                            continue;
                        }
                        $key = serialize([$old['name'], $old['set_type'], $old['set_time'], (int) $old['bytes']]);
                        if ($old['incomplete']) {
                            $incomplete[$key] = true;
                        }
                        if ($old['report_failed']) {
                            $failed[$key] = true;
                        }
                    }
                }
                $this->db->exec(
                    'INSERT INTO storage_space (agent_id, task_id, destination_id, kind, path, total_bytes, free_bytes, recorded_at, location_key)
                     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
                    [$agentId, $d['task_id'], $d['destination_id'], $d['kind'], $d['path'], $d['total_bytes'], $d['free_bytes'], $now, $location]
                );
                $this->db->exec(
                    'DELETE FROM storage_sets WHERE agent_id = ? AND task_id = ? AND destination_id = ?',
                    [$agentId, $d['task_id'], $d['destination_id']]
                );
                foreach ($d['sets'] as $set) {
                    $key = serialize([$set[0], $set[1], $set[2], $set[3]]);
                    $set[6] ??= $incomplete[$key] ?? null;
                    $this->db->exec(
                        'INSERT INTO storage_sets (agent_id, task_id, destination_id, name, set_type, set_time, bytes, verified_at, verify_ok, incomplete, updated_at, location_key, report_failed)
                         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
                        [$agentId, $d['task_id'], $d['destination_id'], $set[0], $set[1], $set[2], $set[3], $set[4],
                         $set[5] === null ? null : (int) $set[5], $set[6] === null ? null : (int) $set[6], $now, $location,
                         isset($failed[$key]) ? 1 : null]
                    );
                }
                if ($location !== null && $d['sets'] !== []) {
                    InventoryFailures::fromInventory($this->db, $agentId, $taskId, $d['destination_id']);
                }
            }
        }, retryDeadlock: true);
        if ($snapshots !== null) {
            (new Snapshots($this->db))->store($agentId, $snapshots, Time::unix($now));
        }
    }

    /** A retained summary also acknowledges retries after the full history row has expired. */
    private function ownRun(string $agentId, string $runId, string $taskId): ?array
    {
        // A.5 may arrive before the first task snapshot. Lock the agent first, like A.6, so that
        // concurrent finishes of distinct runs see each other's committed task and incident updates.
        $this->db->value('SELECT id FROM agents WHERE id = ? FOR UPDATE', [$agentId]);
        $run = $this->db->one('SELECT agent_id, task_id, started_at, finished_at IS NOT NULL AS finished FROM runs WHERE id = ? FOR UPDATE', [$runId]);
        if ($run !== null && ($run['agent_id'] !== $agentId || $run['task_id'] !== $taskId)) {
            throw new InvalidInput("run $runId belongs to another agent or task");
        }
        if (($run === null || !$run['finished']) && $this->db->value('SELECT 1 FROM tasks WHERE agent_id = ? AND id = ?
            AND ? IN (last_run_id, last_result_run_id, last_success_run_id)', [$agentId, $taskId, $runId])) {
            return ['finished' => true];
        }
        return $run;
    }

    private function storeLog(string $runId, string $gz, string $source): void
    {
        $this->db->exec(
            'REPLACE INTO run_logs (run_id, log_gz, source, received_at) VALUES (?, ?, ?, ?)',
            [$runId, $gz, $source, Time::now()]
        );
    }

    /** Decodes a *_gz_b64 field (A.1) and checks that it is gzip. */
    private static function decodeLog(Input $in, string $key, bool $nullable): ?string
    {
        $base64 = $in->string($key, PHP_INT_MAX, $nullable);
        if ($base64 === null) {
            return null;
        }
        $gz = base64_decode($base64, true);
        if ($gz === false || !str_starts_with($gz, "\x1f\x8b")) {
            throw new InvalidInput("$key must be gzip data in base64");
        }
        return $gz;
    }

    /**
     * "databases" of runs/finish (A.5, client stage 2b): one entry per dumped database. Optional: missing for tasks
     * without database servers. Protected exports carry counts and ordinal positions only, even if an agent
     * mistakenly sends raw names, errors or credentials. Retain unknown fields only on ordinary tasks.
     */
    private static function dumps(Input $in, bool $database): ?string
    {
        if (!$in->has('databases') || $in->raw('databases') === null) {
            return null;
        }
        $dumps = [];
        foreach ($in->objects('databases') as $d) {
            if ($database) {
                if (count($dumps) >= 64) {
                    throw new InvalidInput('too many database results');
                }
                $dumps[] = [
                    'engine' => $d->enum('engine', ['postgresql', 'mysql', 'mariadb']),
                    'name' => self::position($d->raw('name'), 64) ?? '—',
                    'bytes' => $d->int('bytes', true),
                    'ok' => $d->bool('ok'),
                ];
                continue;
            }
            $dumps[] = [
                'engine' => $d->code('engine', true),
                'name' => $d->string('name', 255),
                'bytes' => $d->int('bytes', true),
                'ok' => $d->bool('ok', true),
                'error' => $d->string('error', 65535, true),
            ] + $d->toArray();
        }
        return json_encode($dumps, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES);
    }

    private static function position(mixed $value, int $max): ?string
    {
        return is_string($value) && preg_match('/\A#[1-9][0-9]?\z/', $value) && (int) substr($value, 1) <= $max ? $value : null;
    }

    private static function json(?Input $value): ?string
    {
        return $value === null ? null : json_encode($value->toArray(), JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES);
    }
}
