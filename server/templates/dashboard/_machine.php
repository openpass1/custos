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
            <span class="note"><?= e($task['last_success_at'] === null ? t('dashboard.soft.never_success') : t('dashboard.soft.last_success', ['time' => fmt_time($task['last_success_at'])])) ?></span>
        </div>
    <?php endforeach ?>
</div>
