<?php
/** @var array $task a task from the board @var array $agent */
$tip = [task_status_label($task)];
$other = array_diff($task['flags'], [$task['status'], 'ok', 'never']);
foreach ($other as $flag) {
    $tip[] = t('status.' . $flag);
}
$last = $task['application_check']['last_attempt']['started_at'] ?? $task['last_run_at'];
$tip[] = t('pill.last', ['time' => $last === null ? t('tasks.never') : fmt_time($last)]);
if ($task['next_at'] !== null) {
    $tip[] = t('pill.next', ['time' => fmt_unix($task['next_at'])]);
}
?>
<a class="pill pill-<?= e(status_class($task['status'])) ?>" href="<?= e(url('/agents/' . $task['agent_id'] . '/tasks/' . $task['id'])) ?>"
   title="<?= e($task['name'] . ' — ' . implode(' · ', $tip)) ?>"><?= e($task['name']) ?></a>
