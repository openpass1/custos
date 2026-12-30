<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;

/** Structured command results for restoring Linux backup files. */
final class RemoteRestore
{
    public const LIST = 'restore.list';
    public const START = 'restore.start';
    public const STATUS = 'restore.status';
    public const STOP = 'restore.stop';
    public const EXPORT = 'restore.export';
    public const COMMANDS = [self::LIST, self::START, self::STATUS, self::STOP, self::EXPORT];

    private const STATES = ['running', 'success', 'warning', 'error', 'aborted', 'interrupted'];
    private const ERRORS = ['bad_request', 'not_allowed', 'task_missing', 'set_missing', 'busy', 'output_unavailable',
                            'job_missing', 'scan_failed', 'internal_error', 'export_failed', 'export_space', 'export_denied'];

    public function __construct(private readonly Db $db)
    {
    }

    public function latest(string $agentId, string $taskId, string $kind): ?array
    {
        return $this->db->one('SELECT * FROM commands WHERE agent_id = ? AND task_id = ? AND kind = ?
            AND restore_obsolete = 0 ORDER BY queue_sequence DESC LIMIT 1',
            [$agentId, $taskId, $kind]);
    }

    public function currentJob(string $agentId, string $taskId): array
    {
        $start = $this->latest($agentId, $taskId, self::START);
        $job = self::data($start)['job'] ?? null;
        $lastRequest = null;
        if ($job !== null) {
            $args = [$agentId, $taskId, $start['id']];
            $where = " WHERE agent_id = ? AND task_id = ? AND restore_obsolete = 0 AND kind IN ('restore.status', 'restore.stop')
                       AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.job_id')) = ?";
            $db = $this->db;
            $lastRequest = $db->one('SELECT * FROM commands' . $where . ' ORDER BY queue_sequence DESC LIMIT 1', $args);
            // A later network reply reporting 'running' cannot replace an already reported terminal state.
            $confirmed = $db->one('SELECT * FROM commands' . $where . " AND status = 'done'
                ORDER BY (JSON_UNQUOTE(JSON_EXTRACT(result_data, '$.job.state')) = 'running'), queue_sequence DESC LIMIT 1", $args);
            $job = self::data($confirmed)['job'] ?? $job;
        }
        $missing = $lastRequest !== null && $lastRequest['kind'] === self::STATUS
            && (self::data($lastRequest)['error'] ?? null) === 'job_missing';
        $waiting = $start !== null && in_array($start['status'], ['queued', 'delivered'], true) && $start['expires_at'] > Time::now();
        $active = !$missing && ($waiting || ($job['state'] ?? null) === 'running');
        return ['start' => $start, 'job' => $job, 'lastRequest' => $lastRequest, 'active' => $active, 'missing' => $missing];
    }

    public static function data(?array $command): array
    {
        return json_decode($command['result_data'] ?? 'null', true) ?? [];
    }

    /** Read only the fields this feature displays. Errors and job details never carry arbitrary paths or logs. */
    public static function result(string $kind, ?string $jobId, string $status, Input $in): array
    {
        $restore = $in->object('restore', $status !== 'done');
        if ($status !== 'done') {
            return ['error' => $restore?->enum('error', self::ERRORS, true) ?? 'internal_error'];
        }

        if ($kind === self::LIST) {
            if (!$restore->has('sets')) {
                throw new InvalidInput('restore.sets is required');
            }
            $items = $restore->objects('sets');
            if (count($items) > 100) {
                throw new InvalidInput('restore.sets may contain at most 100 items');
            }
            $sets = [];
            foreach ($items as $item) {
                $name = $item->string('name', 120);
                if (str_contains($name, '/') || str_contains($name, '\\') || preg_match('/[\x00-\x1f\x7f]/', $name)) {
                    throw new InvalidInput('restore.sets.name must be a display name');
                }
                $set = [
                    'set_run_id' => $item->uuid('set_run_id'),
                    'destination_id' => $item->uuid('destination_id'),
                    'name' => $name,
                    'started_at' => $item->time('started_at'),
                    'backup_type' => $item->enum('backup_type', Reports::BACKUP_TYPES),
                    'storage' => $item->enum('storage', ['folder', 'zip', '7z']),
                    'parts' => $item->int('parts', min: 1),
                    'bytes' => $item->int('bytes'),
                ];
                if ($item->has('incomplete') && $item->bool('incomplete')) {
                    $set['incomplete'] = true;
                }
                if ($item->has('destination_number')) {
                    $number = $item->int('destination_number', min: 1);
                    if ($number > 4) {
                        throw new InvalidInput('restore.sets.destination_number must be between 1 and 4');
                    }
                    $set['destination_number'] = $number;
                }
                $sets[$set['set_run_id'] . ':' . $set['destination_id']] = $set;
            }
            return ['sets' => $sets, 'truncated' => $restore->bool('truncated'), 'partial' => $restore->bool('partial')];
        }

        if ($kind === self::EXPORT) {
            $export = $restore->object('export');
            $sha256 = $export->string('sha256', 64);
            if ($export->uuid('job_id') !== $jobId || !preg_match('/\A[a-f0-9]{64}\z/', $sha256)) {
                throw new InvalidInput('invalid restore export receipt');
            }
            return ['export' => ['job_id' => $jobId, 'bytes' => $export->int('bytes', min: 1), 'sha256' => $sha256]];
        }

        $job = $restore->object('job');
        $id = $job->uuid('job_id');
        if ($id !== $jobId) {
            throw new InvalidInput('restore.job.job_id does not match the command');
        }
        $result = ['job_id' => $id, 'state' => $job->enum('state', self::STATES)];
        if ($job->has('incomplete') && $job->bool('incomplete')) {
            $result['incomplete'] = true;
            if ($result['state'] === 'success') {
                $result['state'] = 'warning';
            }
        }
        foreach (['files_done', 'files_total', 'bytes_done', 'bytes_total', 'files_restored', 'files_skipped', 'files_failed', 'warnings'] as $key) {
            $value = $job->int($key, true);
            if ($value !== null) {
                $result[$key] = $value;
            }
        }
        if ($job->has('export_task_revision')) {
            $result['export_task_revision'] = $job->int('export_task_revision', min: 1);
        }
        return ['job' => $result];
    }
}
