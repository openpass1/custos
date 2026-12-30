<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;

/**
 * Storages from the inventory (A.8): free space with its forecast (section 11) and the sets that lie in each
 * destination (7.3).
 *
 * Forecast: a least-squares line through the free space of the last 30 days; while it goes down, the days until it
 * reaches zero. Cron recalculates it once an hour, and with it the "space" problems: a task gets one when a destination
 * of it will be full in space_warn_days days or less.
 */
final class Storage
{
    public const WINDOW_DAYS = 30;
    public const EVERY_S = 3600;
    /** A trend needs this many points over at least this long, otherwise the forecast is "unknown". */
    public const MIN_POINTS = 3;
    public const MIN_SPAN_S = 86400;
    /** Shrinking slower than this many bytes a day counts as steady (rounding noise of a few kilobytes). */
    private const NOISE_BYTES_DAY = 1024 * 1024;
    /** Forecasts further away than this are not worth a number. */
    public const MAX_DAYS = 3650;
    /**
     * A space problem closes when the forecast goes beyond this many times the warning limit, not right above it:
     * free space jumps up and down as old sets are deleted, and the problem should not open and close every hour.
     */
    public const CLOSE_FACTOR = 2;

    /**
     * Only ignore a contradictory inventory entry if its location is known to differ. For legacy data
     * either key can be absent. Match before ranking writes, so a failed set still leaves the earlier copy.
     * Bind one map of agent/task/revision/destination to inventory keys, or use the checked storage_space row.
     */
    public static function incompleteSql(bool $space = false): string
    {
        $location = $space ? 's.location_key' : <<<'SQL'
            JSON_UNQUOTE(JSON_EXTRACT(?, CONCAT('$."', inv.agent_id, '/', inv.task_id, '/', t.revision, '/', inv.destination_id, '"')))
            SQL;
        return <<<SQL
            EXISTS (SELECT 1 FROM storage_sets inv
                WHERE inv.incomplete = 1 AND inv.agent_id = r.agent_id AND inv.task_id = r.task_id
                  AND inv.destination_id = d.destination_id AND inv.set_time = r.started_at AND inv.name = d.set_name
                  AND COALESCE(inv.location_key = $location, TRUE))
            SQL;
    }

    /**
     * A.8 has no run ID. Correlate only the exact destination, set name and manifest start (A.5). A byte check
     * cannot outweigh a failed write or a failed database export. A failure at a sibling destination is unrelated.
     * Resolve on read so a late finish and existing inventories follow the same rule.
     */
    public static function setsWithResultsSql(): string
    {
        $failedDump = Reports::DUMP_FAILED_SQL;
        return <<<SQL
            SELECT s.*, (COALESCE(s.incomplete, 0) = 1 OR COALESCE(s.report_failed, 0) = 1 OR EXISTS (
                SELECT 1 FROM runs r JOIN run_destinations d ON d.run_id = r.id
                WHERE r.agent_id = s.agent_id AND r.task_id = s.task_id AND r.started_at = s.set_time
                  AND d.destination_id = s.destination_id AND d.set_name = s.name
                  AND (d.status <> 'success' OR $failedDump)
            )) AS write_failed
            FROM storage_sets s
            SQL;
    }

    public function __construct(private readonly Db $db, private readonly Settings $settings)
    {
    }

    /**
     * Cron step: recalculates every forecast and the space problems once an hour.
     *
     * @return ?array{destinations: int, opened: int, closed: int} null if not due
     */
    public function pass(int $now): ?array
    {
        $last = $this->settings->get('forecast_last_run');
        if ($last !== '' && Time::unix($last) > $now - self::EVERY_S) {
            return null;
        }
        $this->settings->set('forecast_last_run', Time::db($now));
        return ['destinations' => $this->recalculate($now)] + $this->checkSpace($now);
    }

    /** Whether a forecast is close enough to the end to show it in red: within the warning limit. */
    public function soon(?string $state, int|string|null $daysLeft): bool
    {
        $limit = $this->settings->int('space_warn_days');
        return $limit > 0 && $state === 'filling' && $daysLeft !== null && (int) $daysLeft <= $limit;
    }

    /**
     * Opens, updates and closes the "space" problems from the current forecasts (one per task, for its destination
     * that fills up first). Only enabled tasks of approved machines; a disabled task or machine has its problem closed
     * by Monitor::sweep. A limit of 0 closes every open one.
     *
     * @param bool $limitChanged the limit was just changed on the settings page: it applies at once and exactly, without
     *                           the gap of CLOSE_FACTOR, and what it closes is closed by "space_limit"
     * @return array{opened: int, closed: int}
     */
    public function checkSpace(int $now, bool $limitChanged = false): array
    {
        $limit = $this->settings->int('space_warn_days');
        $keepUpTo = $limitChanged ? $limit : $limit * self::CLOSE_FACTOR;
        $worst = [];
        if ($limit > 0) {
            foreach ($this->db->all(
                "SELECT f.agent_id, f.task_id, f.destination_id, f.location_key, f.days_left, t.data AS task_data, s.kind, s.path
                 FROM storage_forecasts f
                 JOIN storage_space s ON s.id = (
                     SELECT l.id FROM storage_space l
                     WHERE l.agent_id = f.agent_id AND l.task_id = f.task_id AND l.destination_id = f.destination_id
                     ORDER BY l.recorded_at DESC, l.id DESC LIMIT 1
                 ) AND s.location_key <=> f.location_key
                 JOIN agents a ON a.id = f.agent_id AND a.status = 'approved'
                 JOIN tasks t ON t.agent_id = f.agent_id AND t.id = f.task_id AND t.deleted = 0 AND t.enabled = 1
                 WHERE f.state = 'filling' AND f.days_left <= ?",
                [$keepUpTo]
            ) as $row) {
                if (self::destination($row) === null) {
                    continue;
                }
                $key = $row['agent_id'] . '/' . $row['task_id'];
                if (!isset($worst[$key]) || (int) $row['days_left'] < (int) $worst[$key]['days_left']) {
                    $worst[$key] = $row;
                }
            }
        }
        $nowDb = Time::db($now);
        $stats = ['opened' => 0, 'closed' => 0];
        foreach ($this->db->all("SELECT id, agent_id, task_id FROM problems WHERE kind = 'space' AND closed_at IS NULL") as $open) {
            $key = $open['agent_id'] . '/' . $open['task_id'];
            if (isset($worst[$key])) {
                $this->db->exec('UPDATE problems SET message = ?, days_left = ? WHERE id = ?',
                    [(string) $worst[$key]['path'], (int) $worst[$key]['days_left'], $open['id']]);
                unset($worst[$key]);
                continue;
            }
            $stats['closed'] += $this->db->exec(
                'UPDATE problems SET closed_at = ?, closed_by = ? WHERE id = ? AND closed_at IS NULL',
                [$nowDb, $limitChanged || $limit === 0 ? 'space_limit' : 'space_ok', $open['id']]
            );
        }
        foreach ($worst as $row) {
            if ((int) $row['days_left'] > $limit) {
                continue;
            }
            // The unique key on open problems keeps this to one per task even if two passes overlap.
            $stats['opened'] += $this->db->exec(
                "INSERT IGNORE INTO problems (agent_id, task_id, kind, opened_at, last_at, message, days_left)
                 VALUES (?, ?, 'space', ?, ?, ?, ?)",
                [$row['agent_id'], $row['task_id'], $nowDb, $nowDb, (string) $row['path'], (int) $row['days_left']]
            );
        }
        return $stats;
    }

    public function recalculate(int $now): int
    {
        $since = Time::db($now - self::WINDOW_DAYS * 86400);
        $series = [];
        $locations = $paths = [];
        foreach ($this->db->all(
            'SELECT agent_id, task_id, destination_id, location_key, kind, path, free_bytes, recorded_at FROM storage_space
             WHERE recorded_at >= ? AND free_bytes IS NOT NULL ORDER BY recorded_at, id',
            [$since]
        ) as $row) {
            $key = $row['agent_id'] . '/' . $row['task_id'] . '/' . $row['destination_id'];
            // Never fit a trend through measurements from different folders. For pre-upgrade rows the
            // reported kind and path are the only location information that survived.
            $path = [$row['kind'], $row['path']];
            if (isset($paths[$key]) && ($paths[$key] !== $path
                || (isset($locations[$key], $row['location_key']) && $locations[$key] !== $row['location_key']))) {
                $series[$key] = [];
            }
            $locations[$key] = $row['location_key'];
            $paths[$key] = $path;
            $series[$key][] = [Time::unix($row['recorded_at']), (float) $row['free_bytes']];
        }
        $computed = Time::db($now);
        $this->db->transaction(function () use ($series, $locations, $computed) {
            $this->db->exec('DELETE FROM storage_forecasts');
            foreach ($series as $key => $points) {
                [$agentId, $taskId, $destinationId] = explode('/', $key);
                $f = self::forecast($points);
                $this->db->exec(
                    'INSERT INTO storage_forecasts (agent_id, task_id, destination_id, state, points, first_at, last_at, free_bytes,
                                                    slope_bytes_day, days_left, computed_at, location_key)
                     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
                    [$agentId, $taskId, $destinationId, $f['state'], count($points), Time::db($points[0][0]), Time::db(end($points)[0]),
                     (int) end($points)[1], $f['slope'] === null ? null : (string) round($f['slope'], 3), $f['days_left'], $computed, $locations[$key]]
                );
            }
        });
        return count($series);
    }

    /**
     * The trend of free space.
     *
     * @param list<array{0: int, 1: float}> $points [unix time, free bytes], oldest first
     * @return array{state: 'unknown'|'steady'|'filling', slope: ?float, days_left: ?int} slope in bytes per day
     */
    public static function forecast(array $points): array
    {
        $n = count($points);
        if ($n < self::MIN_POINTS || $points[$n - 1][0] - $points[0][0] < self::MIN_SPAN_S) {
            return ['state' => 'unknown', 'slope' => null, 'days_left' => null];
        }
        // Days since the first point keep the numbers small.
        $t0 = $points[0][0];
        $sx = $sy = $sxx = $sxy = 0.0;
        foreach ($points as [$time, $free]) {
            $x = ($time - $t0) / 86400;
            $sx += $x;
            $sy += $free;
            $sxx += $x * $x;
            $sxy += $x * $free;
        }
        $denominator = $n * $sxx - $sx * $sx;
        if ($denominator <= 0.0) {
            return ['state' => 'unknown', 'slope' => null, 'days_left' => null];
        }
        $slope = ($n * $sxy - $sx * $sy) / $denominator;
        if ($slope > -self::NOISE_BYTES_DAY) {
            return ['state' => 'steady', 'slope' => $slope, 'days_left' => null];
        }
        // From the latest measured free space, not from the line: that is what is really left now.
        $days = (int) floor($points[$n - 1][1] / -$slope);
        return ['state' => 'filling', 'slope' => $slope, 'days_left' => min(self::MAX_DAYS, max(0, $days))];
    }

    /**
     * Destinations of one machine as the agent last reported them, with the task, the forecast and the sets.
     *
     * @return list<array> rows of storage_space plus task_name, deleted, forecast (?array), soon (bool), sets (list), bad_sets (int)
     */
    public function forAgent(string $agentId): array
    {
        $rows = $this->db->all(
            'SELECT s.*, t.name AS task_name, t.deleted, t.data AS task_data,
                    r.id AS last_run_id, r.started_at AS last_run_at, d.status AS last_destination_status,
                    ' . Reports::DUMP_FAILED_SQL . ' AS last_dump_failed, ' . self::incompleteSql(space: true) . ' AS last_set_incomplete
             FROM storage_space s
             JOIN (SELECT id, ROW_NUMBER() OVER (PARTITION BY task_id, destination_id ORDER BY recorded_at DESC, id DESC) AS row_no
                   FROM storage_space WHERE agent_id = ?) last ON last.id = s.id AND last.row_no = 1
             LEFT JOIN tasks t ON t.agent_id = s.agent_id AND t.id = s.task_id
             LEFT JOIN runs r ON r.id = t.last_run_id AND r.agent_id = t.agent_id AND r.task_id = t.id
                       AND r.task_revision = t.revision AND r.finished_at IS NOT NULL
             LEFT JOIN run_destinations d ON d.run_id = r.id AND d.destination_id = s.destination_id
             ORDER BY t.name, s.path',
            [$agentId]
        );
        $forecasts = [];
        foreach ($this->db->all('SELECT * FROM storage_forecasts WHERE agent_id = ?', [$agentId]) as $f) {
            $forecasts[$f['task_id'] . '/' . $f['destination_id']] = $f;
        }
        $sets = [];
        foreach ($this->db->all(
            self::setsWithResultsSql() . ' WHERE s.agent_id = ? ORDER BY s.set_time DESC, s.name DESC',
            [$agentId]
        ) as $set) {
            $sets[$set['task_id'] . '/' . $set['destination_id']][] = $set;
        }
        $result = [];
        foreach ($rows as $row) {
            // Destinations of deleted tasks, and destinations removed from a task, are no longer reported: skip them.
            $destination = self::destination($row);
            if ($row['task_name'] === null || (int) $row['deleted'] === 1 || $destination === null) {
                continue;
            }
            $key = $row['task_id'] . '/' . $row['destination_id'];
            unset($row['task_data']);
            $row['forecast'] = ($forecasts[$key]['location_key'] ?? null) !== $row['location_key']
                ? null : ($forecasts[$key] ?? null);
            $row['soon'] = $this->soon($row['forecast']['state'] ?? null, $row['forecast']['days_left'] ?? null);
            $location = StorageLocation::inventoryKey($destination);
            $row['sets'] = array_values(array_filter($sets[$key] ?? [],
                fn($set) => $set['location_key'] === null || $set['location_key'] === $location));
            $row['bad_sets'] = count(array_filter($row['sets'], fn($s) => $s['verify_ok'] !== null && (int) $s['verify_ok'] === 0));
            $row['failed_writes'] = count(array_filter($row['sets'], fn($s) => $s['write_failed']));
            $result[] = $row;
        }
        return $result;
    }

    /**
     * For the dashboard (7.1): the destination with the least free space and the one that fills up first,
     * on approved machines and tasks that still exist.
     *
     * @return array{least: ?array, soonest: ?array}
     */
    public function summary(): array
    {
        $rows = $this->db->all(
            "SELECT s.agent_id, s.task_id, s.destination_id, s.location_key, s.kind, s.path, s.free_bytes, s.total_bytes, s.recorded_at, a.hostname, a.display_name,
                    t.data AS task_data, f.state, f.days_left
             FROM storage_space s
             JOIN (SELECT id, ROW_NUMBER() OVER (PARTITION BY agent_id, task_id, destination_id ORDER BY recorded_at DESC, id DESC) AS row_no
                   FROM storage_space) last ON last.id = s.id AND last.row_no = 1
             JOIN agents a ON a.id = s.agent_id AND a.status = 'approved'
             JOIN tasks t ON t.agent_id = s.agent_id AND t.id = s.task_id AND t.deleted = 0
             LEFT JOIN storage_forecasts f ON f.agent_id = s.agent_id AND f.task_id = s.task_id AND f.destination_id = s.destination_id
               AND f.location_key <=> s.location_key
             WHERE s.free_bytes IS NOT NULL"
        );
        $least = $soonest = null;
        foreach ($rows as $row) {
            $destination = self::destination($row);
            if ($destination === null) {
                continue;
            }
            unset($row['task_data']);
            $row['label'] = StorageLocation::identify($destination, $row['agent_id'], Agents::name($row))['label'];
            $row['soon'] = $this->soon($row['state'], $row['days_left']);
            if ($least === null || (int) $row['free_bytes'] < (int) $least['free_bytes']) {
                $least = $row;
            }
            if ($row['state'] === 'filling' && ($soonest === null || (int) $row['days_left'] < (int) $soonest['days_left'])) {
                $soonest = $row;
            }
        }
        return ['least' => $least, 'soonest' => $soonest];
    }

    /** The matching destination if it still exists in the task configuration. */
    private static function destination(array $row): ?array
    {
        $task = json_decode((string) $row['task_data'], true);
        if (!is_array($task)) {
            return null;
        }
        foreach ((array) ($task['destinations'] ?? []) as $d) {
            if (is_array($d) && strtolower((string) ($d['id'] ?? '')) === $row['destination_id']) {
                $matches = $row['location_key'] === null
                    ? StorageLocation::matchesReport($d, $row['kind'], $row['path'])
                    : StorageLocation::inventoryKey($d) === $row['location_key'];
                return $matches ? $d : null;
            }
        }
        return null;
    }
}
