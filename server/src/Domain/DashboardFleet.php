<?php

declare(strict_types=1);

namespace Custos\Domain;

/** One row per approved machine. A machine may have both an incident and a quieter warning. */
final class DashboardFleet
{
    /** @var array<string, array> */
    public array $machines = [];
    public array $counts = ['' => 0, 'attention' => 0, 'watch' => 0];

    public function __construct(Board $board)
    {
        foreach ($board->agents as $id => $agent) {
            if ($agent['status'] !== 'approved') {
                continue;
            }
            $this->machines[$id] = [
                'name' => $agent['name'], 'online' => $agent['online'], 'running' => $agent['running_task'],
                'last_seen' => $agent['online'] ? null : $agent['last_heartbeat_at'],
                'last' => null, 'tasks' => [], 'problems' => [], 'marks' => [], 'flags' => [],
            ];
        }
        foreach ($board->problems as $problem) {
            $id = $problem['agent_id'];
            if (isset($this->machines[$id])) {
                // Do not include the full agent record (heartbeat, queue etc.) in the revision.
                unset($problem['agent']);
                $this->machines[$id]['problems'][] = $problem;
            }
        }
        foreach ($board->tasks as $task) {
            $id = $task['agent_id'];
            if (!isset($this->machines[$id])) {
                continue;
            }
            $row = &$this->machines[$id];
            $row['tasks'][$task['id']] = array_intersect_key($task, array_flip([
                'name', 'last_run_id', 'last_run_status', 'last_success_at', 'enabled', 'offline_slots',
                'last_attempt_status', 'last_attempt_reported', 'copy_issues',
            ]));
            if ($task['enabled'] && $task['last_success_at'] !== null && $task['last_success_at'] > $row['last']) {
                // Same definition as the wall screen. A backup with warnings also counts as a copy.
                $row['last'] = $task['last_success_at'];
            }
            $marks = array_intersect(['missed_offline', 'stale', 'anomaly', 'warning'], $task['flags']);
            if (!isset($task['problems']['error']) && in_array('error', $task['flags'], true)) {
                $marks[] = 'error';
            }
            if ($task['status'] === 'paused') {
                $marks[] = 'paused';
            }
            if ($marks !== [] && $task['enabled']) {
                $row['marks'][$task['id']] = array_values($marks);
            }
            unset($row);
        }
        foreach ($this->machines as $id => &$row) {
            $this->counts['']++;
            if ($row['problems'] !== []) {
                $row['flags'][] = 'attention';
                $this->counts['attention']++;
            }
            if ($row['marks'] !== [] || !$row['online']) {
                $row['flags'][] = 'watch';
                $this->counts['watch']++;
            }
            $row['zone'] = $board->agents[$id]['time_zone'];
            $row['rank'] = $row['problems'] !== [] ? 0 : ($row['flags'] !== [] ? 1 : 2);
        }
        unset($row);
        uasort($this->machines, static fn(array $a, array $b) => $a['rank'] <=> $b['rank'] ?: strnatcasecmp($a['name'], $b['name']));
    }
}
