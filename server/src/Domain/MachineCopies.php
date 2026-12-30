<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;

/** Read-only projection for one machine. A write, a set in inventory and a verification are separate observations. */
final class MachineCopies
{
    /** @param list<array> $tasks Board rows with validated A.4 checks
     * @param list<array> $storages Storage::forAgent rows, newest set first
     * @return array<string, list<array>> destinations by task id
     */
    public static function forAgent(Db $db, string $agentId, array $tasks, array $storages): array
    {
        if (!$tasks) {
            return [];
        }
        $inventory = [];
        foreach ($storages as $row) {
            $inventory[$row['task_id']][$row['destination_id']] = $row;
        }
        $locations = $configured = [];
        foreach ($tasks as $task) {
            foreach ((array) ($task['def']['destinations'] ?? []) as $d) {
                if (is_string($d['id'] ?? null) && preg_match(WorkspaceProtocol::UUID, strtolower($d['id']))) {
                    $id = strtolower($d['id']);
                    $configured[$task['id']][$id] = $d['kind'] ?? null;
                    $locations[$agentId . '/' . $task['id'] . '/' . $task['revision'] . '/' . $id] = StorageLocation::inventoryKey($d);
                }
            }
        }

        // Include only this revision. An unchanged destination ID can now refer to another machine or folder.
        // Keep the latest attempt even if it failed, and the latest actual write even if a sibling failed.
        $dump = Reports::DUMP_FAILED_SQL;
        $incomplete = Storage::incompleteSql();
        // A protected database task uses set_name for the destination's position, not a set name.
        $databaseIds = array_column(array_filter($tasks, Workspace::databaseTask(...)), 'id');
        $database = $databaseIds ? 'r.task_id IN (' . implode(',', array_fill(0, count($databaseIds), '?')) . ')' : 'FALSE';
        $rows = $db->all("WITH reports AS (
                SELECT r.id, r.task_id, r.started_at, r.finished_at, d.destination_id, d.status,
                       CASE WHEN d.set_name IN ('#1','#2','#3','#4') THEN d.set_name END AS target_number,
                       ((NOT ($database) AND d.set_name IS NOT NULL AND d.set_name <> '') OR d.bytes > 0) AS has_set,
                       $dump AS dump_failed, $incomplete AS incomplete,
                       r.id = t.last_run_id AS latest
                FROM runs r JOIN tasks t ON t.agent_id = r.agent_id AND t.id = r.task_id AND t.revision = r.task_revision
                JOIN run_destinations d ON d.run_id = r.id
                WHERE r.agent_id = ? AND r.finished_at IS NOT NULL AND t.deleted = 0
            ), ranked AS (
                SELECT reports.*, ROW_NUMBER() OVER (PARTITION BY task_id, destination_id
                    ORDER BY (status = 'success' AND has_set AND NOT dump_failed AND NOT incomplete) DESC,
                             finished_at DESC, id DESC) AS rn,
                    SUM(status = 'error') OVER (PARTITION BY task_id, destination_id) AS errors
                FROM reports
            ) SELECT * FROM ranked WHERE latest OR rn = 1",
            [...$databaseIds, json_encode($locations, JSON_THROW_ON_ERROR | JSON_UNESCAPED_SLASHES), $agentId]);
        $writes = $last = $errors = $positions = [];
        foreach ($rows as $row) {
            $taskId = $row['task_id'];
            $id = $row['destination_id'];
            $errors[$taskId][$id] = (int) $row['errors'];
            if ($row['latest'] || !isset($positions[$taskId][$id])) {
                $positions[$taskId][$id] = $row['target_number'];
            }
            if ($row['latest']) {
                $last[$taskId][$id] = $row;
            }
            if ($row['rn'] === 1 && $row['status'] === 'success' && $row['has_set'] && !$row['dump_failed'] && !$row['incomplete']) {
                $writes[$taskId][$id] = $row;
            }
        }

        $dates = self::applicationRuns($db, $agentId, $tasks);
        $result = [];
        foreach ($tasks as $task) {
            $taskId = $task['id'];
            $application = isset($task['def']['application']);
            $databaseTask = Workspace::databaseTask($task);
            $checks = array_column($task['application_check']['destinations'] ?? [], null, 'destination_id');
            $targets = $configured[$taskId] ?? [];
            // Profiles list their destinations only in A.4. Protected database and Helper snapshots omit paths.
            if ($application || Workspace::protectedTask($task)) {
                foreach (array_keys($application ? $checks : ($errors[$taskId] ?? [])) as $id) {
                    $targets[$id] ??= null;
                }
            }
            foreach ($targets ?: ['' => null] as $id => $kind) {
                $attempt = $task['last_attempt_reported'] ? ($last[$taskId][$id] ?? null) : null;
                $store = $application || $databaseTask ? null : ($inventory[$taskId][$id] ?? null);
                $check = $checks[$id] ?? null;
                $copy = $application ? self::application($check, $dates[$taskId] ?? []) : self::inventory($store);
                $result[$taskId][] = $copy + [
                    'id' => $databaseTask ? '' : $id,
                    'position' => $databaseTask ? ($positions[$taskId][$id] ?? null) : null,
                    'kind' => in_array($kind, TaskForm::DESTINATION_KINDS, true) ? $kind : null,
                    'attempt' => $attempt,
                    'write' => $writes[$taskId][$id] ?? null,
                    'errors' => $errors[$taskId][$id] ?? 0,
                    'storage' => $store !== null,
                ];
            }
        }
        return $result;
    }

    /** Do not turn an A.4 UUID into a link to a different machine, task, revision or an unfinished report. */
    private static function applicationRuns(Db $db, string $agentId, array $tasks): array
    {
        $ids = [];
        foreach ($tasks as $task) {
            foreach ($task['application_check']['destinations'] ?? [] as $d) {
                foreach (['run_id', 'verified_run_id'] as $field) {
                    if (isset($d[$field])) {
                        $ids[$d[$field]] = true;
                    }
                }
            }
        }
        if (!$ids) {
            return [];
        }
        $marks = implode(',', array_fill(0, count($ids), '?'));
        $dates = [];
        foreach ($db->all("SELECT r.id, r.task_id, r.started_at FROM runs r JOIN tasks t
                ON t.agent_id = r.agent_id AND t.id = r.task_id AND t.revision = r.task_revision
                WHERE r.agent_id = ? AND r.finished_at IS NOT NULL AND r.id IN ($marks)", [$agentId, ...array_keys($ids)]) as $r) {
            $dates[$r['task_id']][$r['id']] = $r['started_at'];
        }
        return $dates;
    }

    private static function application(?array $d, array $dates): array
    {
        $id = $d['run_id'] ?? null;
        $verified = $d['verified_run_id'] ?? null;
        $state = $d === null ? 'unknown' : ApplicationTasks::copyState($d);
        return [
            'state' => $state,
            'set_at' => $dates[$id] ?? null,
            'set_id' => $id,
            'observed' => $d['checked_at'] ?? null,
            'verified_at' => $state === 'verified' ? $d['verified_at'] : null,
            'historical' => $state !== 'verified' && isset($d['verified_at'], $verified) ? [
                'id' => $verified, 'set_at' => $dates[$verified] ?? null, 'verified_at' => $d['verified_at'],
            ] : null,
        ];
    }

    private static function inventory(?array $store): array
    {
        $set = $store['sets'][0] ?? null;
        $verified = !empty($set['verify_ok']) && isset($set['verified_at']);
        $historical = null;
        foreach ($store['sets'] ?? [] as $index => $other) {
            if ($other['incomplete'] !== null && !$other['write_failed'] && $other['verify_ok'] && $other['verified_at'] !== null) {
                if ($index > 0) {
                    $historical = ['id' => null, 'set_at' => $other['set_time'], 'verified_at' => $other['verified_at']];
                }
                break;
            }
        }
        return [
            'state' => match (true) {
                !empty($set['write_failed']) => 'incomplete',
                isset($set['verify_ok']) && !$set['verify_ok'] => 'mismatch',
                $verified => 'verified',
                default => 'unknown',
            },
            'set_at' => $set['set_time'] ?? null,
            'set_id' => null,
            'composition' => $set['incomplete'] ?? null,
            'observed' => $store['recorded_at'] ?? null,
            'verified_at' => $set['verified_at'] ?? null,
            'bytes_only' => $verified && !empty($set['write_failed']),
            'historical' => $historical,
        ];
    }
}
