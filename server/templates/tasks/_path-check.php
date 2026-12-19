<?php
use Custos\Domain\Agents;
use Custos\Domain\TaskEdits;
use Custos\Domain\TaskForm;
use Custos\Domain\TaskTests;

$awaitingConfig = $isNew || $pending !== null;
$check = $awaitingConfig ? null : Agents::pathCheck($agent, $task);
$canTest = !$awaitingConfig && $editable && TaskTests::payload($agent, $task) !== null;
$test = $canTest ? TaskTests::progress($agent, $task, $commands) : null;
$busy = in_array($test['state'] ?? '', ['sending', 'queued', 'checking'], true);
$inactive = !$approved || empty($task['enabled']) || !empty($task['deleted']);
?>
<section class="panel">
    <h2><?= e(t($canTest ? 'task.test.title' : 'task.paths.title')) ?></h2>
    <?php if ($canTest): ?>
        <?php if (!$busy && $agent['online']): ?>
            <form method="post" class="task-test" action="<?= e(url($taskUrl . '/test')) ?>">
                <?= csrf_field() ?>
                <input type="hidden" name="task_revision" value="<?= (int) $task['revision'] ?>">
                <button class="secondary" type="submit"><?= icon('check') ?><?= e(t('task.test.action')) ?></button>
            </form>
            <p class="note"><?= e(t('task.test.hint')) ?></p>
        <?php endif ?>
        <?php if ($test !== null): ?>
            <p role="status"><?= e(t('task.test.' . $test['state'])) ?>
                <?php if (isset($test['selected_files'])): ?>
                    <strong><?= e(t('task.test.selection', ['n' => $test['selected_files'], 'bytes' => fmt_bytes($test['selected_bytes'])])) ?></strong>
                <?php endif ?>
            </p>
        <?php endif ?>
    <?php endif ?>
    <?php if ($test !== null && $test['state'] !== 'complete'): ?>
        <?php if ($check !== null): ?><p class="note"><?= e(t('task.test.previous')) ?> <?= e(fmt_time($check['checked_at'])) ?></p><?php endif ?>
    <?php elseif ($check === null): ?>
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
        <?php if ($remaining > 0 && $approved && $editable && empty($task['deleted'])): ?>
            <a href="<?= e(url($taskUrl . '/edit')) ?>#task-destinations"><?= e(t('task.paths.edit')) ?></a>
        <?php endif ?>
    <?php endif ?>
    <?php if (!$agent['online'] && !empty($agent['last_heartbeat_at'])): ?>
        <p class="note"><?= e(t('task.paths.offline', ['time' => fmt_time($agent['last_heartbeat_at'])])) ?></p>
    <?php endif ?>
</section>
