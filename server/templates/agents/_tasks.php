<?php
/**
 * @var array $agent from the board @var list<array> $tasks tasks from the board
 * @var array<string, array{status: string, name: string}> $edits edits from the site not confirmed yet, by task id
 * @var list<array> $running runs in progress (Board::running)
 *
 * One row per task: the name with its description on one line, the state, the schedule, the last and the next run.
 * While a task runs, its last-run cell says "now" with a ring of how far it has got (app.js lets the ring glide).
 * A row has one button (run, or stop while it runs) and the rest under "⋯".
 */
include __DIR__ . '/../tasks/_actions.php';
$approved = $agent['status'] === 'approved';
$created = array_diff_key($edits, array_column($tasks, null, 'id'));
$progressOf = [];
foreach ($running as $item) {
    if ($item['task'] !== null && $item['progress'] !== null && $item['agent']['id'] === $agent['id']) {
        $progressOf[$item['task']['id']] = min(100.0, (float) $item['progress']['percent']);
    }
}
?>
<section class="panel">
    <h2><?= e(t('agent.tasks')) ?><?php if ($tasks !== []): ?> <span class="count"><?= count($tasks) ?></span><?php endif ?></h2>
    <?php if ($tasks === [] && $created === []): ?>
        <p class="empty"><?= e(t('agent.tasks.empty')) ?></p>
    <?php else: ?>
        <div class="table-wrap">
            <table class="row-links cards align-middle">
                <thead>
                <tr>
                    <th><?= e(t('tasks.col.name')) ?></th>
                    <th><?= e(t('tasks.col.status')) ?></th>
                    <th><?= e(t('tasks.col.schedule')) ?></th>
                    <th><?= e(t('tasks.col.last_run')) ?></th>
                    <th><?= e(t('tasks.col.next')) ?></th>
                    <?php if ($approved): ?><th><span class="visually-hidden"><?= e(t('agent.actions')) ?></span></th><?php endif ?>
                </tr>
                </thead>
                <tbody>
                <?php foreach ($tasks as $task): ?>
                    <?php
                    $check = $task['application_check'] ?? null;
                    $summary = task_summary($task['def'], $check, $agent);
                    $busy = in_array($task['status'], ['running', 'paused'], true);
                    ?>
                    <tr data-key="t<?= e($task['id']) ?>" data-sig="<?= e(implode('|', [$task['status'], implode(',', $task['flags']), (string) $task['last_run_id'],
                        $task['last_run_available'], $task['queued'] ? 'q' : '', $edits[$task['id']]['status'] ?? ''])) ?>">
                        <td><a href="<?= e(url('/agents/' . $agent['id'] . '/tasks/' . $task['id'])) ?>"><strong><?= e($task['name']) ?></strong></a>
                            <div class="note task-desc" title="<?= e($summary) ?>"><?= e(task_route($task['def'], $check)) ?></div>
                            <small><a href="#copies-<?= e($task['id']) ?>"><?= e(t('machine.copies')) ?></a></small></td>
                        <td>
                            <?= badge($task['status'], task_status_label($task)) ?>
                            <?php foreach (array_diff($task['flags'], [$task['status'], 'ok', 'never', 'disabled']) as $flag): ?>
                                <?= badge($flag) ?>
                            <?php endforeach ?>
                            <?php if ($task['queued']): ?><span class="note"><?= e(t('tasks.queued')) ?></span><?php endif ?>
                            <?php if (!empty($task['age_limit_exceeded']) && $task['last_success_at'] !== null && !empty($task['waiting_for_slot']) && $task['status'] === 'ok'): ?>
                                <div class="note"><?= e(t('schedule.on_time')) ?></div>
                            <?php endif ?>
                            <?php if (isset($edits[$task['id']])): ?><div class="note"><?= e(t('tasks.edit_pending')) ?> <?= badge($edits[$task['id']]['status']) ?></div><?php endif ?>
                        </td>
                        <td data-label="<?= e(t('tasks.col.schedule')) ?>"><?= e(schedule_label($task['schedule'])) ?></td>
                        <td class="nowrap" data-label="<?= e(t('tasks.col.last_run')) ?>">
                            <?php if ($busy): ?>
                                <span class="now-run"><?= e(t('tasks.now')) ?><?php if (isset($progressOf[$task['id']])): ?>
                                    <?= ring($progressOf[$task['id']]) ?><span class="percent"><?= (int) floor($progressOf[$task['id']]) ?>%</span><?php endif ?></span>
                            <?php elseif (isset($check['last_attempt'])): ?>
                                <?= application_attempt_link($task, $check['last_attempt']) ?>
                            <?php elseif (isset($task['unreported'])): ?>
                                <a href="<?= e(url('/runs/' . $task['unreported']['id'])) ?>"><?= e(fmt_time($task['unreported']['started_at'])) ?></a>
                                <?= badge('no_finish') ?>
                            <?php elseif ($task['last_run_id'] !== null): ?>
                                <?= last_run_link($task, e(fmt_time($task['last_run_at']))) ?>
                                <?php if ($task['last_run_status'] !== ($task['status'] === 'ok' ? 'success' : $task['status'])): ?><?= badge($task['last_run_status']) ?><?php endif ?>
                            <?php else: ?>
                                <span class="note"><?= e(t('tasks.never')) ?></span>
                            <?php endif ?>
                            <?php if (!$busy && ($task['last_attempt_status'] ?? $task['last_run_status']) !== 'success' && $task['last_success_at'] !== null): ?>
                                <div class="note"><?= e(t('tasks.last_success_note', ['time' => fmt_time($task['last_success_at'])])) ?></div>
                            <?php endif ?>
                        </td>
                        <td class="nowrap" data-label="<?= e(t('tasks.col.next')) ?>"><?= e(fmt_unix($task['next_at'])) ?></td>
                        <?php if ($approved): ?>
                            <td class="row-actions card-side"><?php $taskActions($agent, $task, $check, 'agent'); ?></td>
                        <?php endif ?>
                    </tr>
                <?php endforeach ?>
                <?php foreach ($created as $taskId => $edit): ?>
                    <tr>
                        <td><a href="<?= e(url('/agents/' . $agent['id'] . '/tasks/' . $taskId)) ?>"><strong><?= e($edit['name']) ?></strong></a></td>
                        <td colspan="<?= $approved ? 5 : 4 ?>"><?= e(t('tasks.created_pending')) ?> <?= badge($edit['status']) ?></td>
                    </tr>
                <?php endforeach ?>
                </tbody>
            </table>
        </div>
    <?php endif ?>
</section>
