<?php

declare(strict_types=1);

namespace Custos\Domain;

/** One row per approved machine. A machine may have both an incident and a quieter warning. */
final class DashboardFleet
{
    /** @var array<string, array> */
    public array $machines = [];
    public array $counts = ['' => 0, 'attention' => 0, 'watch' => 0];
    public array $groups = [];

    public function __construct(Board $board)
    {
        foreach ($board->agents as $id => $agent) {
            if ($agent['status'] !== 'approved') {
                continue;
            }
            $group = $agent['group_id'] ?? 'none';
            $this->groups[$group] = $agent['group_name'] ?? '';
            $this->machines[$id] = [
                'group' => $group, 'group_name' => $agent['group_name'] ?? '',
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
                'name', 'last_run_id', 'last_run_available', 'last_run_status', 'last_success_at', 'enabled', 'offline_slots',
                'last_attempt_status', 'last_attempt_reported', 'copy_issues',
                'last_run_at', 'status', 'queued', 'next_at', 'waiting_for_slot',
            ]));
            $row['tasks'][$task['id']]['overdue'] = (bool) array_intersect(['missed', 'missed_offline', 'stale'], $task['flags']);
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
        }
        unset($row);
        natcasesort($this->groups);
        // Urgent incidents have their own ranked list. Keep the table in a predictable order across polls.
        uksort($this->machines, fn(string $a, string $b) => strnatcasecmp($this->machines[$a]['name'], $this->machines[$b]['name']) ?: strcmp($a, $b));
    }

    /** A single pass over the existing history. Group totals use the same local days and result order. */
    public function totals(array $heatmap): array
    {
        $totals = ['' => $heatmap['total']];
        if (count($this->groups) < 2) {
            return $totals;
        }
        foreach ($heatmap['rows'] as $row) {
            $group = $this->machines[$row['agent']['id']]['group'] ?? null;
            if ($group === null) {
                continue;
            }
            foreach ($row['cells'] as $day => $cell) {
                $totals[$group][$day] ??= ['worst' => null, 'counts' => []];
                foreach ($cell['counts'] as $result => $n) {
                    $totals[$group][$day]['counts'][$result] = ($totals[$group][$day]['counts'][$result] ?? 0) + $n;
                }
            }
        }
        foreach ($totals as $id => &$days) {
            if ($id === '') {
                continue;
            }
            foreach ($days as &$day) {
                $day['worst'] = Analytics::worst($day['counts']);
            }
            unset($day);
        }
        unset($days);
        return $totals;
    }

    /** Rank current incidents independently of the heat map and the result of a later retry. */
    public function urgent(): array
    {
        $issues = [];
        foreach ($this->machines as $id => $machine) {
            foreach ($machine['problems'] as $p) {
                $task = $machine['tasks'][$p['task_id']] ?? null;
                $failure = in_array($p['kind'], ['error', 'missed'], true);
                $issues[] = [
                    'problem' => $p, 'name' => $machine['name'], 'agent_id' => $id, 'task' => $task,
                    'rank' => !$failure ? 2 : ($p['kind'] === 'missed' || $task === null || $task['last_success_at'] === null
                        || $task['overdue'] ? 0 : 1),
                ];
            }
        }
        usort($issues, static fn(array $a, array $b) => $a['rank'] <=> $b['rank']
            ?: strcmp($b['problem']['last_at'], $a['problem']['last_at']) ?: $a['problem']['id'] <=> $b['problem']['id']);
        return $issues;
    }
}
