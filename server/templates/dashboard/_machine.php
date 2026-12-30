<?php
/** @var array $machine @var string $agentId */
$taskUrl = static fn(string $taskId) => url('/agents/' . $agentId . '/tasks/' . $taskId);
?>
<div class="fleet-reasons">
    <?php foreach ($machine['problems'] as $p): ?>
        <div class="fleet-problem" data-key="p<?= (int) $p['id'] ?>">
            <a href="<?= e($taskUrl($p['task_id'])) ?>"><strong><?= e($machine['name']) ?></strong> · <?= e($p['task_name'] ?? t('runs.unknown_task')) ?></a>
            <?= badge($p['kind']) ?>
            <span class="note"><?= e(t('problem.since_time', ['time' => fmt_time($p['opened_at'])])) ?></span>
            <div><?= e(problem_text($p)) ?></div>
            <?php $success = $machine['tasks'][$p['task_id']]['last_success_at'] ?? null; ?>
            <span class="note"><?= e($success === null ? t('dashboard.soft.never_success') : t('dashboard.soft.last_success', ['time' => fmt_time($success)])) ?></span>
        </div>
    <?php endforeach ?>
    <?php if (!$machine['online']): ?>
        <div><?= badge('offline') ?> <?= e(t('dashboard.soft.last_seen', ['ago' => fmt_time($machine['last_seen'])])) ?></div>
    <?php endif ?>
    <?php foreach ($machine['marks'] as $taskId => $marks): ?>
        <?php $task = $machine['tasks'][$taskId]; ?>
        <div>
            <a href="<?= e($taskUrl($taskId)) ?>"><?= e($task['name']) ?></a>
            <?php foreach ($marks as $mark): ?>
                <?= badge($mark) ?>
                <?php if ($mark === 'missed_offline'): ?>
                    <span class="note"><?= e(fmt_local(end($task['offline_slots']), $machine['zone'])) ?>
                        <?= count($task['offline_slots']) > 1 ? e(t('dashboard.soft.more', ['n' => count($task['offline_slots'])])) : '' ?></span>
                <?php endif ?>
            <?php endforeach ?>
            <?php if ($task['last_attempt_status'] === 'aborted'): ?>
                <span class="note"><?= e(t('status.aborted')) ?><?= !$task['last_attempt_reported'] ? ' · ' . e(t('application.no_report')) : '' ?></span>
            <?php endif ?>
            <?php if ($task['last_attempt_status'] === 'no_finish'): ?>
                <span class="note"><?= e(t('status.no_finish')) ?></span>
            <?php endif ?>
            <?php if (!empty($task['copy_issues'])): ?>
                <span class="note"><?= e(t('wall.mark.copies', ['n' => $task['copy_issues']])) ?></span>
            <?php endif ?>
            <span class="note"><?= e($task['last_success_at'] === null ? t('dashboard.soft.never_success') : t('dashboard.soft.last_success', ['time' => fmt_time($task['last_success_at'])])) ?></span>
        </div>
    <?php endforeach ?>
    <?php foreach ($machine['tasks'] as $taskId => $task): ?>
        <?php
        $status = $task['last_attempt_status'] ?: 'never';
        $isRunning = $machine['running'] === $taskId;
        $current = match (true) {
            $isRunning && $task['status'] === 'paused' => t('status.paused'),
            $isRunning && in_array($task['last_run_status'], ['error', 'aborted', 'no_finish'], true) => t('dashboard.recovery_run'),
            $isRunning => t('status.running'),
            !$task['enabled'] => t('status.disabled'),
            $task['queued'] => t('tasks.queued'),
            $status === 'never' && $task['waiting_for_slot'] => t('schedule.await_first'),
            default => t('status.' . $status),
        };
        ?>
        <div class="fleet-current">
            <a href="<?= e($taskUrl($taskId)) ?>"><?= e($task['name']) ?></a>
            <span><?= e($current) ?><?php if ($isRunning): ?><span data-fleet-progress="<?= e($agentId . '/' . $taskId) ?>"></span><?php endif ?></span>
            <?php if (!$isRunning && $task['enabled'] && !$task['queued'] && $task['last_attempt_reported'] && $task['last_run_id'] !== null): ?>
                <?php if ($task['last_run_available']): ?>
                    <a class="note" href="<?= e(url('/runs/' . $task['last_run_id'])) ?>"><?= e(fmt_time($task['last_run_at'])) ?></a>
                <?php else: ?>
                    <span class="note"><?= e(fmt_time($task['last_run_at'])) ?></span>
                <?php endif ?>
            <?php endif ?>
            <?php if ($task['last_success_at'] !== null && $task['last_success_at'] !== $task['last_run_at']): ?>
                <span class="note"><?= e(t('dashboard.soft.last_success', ['time' => fmt_time($task['last_success_at'])])) ?></span>
            <?php endif ?>
            <?php if ($task['next_at'] !== null): ?>
                <span class="note"><?= e(t('task.meta.next', ['time' => fmt_unix($task['next_at'])])) ?></span>
            <?php endif ?>
        </div>
    <?php endforeach ?>
</div>
