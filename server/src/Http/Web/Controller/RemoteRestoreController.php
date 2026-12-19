<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Agents;
use Custos\Domain\ApplicationTasks;
use Custos\Domain\RemoteRestore;
use Custos\Domain\RestoreExport;
use Custos\Domain\TaskEdits;
use Custos\Domain\Workspace;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use Custos\Http\Web\Session;

final class RemoteRestoreController extends Controller
{
    public function show(string $agentId, string $taskId): Response
    {
        [$agent, $task] = $this->load($agentId, $taskId);
        if ($task === null) {
            return $this->notFound();
        }
        $restore = new RemoteRestore($this->app->db());
        $list = $restore->latest($agent['id'], $task['id'], RemoteRestore::LIST);
        $current = $restore->currentJob($agent['id'], $task['id']);
        $secureOwner = $this->secureOwner();
        $export = $secureOwner && $current['job'] !== null
            ? (new RestoreExport($this->app->db()))->latest($agent['id'], $task['id'], $current['job']['job_id']) : null;
        $definition = json_decode($task['data'], true) ?: [];
        $destinations = [];
        foreach ($definition['destinations'] ?? [] as $index => $destination) {
            if (isset($destination['id'])) {
                $destinations[strtolower($destination['id'])] = $index + 1;
            }
        }
        if ($list && Workspace::databaseTask($task)) {
            // Protected task snapshots omit destination paths. Match the ordinal from the signed run report.
            foreach ($this->app->db()->all(
                'SELECT d.destination_id, d.set_name FROM run_destinations d JOIN runs r ON r.id = d.run_id
                 WHERE r.agent_id = ? AND r.task_id = ? AND d.set_name IS NOT NULL ORDER BY r.started_at DESC LIMIT 200',
                [$agent['id'], $task['id']]
            ) as $row) {
                if (preg_match('/\A#[1-4]\z/', $row['set_name'])) {
                    $destinations[$row['destination_id']] ??= $row['set_name'];
                }
            }
        }
        return $this->render('tasks/backup-restore', [
            'section' => 'agents',
            'live' => 5,
            'agent' => $agent,
            'task' => $task,
            'list' => $list,
            'listData' => RemoteRestore::data($list),
            'destinations' => $destinations,
            'secureOwner' => $secureOwner,
            'export' => $export,
            'exportApproval' => $secureOwner ? (RestoreExport::payload($agent, $task, $current, (int) $this->user()['id'])['approval'] ?? null) : null,
        ] + $current, $this->t('restore.title'));
    }

    private function secureOwner(): bool
    {
        return $this->user()['workspace_owner'] && Session::secureCookie($this->request, $this->app->config->url());
    }

    public function command(string $agentId, string $taskId, string $action): Response
    {
        if ($action === 'export') {
            if (!$this->secureOwner() || array_diff(array_keys($this->request->post), ['_csrf', 'job_id', 'approval', 'current'])) {
                return Response::text($this->t('restore.error.export_denied'), 403);
            }
            $actor = $this->user();
            if ($this->app->audit()->recentFailures($this->request->ip, $actor['login'], AuthController::FAILURE_WINDOW_MIN) >= AuthController::MAX_FAILURES) {
                return Response::text($this->t('login.too_many', ['minutes' => AuthController::FAILURE_WINDOW_MIN]), 429);
            }
            if (!password_verify($this->post('current'), $actor['password_hash'])) {
                $this->audit('login.failed', 'user', (string) $actor['id']);
                return Response::text($this->t('profile.error.current'), 403);
            }
        }
        return $this->app->db()->transaction(fn() => $this->queueCommand($agentId, $taskId, $action));
    }

    private function queueCommand(string $agentId, string $taskId, string $action): Response
    {
        // Serialize the active-job check and enqueue for this agent across concurrent web requests.
        $agent = $this->app->db()->one('SELECT * FROM agents WHERE id = ? FOR UPDATE', [strtolower($agentId)]);
        [, $task] = $this->loadTask($agent, $taskId);
        if ($task === null) {
            return $this->notFound();
        }
        $agentId = $agent['id'];
        $taskId = $task['id'];
        $back = '/agents/' . $agentId . '/tasks/' . $taskId . '/backup-restore';
        if (TaskEdits::remoteEditOff($agent)) {
            return Response::text($this->t('restore.remote_off'), 403);
        }
        $kind = 'restore.' . $action;
        $payload = ['task_id' => $taskId];
        $restore = new RemoteRestore($this->app->db());
        if ($kind === RemoteRestore::EXPORT) {
            $export = new RestoreExport($this->app->db());
            if (!$export->queue($agent, $task, $this->user(), $this->post('job_id'), $this->post('approval'))) {
                return $this->refuse($back, 'restore.error.export_denied');
            }
            $this->audit('command', 'agent', $agentId, ['name' => Agents::name($agent), 'command' => $kind,
                'task_id' => $taskId, 'job_id' => $this->post('job_id')]);
            return $this->redirect($back);
        }
        if ($kind === RemoteRestore::START) {
            $list = $restore->latest($agentId, $taskId, RemoteRestore::LIST);
            $set = $list !== null && $list['id'] === $this->post('list_id') ? (RemoteRestore::data($list)['sets'][$this->post('set')] ?? null) : null;
            if ($set === null) {
                return $this->refuse($back, 'restore.invalid_set');
            }
            if ($restore->currentJob($agentId, $taskId)['active']) {
                return $this->refuse($back, 'restore.active');
            }
            $payload += ['set_run_id' => $set['set_run_id'], 'destination_id' => $set['destination_id']];
        } elseif ($kind === RemoteRestore::STATUS || $kind === RemoteRestore::STOP) {
            $current = $restore->currentJob($agentId, $taskId);
            $start = $current['start'];
            if (!$current['active'] || $start['id'] !== $this->post('job_id')) {
                return $this->refuse($back, 'restore.invalid_job');
            }
            if ($start['status'] === 'queued') {
                if ($kind !== RemoteRestore::STOP || !$this->app->commands()->cancel($agentId, $start['id'])) {
                    return $this->refuse($back, 'restore.refresh');
                }
                $this->audit('command.cancel', 'agent', $agentId, ['name' => Agents::name($agent), 'command' => RemoteRestore::START, 'task' => $task['name']]);
                return $this->redirect($back);
            }
            if ($start['status'] !== 'done' || (RemoteRestore::data($start)['job']['job_id'] ?? null) !== $start['id']) {
                return $this->refuse($back, 'restore.refresh');
            }
            $payload['job_id'] = $start['id'];
        }

        $this->app->commands()->queue($agentId, $kind, $payload, $this->user());
        $this->audit('command', 'agent', $agentId, ['name' => Agents::name($agent), 'command' => $kind, 'task' => $task['name']] + $payload);
        return $this->redirect($back);
    }

    private function load(string $agentId, string $taskId): array
    {
        return $this->loadTask($this->app->agents()->find($agentId), $taskId);
    }

    private function loadTask(?array $agent, string $taskId): array
    {
        $task = $agent !== null && Agents::canRemoteRestore($agent) ? $this->app->tasks()->find($agent['id'], strtolower($taskId)) : null;
        if (Workspace::databaseTask($task)) {
            $access = (new Workspace($this->app->db()))->access($agent, (int) $this->user()['id']);
            return [$agent, $agent['workspace_managed'] && !empty($access['owner']) && $access['rights']['database'] && !$task['deleted'] ? $task : null];
        }
        return [$agent, $task !== null && empty($task['deleted']) && !ApplicationTasks::protectedTask($task) ? $task : null];
    }

    private function refuse(string $back, string $key): Response
    {
        $this->session->flash('error', $this->t($key));
        return $this->redirect($back);
    }
}
