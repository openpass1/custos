<?php
use Custos\Domain\Agents;
use Custos\Domain\ApplicationTasks;
use Custos\Domain\TaskEdits;
use Custos\Domain\TaskForm;
use Custos\Domain\Templates;

/** Render the same controls on the machine and all-tasks pages. Use the report already checked for this row. */
$taskActions = static function (array $agent, array $task, ?array $check, string $back): void {
    if ($agent['status'] !== 'approved' || !ordinary_controls($agent)) {
        return;
    }
    $taskUrl = '/agents/' . $agent['id'] . '/tasks/' . $task['id'];
    if (isset($task['def']['workspace_database'])) {
        echo '<a href="' . e(url($taskUrl)) . '">' . e(t('workspace.db_task')) . '</a>';
        return;
    }
    if (isset($task['def']['workspace_helper'])) {
        echo '<a href="' . e(url($taskUrl)) . '">Helper</a>';
        return;
    }
    $application = isset($task['def']['application']);
    $busy = in_array($task['status'], ['running', 'paused'], true);
    if ($application && (ApplicationTasks::localOnly($task) || (!$busy && !ApplicationTasks::canRun($agent, $check)))) {
        echo '<a href="' . e(url($taskUrl)) . '">' . e(t('application.title')) . '</a>';
        return;
    }
    $canEdit = !$application && !TaskEdits::remoteEditOff($agent);
    $canSave = $canEdit && TaskForm::editError($task['def'], $agent['edition'] ?? '') === null;
    $button = static function (string $action, string $class, string $iconName) use ($task, $taskUrl, $check, $back): string {
        $confirm = match ($action) {
            'delete' => t('task.confirm.delete', ['name' => $task['name']]),
            'disable' => t('task.confirm.disable'),
            'stop' => t('task.confirm.stop'),
            default => null,
        };
        return '<form method="post" action="' . e(url($taskUrl . '/' . $action)) . '"'
            . ($confirm === null ? '' : ' data-confirm="' . e($confirm) . '"') . '>'
            . csrf_field() . ($action === 'run' ? application_fields($check) : '')
            . '<input type="hidden" name="back" value="' . e($back) . '"><button type="submit" class="' . e($class) . '">'
            . icon($iconName) . e(t('task.action.' . $action)) . '</button></form>';
    };
    ?>
    <?php if ($busy): ?>
        <?= $button('stop', 'small danger', 'stop') ?>
    <?php elseif (!$task['queued']): ?>
        <?= $button('run', 'small secondary', 'play') ?>
    <?php endif ?>
    <details class="dropdown">
        <summary class="dots" title="<?= e(t('common.more')) ?>"><?= icon('dots') ?><span class="visually-hidden"><?= e(t('tasks.more_for', ['name' => $task['name']])) ?></span></summary>
        <div class="dropdown-menu">
            <?php if ($application): ?>
                <a class="menu-item" href="<?= e(url($taskUrl)) ?>"><?= icon('clock') ?><?= e(t('application.title')) ?></a>
            <?php else: ?>
                <a class="menu-item" href="<?= e(url($taskUrl . '/edit')) ?>"><?= icon($canSave ? 'pencil' : 'sliders') ?><?= e(t($canSave ? 'task.action.edit' : 'task.action.view')) ?></a>
            <?php endif ?>
            <?php if ($task['status'] === 'paused'): ?><?= $button('resume', 'menu-item', 'play') ?>
            <?php elseif ($task['status'] === 'running'): ?><?= $button('pause', 'menu-item', 'pause') ?><?php endif ?>
            <?php if (!$application): ?>
                <?php if (Agents::canRemoteRestore($agent)): ?>
                    <a class="menu-item" href="<?= e(url($taskUrl . '/backup-restore')) ?>"><?= icon('restore') ?><?= e(t('restore.title')) ?></a>
                <?php endif ?>
                <?php if ($canEdit): ?>
                    <?= !empty($task['def']['enabled']) ? $button('disable', 'menu-item', 'power') : $button('enable', 'menu-item', 'power') ?>
                <?php endif ?>
                <?php if ($canSave): ?>
                    <a class="menu-item" href="<?= e(url('/agents/' . $agent['id'] . '/tasks/new', ['from' => $task['id']])) ?>"><?= icon('copy') ?><?= e(t('task.action.clone')) ?></a>
                <?php endif ?>
                <a class="menu-item" href="<?= e(url($taskUrl . '/versions')) ?>"><?= icon('clock') ?><?= e(t('task.action.history')) ?></a>
                <?php if (Templates::sourceError($task['def']) === null): ?>
                    <a class="menu-item" href="<?= e(url('/templates/new', ['agent' => $agent['id'], 'task' => $task['id']])) ?>"><?= icon('template') ?><?= e(t('task.action.template')) ?></a>
                <?php endif ?>
                <?php if ($canEdit): ?>
                    <div class="menu-sep"></div>
                    <?= $button('delete', 'menu-item danger', 'trash') ?>
                <?php endif ?>
            <?php endif ?>
        </div>
    </details>
<?php };
