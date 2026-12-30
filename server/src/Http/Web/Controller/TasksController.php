<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Agents;
use Custos\Domain\ApplicationTasks;
use Custos\Domain\Commands;
use Custos\Domain\Reports;
use Custos\Domain\TaskDiff;
use Custos\Domain\TaskEdits;
use Custos\Domain\TaskForm;
use Custos\Domain\Workspace;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use Custos\Infra\Time;

/**
 * The list of all tasks, the task page (7.4), commands for a task, the task editor (7.5) and the version history with
 * differences and "return this version" (7.4).
 */
final class TasksController extends Controller
{
    public const SLOT_DAYS = 30;
    /** The task page refreshes its live parts this often (seconds). */
    public const REFRESH_S = 10;

    /** Groups of the task list, in the order of the list; the first five are the parts of the dashboard tile. */
    public const LIST_GROUPS = ['bad', 'warning', 'running', 'other', 'ok', 'disabled'];

    /** Commands of the task page and what they need: an edit is refused by an agent that does not allow remote edits. */
    private const COMMANDS = ['test' => 'task.test', 'run' => 'task.run', 'stop' => 'task.stop', 'pause' => 'task.pause', 'resume' => 'task.resume',
                              'enable' => 'task.enable', 'disable' => 'task.disable', 'delete' => 'task.delete', 'analyze' => ApplicationTasks::ANALYZE];

    /**
     * All tasks of all machines in one list (the "Tasks" tile of the dashboard), in the same groups as the tile: errors
     * and missed runs first, then warnings, running, others, fine, and the disabled ones last. Machines that wait for
     * approval are left out, as on the machine list.
     */
    public function index(): Response
    {
        $board = $this->app->board();
        $rank = array_flip(self::LIST_GROUPS);
        $rows = [];
        $counts = array_fill_keys(['', ...self::LIST_GROUPS], 0);
        foreach ($board->tasks as $task) {
            $agent = $board->agents[$task['agent_id']];
            if ($agent['status'] === 'pending') {
                continue;
            }
            $task['group'] = self::listGroup($task, $agent);
            $task['agent'] = $agent;
            $rows[] = $task;
            $counts['']++;
            $counts[$task['group']]++;
        }
        usort($rows, fn($a, $b) => [$rank[$a['group']], mb_strtolower($a['agent']['name']), mb_strtolower($a['name'])]
            <=> [$rank[$b['group']], mb_strtolower($b['agent']['name']), mb_strtolower($b['name'])]);
        return $this->render('tasks/index', [
            'section' => 'agents',
            'agents' => $board->agents,
            'tasks' => $rows,
            'counts' => $counts,
            'hasAgents' => $board->agents !== [],
            'live' => AgentsController::REFRESH_LIST_S,
        ], $this->t('tasks.list.title'));
    }

    /** The group of a task in the list, by the same rule as the dashboard tile (Board::summary). */
    public static function listGroup(array $task, array $agent): string
    {
        if ($agent['status'] !== 'approved' || $task['status'] === 'disabled') {
            return 'disabled';
        }
        return match ($task['status']) {
            'ok' => 'ok',
            'warning', 'anomaly' => 'warning',
            'error', 'missed' => 'bad',
            'running', 'paused' => 'running',
            default => 'other',
        };
    }

    public function show(string $agentId, string $taskId): Response
    {
        $agentId = strtolower($agentId);
        $taskId = strtolower($taskId);
        $board = $this->app->board($agentId);
        $agent = $board->agents[$agentId] ?? null;
        $task = $agent === null ? null : $board->task($agentId, $taskId);
        $db = $this->app->db();
        if ($task === null) {
            // A deleted task is still shown, with its history.
            $row = $agent === null ? null : $this->app->tasks()->find($agentId, $taskId);
            if ($row === null) {
                // A task created on the site that the agent has not reported yet.
                $pending = $agent === null ? null : $this->app->taskEdits()->pending($agent, $taskId);
                if ($pending === null) {
                    return $this->notFound();
                }
                $def = $pending['data']['task'] ?? [];
                $row = ['id' => $taskId, 'agent_id' => $agentId, 'name' => (string) ($def['name'] ?? ''), 'enabled' => (int) !empty($def['enabled']),
                        'revision' => 0, 'updated_at' => null, 'updated_by' => null, 'deleted' => 0, 'last_run_id' => null,
                        'last_run_status' => null, 'last_run_at' => null, 'last_success_at' => null, 'first_seen_at' => null,
                        'watch_from' => null, 'data' => json_encode($def), 'new' => true];
            }
            $task = $row + ['def' => json_decode($row['data'], true) ?: [], 'status' => 'disabled', 'flags' => [], 'next_at' => null,
                            'problems' => [], 'offline_slots' => [], 'queued' => false, 'watched' => false];
        }
        $chart = $this->app->analytics()->taskChart($agentId, $taskId, time());
        $workspace = new Workspace($db);
        $application = isset($task['def']['application'], $agent['workspace']);
        $check = $task['application_check'] ?? null;
        $sftp = in_array('sftp', array_column((array) ($task['def']['destinations'] ?? []), 'kind'), true);
        $access = Workspace::protectedTask($task) || $application || $sftp ? $workspace->access($agent, (int) $this->user()['id']) : null;
        $runs = $db->all(
            'SELECT r.*, ? AS task_name FROM runs r WHERE r.agent_id = ? AND r.task_id = ?
             ORDER BY ' . Reports::LATEST_SQL . ' LIMIT 20',
            [$task['name'], $agentId, $taskId]
        );
        foreach ($runs as $i => $run) {
            $runs[$i]['display_status'] = $this->app->monitor()->runStatus($run, $agent, $board->now);
        }
        return $this->render('tasks/show', [
            'section' => 'agents',
            'agent' => $agent,
            'task' => $task,
            'chart' => $chart,
            'check' => $check,
            'copyRuns' => $this->copyRuns($task, $check),
            'workspace' => $access,
            'databasePlan' => Workspace::databaseTask($task)
                ? $workspace->databasePlan($agentId, $taskId, (int) $this->user()['id'], $access) : null,
            'applicationPlan' => $application
                ? $workspace->applicationPlan($agentId, $taskId, (int) $this->user()['id'], $access) : null,
            'siblings' => $board->tasksOf($agentId),
            // The second run can arrive while the task page is open.
            'scripts' => ['vendor/chart.umd.min.js'],
            'problems' => $db->all(
                'SELECT * FROM problems WHERE agent_id = ? AND task_id = ? ORDER BY closed_at IS NULL DESC, opened_at DESC LIMIT 20',
                [$agentId, $taskId]
            ),
            'slots' => $db->all(
                'SELECT s.slot_at, s.kind, s.result, s.closed_at, s.closed_by, r.id AS run_id, c.id AS closed_run_id
                 FROM expected_slots s
                 LEFT JOIN runs r ON r.id = s.run_id AND r.agent_id = s.agent_id AND r.task_id = s.task_id
                 LEFT JOIN runs c ON c.id = s.closed_run_id AND c.agent_id = s.agent_id AND c.task_id = s.task_id
                 WHERE s.agent_id = ? AND s.task_id = ? AND s.slot_at >= ? ORDER BY s.slot_at DESC LIMIT 200',
                [$agentId, $taskId, Time::db(time() - self::SLOT_DAYS * 86400)]
            ),
            'runs' => $runs,
            'progress' => $agent['running_task'] === $taskId
                ? $db->one('SELECT * FROM run_progress WHERE agent_id = ? AND run_id = ?', [$agentId, (string) $agent['running_run']])
                : null,
            'commands' => $this->app->commands()->forTask($agentId, $taskId),
            'pending' => $this->app->taskEdits()->pending($agent, $taskId),
            'templateLink' => $this->app->templates()->linkOf($agentId, $taskId),
            'versionCount' => (int) $db->value('SELECT COUNT(*) FROM task_versions WHERE agent_id = ? AND task_id = ?', [$agentId, $taskId]),
            'live' => self::REFRESH_S,
        ], $task['name'] . ' · ' . Agents::name($agent));
    }

    /** The last verified copy can predate the 20 visible runs. Only link reports for this exact task. */
    private function copyRuns(array $task, ?array $check): array
    {
        $destinations = $check['destinations'] ?? [];
        $ids = array_unique(array_filter([$check['last_attempt']['run_id'] ?? null,
            ...array_column($destinations, 'run_id'), ...array_column($destinations, 'verified_run_id')]));
        if ($ids === []) {
            return [];
        }
        // A crash can leave only a start record. Its report would still say "running" for a completed attempt.
        $finished = isset($check['last_attempt']) && $check['last_attempt']['status'] !== 'running' ? $check['last_attempt']['run_id'] : '';
        $marks = implode(',', array_fill(0, count($ids), '?'));
        $rows = $this->app->db()->all(
            "SELECT id, started_at FROM runs WHERE agent_id = ? AND task_id = ? AND task_revision = ?
                AND (id <> ? OR finished_at IS NOT NULL) AND id IN ($marks)",
            [$task['agent_id'], $task['id'], $task['revision'], $finished, ...$ids]
        );
        return array_column($rows, 'started_at', 'id');
    }

    /** Run, stop, pause, resume, enable, disable, delete or recheck: a command to the agent (A.4). */
    public function command(string $agentId, string $taskId, string $action): Response
    {
        [$agent, $task] = $this->load($agentId, $taskId);
        if ($agent === null || $task === null) {
            return $this->notFound();
        }
        if (\Custos\Domain\Workspace::protectedTask($task)) {
            return Response::text($this->t('workspace.denied'), 403);
        }
        $kind = self::COMMANDS[$action];
        $agentUrl = '/agents/' . $agent['id'];
        $back = match ($this->post('back')) {
            'tasks' => '/tasks',
            'agent' => $agentUrl,
            default => $agentUrl . '/tasks/' . $task['id'],
        };
        if ($error = $this->refusal($agent, $kind)) {
            $this->session->flash('error', $error);
            return $this->redirect($back);
        }
        $payload = ['task_id' => $task['id']];
        if ($kind === 'task.test') {
            $payload = \Custos\Domain\TaskTests::payload($agent, $task);
            if ($payload === null || (string) $payload['task_revision'] !== $this->post('task_revision')
                || array_diff(array_keys($this->request->post), ['_csrf', 'task_revision'])
                || $this->app->taskEdits()->pending($agent, $task['id']) !== null) {
                $this->session->flash('error', $this->t('task.test.changed'));
                return $this->redirect($back);
            }
        }
        if ($kind === ApplicationTasks::ANALYZE
            || ($kind === 'task.run' && (ApplicationTasks::protectedTask($task) || $this->post('plan_id') !== ''))) {
            $payload = ApplicationTasks::payload($agent, $task, $kind);
            if ($payload === null || (string) $payload['task_revision'] !== $this->post('task_revision')
                || $payload['plan_id'] !== $this->post('plan_id')
                || array_diff(array_keys($this->request->post), ['_csrf', 'back', 'task_revision', 'plan_id'])) {
                $this->session->flash('error', $this->t('application.denied'));
                return $this->redirect($back);
            }
        } elseif (in_array($kind, Commands::REVISION_CONTROLS, true)) {
            if ((string) $task['revision'] !== $this->post('base_revision')
                || array_diff(array_keys($this->request->post), ['_csrf', 'back', 'base_revision'])) {
                $this->session->flash('error', $this->t('commands.error.task_changed'));
                return $this->redirect($back);
            }
            $payload['base_revision'] = (int) $task['revision'];
        }
        try {
            $this->app->commands()->queue($agent['id'], $kind, $payload, $this->user());
        } catch (\DomainException $e) {
            $this->session->flash('error', $this->t($e->getMessage()));
            return $this->redirect($back);
        }
        $this->audit('command', 'agent', $agent['id'], ['name' => Agents::name($agent), 'command' => $kind, 'task' => $task['name']]
            + (isset($payload['plan_id']) || isset($payload['base_revision']) ? $payload : []));
        $this->session->flash('info', $this->t('commands.flash.queued', ['command' => $this->t('command.' . $kind), 'task' => $task['name']]));
        return $this->redirect($action === 'delete' && $back !== '/tasks' ? $agentUrl : $back);
    }

    public function edit(string $agentId, string $taskId): Response
    {
        $agent = $this->app->agents()->find($agentId);
        $current = $agent === null ? null : $this->app->taskEdits()->current($agent, strtolower($taskId));
        if ($current === null) {
            return $this->notFound();
        }
        if (isset($current['task']['application']) || \Custos\Domain\Workspace::protectedDefinition($current['task'])) {
            $this->session->flash('error', $this->t('application.local'));
            return $this->redirect('/agents/' . $agent['id'] . '/tasks/' . $current['task']['id']);
        }
        return $this->editor($agent, $current['task'], [], $current['pending'], false);
    }

    public function save(string $agentId, string $taskId): Response
    {
        $agent = $this->app->agents()->find($agentId);
        $taskId = strtolower($taskId);
        $current = $agent === null ? null : $this->app->taskEdits()->current($agent, $taskId);
        if ($current === null) {
            return $this->notFound();
        }
        if ($error = $this->refusal($agent, 'task.upsert', $current['task'])) {
            $this->session->flash('error', $error);
            return $this->redirect('/agents/' . $agent['id'] . '/tasks/' . $taskId . '/edit');
        }
        if ($this->post('_base_revision') !== (string) $current['task']['revision']) {
            $this->session->flash('error', $this->t('commands.error.task_changed'));
            return $this->redirect('/agents/' . $agent['id'] . '/tasks/' . $taskId . '/edit');
        }
        $form = TaskForm::parse($current['task'], $this->request->post, TaskEdits::credentials($agent),
            withoutCloud: Agents::withoutCloud($agent), pathShortening: TaskForm::supportsPathShortening($agent));
        if (!$form->valid()) {
            return $this->editor($agent, $form->view, $form->errors, $current['pending'], false, 422);
        }
        $base = (int) $current['task']['revision'];
        try {
            $this->queueEdit($agent, $taskId, fn() => $this->app->taskEdits()->save($agent, $form, $base, $this->user()));
        } catch (\DomainException $e) {
            $this->session->flash('error', $this->t($e->getMessage()));
            return $this->redirect('/agents/' . $agent['id'] . '/tasks/' . $taskId . '/edit');
        }
        $this->audit('task.save', 'agent', $agent['id'], ['name' => Agents::name($agent), 'task' => $form->view['name'], 'base_revision' => $base]);
        $this->session->flash('info', $this->t('task_form.flash.saved'));
        return $this->redirect('/agents/' . $agent['id'] . '/tasks/' . $taskId);
    }

    /** A new task, or a copy of an existing one (?from=task id). */
    public function create(string $agentId): Response
    {
        $agent = $this->app->agents()->find($agentId);
        if ($agent === null) {
            return $this->notFound();
        }
        $task = TaskForm::defaults($agent);
        $from = strtolower($this->query('from'));
        if ($from !== '') {
            $current = $this->app->taskEdits()->current($agent, $from);
            if ($current === null) {
                return $this->notFound();
            }
            if (isset($current['task']['application']) || \Custos\Domain\Workspace::protectedDefinition($current['task'])) {
                $this->session->flash('error', $this->t('application.local'));
                return $this->redirect('/agents/' . $agent['id'] . '/tasks/' . $current['task']['id']);
            }
            $task = TaskForm::copy($current['task'], $this->t('task_form.copy_name', ['name' => (string) ($current['task']['name'] ?? '')]));
        }
        return $this->editor($agent, $task, [], null, true);
    }

    public function store(string $agentId): Response
    {
        $agent = $this->app->agents()->find($agentId);
        if ($agent === null) {
            return $this->notFound();
        }
        // The new task travels in the form, so that a copy keeps the fields this editor does not show.
        $base = self::decodeBase($this->post('_base')) ?? TaskForm::defaults($agent);
        if ($error = $this->refusal($agent, 'task.upsert', $base)) {
            $this->session->flash('error', $error);
            return $this->redirect('/agents/' . $agent['id']);
        }
        if ($this->app->tasks()->find($agent['id'], (string) $base['id']) !== null) {
            $base['id'] = TaskForm::defaults()['id'];
        }
        $form = TaskForm::parse($base, $this->request->post, TaskEdits::credentials($agent),
            withoutCloud: Agents::withoutCloud($agent), pathShortening: TaskForm::supportsPathShortening($agent));
        if (!$form->valid()) {
            return $this->editor($agent, $form->view, $form->errors, null, true, 422);
        }
        try {
            $this->app->taskEdits()->save($agent, $form, 0, $this->user());
        } catch (\DomainException $e) {
            $this->session->flash('error', $this->t($e->getMessage()));
            return $this->redirect('/agents/' . $agent['id']);
        }
        $this->audit('task.create', 'agent', $agent['id'], ['name' => Agents::name($agent), 'task' => $form->view['name']]);
        $this->session->flash('info', $this->t('task_form.flash.created'));
        return $this->redirect('/agents/' . $agent['id'] . '/tasks/' . $base['id']);
    }

    /** Version history (7.4) with the differences of one version from the one before. */
    public function versions(string $agentId, string $taskId): Response
    {
        [$agent, $task] = $this->load($agentId, $taskId);
        if ($agent === null || $task === null) {
            return $this->notFound();
        }
        $edits = $this->app->taskEdits();
        $versions = $edits->versions($agent['id'], $task['id']);
        $selected = ctype_digit($this->query('rev')) ? (int) $this->query('rev') : (int) ($versions[0]['revision'] ?? 0);
        $version = $versions === [] ? null : $edits->version($agent['id'], $task['id'], $selected);
        return $this->render('tasks/versions', [
            'section' => 'agents',
            'agent' => $agent,
            'task' => $task,
            'versions' => $versions,
            'version' => $version,
            'diff' => $version === null || $version['previous'] === null ? null : TaskDiff::compare($version['previous'], $version['task']),
            'refusal' => ApplicationTasks::protectedTask($task) ? $this->t('application.local')
                : $this->refusal($agent, 'task.upsert', $version['task'] ?? []),
        ], $this->t('versions.title', ['name' => $task['name']]));
    }

    public function restore(string $agentId, string $taskId, string $revision): Response
    {
        [$agent, $task] = $this->load($agentId, $taskId);
        if ($agent === null || $task === null) {
            return $this->notFound();
        }
        $back = '/agents/' . $agent['id'] . '/tasks/' . $task['id'];
        if ($error = $this->refusal($agent, 'task.upsert', json_decode($task['data'], true) ?: [])) {
            $this->session->flash('error', $error);
            return $this->redirect($back . '/versions');
        }
        try {
            $result = $this->queueEdit($agent, $task['id'],
                fn() => $this->app->taskEdits()->restore($agent, $task['id'], (int) $revision, $this->user()));
        } catch (\DomainException $e) {
            $this->session->flash('error', $this->t($e->getMessage()));
            return $this->redirect($back . '/versions', ['rev' => $revision]);
        } catch (\InvalidArgumentException) {
            return $this->notFound();
        }
        if ($result['command'] === null) {
            $this->session->flash('error', $this->t('versions.error.credentials'));
            return $this->redirect($back . '/versions', ['rev' => $revision]);
        }
        $this->audit('task.restore', 'agent', $agent['id'], ['name' => Agents::name($agent), 'task' => $task['name'], 'revision' => (int) $revision]);
        $this->session->flash('info', $this->t('versions.flash.restored', ['revision' => (int) $revision]));
        return $this->redirect($back);
    }

    // ---- helpers ----

    /** Never rebase an open form onto a later import or guess the result of an edit already on the machine. */
    private function queueEdit(array $agent, string $taskId, callable $queue): mixed
    {
        return $this->app->db()->transaction(function () use ($agent, $taskId, $queue) {
            $current = $this->app->db()->one('SELECT * FROM agents WHERE id = ? FOR UPDATE', [$agent['id']]);
            $task = $this->app->tasks()->find($agent['id'], $taskId);
            $pending = $this->app->taskEdits()->pending($agent, $taskId);
            $base = (int) ($task['revision'] ?? 0);
            if ($current === null || $current['status'] !== 'approved' || TaskEdits::remoteEditOff($current)
                || $current['credentials'] !== $agent['credentials'] || $current['edition'] !== $agent['edition']
                || ($task === null && $pending === null) || !empty($task['deleted']) || $this->post('_base_revision') !== (string) $base) {
                throw new \DomainException('commands.error.task_changed');
            }
            if ($pending !== null && ($pending['status'] !== 'queued' || ($pending['data']['base_revision'] ?? null) !== $base)) {
                throw new \DomainException('commands.error.task_sync');
            }
            return $queue();
        });
    }

    /** @return array{0: ?array, 1: ?array} the agent and its task (deleted tasks included) */
    private function load(string $agentId, string $taskId): array
    {
        $agent = $this->app->agents()->find($agentId);
        $task = $agent === null ? null : $this->app->tasks()->find($agent['id'], strtolower($taskId));
        return [$agent, $task];
    }

    /** Why a command cannot be sent to this machine now, or null. */
    private function refusal(array $agent, string $kind, array $task = []): ?string
    {
        if ($agent['status'] !== 'approved') {
            return $this->t('commands.error.not_approved');
        }
        if (in_array($kind, Commands::EDITS, true) && TaskEdits::remoteEditOff($agent)) {
            return $this->t('commands.error.remote_edit_off');
        }
        if (($error = TaskForm::editError($task, $agent['edition'] ?? '')) !== null) {
            return $this->t($error);
        }
        return null;
    }

    private function editor(array $agent, array $task, array $errors, ?array $pending, bool $isNew, int $status = 200): Response
    {
        $refusal = $this->refusal($agent, 'task.upsert', $task);
        return $this->render('tasks/edit', [
            'section' => 'agents',
            'scripts' => $refusal === null ? ['task-filters.js'] : [],
            'agent' => $agent,
            'task' => $task,
            'errors' => $errors,
            'pending' => $pending,
            'isNew' => $isNew,
            'workspace' => isset($agent['workspace'])
                ? (new \Custos\Domain\Workspace($this->app->db()))->access($agent, (int) $this->user()['id']) : null,
            'readOnly' => $refusal !== null,
            'refusal' => $refusal,
            'credentials' => TaskEdits::credentials($agent),
            'action' => $isNew ? '/agents/' . $agent['id'] . '/tasks/new' : '/agents/' . $agent['id'] . '/tasks/' . $task['id'] . '/edit',
            'base' => $isNew ? self::encodeBase($task) : null,
        ], $isNew ? $this->t('task_form.title.new') : $this->t('task_form.title.edit', ['name' => (string) ($task['name'] ?? '')]), $status);
    }

    /** A task carried through the form as base64 JSON (it holds no secrets: those never are in a task object). */
    public static function encodeBase(array $task): string
    {
        return base64_encode(json_encode(TaskEdits::object(TaskForm::clean($task)), JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES));
    }

    public static function decodeBase(string $value): ?array
    {
        $json = base64_decode($value, true);
        if ($json === false || $json === '') {
            return null;
        }
        $task = TaskEdits::decode($json);
        if (!is_string($task['id'] ?? null) || !preg_match('/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/', $task['id'])) {
            return null;
        }
        return $task;
    }
}
