<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Board;
use Custos\Domain\WallDisplay;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use Custos\Infra\Time;

/** Read-only wall screen. Web checks its separate token and allowed addresses for both endpoints. */
final class WallController extends Controller
{
    public const REFRESH_S = 30;
    private const LIST_LIMIT = 3;

    public function index(): Response
    {
        return $this->view->page('wall/index', [
            'parts' => $this->parts(),
            'refresh' => self::REFRESH_S,
            'serverName' => $this->serverName(),
        ]);
    }

    public function live(): Response
    {
        return Response::json(200, ['parts' => $this->parts()]);
    }

    private function serverName(): string
    {
        $settings = $this->app->settings();
        return $settings->int('wall_shared') === 1 ? 'CUSTOS' : self::publicText($settings->get('server_name'));
    }

    /** @return array<string, string> */
    private function parts(): array
    {
        $now = time();
        $board = $this->app->board(null, $now);
        $settings = $this->app->settings();
        $cronLast = $settings->get('cron_last_run');
        $shared = $settings->int('wall_shared') === 1;
        $taskName = fn(string $id, ?string $name): string => $shared
            ? $this->t('wall.task_alias', ['id' => WallDisplay::alias($id)])
            : (trim($name ?? '') === '' ? $this->t('runs.unknown_task') : self::publicText($name));
        $machines = $this->machines($board, $shared, $taskName);
        $soft = ['offline' => 0, 'stale' => 0, 'anomaly' => 0, 'aborted' => 0, 'copies' => 0, 'warning' => 0, 'error' => 0];
        foreach ($machines as $machine) {
            foreach ($machine['marks'] as $kind => $number) {
                $soft[$kind] += $number;
            }
        }
        $online = count(array_filter($machines, static fn(array $m) => $m['online']));
        $running = array_filter($machines, static fn(array $m) => $m['running_task'] !== null);
        $problems = [];
        foreach ($board->problems as $problem) {
            $id = $problem['agent_id'];
            if (!isset($machines[$id])) {
                continue;
            }
            $taskId = (string) $problem['task_id'];
            $task = $board->task($id, $taskId);
            $problems[] = [
                'key' => WallDisplay::alias((string) $problem['id']), 'kind' => $problem['kind'],
                'name' => $machines[$id]['name'], 'task' => $taskId === '' ? null : $taskName($taskId, $task['name'] ?? null),
                'success' => $task['last_success_at'] ?? null, 'opened' => $problem['opened_at'],
                'event' => $problem['last_slot_at'] ?? $problem['last_at'],
                'details' => $shared ? null : $problem,
            ];
        }
        $storage = $this->app->storage()->summary();
        foreach ($storage as $key => $row) {
            if ($row === null) {
                continue;
            }
            $storage[$key]['name'] = $machines[$row['agent_id']]['name'];
            $storage[$key]['location'] = $shared
                ? $this->t('wall.target_alias', ['id' => WallDisplay::alias($row['destination_id'])])
                : self::publicText(trim((string) $row['path']) !== '' ? $row['path'] : $this->t('wall.no_path'));
        }
        $results = ['ok' => 0, 'warning' => 0, 'error' => 0, 'cancelled' => 0];
        $db = $this->app->db();
        $destinations = WallDisplay::destinations($db, $board);
        foreach ($destinations['pages'] as $index => $page) {
            $task = $board->task($page['agent'], $page['task']);
            $destinations['pages'][$index]['title'] = $taskName($page['task'], $task['name']);
        }
        foreach ($db->all(
            "SELECT r.status, COUNT(*) AS n FROM runs r JOIN agents a ON a.id = r.agent_id AND a.status = 'approved'
             WHERE r.finished_at BETWEEN ? AND ? AND r.status IN ('success', 'warning', 'error', 'aborted') GROUP BY r.status",
            [Time::db($now - 86400), Time::db($now)]
        ) as $result) {
            $key = match ($result['status']) { 'success' => 'ok', 'aborted' => 'cancelled', default => $result['status'] };
            $results[$key] = (int) $result['n'];
        }

        return ['board' => $this->view->partial('wall/_board', [
            'mode' => $settings->get('wall_display_mode') === 'overview' ? 'overview' : 'overview_fleet',
            'seconds' => min(300, max(5, $settings->int('wall_interval_seconds'))),
            'updated' => Time::db($now),
            'serverName' => $this->serverName(),
            'days' => WallDisplay::days($this->app->analytics()->heatmap($now, $this->app->config->timezone(), 7)),
            'destinations' => $destinations,
            'cronLate' => $cronLast === '' || Time::unix($cronLast) < $now - DashboardController::CRON_LATE_S,
            'machines' => $machines,
            'online' => $online,
            'running' => $running,
            'soft' => $soft,
            'problems' => $problems,
            'spaceIncidents' => count(array_filter($problems, static fn(array $p) => $p['kind'] === 'space')),
            'results' => $results,
            'storage' => $storage,
            'limit' => self::LIST_LIMIT,
            'publicText' => self::publicText(...),
        ])];
    }

    /** Active fleet in stable display order, with at most one progress query for all running agents. */
    private function machines(Board $board, bool $shared, callable $taskName): array
    {
        $machines = [];
        $hasRunning = false;
        foreach ($board->agents as $id => $agent) {
            if ($agent['status'] !== 'approved') {
                continue;
            }
            if ($shared) {
                $agent['id'] = WallDisplay::alias($id);
                $agent['name'] = $this->t('wall.machine_alias', ['id' => $agent['id']]);
                $agent['group_name'] = '';
            } else {
                $agent['name'] = self::publicText($agent['name']);
                $agent['group_name'] = self::publicText((string) $agent['group_name']);
            }
            $agent['run_name'] = $agent['running_task'] === null ? null
                : $taskName($agent['running_task'], $board->task($id, $agent['running_task'])['name'] ?? null);
            $agent['paused'] = $agent['running_task'] !== null && ($agent['state'] === 'paused' || $agent['paused_at'] !== null);
            $agent['progress'] = null;
            $agent['task_count'] = 0;
            $agent['marks'] = [];
            $agent['incident_count'] = 0;
            $agent['first_problem'] = null;
            $agent['last_success'] = null;
            $machines[$id] = $agent;
            $hasRunning = $hasRunning || $agent['running_task'] !== null;
        }
        foreach ($board->tasks as $task) {
            $id = $task['agent_id'];
            if (!isset($machines[$id])) {
                continue;
            }
            // An offline miss is counted once per machine, as on the dashboard. Other marks count affected tasks.
            if (in_array('missed_offline', $task['flags'], true)) {
                $machines[$id]['marks']['offline'] = 1;
            }
            foreach (['stale', 'anomaly'] as $kind) {
                if (in_array($kind, $task['flags'], true)) {
                    $machines[$id]['marks'][$kind] = ($machines[$id]['marks'][$kind] ?? 0) + 1;
                }
            }
            if (!$task['enabled']) {
                continue;
            }
            if (!empty($task['copy_issues'])) {
                $machines[$id]['marks']['copies'] = ($machines[$id]['marks']['copies'] ?? 0) + $task['copy_issues'];
            }
            if ($task['last_attempt_status'] === 'aborted') {
                $machines[$id]['marks']['aborted'] = ($machines[$id]['marks']['aborted'] ?? 0) + 1;
            } elseif (empty($task['copy_issues']) && in_array('warning', $task['flags'], true)) {
                $machines[$id]['marks']['warning'] = ($machines[$id]['marks']['warning'] ?? 0) + 1;
            }
            if (!isset($task['problems']['error']) && in_array('error', $task['flags'], true)) {
                $machines[$id]['marks']['error'] = ($machines[$id]['marks']['error'] ?? 0) + 1;
            }
            $machines[$id]['task_count']++;
            if ($task['last_success_at'] !== null && ($machines[$id]['last_success'] === null || $task['last_success_at'] > $machines[$id]['last_success'])) {
                $machines[$id]['last_success'] = $task['last_success_at'];
            }
        }
        foreach ($board->problems as $problem) {
            if (isset($machines[$problem['agent_id']])) {
                $machines[$problem['agent_id']]['incident_count']++;
                $machines[$problem['agent_id']]['first_problem'] ??= $problem['kind'];
            }
        }
        if ($hasRunning) {
            foreach ($this->app->db()->all('SELECT agent_id, run_id, percent, eta_s, updated_at FROM run_progress') as $progress) {
                $id = $progress['agent_id'];
                if (isset($machines[$id]) && $machines[$id]['running_run'] === $progress['run_id']) {
                    $progress['age'] = max(0, $board->now - Time::unix($progress['updated_at']));
                    $progress['stale'] = !$machines[$id]['paused'] && $progress['age'] >= self::REFRESH_S * 2;
                    $machines[$id]['progress'] = $progress;
                }
            }
        }
        uasort($machines, static fn(array $a, array $b) => strnatcasecmp($a['name'], $b['name']) ?: strcmp($a['id'], $b['id']));
        return $machines;
    }

    /** Keep addresses identifiable on the operator display without showing URI credentials or query tokens. */
    private static function publicText(string $text): string
    {
        return preg_replace_callback('~\b([a-z][a-z0-9+.-]*://)[^\s<>"\']+~i', static function (array $match): string {
            $uri = parse_url($match[0]);
            if (empty($uri['host'])) {
                return $match[1] . '…';
            }
            $port = isset($uri['port']) ? ':' . $uri['port'] : '';
            return $match[1] . $uri['host'] . $port . ($uri['path'] ?? '');
        }, $text) ?? '';
    }
}
