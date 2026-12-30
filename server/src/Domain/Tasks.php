<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;

/**
 * Tasks as the agents report them in configuration snapshots (A.6, A.9).
 */
final class Tasks
{
    /** A cached result can outlive its history page. The task table must have alias t. */
    public const RUN_AVAILABLE_SQL = 'EXISTS (SELECT 1 FROM runs h WHERE h.id = t.last_run_id
        AND h.agent_id = t.agent_id AND h.task_id = t.id AND h.finished_at IS NOT NULL)';

    public function __construct(private readonly Db $db)
    {
    }

    public function forAgent(string $agentId, bool $withDeleted = false): array
    {
        return $this->db->all(
            'SELECT * FROM tasks WHERE agent_id = ?' . ($withDeleted ? '' : ' AND deleted = 0') . ' ORDER BY deleted, name',
            [$agentId]
        );
    }

    public function find(string $agentId, string $taskId): ?array
    {
        return $this->db->one('SELECT t.*, ' . self::RUN_AVAILABLE_SQL . ' AS last_run_available
            FROM tasks t WHERE t.agent_id = ? AND t.id = ?', [$agentId, $taskId]);
    }

    /**
     * A delayed report may predate a result already pruned from runs. Compare the newest retained
     * report with the cached one in exactly the same order, including ties within one second.
     */
    public static function latestRun(Db $db, string $agentId, string $taskId, string $kind): ?array
    {
        // Older installations can have a pruned error followed by an abort with no remaining
        // error timestamp. Use the abort as an upper bound until a newer result supersedes it.
        [$condition, $cached, $id, $known] = match ($kind) {
            'run' => ['', 't.last_run_id, t.last_run_status, t.last_run_at, t.last_run_finished_at,
                t.last_run_received_at, t.last_bytes_written, NULL', 't.last_run_id', 't.last_run_id'],
            'result' => [" AND r.status <> 'aborted'", 't.last_result_run_id, t.last_result,
                COALESCE(t.last_result_at, t.last_run_at), t.last_result_finished_at, t.last_result_received_at, NULL, NULL',
                't.last_result_run_id', 't.last_result_run_id'],
            'success' => [" AND r.status IN ('success', 'warning')", 't.last_success_run_id, t.last_success_status,
                t.last_success_at, t.last_success_finished_at, t.last_success_received_at, NULL, t.anomaly',
                't.last_success_run_id', 't.last_success_at'],
        };
        return $db->one(
            "SELECT r.* FROM (
                (SELECT r.id, r.status, r.started_at, r.finished_at, r.received_at, r.bytes_written, r.anomaly IS NOT NULL AS anomalous FROM runs r
                 WHERE r.agent_id = ? AND r.task_id = ? AND r.finished_at IS NOT NULL$condition
                 ORDER BY " . Reports::LATEST_SQL . " LIMIT 1)
                UNION ALL
                SELECT $cached FROM tasks t WHERE t.agent_id = ? AND t.id = ? AND $known IS NOT NULL
                    AND NOT EXISTS (SELECT 1 FROM runs h WHERE h.id = $id AND h.agent_id = t.agent_id
                        AND h.task_id = t.id AND h.finished_at IS NOT NULL)
             ) r ORDER BY " . Reports::SUMMARY_SQL . ' LIMIT 1',
            [$agentId, $taskId, $agentId, $taskId]
        );
    }

    /** @return array{?array, ?array} Latest attempt and latest non-aborted result, shared with incident handling. */
    public static function latestAttemptAndResult(Db $db, string $agentId, string $taskId): array
    {
        $last = self::latestRun($db, $agentId, $taskId, 'run');
        $result = ($last['status'] ?? null) === 'aborted'
            ? self::latestRun($db, $agentId, $taskId, 'result') : $last;
        return [$last, $result];
    }

    /**
     * Recomputes the cached run data of a task: the last run, the last successful run, the latest result that was not
     * aborted (for warning/ok, 6.6) and whether the latest successful run is an anomaly (6.5).
     */
    public function refreshRunCache(string $agentId, string $taskId): void
    {
        [$last, $result] = self::latestAttemptAndResult($this->db, $agentId, $taskId);
        $success = self::latestRun($this->db, $agentId, $taskId, 'success');
        $this->db->exec(
            'UPDATE tasks SET last_run_id = ?, last_run_status = ?, last_run_at = ?, last_run_finished_at = ?,
                              last_run_received_at = ?, last_bytes_written = ?, last_result = ?, last_result_run_id = ?,
                              last_result_at = ?, last_result_finished_at = ?, last_result_received_at = ?,
                              last_success_run_id = ?, last_success_status = ?, last_success_at = ?,
                              last_success_finished_at = ?, last_success_received_at = ?, anomaly = ?
             WHERE agent_id = ? AND id = ?',
            [
                $last['id'] ?? null, $last['status'] ?? null, $last['started_at'] ?? null, $last['finished_at'] ?? null,
                $last['received_at'] ?? null, $last['bytes_written'] ?? null, $result['status'] ?? null, $result['id'] ?? null,
                $result['started_at'] ?? null, $result['finished_at'] ?? null, $result['received_at'] ?? null,
                $success['id'] ?? null, $success['status'] ?? null, $success['started_at'] ?? null,
                $success['finished_at'] ?? null, $success['received_at'] ?? null, (int) ($success['anomalous'] ?? 0),
                $agentId, $taskId,
            ]
        );
    }
}
