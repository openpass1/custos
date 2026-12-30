<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;

/** Attach only a confirmed negative A.5 finding to the exact set currently listed by A.8. */
final class InventoryFailures
{
    /** A late finish or a batch of historical reports about to expire. The caller holds the run locks. */
    public static function fromRuns(Db $db, array $ids): void
    {
        if ($ids === []) {
            return;
        }
        $marks = implode(',', array_fill(0, count($ids), '?'));
        self::remember($db, "r.id IN ($marks)", $ids, true);
    }

    /** The inventory transaction already owns these new rows. Avoid locking runs in the opposite order. */
    public static function fromInventory(Db $db, string $agent, string $task, string $destination): void
    {
        self::remember($db, 's.agent_id = ? AND s.task_id = ? AND s.destination_id = ?', [$agent, $task, $destination], false);
    }

    private static function remember(Db $db, string $where, array $params, bool $lock): void
    {
        $dump = Reports::DUMP_FAILED_SQL;
        // A.5 start names the plan. The agent may have to make a full set after inspecting the chain.
        // A.8 has no run ID, so require a stronger match than the transient warning shown on a live report.
        $rows = $db->all("SELECT s.id, s.location_key, s.destination_id, r.agent_id, r.task_id, r.task_revision
            FROM runs r JOIN run_destinations d ON d.run_id = r.id
            JOIN storage_sets s ON s.agent_id = r.agent_id AND s.task_id = r.task_id AND s.destination_id = d.destination_id
                AND s.set_time = r.started_at AND s.bytes = d.bytes
                AND (s.set_type = r.backup_type OR (s.set_type = 'full' AND r.backup_type IN ('incremental','differential')))
                AND CAST(s.name AS BINARY) = CAST(d.set_name AS BINARY)
            WHERE $where AND r.task_revision IS NOT NULL AND d.set_name <> ''
              AND s.location_key IS NOT NULL AND s.report_failed IS NULL AND (d.status <> 'success' OR $dump)"
            . ($lock ? ' FOR UPDATE' : ''), $params);
        $versions = $failed = [];
        foreach ($rows as $row) {
            $version = [$row['agent_id'], $row['task_id'], $row['task_revision']];
            $versions[implode('/', $version)] = $version;
        }
        $locations = self::locations($db, $versions);
        foreach ($rows as $row) {
            $key = $row['agent_id'] . '/' . $row['task_id'] . '/' . $row['task_revision'];
            if (($locations[$key][$row['destination_id']] ?? null) === $row['location_key']) {
                $failed[$row['id']] = $row['id'];
            }
        }
        foreach (array_chunk($failed, 5000) as $sets) {
            $marks = implode(',', array_fill(0, count($sets), '?'));
            $db->exec("UPDATE storage_sets SET report_failed = 1 WHERE id IN ($marks)", $sets);
        }
    }

    /** A reinstall can reuse a revision number. Keep only destinations on which both definitions agree. */
    private static function locations(Db $db, array $versions): array
    {
        $keys = [];
        // Load only matching revisions, in bounded groups even when many different tasks expire together.
        foreach (array_chunk($versions, 64) as $batch) {
            $marks = implode(',', array_fill(0, count($batch), '(?,?,?)'));
            $params = array_merge(...$batch);
            $definitions = $db->all("SELECT agent_id, id AS task_id, revision, data FROM tasks
                    WHERE (agent_id, id, revision) IN ($marks)
                UNION ALL SELECT agent_id, task_id, revision, data FROM task_versions
                    WHERE (agent_id, task_id, revision) IN ($marks)", [...$params, ...$params]);
            foreach ($definitions as $row) {
                $key = $row['agent_id'] . '/' . $row['task_id'] . '/' . $row['revision'];
                $definition = [];
                foreach (json_decode($row['data'], true)['destinations'] ?? [] as $dest) {
                    if (is_array($dest) && is_string($dest['id'] ?? null)) {
                        $definition[strtolower($dest['id'])] = StorageLocation::inventoryKey($dest);
                    }
                }
                $keys[$key] = isset($keys[$key]) ? array_intersect_assoc($keys[$key], $definition) : $definition;
            }
        }
        return $keys;
    }
}
