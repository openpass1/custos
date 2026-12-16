<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Agents;
use Custos\Domain\Workspace;
use Custos\Domain\WorkspaceProtocol;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use Custos\Http\Web\Session;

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
            return Response::text($this->t('workspace.https'), 403);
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
        $tasks = [];
        if ($access['rights']['run']) {
            foreach ($this->app->db()->all('SELECT id, name, data FROM tasks WHERE agent_id = ? AND deleted = 0 ORDER BY name', [$id]) as $task) {
                if ((json_decode($task['data'], true)['workspace_helper'] ?? null) === true) {
                    $tasks[] = $task;
                }
            }
        }
        $title = $this->t('workspace.title');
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
        ], $title . ' · ' . Agents::name($agent));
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
            || (in_array($action, ['grant', 'release'], true) ? !$access['owner'] : !Workspace::allowed($access['rights'], $action))) {
            return $this->deny($id);
        }
        $id = $agent['id'];
        $back = '/agents/' . $id . '/workspace';
        $form = $this->request->post;
        unset($form['_csrf'], $form['current']);
        if (array_filter($form, 'is_string') !== $form || !mb_check_encoding($form, 'UTF-8')) {
            return Response::text($this->t('workspace.invalid'), 422);
        }
        if (in_array($action, ['grant', 'release'], true) || in_array($action, WorkspaceProtocol::CONFIRM, true)) {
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
            return $this->redirect($back, ['operation' => $command]);
        } catch (\DomainException $e) {
            if ($e->getMessage() === 'workspace.denied') {
                return $this->deny($id);
            }
            $this->session->flash('error', $this->t($e->getMessage()));
            return $this->redirect($back);
        }
    }
}
