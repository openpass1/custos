<?php
use Custos\Domain\Agents;
use Custos\Domain\TaskEdits;
use Custos\Domain\TaskForm;

$awaitingConfig = $isNew || $pending !== null;
$check = $awaitingConfig ? null : Agents::pathCheck($agent, $task);
$inactive = !$approved || empty($task['enabled']) || !empty($task['deleted']);
?>
<section class="panel">
    <h2><?= e(t('task.paths.title')) ?></h2>
    <?php if ($check === null): ?>
        <p class="note"><?php
            $message = match (true) {
                $awaitingConfig => 'task.paths.confirm',
                !isset($agent['task_path_checks']) => 'task.paths.unreported',
                $inactive => 'task.paths.no_result',
                default => 'task.paths.waiting',
            };
            echo e(t($message, ['revision' => (int) $task['revision']]));
        ?></p>
    <?php else:
        $shortens = !empty($def['layout']['shorten_incompatible_paths']) && TaskForm::canShortenPaths($def);
        $issues = $check['issues'];
        $remaining = $shortens ? $check['unresolved_issues'] : $issues;
        [$tone, $label] = match (true) {
            $check['check_failed'] => ['error', 'task.paths.failed'],
            $check['incomplete'] => ['warning', 'task.paths.partial'],
            $remaining > 0 => ['warning', 'task.paths.conflicts'],
            $issues > 0 => ['ok', 'task.paths.handled'],
            default => ['ok', 'task.paths.clean'],
        };
        ?>
        <p><?= badge($tone, t($label)) ?> <span class="note"><?= e(t('task.paths.checked', [
            'time' => fmt_time($check['checked_at']), 'revision' => $check['task_revision'],
        ])) ?></span></p>
        <?php if ($issues > 0): ?>
            <dl class="props">
                <dt><?= e(t('task.paths.found')) ?></dt><dd><?= (int) $issues ?></dd>
                <?php if ($shortens): ?>
                    <dt><?= e(t('task.paths.adapted')) ?></dt><dd><?= (int) ($issues - $remaining) ?></dd>
                    <dt><?= e(t('task.paths.unresolved')) ?></dt><dd><?= (int) $remaining ?></dd>
                <?php endif ?>
            </dl>
        <?php endif ?>
        <?php if ($issues > 0 || $check['incomplete'] || $check['check_failed']): ?>
            <p class="note"><?= e(t('task.paths.journal')) ?></p>
        <?php endif ?>
        <?php if ($remaining > 0 && $approved && empty($task['deleted']) && !TaskEdits::remoteEditOff($agent)): ?>
            <a href="<?= e(url($taskUrl . '/edit')) ?>#task-destinations"><?= e(t('task.paths.edit')) ?></a>
        <?php endif ?>
    <?php endif ?>
    <?php if (!$agent['online'] && !empty($agent['last_heartbeat_at'])): ?>
        <p class="note"><?= e(t('task.paths.offline', ['time' => fmt_time($agent['last_heartbeat_at'])])) ?></p>
    <?php endif ?>
</section>
