<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;
use DateTimeImmutable;
use DateTimeZone;

/** Read-only projections of task definitions and agent reports, shared by the dashboard and the analytics page. */
final class StorageAnalytics
{
    public const ALL = 'all';

    private array $aliases;
    private array $hostAliases = [];
    public array $tasks = [];
    public array $locations = [];
    public array $groups = [];
    private array $versions = [];
    private array $samples = [];
    private int $longest = 0;
    private bool $samplesLoaded = false;

    public function __construct(private readonly Db $db, private readonly int $now)
    {
        $this->aliases = array_column($db->all('SELECT * FROM storage_aliases'), 'group_name', 'location_key');
        $legacy = [];
        foreach ($db->all("SELECT t.agent_id,t.id,t.revision,t.data,t.enabled,t.name, a.hostname, a.display_name, a.time_zone, a.schedule_edit, a.allow_remote_edit FROM tasks t JOIN agents a ON a.id=t.agent_id
                          WHERE a.status='approved' AND t.deleted=0 ORDER BY a.hostname, t.name") as $row) {
            $data = json_decode($row['data'], true) ?: [];
            $key = $row['agent_id'] . '/' . $row['id'];
            $machine = Agents::name($row);
            $destinations = $this->destinations($data, $row['agent_id'], $machine, false);
            foreach ($destinations as $dest) {
                if ($dest['folder'] && $dest['alias'] !== '') {
                    $legacy[$dest['default_group']][$dest['alias']] = true;
                }
            }
            try {
                $zone = (new DateTimeZone($row['time_zone'] ?: 'UTC'))->getName();
            } catch (\Exception) {
                $zone = 'UTC';
            }
            $this->tasks[$key] = ['key' => $key, 'agent' => $row['agent_id'], 'id' => $row['id'], 'name' => $row['name'],
                'machine' => $machine, 'revision' => (int) $row['revision'],
                'editable' => !isset($data['application']) && (bool) $row['schedule_edit'] && !TaskEdits::remoteEditOff($row),
                'zone' => $zone, 'type' => is_string($data['backup_type'] ?? null) ? $data['backup_type'] : '', 'enabled' => (bool) $row['enabled'],
                'schedule' => (array) ($data['schedule'] ?? []), 'force' => (array) ($data['force_full'] ?? []), 'destinations' => $destinations,
                'verification' => ($data['verify']['every_runs'] ?? 0) > 0 || ($data['verify']['stored_every_days'] ?? 0) > 0,
                'groups' => []];
        }
        // Older versions saved aliases per folder. A single unambiguous name carries over to the whole host.
        foreach ($legacy as $host => $names) {
            $this->hostAliases[$host] = count($names) === 1 ? (string) array_key_first($names) : '';
        }
        foreach ($this->tasks as $key => &$task) {
            foreach ($task['destinations'] as $id => $dest) {
                $dest = $this->groupLocation($dest);
                $task['destinations'][$id] = $dest;
                if ($dest['folder']) {
                    $this->locations[$dest['default_group']] = $dest;
                }
                if ($dest['shared']) {
                    $this->groups[$dest['group']] = $dest['label'];
                    $task['groups'][$dest['group']] = $dest['group'];
                }
            }
            $task['groups'] = array_values($task['groups']);
            $this->versions[$key][$task['revision']] = $task['destinations'];
        }
        uasort($this->locations, fn($a, $b) => strnatcasecmp($a['default'], $b['default']));
    }

    private function groupLocation(array $loc): array
    {
        if ($loc['folder']) {
            $loc['alias'] = $this->aliases[$loc['default_group']] ?? $this->hostAliases[$loc['default_group']] ?? $loc['alias'];
            if ($loc['alias'] !== '') {
                $loc['group'] = StorageLocation::aliasGroup($loc['alias']);
                $loc['label'] = $loc['alias'];
            }
        }
        return $loc;
    }

    private function loadSamples(): void
    {
        if ($this->samplesLoaded) {
            return;
        }
        $this->samplesLoaded = true;
        // Limit the sample per task/type, even for an agent that runs every minute.
        $rows = $this->db->all("SELECT agent_id, task_id, backup_type, duration_s, source_bytes, id FROM (
              SELECT r.agent_id, r.task_id, r.backup_type, r.duration_s, r.source_bytes, r.id,
                     ROW_NUMBER() OVER (PARTITION BY r.agent_id,r.task_id,r.backup_type ORDER BY r.started_at DESC,r.id DESC) AS n
              FROM runs r JOIN tasks t ON t.agent_id=r.agent_id AND t.id=r.task_id JOIN agents a ON a.id=t.agent_id
              WHERE t.deleted=0 AND a.status='approved' AND r.started_at>=? AND r.finished_at<=?
                AND r.status='success' AND r.duration_s>0
            ) ranked WHERE n<=8 ORDER BY n", [Time::db($this->now - 90 * 86400), Time::db($this->now)]);
        $byType = [];
        foreach ($rows as $row) {
            $byType[$row['agent_id'] . '/' . $row['task_id']][$row['backup_type']][] = $row;
        }
        foreach ($byType as $task => $types) {
            foreach ($types as $type => $runs) {
                $recent = array_slice($runs, 0, 7);
                $duration = StorageSchedule::median(array_column($recent, 'duration_s'));
                $this->samples[$task][$type] = ['duration' => $duration, 'count' => count($recent), 'runs' => $runs];
                $this->longest = max($this->longest, $duration);
            }
        }
    }

    private function destinations(array $data, string $agent, string $machine, bool $group = true): array
    {
        $result = [];
        foreach ((array) ($data['destinations'] ?? []) as $dest) {
            if (!is_array($dest) || !is_string($dest['id'] ?? null) || $dest['id'] === '') {
                continue;
            }
            $loc = StorageLocation::identify($dest, $agent, $machine);
            $loc['inventory_key'] = StorageLocation::inventoryKey($dest);
            $loc['default'] = $loc['label'];
            $loc['default_group'] = $loc['group'];
            $loc['alias'] = $loc['folder'] ? ($this->aliases[$loc['key']] ?? '') : '';
            $result[strtolower($dest['id'])] = $group ? $this->groupLocation($loc) : $loc;
        }
        return $result;
    }

    public function forecast(int $until): array
    {
        $this->loadSamples();
        $events = [];
        $padding = $this->longest + StorageSchedule::MARGIN;
        foreach ($this->tasks as $task) {
            if (!$task['enabled'] || !Schedule::hasSlots($task['schedule'])) {
                continue;
            }
            $slots = StorageSchedule::slots($task, $this->samples[$task['key']] ?? [], $this->now - $padding, $until + $padding);
            foreach ($task['groups'] as $group) {
                foreach ($slots as $slot) {
                    $events[$group][] = $slot;
                }
            }
        }
        return $events;
    }

    public function planner(DateTimeZone $zone, string $from, string $to): StoragePlanner
    {
        $this->loadSamples();
        return new StoragePlanner($this->tasks, $this->samples, $this->now, $zone, $from, $to);
    }

    public function duration(array $task): ?int
    {
        $this->loadSamples();
        $types = $this->samples[$task['key']] ?? [];
        return isset($types[$task['type']]) ? max(array_column($types, 'duration')) : null;
    }

    public function nextConflict(int $until): ?array
    {
        $next = null;
        foreach ($this->forecast($until) as $group => $slots) {
            $pair = StorageSchedule::conflicts($slots, $this->now, $until, 1)[0] ?? null;
            if ($pair !== null && ($next === null || $pair['b']['start'] < $next['time'])) {
                $next = ['group' => $group, 'label' => $this->groups[$group], 'time' => $pair['b']['start']];
            }
        }
        return $next;
    }

    public function suggest(array $task, string $slot, array $forecast, int $until, ?string $requested): ?array
    {
        return StorageSchedule::suggest($task, $slot, $this->samples[$task['key']] ?? [], $forecast, $this->now, $until, $requested);
    }

    /** Resolve an old destination using the definition attached to the run revision. */
    private function loadVersions(string $after): void
    {
        $rows = $this->db->all("SELECT v.agent_id,v.task_id,v.revision,v.data,a.hostname,a.display_name
            FROM task_versions v JOIN agents a ON a.id=v.agent_id
            WHERE a.status='approved' AND EXISTS (SELECT 1 FROM runs r WHERE r.agent_id=v.agent_id AND r.task_id=v.task_id
                AND r.task_revision=v.revision AND r.finished_at>=?)", [$after]);
        foreach ($rows as $row) {
            $key = $row['agent_id'] . '/' . $row['task_id'];
            $data = json_decode($row['data'], true) ?: [];
            $this->versions[$key][$row['revision']] ??= $this->destinations($data, $row['agent_id'], Agents::name($row));
        }
    }

    /** One interval per run and storage, even if two destination folders are on the same NAS. */
    public function history(int $since): array
    {
        $after = Time::db($since);
        $this->loadVersions($after);
        $rows = $this->db->all("SELECT r.id,r.agent_id,r.task_id,r.task_revision,r.started_at,r.finished_at,
                d.destination_id, a.hostname,a.display_name,t.name
            FROM runs r LEFT JOIN run_destinations d ON d.run_id=r.id JOIN agents a ON a.id=r.agent_id
            LEFT JOIN tasks t ON t.agent_id=r.agent_id AND t.id=r.task_id
            WHERE a.status='approved' AND r.finished_at>=? AND r.started_at<=? AND r.finished_at<=?
            ORDER BY r.started_at,r.id", [$after, Time::db($this->now), Time::db($this->now)]);
        $events = [];
        $unmapped = [];
        foreach ($rows as $row) {
            $key = $row['agent_id'] . '/' . $row['task_id'];
            $location = $row['task_revision'] !== null && $row['destination_id'] !== null
                ? ($this->versions[$key][$row['task_revision']][$row['destination_id']] ?? null) : null;
            if ($location === null) {
                $unmapped[$row['id']] = true;
                continue;
            }
            if (!$location['shared']) {
                continue;
            }
            $this->groups[$location['group']] = $location['label'];
            $events[$location['group']][$row['id']] = ['task' => $key, 'run' => $row['id'],
                'caption' => Agents::name($row) . ' · ' . ($row['name'] ?: $row['task_id']),
                'start' => Time::unix($row['started_at']), 'end' => Time::unix($row['finished_at'])];
        }
        return ['groups' => $events, 'unmapped' => count($unmapped)];
    }

    /** Latest successful destination run, even when another destination in that run failed. */
    public function protection(): array
    {
        // An unchanged incremental run can report success with zero bytes and no new set.
        $failedDump = Reports::DUMP_FAILED_SQL;
        $incomplete = Storage::incompleteSql();
        $locations = [];
        foreach ($this->tasks as $task) {
            foreach ($task['destinations'] as $id => $dest) {
                $locations[$task['key'] . '/' . $task['revision'] . '/' . $id] = $dest['inventory_key'];
            }
        }
        $rows = $this->db->all("SELECT h.*,v.data FROM (
                SELECT r.agent_id,r.task_id,d.destination_id,r.task_revision,MAX(r.finished_at) AS success_at
                FROM run_destinations d JOIN runs r ON r.id=d.run_id JOIN tasks t ON t.agent_id=r.agent_id AND t.id=r.task_id
                JOIN agents a ON a.id=r.agent_id WHERE a.status='approved' AND t.deleted=0 AND d.status='success'
                  AND NOT $failedDump AND NOT $incomplete
                  AND (d.set_name IS NOT NULL OR d.bytes IS NULL OR d.bytes > 0)
                GROUP BY r.agent_id,r.task_id,d.destination_id,r.task_revision
            ) h LEFT JOIN task_versions v ON v.agent_id=h.agent_id AND v.task_id=h.task_id AND v.revision=h.task_revision",
            [json_encode($locations, JSON_THROW_ON_ERROR | JSON_UNESCAPED_SLASHES)]);
        // A destination ID can survive an edit that moves it to another NAS. Use the definition Monitor knew
        // when it received the inventory so the previous NAS cannot supply a healthy check for the new path.
        // Rank within a location, keeping one set's creation and verification dates together. Combining
        // locations before checking their keys can attach the old NAS's successful check to the new one.
        $sets = Storage::setsWithResultsSql();
        $verified = $this->db->all("SELECT i.*, v.revision AS task_revision,v.data FROM (
                SELECT agent_id,task_id,destination_id,location_key,MAX(updated_at) AS inventory_at,
                    MAX(CASE WHEN rn=1 AND verify_ok=1 AND NOT write_failed THEN verified_at END) AS verified_at,
                    MAX(CASE WHEN rn=1 AND verify_ok=1 AND NOT write_failed AND verified_at IS NOT NULL THEN set_time END) AS verified_copy_at,
                    MAX(CASE WHEN rn=1 AND verify_ok=1 AND NOT write_failed AND verified_at IS NOT NULL THEN incomplete IS NULL END) AS unknown_composition,
                    SUM(verify_ok=0) AS bad, SUM(write_failed) AS failed_writes
                FROM (
                    SELECT s.*, ROW_NUMBER() OVER (PARTITION BY agent_id,task_id,destination_id,location_key
                        ORDER BY (verify_ok=1 AND NOT write_failed AND verified_at IS NOT NULL) DESC,
                            set_time DESC,verified_at DESC,id DESC) AS rn
                    FROM ($sets) s
                ) ranked GROUP BY agent_id,task_id,destination_id,location_key
            ) i LEFT JOIN task_versions v ON v.agent_id=i.agent_id AND v.task_id=i.task_id AND v.revision=(
                SELECT MAX(version_at.revision) FROM task_versions version_at
                WHERE version_at.agent_id=i.agent_id AND version_at.task_id=i.task_id AND version_at.received_at<=i.inventory_at)");
        $success = $checks = [];
        foreach ($rows as $row) {
            $id = $this->currentDestination($row);
            if ($id !== null) {
                $success[$id] = max($success[$id] ?? '', $row['success_at']);
            }
        }
        foreach ($verified as $row) {
            $id = $this->currentDestination($row);
            if ($id !== null) {
                // A legacy group matched by task revision can coexist with the exact key. Keep its warnings,
                // but take verification dates only from the directly identified location.
                if (isset($checks[$id])) {
                    $other = $checks[$id];
                    if ($row['location_key'] === null) {
                        [$row, $other] = [$other, $row];
                    }
                    $row['bad'] += $other['bad'];
                    $row['failed_writes'] += $other['failed_writes'];
                }
                $checks[$id] = $row;
            }
        }
        $result = [];
        foreach ($this->tasks as $task) {
            foreach ($task['destinations'] ?: [null] as $id => $dest) {
                $key = $task['key'] . '/' . $id;
                // A missing chain member can be reported by inventory even without scheduled checks.
                if (!$task['verification'] && empty($checks[$key]['bad']) && empty($checks[$key]['failed_writes'])) {
                    continue;
                }
                $result[$task['key']][] = ['task' => $task['key'], 'dest' => $dest, 'success' => $success[$key] ?? null,
                    'verified_copy' => $checks[$key]['verified_copy_at'] ?? null, 'verified' => $checks[$key]['verified_at'] ?? null,
                    'bad' => isset($checks[$key]['bad']) ? (int) $checks[$key]['bad'] : null,
                    'failed_writes' => (int) ($checks[$key]['failed_writes'] ?? 0),
                    'unknown_composition' => !empty($checks[$key]['unknown_composition'])];
            }
        }
        return $result;
    }

    private function currentDestination(array $row): ?string
    {
        $key = $row['agent_id'] . '/' . $row['task_id'];
        $id = $row['destination_id'];
        $current = $this->tasks[$key]['destinations'][$id] ?? null;
        if ($current === null) {
            return null;
        }
        if (isset($row['location_key'])) {
            return $row['location_key'] === $current['inventory_key'] ? $key . '/' . $id : null;
        }
        if ($row['task_revision'] === null) {
            return null;
        }
        $this->versions[$key][$row['task_revision']] ??= $this->destinations(json_decode($row['data'] ?? '', true) ?: [],
            $row['agent_id'], $this->tasks[$key]['machine']);
        return ($this->versions[$key][$row['task_revision']][$id]['key'] ?? null) === $current['key'] ? $key . '/' . $id : null;
    }

    /** Combine storage views without counting a multi-destination run or forecast slot twice. */
    public static function eventsFor(array $groups, string $selected): array
    {
        if ($selected !== self::ALL) {
            return $groups[$selected] ?? [];
        }
        $events = [];
        foreach ($groups as $group => $rows) {
            foreach ($rows as $row) {
                $id = $row['run'] ?? ($row['task'] . '@' . $row['start']);
                $events[$id] ??= $row;
                $events[$id]['groups'][] = $group;
            }
        }
        return $events;
    }

    public static function usesGroup(array $task, string $group): bool
    {
        return $group === self::ALL ? (bool) $task['groups'] : in_array($group, $task['groups'], true);
    }

    public function slowRuns(array $events): array
    {
        $this->loadSamples();
        $result = [];
        foreach ($this->samples as $types) {
            foreach ($types as $type => $sample) {
                $latest = $sample['runs'][0];
                if (!isset($events[$latest['id']]) || $sample['count'] < 4) {
                    continue;
                }
                $previous = array_slice($sample['runs'], 1);
                $typical = StorageSchedule::median(array_column($previous, 'duration_s'));
                if ($latest['duration_s'] < max($typical * 1.25, $typical + 300)) {
                    continue;
                }
                $run = $events[$latest['id']];
                $concurrent = [];
                foreach ($events as $other) {
                    if ($other['task'] !== $run['task'] && $other['start'] < $run['end'] && $other['end'] > $run['start']
                        && (!isset($run['groups']) || array_intersect($run['groups'], $other['groups']))) {
                        $concurrent[$other['task']] = true;
                    }
                }
                $result[] = ['run' => $run, 'type' => $type, 'duration' => $latest['duration_s'], 'typical' => $typical,
                    'bytes' => $latest['source_bytes'], 'typical_bytes' => StorageSchedule::median(array_filter(array_column($previous, 'source_bytes'), 'is_numeric')),
                    'others' => count($concurrent)];
            }
        }
        return $result;
    }

    /** Use the date of the morning that closes the night, including DST and finishes after noon. */
    public static function nights(array $events, DateTimeZone $zone, string $deadline, int $now): array
    {
        $today = (new DateTimeImmutable('@' . $now))->setTimezone($zone);
        $lastMorning = $today->setTime(12, 0);
        if ($lastMorning > $today) {
            $lastMorning = $lastMorning->modify('-1 day');
        }
        $first = $lastMorning->modify('-29 days')->format('Y-m-d');
        $last = $lastMorning->format('Y-m-d');
        $nights = [];
        foreach ($events as $run) {
            $local = (new DateTimeImmutable('@' . $run['start']))->setTimezone($zone);
            $hour = (int) $local->format('G');
            if ($hour >= 12 && $hour < 18) {
                continue;
            }
            $date = ($hour < 12 ? $local : $local->modify('+1 day'))->format('Y-m-d');
            if ($date < $first || $date > $last || ($nights[$date]['run']['end'] ?? 0) >= $run['end']) {
                continue;
            }
            [$h, $m] = array_map('intval', explode(':', $deadline));
            $nights[$date] = ['run' => $run, 'late' => $run['end'] > Schedule::toUtc($date, $h * 60 + $m, $zone)];
        }
        krsort($nights);
        return $nights;
    }
}
