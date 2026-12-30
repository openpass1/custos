<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;

/** Read-only projections for the wall. No paths, report messages or set names leave these projections. */
final class WallDisplay
{
    /** The same stable reference appears in the authenticated settings page. */
    public static function alias(string $id): string
    {
        return strtoupper(substr(hash('sha256', $id), 0, 10));
    }

    /** Count a machine once per local day. A day without any events has no count. */
    public static function days(array $heatmap): array
    {
        $days = [];
        foreach ($heatmap['days'] as $day) {
            $days[$day] = $heatmap['total'][$day]['counts'] === [] ? null : 0;
            foreach ($heatmap['rows'] as $row) {
                $counts = $row['cells'][$day]['counts'];
                if (isset($counts['error']) || isset($counts['missed']) || isset($counts['missed_offline'])) {
                    $days[$day]++;
                }
            }
        }
        return $days;
    }

    /**
     * A.5 describes the last completed run, A.4 a separate check that may concern a different attempt.
     * Match A.8 to that exact set and location. A missing row never inherits another target's success.
     */
    public static function destinations(Db $db, Board $board): array
    {
        $reports = [];
        $hasErrors = false;
        $failedDump = Reports::DUMP_FAILED_SQL;
        foreach ($db->all(
            "SELECT r.agent_id, r.task_id, r.finished_at, d.destination_id, d.status, d.bytes,
                    d.set_name IS NOT NULL AND d.set_name <> '' AS named_set, $failedDump AS failed_dump,
                    CASE WHEN d.set_name IN ('#1','#2','#3','#4') THEN d.set_name END AS target_number,
                    s.location_key, s.incomplete, s.verify_ok, s.verified_at
             FROM tasks t JOIN agents a ON a.id = t.agent_id AND a.status = 'approved'
             JOIN runs r ON r.id = t.last_run_id AND t.revision = r.task_revision AND r.agent_id = t.agent_id AND r.task_id = t.id
             JOIN run_destinations d ON d.run_id = r.id
             LEFT JOIN storage_sets s ON s.id = (
                 SELECT i.id FROM storage_sets i WHERE i.agent_id = r.agent_id AND i.task_id = r.task_id
                    AND i.destination_id = d.destination_id AND i.name = d.set_name AND i.set_time = r.started_at
                 ORDER BY i.updated_at DESC, i.id DESC LIMIT 1)
             WHERE t.deleted = 0 AND t.enabled = 1"
        ) as $report) {
            $reports[$report['agent_id'] . '/' . $report['task_id']][$report['destination_id']] = $report;
            $hasErrors = $hasErrors || $report['status'] === 'error';
        }

        $failures = [];
        if ($hasErrors) {
            foreach ($db->all(
                "SELECT r.agent_id, r.task_id, d.destination_id, COUNT(*) AS n
                 FROM runs r JOIN tasks t ON t.agent_id = r.agent_id AND t.id = r.task_id AND t.revision = r.task_revision
                 JOIN run_destinations d ON d.run_id = r.id
                 WHERE r.started_at BETWEEN ? AND ? AND d.status = 'error' AND t.enabled = 1 AND t.deleted = 0
                 GROUP BY r.agent_id, r.task_id, d.destination_id",
                [Time::db($board->now - 7 * 86400), Time::db($board->now)]
            ) as $row) {
                $failures[$row['agent_id'] . '/' . $row['task_id']][$row['destination_id']] = (int) $row['n'];
            }
        }

        $issues = 0;
        $unknown = false;
        $urgent = $other = [];
        foreach ($board->tasks as $key => $task) {
            if (!$task['enabled'] || $board->agents[$task['agent_id']]['status'] !== 'approved') {
                continue;
            }
            $database = Workspace::databaseTask($task);
            $checks = array_column($task['application_check']['destinations'] ?? [], null, 'destination_id');
            $configured = [];
            foreach ((array) ($task['def']['destinations'] ?? []) as $dest) {
                if (is_string($dest['id'] ?? null) && $dest['id'] !== '') {
                    $configured[strtolower($dest['id'])] = $dest;
                }
            }
            // A protected application may omit its destination list from the configuration entirely.
            $targets = $configured ?: ($checks + ($reports[$key] ?? []));
            if ($checks === [] && empty($reports[$key]) && ($task['last_run_id'] === null || count($targets) < 2)) {
                continue;
            }
            $rows = [];
            $affected = false;
            foreach ($targets as $id => $dest) {
                $report = $reports[$key][$id] ?? null;
                $check = $checks[$id] ?? null;
                $write = $report['status'] ?? null;
                $write = in_array($write, Reports::FINAL_STATUSES, true) ? $write : 'unknown';
                $state = $check === null ? 'unknown' : ApplicationTasks::copyState($check);
                $checked = $state === 'verified' ? $check['verified_at'] : ($check['checked_at'] ?? null);
                $sameSet = $check === null && isset($report['location_key'], $configured[$id])
                    && $report['location_key'] === StorageLocation::inventoryKey($dest);
                if ($sameSet) {
                    // As in Storage::setsWithResultsSql, a byte check cannot outweigh a failed write.
                    $checked = $report['verified_at'];
                    $state = match (true) {
                        $report['status'] !== 'success', (bool) $report['failed_dump'], (bool) $report['incomplete'] => 'incomplete',
                        $report['verify_ok'] === null => 'unknown',
                        !$report['verify_ok'] => 'mismatch',
                        $checked === null => 'unknown',
                        $report['incomplete'] === null => 'bytes_only',
                        default => 'verified',
                    };
                }
                if ($write === 'success') {
                    // NothingToDo is a successful attempt without a write. Older reports can omit the byte count.
                    $write = match (true) {
                        (bool) $report['failed_dump'], $sameSet && $report['incomplete'] => 'incomplete',
                        !$database && $report['named_set'], $report['bytes'] > 0 => 'success',
                        $report['bytes'] === null => 'unknown',
                        default => 'no_set',
                    };
                }
                // Protected DB jobs use #1...#4 as a position in the task, never as proof of a set.
                $number = $database && isset($report['target_number'])
                    ? (int) substr($report['target_number'], 1) : count($rows) + 1;
                $unknown = $unknown || ($write === 'unknown' && $state === 'unknown');
                $issue = !in_array($write, ['success', 'unknown', 'no_set'], true) || !in_array($state, ['verified', 'bytes_only', 'unknown'], true);
                $issues += (int) $issue;
                $affected = $affected || $issue;
                $rows[] = [
                    'number' => $number,
                    'kind' => in_array($dest['kind'] ?? '', ['local', 'unc', 'usb'], true) ? $dest['kind'] : 'other',
                    'write' => $write, 'at' => in_array($write, ['no_set', 'unknown'], true) ? null : $report['finished_at'],
                    'failures' => $write === 'error' ? ($failures[$key][$id] ?? 0) : 0,
                    'check' => $state, 'checked' => $checked, 'issue' => $issue,
                ];
            }
            foreach (array_chunk($rows, 2) as $index => $pair) {
                $page = ['agent' => $task['agent_id'], 'task' => $task['id'], 'targets' => $pair,
                    'key' => self::alias($key . '/' . $index)];
                if ($affected) {
                    $urgent[] = $page;
                } else {
                    $other[] = $page;
                }
            }
        }
        return ['issues' => $issues === 0 && $unknown ? null : $issues, 'pages' => array_merge($urgent, $other)];
    }
}
