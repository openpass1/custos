<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Agents;
use Custos\Domain\Tasks;
use Custos\Domain\Workspace;
use Custos\Domain\WorkspaceApplication;
use Custos\Domain\WorkspaceCloud;
use Custos\Domain\WorkspaceDatabase;
use Custos\Domain\WorkspaceProtocol;
use Custos\Domain\WorkspaceSftp;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use Custos\Http\Web\Session;
use Custos\Infra\Time;

final class WorkspaceController extends Controller
{
    public function show(string $id): Response
    {
        $agent = $this->app->agents()->find($id);
        $userId = (int) $this->user()['id'];
        $workspace = new Workspace($this->app->db());
        $access = $agent ? $workspace->access($agent, $userId) : null;
        if (!$access) {
            return $this->deny($id);
        }
        if (!Session::secureCookie($this->request, $this->app->config->url())) {
            // Only a user who passed the machine-specific access check may see the return link.
            $response = $this->render('agents/workspace-https', [
                'section' => 'agents',
                'machineId' => $agent['id'],
            ], $this->t('workspace.title'), 403);
            $response->headers['Cache-Control'] = 'no-store';
            return $response;
        }
        if ($this->query('helper') === 'prepare') {
            return $access['rights']['helper'] ? $this->prepare($agent, $access) : $this->deny($id);
        }
        $id = $agent['id'];
        $op = null;
        $history = $workspace->history($id, $userId, $access);
        $selected = $this->query('operation');
        if ($selected !== '') {
            $op = $workspace->operation($id, $userId, $access, $selected);
            if (!$op) {
                return $this->notFound();
            }
        }
        $application = $op && $op['kind'] === 'workspace.application';
        $cloud = $op && $op['kind'] === 'workspace.cloud';
        $sftp = $op && $op['kind'] === 'workspace.sftp';
        $sftpTargets = [];
        if ($sftp) {
            $byTask = [];
            $targets = $op['result']['sftp']['targets'] ?? (isset($op['payload']['sftp']['task_id']) ? [$op['payload']['sftp']] : []);
            foreach ($targets as $target) {
                $taskId = $target['task_id'];
                $task = $byTask[$taskId] ??= $this->app->tasks()->find($id, $taskId);
                if ($destination = WorkspaceSftp::destination($task, $target)) {
                    $sftpTargets[] = ['target' => $target, 'name' => $task['name'], 'destination' => $destination];
                }
            }
        }
        $tasks = $databaseTasks = [];
        if (!$application && !$cloud && !$sftp && ($access['rights']['run'] || $access['rights']['database'])) {
            foreach ($this->app->db()->all('SELECT id, name, data, revision, last_run_id, last_run_status, last_run_at,
                ' . Tasks::RUN_AVAILABLE_SQL . ' AS last_run_available
                FROM tasks t WHERE t.agent_id = ? AND t.deleted = 0 ORDER BY t.name', [$id]) as $task) {
                if ($access['rights']['run'] && (json_decode($task['data'], true)['workspace_helper'] ?? null) === true) {
                    $tasks[] = $task;
                } elseif ($access['rights']['database'] && Workspace::databaseTask($task)) {
                    $databaseTasks[$task['id']] = $task;
                }
            }
        }
        $database = $op && $op['kind'] === 'workspace.database';
        $applicationTask = null;
        $canEditApplication = false;
        $applicationTemplate = $previousName = null;
        if ($application && $op['action'] === 'appplan' && !in_array($op['status'], ['queued', 'delivered'], true)
            && isset($op['workspace_parent'])) {
            $parent = $workspace->operation($id, $userId, $access, $op['workspace_parent']);
            $canEditApplication = $parent && $parent['expires_at'] > Time::now();
            $discovery = $parent['result']['application']['discovery'] ?? [];
            $input = $op['payload']['application'];
            $applicationTemplate = array_column($discovery['templates'] ?? [], 'name', 'id')[$input['template_id']] ?? null;
            $previousName = array_column($discovery['tasks'] ?? [], 'name', 'id')[$input['replace_id'] ?? ''] ?? null;
        }
        if ($application && $op['action'] === 'appsave' && isset($op['result']['application']['task_id'])) {
            $applicationTask = $this->app->tasks()->find($id, $op['result']['application']['task_id']);
        }
        $edit = $this->query('edit');
        $draft = null;
        if ($edit !== '') {
            $plan = $workspace->operation($id, $userId, $access, $edit);
            if (!$op || !$plan || $plan['action'] !== ($application ? 'appplan' : 'dbplan')
                || $plan['workspace_parent'] !== $op['id']) {
                return $this->notFound();
            }
            $draft = $plan['payload'][$application ? 'application' : 'database'];
        }
        $fresh = $agent['last_heartbeat_at'] && Time::unix($agent['last_heartbeat_at']) >= time() - $this->app->monitor()->freshSeconds();
        $title = $this->t(match (true) {
            $application => 'workspace.app_title',
            $database => 'workspace.db_title',
            $cloud => 'workspace.cloud_title',
            $sftp => 'workspace.sftp_title',
            default => 'workspace.title',
        });
        $response = $this->render('agents/workspace', [
            'section' => 'agents',
            'live' => 5,
            'agent' => $agent,
            'online' => Agents::isOnline($agent, $this->app->settings()->int('offline_after_min')),
            'access' => $access,
            'rights' => $access['rights'],
            'delegates' => $access['owner'] && $access['caps'] ? $workspace->delegates($id, $access['revision']) : [],
            'operation' => $op,
            'history' => $history,
            'tasks' => $tasks,
            'database' => $database,
            'application' => $application,
            'cloud' => $cloud,
            'sftp' => $sftp,
            'sftpTargets' => $sftpTargets,
            'applicationTask' => $applicationTask,
            'canEditApplication' => $canEditApplication,
            'applicationTemplate' => $applicationTemplate,
            'previousName' => $previousName,
            'focusTask' => $draft['replace_id'] ?? $this->query('task'),
            'scripts' => match (true) {
                $application => ['workspace-application.js'],
                $database => ['workspace-database.js'],
                $cloud => ['workspace-cloud.js'],
                default => [],
            },
            'databaseTasks' => $databaseTasks,
            'draft' => $draft,
            'runningTask' => $fresh ? (json_decode($agent['running'] ?? 'null', true)['task_id'] ?? null) : null,
            'queuedTasks' => $fresh ? (json_decode($agent['queue'] ?? '[]', true) ?? []) : [],
            'title' => $title,
        ], $title . ' · ' . Agents::name($agent));
        $response->headers['Cache-Control'] = 'no-store';
        return $response;
    }

    /** A local validation error returns the draft just once, without the password or session storage. */
    private function prepare(array $agent, array $access, array $form = [], ?string $error = null): Response
    {
        $response = $this->render('agents/workspace-prepare', [
            'section' => 'agents',
            'scripts' => ['workspace-helper.js'],
            'agent' => $agent,
            'revision' => $access['revision'],
            'form' => $form,
            'error' => $error,
        ], $this->t('workspace.add') . ' · ' . Agents::name($agent), $error === null ? 200 : 422);
        $response->headers['Cache-Control'] = 'no-store';
        return $response;
    }

    private function deny(string $id): Response
    {
        if (!$this->request->isLive()) {
            $this->audit('workspace.denied', 'agent', $id);
        }
        return Response::text($this->t('workspace.denied'), 403);
    }

    public function command(string $id, string $action): Response
    {
        $agent = $this->app->agents()->find($id);
        $actor = $this->user();
        $workspace = new Workspace($this->app->db());
        $access = $agent ? $workspace->access($agent, (int) $actor['id']) : null;
        if (!$access || !Session::secureCookie($this->request, $this->app->config->url())
            || ($action === 'dbdelete' ? (!$access['owner'] || !$access['rights']['database'])
                : (in_array($action, ['grant', 'release'], true) ? !$access['owner'] : !Workspace::allowed($access['rights'], $action)))) {
            return $this->deny($id);
        }
        $id = $agent['id'];
        $back = '/agents/' . $id . '/workspace';
        $form = $this->request->post;
        unset($form['_csrf'], $form['current']);
        $lists = match ($action) {
            'dbtrial' => ['ids'],
            'dbplan' => ['ids', 'destinations'],
            default => [],
        };
        foreach ($form as $key => $value) {
            if (in_array($key, $lists, true)
                    ? !is_array($value) || !array_is_list($value) || array_filter($value, 'is_string') !== $value
                    : !is_string($value)) {
                return Response::text($this->t('workspace.invalid'), 422);
            }
        }
        if (!mb_check_encoding($form, 'UTF-8')) {
            return Response::text($this->t('workspace.invalid'), 422);
        }
        if (in_array($action, ['grant', 'release', 'dbdelete'], true) || in_array($action, WorkspaceProtocol::CONFIRM, true)) {
            $audit = $this->app->audit();
            if ($audit->recentFailures($this->request->ip, $actor['login'], AuthController::FAILURE_WINDOW_MIN) >= AuthController::MAX_FAILURES) {
                return Response::text($this->t('login.too_many', ['minutes' => AuthController::FAILURE_WINDOW_MIN]), 429);
            }
            if (!password_verify($this->post('current'), $actor['password_hash'])) {
                $this->audit('login.failed', 'user', (string) $actor['id']);
                return Response::text($this->t('profile.error.current'), 403);
            }
        }
        try {
            if ($action === 'dbdelete') {
                $taskId = $form['task_id'] ?? '';
                if (!preg_match(WorkspaceProtocol::UUID, $taskId) || !ctype_digit($form['task_revision'] ?? '')
                    || array_diff(array_keys($form), ['revision', 'task_id', 'task_revision'])) {
                    throw new \DomainException('workspace.db_invalid');
                }
                $command = $this->app->db()->transaction(function () use ($id, $form, $taskId, $actor, $workspace) {
                    $agent = $this->app->db()->one('SELECT * FROM agents WHERE id = ? FOR UPDATE', [$id]);
                    $access = $agent ? $workspace->access($agent, (int) $actor['id'], true) : null;
                    if (empty($access['owner']) || !$access['rights']['database'] || $access['epoch'] !== (int) $actor['auth_epoch']
                        || $access['revision'] !== ($form['revision'] ?? '')) {
                        throw new \DomainException('workspace.denied');
                    }
                    return $this->app->commands()->queue($id, 'task.delete', [
                        'task_id' => $taskId, 'workspace_database' => true, 'task_revision' => (int) $form['task_revision'],
                    ], $actor);
                });
                $this->audit('workspace.command', 'agent', $id, ['action' => $action, 'operation' => $command, 'task_id' => $taskId]);
                $this->session->flash('info', $this->t('workspace.db_delete_queued'));
                return $this->redirect('/agents/' . $id . '/tasks/' . $taskId);
            }
            if ($action === 'release') {
                $workspace->release($id, $actor);
                $this->audit('workspace.release', 'agent', $id);
                $this->session->flash('info', $this->t('workspace.released'));
                return $this->redirect('/agents/' . $id);
            }
            if ($action === 'grant') {
                $rights = array_intersect(Workspace::RIGHTS, array_keys($form));
                if (array_diff(array_keys($form), ['user_id', 'revision', ...Workspace::RIGHTS])
                    || array_filter($rights, fn($right) => $form[$right] !== '1') || !ctype_digit($form['user_id'] ?? '')) {
                    throw new \DomainException('workspace.invalid');
                }
                $workspace->grant($id, $actor, $form['revision'] ?? '', (int) $form['user_id'], $rights);
                $this->audit('workspace.grant', 'agent', $id, ['user_id' => (int) $form['user_id'], 'rights' => array_values($rights)]);
                $this->session->flash('info', $this->t('workspace.granted'));
                return $this->redirect($back);
            }
            $command = $workspace->queue($id, $actor, $action, $form);
            $this->audit('workspace.command', 'agent', $id, ['action' => $action, 'operation' => $command]);
            // A task shortcut can open its comparison row. Only the agent's discovery supplies selectable tasks.
            $focus = $this->query('task');
            $params = $action === 'appdiscover' && preg_match(WorkspaceProtocol::UUID, $focus) ? ['task' => $focus] : [];
            return $this->redirect($back, ['operation' => $command] + $params);
        } catch (\DomainException $e) {
            if ($e->getMessage() === 'workspace.denied') {
                return $this->deny($id);
            }
            if ($action === 'prepare' && ($e->getMessage() === 'workspace.invalid' || str_starts_with($e->getMessage(), 'workspace.scope_'))) {
                return $this->prepare($agent, $access, $form, $this->t($e->getMessage(), ['line' => $e->getCode()]));
            }
            $this->session->flash('error', $this->t($e->getMessage()));
            if (in_array($action, [...WorkspaceDatabase::ACTIONS, ...WorkspaceApplication::ACTIONS, ...WorkspaceCloud::ACTIONS,
                    ...WorkspaceSftp::ACTIONS], true) && isset($form['parent'])
                && $workspace->operation($id, (int) $actor['id'], $access, $form['parent'])) {
                return $this->redirect($back, ['operation' => $form['parent']]);
            }
            return $this->redirect($back);
        }
    }
}
