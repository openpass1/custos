<?php
/**
 * @var array $agent from the board @var array $task from the board @var list<array> $problems @var list<array> $slots
 * @var list<array> $runs @var ?array $progress @var list<array> $commands @var ?array $pending @var ?array $templateLink
 * @var int $versionCount @var list<array> $chart @var ?array $check @var array<string, string> $copyRuns
 *
 * The live parts stay on the page even before the agent confirms a new task, so its first reports can fill them.
 */
use Custos\Domain\ApplicationTasks;
use Custos\Domain\TaskEdits;
use Custos\Domain\TaskForm;
use Custos\Domain\Templates;

$def = $task['def'];
$application = isset($def['application']);
$localRestore = ApplicationTasks::hasLocalRestoreGuide($def);
$taskUrl = '/agents/' . $agent['id'] . '/tasks/' . $task['id'];
$isNew = !empty($task['new']);
$approved = $agent['status'] === 'approved';
$showRetention = ordinary_controls($agent) && !$application && !\Custos\Domain\Workspace::protectedDefinition($def)
    && $approved && !$isNew && empty($task['deleted']);
$editable = ordinary_controls($agent) && !TaskEdits::remoteEditOff($agent);
$canSave = $editable && TaskForm::editError($def, $agent['edition'] ?? '') === null;
$running = in_array($task['status'], ['running', 'paused'], true);
// A button that sends a command to the task, with a question first when given.
$command = function (string $action, string $class, string $iconName, ?string $confirm = null) use ($task, $taskUrl, $check): string {
    return '<form method="post" action="' . e(url($taskUrl . '/' . $action)) . '"' . ($confirm === null ? '' : ' data-confirm="' . e($confirm) . '"') . '>'
        . csrf_field() . task_control_fields($action, $task, $check) . '<button type="submit"' . ($class === '' ? '' : ' class="' . e($class) . '"') . '>' . icon($iconName)
        . e(t('task.action.' . $action)) . '</button></form>';
};
?>
<div data-part="head">
<div class="crumbs">
    <a href="<?= e(url('/agents')) ?>" data-list-return><?= e(t('agents.title')) ?></a> ›
    <a href="<?= e(url('/agents/' . $agent['id'])) ?>"><?= e($agent['name']) ?></a> ·
    <a href="<?= e(url('/tasks')) ?>" data-list-return><?= e(t('tasks.list.link')) ?></a>
    <?php $others = array_filter($siblings, static fn($s) => $s['id'] !== $task['id']); ?>
    <?php if ($others !== []): ?>
        <details class="dropdown fleet-picker">
            <summary><?= e(t('tasks.siblings')) ?><?= icon('chevron') ?></summary>
            <div class="dropdown-menu">
                <?php foreach ($others as $sibling): ?>
                    <a class="menu-item" href="<?= e(url('/agents/' . $agent['id'] . '/tasks/' . $sibling['id'])) ?>">
                        <?= e($sibling['name']) ?><?= badge($sibling['status'], task_status_label($sibling)) ?>
                    </a>
                <?php endforeach ?>
            </div>
        </details>
    <?php endif ?>
</div>
<div class="page-head">
    <h1><?= e($task['name']) ?> <?= badge($task['status'], task_status_label($task)) ?>
        <?php foreach (array_diff($task['flags'], [$task['status'], 'ok', 'never', 'disabled']) as $flag): ?><?= badge($flag) ?><?php endforeach ?>
        <?php if (!empty($task['deleted'])): ?><?= badge('deleted', t('tasks.deleted')) ?><?php endif ?>
    </h1>
    <?php if (\Custos\Domain\Workspace::databaseTask($task) && empty($task['deleted'])): ?>
        <?php if (!empty($workspace['rights']['database'])): ?>
            <div class="page-tools">
                <?php if ($workspace['rights']['run_database']): ?>
                    <a class="button-link" href="<?= e(url('/agents/' . $agent['id'] . '/workspace')) ?>#database-<?= e($task['id']) ?>">
                        <?= icon($running ? 'stop' : 'play') ?><?= e(t($running ? 'workspace.action.dbstop' : 'workspace.action.dbrun')) ?>
                    </a>
                <?php endif ?>
                <?php if ($workspace['owner'] && \Custos\Domain\Agents::canRemoteRestore($agent)): ?>
                    <a class="button-link" href="<?= e(url($taskUrl . '/backup-restore')) ?>"><?= icon('restore') ?><?= e(t('workspace.db_restore')) ?></a>
                <?php endif ?>
            </div>
        <?php endif ?>
    <?php elseif (($def['workspace_helper'] ?? null) === true && !empty($workspace['rights']['run']) && empty($task['deleted'])): ?>
        <a class="button-link" href="<?= e(url('/agents/' . $agent['id'] . '/workspace')) ?>#helper-<?= e($task['id']) ?>"><?= icon('server') ?><?= e(t('workspace.tasks')) ?></a>
    <?php elseif ($approved && ordinary_controls($agent) && empty($task['deleted']) && !ApplicationTasks::localOnly($task)): ?>
        <div class="page-tools">
            <?php if (!$isNew): ?>
                <?php if ($running): ?>
                    <?= $task['status'] === 'paused' ? $command('resume', '', 'play') : $command('pause', 'secondary', 'pause') ?>
                    <?= $command('stop', 'danger', 'stop', t('task.confirm.stop')) ?>
                <?php elseif (!$task['queued'] && (!$application || ApplicationTasks::canRun($agent, $check))): ?>
                    <?= $command('run', '', 'play') ?>
                <?php endif ?>
            <?php endif ?>
            <?php if (!$application): ?>
                <a class="button-link" href="<?= e(url($taskUrl . '/edit')) ?>"><?= icon($canSave ? 'pencil' : 'sliders') ?><?= e(t($canSave ? 'task.action.edit' : 'task.action.view')) ?></a>
                <?php if (!$isNew): ?>
                    <?php if (\Custos\Domain\Agents::canRemoteRestore($agent)): ?>
                        <a class="button-link" href="<?= e(url($taskUrl . '/backup-restore')) ?>"><?= icon('restore') ?><?= e(t('restore.title')) ?></a>
                    <?php endif ?>
                    <details class="dropdown">
                        <summary><?= e(t('common.more')) ?><?= icon('chevron') ?></summary>
                        <div class="dropdown-menu">
                            <?php if ($editable): ?>
                                <?= !empty($def['enabled']) ? $command('disable', 'menu-item', 'power', t('task.confirm.disable')) : $command('enable', 'menu-item', 'power') ?>
                            <?php endif ?>
                            <?php if ($canSave): ?>
                                <a class="menu-item" href="<?= e(url('/agents/' . $agent['id'] . '/tasks/new', ['from' => $task['id']])) ?>"><?= icon('copy') ?><?= e(t('task.action.clone')) ?></a>
                            <?php endif ?>
                            <?php if (Templates::sourceError($def) === null): ?>
                                <a class="menu-item" href="<?= e(url('/templates/new', ['agent' => $agent['id'], 'task' => $task['id']])) ?>"><?= icon('template') ?><?= e(t('task.action.template')) ?></a>
                            <?php endif ?>
                            <?php if ($versionCount > 0): ?>
                                <a class="menu-item" href="<?= e(url($taskUrl . '/versions')) ?>"><?= icon('clock') ?><?= e(t('task.action.history')) ?></a>
                            <?php endif ?>
                            <?php if ($editable): ?>
                                <div class="menu-sep"></div>
                                <?= $command('delete', 'menu-item danger', 'trash', t('task.confirm.delete', ['name' => $task['name']])) ?>
                            <?php endif ?>
                        </div>
                    </details>
                <?php endif ?>
            <?php endif ?>
        </div>
    <?php endif ?>
    <p class="page-meta">
        <span><?= e(task_summary($def, $check, $agent, includeRetention: !$showRetention)) ?></span>
        <?php if (!$running && $progress === null && $task['next_at'] !== null): ?><span><?= e(t('task.meta.next', ['time' => fmt_unix($task['next_at'])])) ?></span><?php endif ?>
    </p>
    <?php if ($showRetention): ?>
        <?php include __DIR__ . '/_retention.php' ?>
    <?php endif ?>
</div>

<?php if (!$application && $pending !== null): ?>
    <div class="alert alert-info"><?= e(t($isNew ? 'task.pending.new' : 'task.pending', [
        'time' => fmt_time($pending['created_at']), 'by' => (string) $pending['created_by_login'],
    ])) ?> <?= badge($pending['status']) ?></div>
<?php endif ?>
<?php if (!$application && $templateLink !== null): ?>
    <p class="note"><?= e(t('task.template', ['name' => $templateLink['name'], 'revision' => (int) $templateLink['template_revision']])) ?>
        <?= badge($templateLink['command_status'] ?? 'unconfirmed') ?>
        <?php if ((int) $templateLink['template_revision'] < (int) $templateLink['revision']): ?><?= badge('warning', t('task.template.outdated', ['revision' => (int) $templateLink['revision']])) ?><?php endif ?>
        <a href="<?= e(url('/templates/' . $templateLink['id'])) ?>"><?= e(t('task.template.open')) ?></a></p>
<?php endif ?>
</div>

<div class="columns" data-part="state">
    <section class="panel">
        <h2><?= e(t('task.state')) ?></h2>
        <dl class="props">
            <dt><?= e(t('tasks.col.schedule')) ?></dt><dd><?= e(schedule_label($def['schedule'] ?? null)) ?>
                <span class="note">(<?= e(t('task.agent_time', ['zone' => $agent['time_zone']])) ?>)</span></dd>
            <dt><?= e(t('tasks.col.next')) ?></dt>
            <dd><?= e(isset($def['workspace_database']) && $task['next_at'] !== null
                ? fmt_local(gmdate('Y-m-d H:i:s', $task['next_at']), $agent['time_zone']) . ' (' . $agent['time_zone'] . ')'
                : fmt_unix($task['next_at'])) ?><?= $task['queued'] ? ' · ' . e(t('tasks.queued')) : '' ?></dd>
            <?php if ($task['next_at'] !== null && !$isNew && $pending === null): ?>
                <dt><?= e(t('task.preview')) ?></dt>
                <dd>
                    <details id="schedule-preview">
                        <summary><?= e(t('task.preview.times', ['zone' => $agent['time_zone']])) ?></summary>
                        <?php $nextSlot = $task['next_at']; ?>
                        <ol>
                            <?php for ($i = 0; $i < 3 && $nextSlot !== null; $i++): ?>
                                <li><?= e(fmt_local(gmdate('Y-m-d H:i:s', $nextSlot), $agent['time_zone'])) ?></li>
                                <?php $nextSlot = \Custos\Domain\Schedule::next($task['schedule'], $agent['time_zone'], $nextSlot); ?>
                            <?php endfor ?>
                        </ol>
                        <small class="note"><?= e(t('task.preview.hint')) ?></small>
                    </details>
                </dd>
            <?php endif ?>
            <dt><?= e(t('tasks.col.last_run')) ?></dt>
            <dd><?php if (isset($check['last_attempt'])): ?>
                    <?= application_attempt_link($task, $check['last_attempt']) ?>
                <?php elseif (isset($task['unreported'])): ?>
                    <a href="<?= e(url('/runs/' . $task['unreported']['id'])) ?>"><?= e(fmt_time($task['unreported']['started_at'])) ?></a>
                    <?= badge('no_finish') ?>
                <?php elseif ($task['last_run_id'] !== null): ?>
                    <a href="<?= e(url('/runs/' . $task['last_run_id'])) ?>"><?= badge($task['last_run_status']) ?></a> <?= e(fmt_time($task['last_run_at'])) ?>
                <?php else: ?><?= e(t('tasks.never')) ?><?php endif ?></dd>
            <dt><?= e(t('tasks.col.last_success')) ?></dt>
            <dd>
                <?= e(fmt_time($task['last_success_at'])) ?>
                <?php if (!empty($task['age_limit_exceeded']) && $task['last_success_at'] !== null && !empty($task['waiting_for_slot']) && $task['status'] === 'ok'): ?>
                    <span class="note"><?= e(t('schedule.on_time')) ?></span>
                <?php endif ?>
            </dd>
            <dt><?= e(t('task.watched')) ?></dt>
            <dd><?= e($task['watched'] ? t('task.watched.since', ['time' => fmt_time($task['watch_from'] ?? $task['first_seen_at'])]) : t('task.watched.no')) ?></dd>
            <dt><?= e(t('tasks.col.revision')) ?></dt>
            <dd><?= (int) $task['revision'] ?> · <?= e(fmt_time($task['updated_at'])) ?> · <?= e((string) $task['updated_by']) ?>
                <?php if ($versionCount > 0): ?>· <a href="<?= e(url($taskUrl . '/versions')) ?>"><?= e(t('task.versions', ['n' => $versionCount])) ?></a><?php endif ?></dd>
        </dl>
        <p><a href="<?= e(url('/runs', ['agent' => $agent['id'], 'task' => $task['id']])) ?>"><?= e(t('task.all_runs')) ?></a></p>
        <?php if ($localRestore && !$isNew && empty($task['deleted'])): ?>
            <details id="restore-local" open>
                <summary><?= e(t('restore.local_title')) ?></summary>
                <p><?= e(t('restore.local_intro')) ?></p>
                <?php if (($def['application']['kind'] ?? '') === 'carbonio' || ($def['application']['capture'] ?? '') === 'lvm'): ?>
                    <ol>
                        <li><?= e(t('restore.strict_check')) ?></li>
                        <li><?= e(t('restore.strict_target')) ?></li>
                    </ol>
                <?php else: ?>
                    <?php $headless = ($agent['linux_client'] ?? null) === 'cli'; ?>
                    <?php if (\Custos\Domain\Agents::isLinux($agent)): ?>
                        <details<?= $headless ? ' open' : '' ?>>
                            <summary><?= e(t('restore.cli_title')) ?></summary>
                            <?php if ($application): ?>
                                <p><?= e(t('restore.cli_receipt')) ?></p>
                                <p><code>sudo custos restore start --from /mnt/backup --set RUN_ID --to /srv/restored --manifest-sha256 HEX</code></p>
                                <p><strong><?= e(t('restore.cli_standard')) ?></strong></p>
                            <?php endif ?>
                            <ol>
                                <li><?= e(t('restore.cli_list')) ?>
                                    <p><code>sudo custos restore list --from /mnt/backup</code></p></li>
                                <li><?= e(t('restore.cli_start')) ?>
                                    <p><code>sudo custos restore start --from /mnt/backup --set RUN_ID --to /srv/restored</code></p></li>
                                <li><?= e(t('restore.cli_status')) ?>
                                    <p><code>sudo custos restore status</code></p></li>
                            </ol>
                            <p><?= e(t('restore.cli_task', ['id' => $task['id']])) ?></p>
                        </details>
                    <?php endif ?>
                    <details<?= $headless ? '' : ' open' ?>>
                        <summary><?= e(t('restore.desktop_title')) ?></summary>
                        <ol>
                            <li>
                                <?php if (!$headless): ?>
                                    <?= e(t('restore.local_task', ['agent' => $agent['name'], 'task' => $task['name']])) ?>
                                <?php endif ?>
                                <?= e(t('restore.local_folder')) ?>
                            </li>
                            <li><?= e(t('restore.local_target')) ?></li>
                        </ol>
                    </details>
                    <p class="hint"><?= e(t($application ? 'restore.local_application' : 'restore.local_helper')) ?></p>
                <?php endif ?>
            </details>
        <?php endif ?>
    </section>

    <?php /* While the task does not run, the head says when it runs next: no panel for one line. */ ?>
    <?php if ($progress !== null || $agent['running_task'] === $task['id']): ?>
        <section class="panel">
            <h2><?= e(t('task.now')) ?></h2>
            <?php $item = ['agent' => $agent, 'task' => $task, 'progress' => $progress]; include __DIR__ . '/../agents/_progress.php'; ?>
        </section>
    <?php endif ?>

    <?php if ($application): ?>
        <?php include __DIR__ . '/_application.php' ?>
    <?php elseif (isset($def['workspace_database'])): ?>
        <section class="panel">
            <h2><?= e(t('workspace.db_task')) ?></h2>
            <p><?= e(t('workspace.db_task_hint')) ?></p>
            <?php if ($databasePlan !== null): ?>
                <p><a href="<?= e(url('/agents/' . $agent['id'] . '/workspace', ['operation' => $databasePlan])) ?>"><?= e(t('workspace.db_saved_plan')) ?></a></p>
            <?php endif ?>
            <?php if (!empty($workspace['owner']) && $workspace['rights']['database'] && !$running && empty($task['deleted'])): ?>
                <details>
                    <summary><?= e(t('task.action.delete')) ?></summary>
                    <p class="hint"><?= e(t('workspace.db_delete_hint')) ?></p>
                    <form method="post" class="inline" action="<?= e(url('/agents/' . $agent['id'] . '/workspace/dbdelete')) ?>"
                          data-confirm="<?= e(t('task.confirm.delete', ['name' => $task['name']])) ?>">
                        <?= csrf_field() ?>
                        <input type="hidden" name="revision" value="<?= e($workspace['revision']) ?>">
                        <input type="hidden" name="task_id" value="<?= e($task['id']) ?>">
                        <input type="hidden" name="task_revision" value="<?= (int) $task['revision'] ?>">
                        <label><?= e(t('workspace.password')) ?> <input type="password" name="current" required autocomplete="current-password"></label>
                        <button class="danger" type="submit"><?= e(t('task.action.delete')) ?></button>
                    </form>
                </details>
            <?php endif ?>
        </section>
    <?php elseif (!isset($def['workspace_helper'])): ?>
        <?php include __DIR__ . '/_path-check.php' ?>
        <?php if (!$isNew && empty($task['deleted']) && in_array('sftp', array_column((array) ($def['destinations'] ?? []), 'kind'), true)): ?>
            <section class="panel" id="sftp">
                <h2><?= e(t('workspace.sftp_title')) ?></h2>
                <?php if (!empty($workspace['rights']['sftp']) && ordinary_controls($agent)): ?>
                    <p class="hint"><?= e(t('workspace.sftp_hint')) ?></p>
                    <form method="post" class="inline" action="<?= e(url('/agents/' . $agent['id'] . '/workspace/sftplist')) ?>">
                        <?= csrf_field() ?>
                        <input type="hidden" name="revision" value="<?= e($workspace['revision']) ?>">
                        <input type="hidden" name="request_id" value="<?= e(\Custos\Infra\Crypto::uuid4()) ?>">
                        <button class="secondary" type="submit"><?= e(t('workspace.action.sftplist')) ?></button>
                    </form>
                <?php else: ?>
                    <p class="hint"><?= e(t('workspace.sftp_off')) ?></p>
                <?php endif ?>
            </section>
        <?php endif ?>
    <?php endif ?>
</div>

<div data-part="task-charts">
<?php if (!$isNew): ?>
    <?php include __DIR__ . '/_charts.php' ?>
<?php endif ?>
</div>

<div data-part="problems">
<section class="panel<?= $problems === [] ? ' panel-empty' : '' ?>">
    <h2><?= e(t('task.problems')) ?></h2>
    <?php if ($problems === []): ?>
        <p class="empty"><?= e(t('task.problems.none')) ?></p>
    <?php else: ?>
        <div class="table-wrap">
            <table>
                <thead><tr><th><?= e(t('problems.col.kind')) ?></th><th><?= e(t('problems.col.what')) ?></th>
                    <th><?= e(t('problems.col.opened')) ?></th><th><?= e(t('problems.col.closed')) ?></th></tr></thead>
                <tbody>
                <?php foreach ($problems as $p): ?>
                    <?php $p['time_zone'] = $agent['time_zone']; ?>
                    <tr>
                        <td><?= badge($p['closed_at'] === null ? $p['kind'] : 'closed', t('problem.kind.' . $p['kind'])) ?></td>
                        <td><?= e(problem_text($p)) ?></td>
                        <td class="nowrap"><?= e(fmt_time($p['opened_at'])) ?></td>
                        <td><?= $p['closed_at'] === null ? e(t('problems.open')) : e(fmt_time($p['closed_at']) . ' · ' . t('closed_by.' . $p['closed_by'])) ?></td>
                    </tr>
                <?php endforeach ?>
                </tbody>
            </table>
        </div>
    <?php endif ?>
</section>

</div>

<div data-part="slots">
<section class="panel">
    <h2><?= e(t('task.slots', ['days' => \Custos\Http\Web\Controller\TasksController::SLOT_DAYS])) ?></h2>
    <p class="hint"><?= e(t('task.slots.hint')) ?></p>
    <?php if ($slots === []): ?>
        <p class="empty"><?= e(t('task.slots.none')) ?></p>
    <?php else: ?>
        <div class="table-wrap">
            <table>
                <thead><tr><th><?= e(t('task.slot')) ?></th><th><?= e(t('task.slot.result')) ?></th><th><?= e(t('task.slot.closed')) ?></th></tr></thead>
                <tbody>
                <?php foreach ($slots as $slot): ?>
                    <tr>
                        <td class="nowrap"><?= e(fmt_local($slot['slot_at'], $agent['time_zone'])) ?>
                            <?php if ($slot['kind'] === 'interval'): ?><span class="note"><?= e(t('task.slot.interval')) ?></span><?php endif ?></td>
                        <td><?= badge($slot['result'], t('slot.' . $slot['result'])) ?>
                            <?php if ($slot['run_id'] !== null): ?><a href="<?= e(url('/runs/' . $slot['run_id'])) ?>"><?= e(t('task.slot.run')) ?></a><?php endif ?></td>
                        <td><?php if ($slot['closed_at'] !== null): ?>
                                <?= e(fmt_time($slot['closed_at']) . ' · ' . t('closed_by.' . $slot['closed_by'])) ?>
                                <?php if ($slot['closed_run_id'] !== null): ?><a href="<?= e(url('/runs/' . $slot['closed_run_id'])) ?>"><?= e(t('task.slot.run')) ?></a><?php endif ?>
                            <?php elseif (in_array($slot['result'], ['missed', 'missed_offline'], true)): ?>
                                <?= e(t('problems.open')) ?>
                            <?php endif ?></td>
                    </tr>
                <?php endforeach ?>
                </tbody>
            </table>
        </div>
    <?php endif ?>
</section>

</div>

<div data-part="runs">
<section class="panel<?= $runs === [] ? ' panel-empty' : '' ?>">
    <h2><?= e(t('agent.runs')) ?></h2>
    <?php if ($runs === []): ?>
        <p class="empty"><?= e(t('runs.empty')) ?></p>
    <?php else: ?>
        <?php $showAgent = false; include __DIR__ . '/../runs/_table.php'; ?>
    <?php endif ?>
</section>

</div>

<div data-part="commands">
<?php if ($commands !== []): ?>
    <section class="panel">
        <h2><?= e(t('commands.title')) ?></h2>
        <?php $showTask = false; $back = $taskUrl; include __DIR__ . '/../agents/_commands.php'; ?>
    </section>
<?php endif ?>
</div>
