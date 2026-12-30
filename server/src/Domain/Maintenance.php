<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;

/**
 * Daily cleanup by the retention periods of 7.8: run history, presence, problems, notices and the audit log are kept
 * for history_months months, full run logs for log_days days.
 */
final class Maintenance
{
    private const BATCH = 5000;

    public function __construct(private readonly Db $db, private readonly Settings $settings)
    {
    }

    /** @return array<string, int> deleted rows per table */
    public function cleanup(int $now): array
    {
        $months = max(1, $this->settings->int('history_months'));
        $history = Time::db((new \DateTimeImmutable('@' . $now))->modify("-$months months")->getTimestamp());
        $logs = Time::db($now - max(1, $this->settings->int('log_days')) * 86400);

        $deleted = [];
        // Full logs go first and by the run's start, so that a log is never kept longer than its run.
        $deleted['run_logs'] = $this->byIds(
            'SELECT l.run_id FROM run_logs l JOIN runs r ON r.id = l.run_id WHERE r.started_at < ? LIMIT ' . self::BATCH,
            [$logs],
            'DELETE FROM run_logs WHERE run_id IN (%s)'
        );
        // Runs take their destinations and logs with them (foreign keys).
        $deleted['runs'] = $this->expiredRuns($history);
        $deleted['runs_unfinished'] = $this->batched('DELETE FROM runs WHERE started_at < ? AND finished_at IS NULL', [$history]);
        $deleted['agent_presence'] = $this->batched('DELETE FROM agent_presence WHERE to_at < ?', [$history]);
        $deleted['expected_slots'] = $this->batched('DELETE FROM expected_slots WHERE slot_at < ? AND result <> \'pending\'', [$history]);
        $deleted['problems'] = $this->batched('DELETE FROM problems WHERE closed_at IS NOT NULL AND closed_at < ?', [$history]);
        $deleted['notices'] = $this->batched('DELETE FROM notices WHERE created_at < ?', [$history]);
        $deleted['notifications'] = $this->batched('DELETE FROM notifications WHERE created_at < ?', [$history]);
        $deleted['audit_log'] = $this->batched('DELETE FROM audit_log WHERE created_at < ?', [$history]);
        $deleted['commands'] = $this->batched(
            "DELETE FROM commands WHERE created_at < ? AND status IN ('done', 'failed', 'rejected', 'expired')",
            [$history]
        );
        $deleted['storage_space'] = $this->batched('DELETE FROM storage_space WHERE recorded_at < ?', [$history]);
        $deleted['task_versions'] = $this->batched(
            'DELETE v FROM task_versions v JOIN tasks t ON t.agent_id = v.agent_id AND t.id = v.task_id
             WHERE t.deleted = 1 AND t.deleted_at < ?',
            [$history],
            false
        );
        $deleted['tasks'] = $this->batched('DELETE FROM tasks WHERE deleted = 1 AND deleted_at < ?', [$history]);
        return array_filter($deleted);
    }

    /** Keep the fact of a failed write on an existing inventory row, never the expired report or its contents. */
    private function expiredRuns(string $history): int
    {
        $total = 0;
        do {
            $count = $this->db->transaction(function () use ($history): int {
                $ids = $this->db->column('SELECT id FROM runs WHERE started_at < ? AND finished_at IS NOT NULL
                    ORDER BY started_at LIMIT ' . self::BATCH . ' FOR UPDATE', [$history]);
                if ($ids === []) {
                    return 0;
                }
                $list = implode(',', array_fill(0, count($ids), '?'));
                $this->retainFailures($list, $ids);
                return $this->db->exec("DELETE FROM runs WHERE id IN ($list)", $ids);
            });
            $total += $count;
        } while ($count === self::BATCH);
        return $total;
    }

    /** A.8 has no run ID. Require a stronger match for a persistent warning than for a live report. */
    private function retainFailures(string $list, array $ids): void
    {
        $dump = Reports::DUMP_FAILED_SQL;
        // A.5 start names the plan. The agent may have to make a full set after inspecting the chain.
        $rows = $this->db->all("SELECT s.id, s.location_key, s.destination_id, r.agent_id, r.task_id, r.task_revision
            FROM runs r JOIN run_destinations d ON d.run_id = r.id
            JOIN storage_sets s ON s.agent_id = r.agent_id AND s.task_id = r.task_id AND s.destination_id = d.destination_id
                AND s.set_time = r.started_at AND s.bytes = d.bytes
                AND (s.set_type = r.backup_type OR (s.set_type = 'full' AND r.backup_type IN ('incremental','differential')))
                AND CAST(s.name AS BINARY) = CAST(d.set_name AS BINARY)
            WHERE r.id IN ($list) AND r.task_revision IS NOT NULL AND d.set_name <> ''
              AND s.location_key IS NOT NULL AND s.report_failed IS NULL AND (d.status <> 'success' OR $dump)
            FOR UPDATE", $ids);
        $locations = $failed = [];
        foreach ($rows as $row) {
            $version = [$row['agent_id'], $row['task_id'], $row['task_revision']];
            $key = implode('/', $version);
            // The same destination ID may now refer to a different disk or server.
            if (!isset($locations[$key])) {
                $data = $this->db->value('SELECT COALESCE(
                    (SELECT data FROM tasks WHERE agent_id = ? AND id = ? AND revision = ?),
                    (SELECT data FROM task_versions WHERE agent_id = ? AND task_id = ? AND revision = ?))',
                    [...$version, ...$version]);
                $locations[$key] = [];
                foreach (json_decode((string) $data, true)['destinations'] ?? [] as $dest) {
                    if (is_array($dest) && is_string($dest['id'] ?? null)) {
                        $locations[$key][strtolower($dest['id'])] = StorageLocation::inventoryKey($dest);
                    }
                }
            }
            if (($locations[$key][$row['destination_id']] ?? null) === $row['location_key']) {
                $failed[] = $row['id'];
            }
        }
        foreach (array_chunk($failed, self::BATCH) as $sets) {
            $marks = implode(',', array_fill(0, count($sets), '?'));
            $this->db->exec("UPDATE storage_sets SET report_failed = 1 WHERE id IN ($marks)", $sets);
        }
    }

    private function batched(string $sql, array $params, bool $limit = true): int
    {
        $total = 0;
        do {
            $count = $this->db->exec($sql . ($limit ? ' LIMIT ' . self::BATCH : ''), $params);
            $total += $count;
        } while ($limit && $count === self::BATCH);
        return $total;
    }

    private function byIds(string $select, array $params, string $delete): int
    {
        $total = 0;
        while (($ids = $this->db->column($select, $params)) !== []) {
            $total += $this->db->exec(sprintf($delete, implode(',', array_fill(0, count($ids), '?'))), $ids);
            if (count($ids) < self::BATCH) {
                break;
            }
        }
        return $total;
    }
}
