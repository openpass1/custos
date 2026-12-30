<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;

/**
 * What the pages show: machines with their on-line state and every task with its resulting status (6.6), open
 * problems and soft marks. Computed on every request from a handful of queries, so it is never out of date.
 */
final class Board
{
    /** 6.6, most important first. "disabled" is the exception: a disabled task shows only running/paused above it. */
    public const ORDER = ['running', 'paused', 'error', 'missed', 'warning', 'anomaly', 'missed_offline', 'stale', 'ok', 'never', 'disabled'];

    /** @var array<string, array> agent id => agent row with name, online, fresh, running, queue */
    public array $agents = [];
    /** @var array<string, array> "agent_id/task_id" => task row with status, flags, next_at, problems, offline_slots */
    public array $tasks = [];
    /** @var list<array> open problems, errors first, newest first */
    public array $problems = [];

    private function __construct(public readonly int $now)
    {
    }

    public static function load(Db $db, Settings $settings, Monitor $monitor, int $now, ?string $agentId = null, bool $forPanel = true): self
    {
        $board = new self($now);
        $offlineAfter = $settings->int('offline_after_min');
        $fresh = $monitor->freshSeconds();
        $staleBefore = $now - max(1, $settings->int('stale_days')) * 86400;
        $respectSchedule = $settings->get('stale_policy') === 'schedule';
        $grace = $monitor->graceSeconds();
        $where = $agentId === null ? '' : ' WHERE a.id = ?';
        $params = $agentId === null ? [] : [$agentId];

        foreach ($db->all("SELECT a.*, g.name AS group_name FROM agents a LEFT JOIN agent_groups g ON g.id = a.group_id$where", $params) as $agent) {
            $agent['name'] = Agents::name($agent);
            // Task lists reuse the same bounded report across all rows on this machine.
            if (isset($agent['application_checks'])) {
                $agent['application_checks'] = json_decode($agent['application_checks'], true);
            }
            $agent['online'] = $agent['status'] !== 'pending' && Agents::isOnline($agent, $offlineAfter);
            $agent['fresh'] = $agent['last_heartbeat_at'] !== null && Time::unix($agent['last_heartbeat_at']) >= $now - $fresh;
            $running = json_decode((string) $agent['running'], true);
            $agent['running_task'] = $agent['fresh'] && is_array($running) ? ($running['task_id'] ?? null) : null;
            $agent['running_run'] = $agent['running_task'] === null ? null : ($running['run_id'] ?? null);
            $agent['paused_at'] = $agent['running_task'] === null ? null : Time::parseIso((string) ($running['paused_at'] ?? ''));
            $agent['queue_ids'] = $agent['fresh'] ? array_values(array_filter((array) json_decode((string) $agent['queue'], true), 'is_string')) : [];
            $board->agents[$agent['id']] = $agent;
        }

        $taskWhere = $agentId === null ? '' : ' AND t.agent_id = ?';
        foreach ($db->all("SELECT t.*,
                (SELECT MAX(r.finished_at) FROM runs r WHERE r.agent_id = t.agent_id AND r.task_id = t.id
                 AND r.started_at = t.last_success_at AND r.status IN ('success', 'warning')) AS success_finished_at
                FROM tasks t
                WHERE t.deleted = 0$taskWhere ORDER BY t.name", $params) as $task) {
            if (!isset($board->agents[$task['agent_id']])) {
                continue;
            }
            $data = json_decode($task['data'], true);
            $task['def'] = is_array($data) ? $data : [];
            $task['schedule'] = $task['def']['schedule'] ?? null;
            $task['problems'] = [];
            $task['offline_slots'] = [];
            $board->tasks[$task['agent_id'] . '/' . $task['id']] = $task;
        }

        $problemWhere = $agentId === null ? '' : ' AND p.agent_id = ?';
        foreach ($db->all(
            "SELECT p.* FROM problems p WHERE p.closed_at IS NULL$problemWhere ORDER BY p.kind = 'error' DESC, p.opened_at DESC",
            $params
        ) as $problem) {
            if (!isset($board->agents[$problem['agent_id']])) {
                continue;
            }
            $key = $problem['agent_id'] . '/' . $problem['task_id'];
            if (isset($board->tasks[$key])) {
                $board->tasks[$key]['problems'][$problem['kind']] = $problem;
            }
            $problem['agent'] = $board->agents[$problem['agent_id']];
            $problem['task_name'] = $board->tasks[$key]['name'] ?? null;
            $problem['time_zone'] = $board->agents[$problem['agent_id']]['time_zone'];
            $board->problems[] = $problem;
        }

        $slotWhere = $agentId === null ? '' : ' AND agent_id = ?';
        foreach ($db->all(
            "SELECT agent_id, task_id, slot_at FROM expected_slots WHERE result = 'missed_offline' AND closed_at IS NULL$slotWhere ORDER BY slot_at",
            $params
        ) as $slot) {
            $key = $slot['agent_id'] . '/' . $slot['task_id'];
            if (isset($board->tasks[$key])) {
                $board->tasks[$key]['offline_slots'][] = $slot['slot_at'];
            }
        }

        foreach ($board->tasks as $key => $task) {
            $board->tasks[$key] = $board->evaluate($task, $board->agents[$task['agent_id']], $staleBefore, $respectSchedule, $grace);
        }
        $board->applyAttempts($db, $agentId, $forPanel, $fresh);
        $board->applyInventory($db, $agentId);
        return $board;
    }

    /** A.4 contributes to the same status on every surface. Only the Panel needs the detailed receipts. */
    private function applyAttempts(Db $db, ?string $agentId, bool $forPanel, int $fresh): void
    {
        $attempts = [];
        foreach ($this->tasks as $key => $task) {
            if (!isset($task['def']['application'])) {
                continue;
            }
            $agent = $this->agents[$task['agent_id']];
            $check = ApplicationTasks::check($agent, $task);
            $attempt = $check['last_attempt'] ?? null;
            unset($check['last_attempt']);
            if ($forPanel) {
                $this->tasks[$key]['application_check'] = $check;
            }
            $issues = ApplicationTasks::copyIssues($check, $task);
            $this->tasks[$key]['copy_issues'] = $issues;
            if ($issues > 0) {
                $this->flag($key, 'warning');
            }
            if ($attempt === null) {
                continue;
            }
            // Only a fresh heartbeat for this task and run can establish that a backup is still running.
            $live = $agent['running_task'] === $task['id'];
            if (($live && $agent['running_run'] !== $attempt['run_id']) || (!$live && $attempt['status'] === 'running')) {
                continue;
            }
            // A finish can arrive ahead of the next heartbeat, including for the run still marked as running.
            $sameRun = $task['last_run_id'] === $attempt['run_id'];
            if (($sameRun && $attempt['status'] === 'running') || (!$sameRun && $task['last_run_at'] > $attempt['started_at'])) {
                continue;
            }
            $attempts[$key] = $attempt;
        }
        // A.5 can arrive before A.4. One lookup covers both ordinary and application tasks. Never infer an
        // abort from silence, and allow time for the first heartbeat before raising a warning.
        $where = $agentId === null ? '' : ' AND r.agent_id = ?';
        $seen = [];
        foreach ($db->all("SELECT r.id, r.agent_id, r.task_id, r.started_at, r.received_at
            FROM runs r JOIN tasks t ON t.agent_id = r.agent_id AND t.id = r.task_id AND t.revision = r.task_revision
            WHERE r.status = 'running' AND t.deleted = 0 AND (t.last_run_at IS NULL OR r.started_at > t.last_run_at)$where
            ORDER BY r.started_at DESC, r.received_at DESC, r.id DESC", $agentId === null ? [] : [$agentId]) as $run) {
            $key = $run['agent_id'] . '/' . $run['task_id'];
            if (!isset($this->tasks[$key]) || isset($seen[$key]) || $this->agents[$run['agent_id']]['running_task'] === $run['task_id']) {
                continue;
            }
            $seen[$key] = true;
            if (isset($attempts[$key]) && ($attempts[$key]['run_id'] === $run['id']
                || $attempts[$key]['started_at'] >= $run['started_at'])) {
                continue;
            }
            unset($attempts[$key]);
            $this->tasks[$key]['last_attempt_status'] = 'no_finish';
            $this->tasks[$key]['last_attempt_reported'] = false;
            if ($forPanel) {
                $this->tasks[$key]['unreported'] = ['id' => $run['id'], 'started_at' => $run['started_at']];
            }
            if (Time::unix($run['received_at']) < $this->now - $fresh) {
                $this->flag($key, 'warning');
            }
        }
        foreach ($attempts as $key => $attempt) {
            if ($forPanel) {
                $this->tasks[$key]['application_check']['last_attempt'] = $attempt;
            }
            $this->tasks[$key]['last_attempt_status'] = $attempt['status'];
            $this->tasks[$key]['last_attempt_reported'] = $this->tasks[$key]['last_run_id'] === $attempt['run_id'];
            $flag = match ($attempt['status']) {
                'aborted', 'warning' => 'warning',
                'error' => 'error',
                default => null,
            };
            if ($flag !== null) {
                $this->flag($key, $flag);
            }
        }
    }

    /** Older incomplete sets remain in the inventory. Only the newest observation per current location affects the board. */
    private function applyInventory(Db $db, ?string $agentId): void
    {
        $where = $agentId === null ? '' : ' AND s.agent_id = ?';
        $rows = $db->all("SELECT DISTINCT s.agent_id, s.task_id, s.destination_id, s.location_key
            FROM storage_sets s WHERE s.incomplete = 1 AND s.location_key IS NOT NULL$where
            AND NOT EXISTS (SELECT 1 FROM storage_sets newer
                WHERE newer.agent_id = s.agent_id AND newer.task_id = s.task_id AND newer.destination_id = s.destination_id
                    AND newer.location_key = s.location_key AND newer.set_time > s.set_time)", $agentId === null ? [] : [$agentId]);
        foreach ($rows as $row) {
            $key = $row['agent_id'] . '/' . $row['task_id'];
            $task = $this->tasks[$key] ?? null;
            if ($task === null || isset($task['def']['application'])) {
                continue;
            }
            foreach ($task['def']['destinations'] ?? [] as $destination) {
                if (is_array($destination) && strtolower((string) ($destination['id'] ?? '')) === $row['destination_id']
                    && StorageLocation::inventoryKey($destination) === $row['location_key']) {
                    $this->tasks[$key]['copy_issues'] = ($task['copy_issues'] ?? 0) + 1;
                    $this->flag($key, 'warning');
                    break;
                }
            }
        }
    }

    private function flag(string $key, string $flag): void
    {
        if (!in_array($flag, $this->tasks[$key]['flags'], true)) {
            $this->tasks[$key]['flags'][] = $flag;
            $this->tasks[$key]['status'] = self::pick($this->tasks[$key]['flags']);
        }
    }

    /** Status, active flags and the next expected start of one task. */
    private function evaluate(array $task, array $agent, int $staleBefore, bool $respectSchedule, int $grace): array
    {
        $watched = $agent['status'] === 'approved' && $task['enabled'] && Schedule::isExpected($task['schedule']);
        $flags = [];
        if ($agent['running_task'] === $task['id']) {
            $flags[] = $agent['state'] === 'paused' || $agent['paused_at'] !== null ? 'paused' : 'running';
        }
        if (!$task['enabled'] || $agent['status'] !== 'approved') {
            $flags[] = 'disabled';
        }
        // A failed last run is an error even when its problem was closed by disabling the task or the machine.
        if (isset($task['problems']['error']) || $task['last_result'] === 'error') {
            $flags[] = 'error';
        }
        if (isset($task['problems']['missed'])) {
            $flags[] = 'missed';
        }
        if ($task['last_result'] === 'warning' || $task['last_run_status'] === 'aborted') {
            $flags[] = 'warning';
        }
        if ($task['anomaly']) {
            $flags[] = 'anomaly';
        }
        if ($task['offline_slots'] !== []) {
            $flags[] = 'missed_offline';
        }
        $task['queued'] = in_array($task['id'], $agent['queue_ids'], true);
        $start = Time::unix($task['watch_from'] ?? $task['first_seen_at']);
        $last = $task['last_success_at'] === null ? null : Time::unix($task['last_success_at']);
        $task['age_limit_exceeded'] = $watched && ($last ?? $start) < $staleBefore;
        $stale = $task['age_limit_exceeded'];
        $task['waiting_for_slot'] = false;
        if ($respectSchedule && $watched && Schedule::hasSlots($task['schedule']) && ($stale || $last === null)) {
            // A successful run can start one minute early or cover a later slot (Monitor::runForSlot).
            // Anchor to the current schedule, even if an earlier revision had an old successful copy.
            $covered = $last === null ? $start : max($start, $last + 60,
                $task['success_finished_at'] === null ? $last : Time::unix($task['success_finished_at']));
            $expected = Schedule::next($task['schedule'], $agent['time_zone'], $covered);
            $task['waiting_for_slot'] = $expected !== null && $expected + $grace > $this->now;
            $stale = $stale && !$task['waiting_for_slot'] && !$task['queued'] && $agent['running_task'] !== $task['id'];
        }
        if ($stale) {
            $flags[] = 'stale';
        }
        $flags[] = $task['last_result'] === null ? 'never' : 'ok';

        $task['flags'] = $flags;
        $live = $agent['running_task'] === $task['id'] && $agent['running_run'] !== $task['last_run_id'];
        $task['last_attempt_status'] = $live ? 'running' : $task['last_run_status'];
        $task['last_attempt_reported'] = !$live && $task['last_run_id'] !== null;
        $task['status'] = self::pick($flags);
        $task['watched'] = $watched;
        $task['next_at'] = $watched ? Schedule::next($task['schedule'], $agent['time_zone'], $this->now) : null;
        return $task;
    }

    /** The resulting status from the active flags (6.6). */
    public static function pick(array $flags): string
    {
        foreach (['running', 'paused'] as $status) {
            if (in_array($status, $flags, true)) {
                return $status;
            }
        }
        if (in_array('disabled', $flags, true)) {
            return 'disabled';
        }
        foreach (self::ORDER as $status) {
            if (in_array($status, $flags, true)) {
                return $status;
            }
        }
        return 'never';
    }

    /** Tasks of one agent, in name order. */
    public function tasksOf(string $agentId): array
    {
        return array_values(array_filter($this->tasks, fn($t) => $t['agent_id'] === $agentId));
    }

    public function task(string $agentId, string $taskId): ?array
    {
        return $this->tasks[$agentId . '/' . $taskId] ?? null;
    }

    /**
     * Dashboard figures (7.1): machines and tasks of approved machines by status.
     *
     * @return array<string, int>
     */
    public function summary(): array
    {
        $s = ['agents' => 0, 'online' => 0, 'pending' => 0, 'disabled_agents' => 0,
              'ok' => 0, 'warning' => 0, 'error' => 0, 'missed' => 0, 'running' => 0, 'soft' => 0, 'tasks' => 0];
        foreach ($this->agents as $agent) {
            match ($agent['status']) {
                'pending' => $s['pending']++,
                'disabled' => $s['disabled_agents']++,
                default => null,
            };
            if ($agent['status'] !== 'pending') {
                $s['agents']++;
            }
            if ($agent['status'] === 'approved' && $agent['online']) {
                $s['online']++;
            }
        }
        foreach ($this->tasks as $task) {
            if ($this->agents[$task['agent_id']]['status'] !== 'approved' || $task['status'] === 'disabled') {
                continue;
            }
            $s['tasks']++;
            match ($task['status']) {
                'ok' => $s['ok']++,
                'warning', 'anomaly' => $s['warning']++,
                'error' => $s['error']++,
                'missed' => $s['missed']++,
                'running', 'paused' => $s['running']++,
                'missed_offline', 'stale' => $s['soft']++,
                default => null,
            };
        }
        return $s;
    }

    /**
     * Soft marks for the calm block under the problems (7.1): machines that were off at their slots, tasks without a
     * recent successful copy, anomalies and paused runs.
     *
     * @return array{offline: list<array{agent: array, tasks: list<array>}>, stale: list<array>, anomaly: list<array>, paused: list<array>}
     */
    public function softMarks(): array
    {
        $offline = [];
        $stale = $anomaly = $paused = [];
        foreach ($this->tasks as $task) {
            $agent = $this->agents[$task['agent_id']];
            if ($agent['status'] !== 'approved') {
                continue;
            }
            if (in_array('missed_offline', $task['flags'], true)) {
                $offline[$agent['id']]['agent'] = $agent;
                $offline[$agent['id']]['tasks'][] = $task;
            }
            if (in_array('stale', $task['flags'], true)) {
                $stale[] = $task + ['agent' => $agent];
            }
            if (in_array('anomaly', $task['flags'], true)) {
                $anomaly[] = $task + ['agent' => $agent];
            }
            if ($task['status'] === 'paused') {
                $paused[] = $task + ['agent' => $agent];
            }
        }
        return ['offline' => array_values($offline), 'stale' => $stale, 'anomaly' => $anomaly, 'paused' => $paused];
    }

    /**
     * Runs in progress (7.1): fresh agents that report a running or paused task, with the latest progress.
     *
     * @return list<array{agent: array, task: ?array, progress: ?array}>
     */
    public function running(Db $db): array
    {
        $result = [];
        foreach ($this->agents as $agent) {
            if ($agent['status'] !== 'approved' || $agent['running_task'] === null) {
                continue;
            }
            $progress = $db->one('SELECT * FROM run_progress WHERE agent_id = ? AND run_id = ?', [$agent['id'], (string) $agent['running_run']]);
            $result[] = ['agent' => $agent, 'task' => $this->task($agent['id'], $agent['running_task']), 'progress' => $progress];
        }
        usort($result, fn($a, $b) => strcmp($a['agent']['name'], $b['agent']['name']));
        return $result;
    }
}
