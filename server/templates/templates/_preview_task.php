<?php
/** @var array $task @var array<string, array> $credentials public metadata from the machine */
use Custos\Domain\TaskForm;
use Custos\Domain\TaskRetention;

$type = in_array($task['backup_type'] ?? null, TaskForm::BACKUP_TYPES, true) ? $task['backup_type'] : '';
[$retention, $params] = TaskRetention::describe($task);
$destinations = [];
foreach ((array) ($task['destinations'] ?? []) as $d) {
    $kind = $d['kind'] ?? '';
    if (!in_array($kind, TaskForm::DESTINATION_KINDS, true)) {
        $destinations[] = '—';
        continue;
    }
    $label = t('task_form.destination.kind.' . $kind);
    if (in_array($kind, TaskForm::CLOUD_KINDS, true)) {
        $account = $credentials[$d['credential_id'] ?? ''] ?? [];
        $user = (string) ($account['user'] ?? '');
        if (($account['kind'] ?? '') === $kind && preg_match('/^[\p{L}\p{M}\p{N}_.@+\'’ -]+$/uD', $user)) {
            $label .= ' (' . $user . ')';
        }
    }
    $destinations[] = $label;
}
$schedule = $task['schedule'] ?? null;
$actions = $task['events'] ?? [];
?>
<div class="buttons">
    <strong><?= e($task['name']) ?></strong>
    <?php if (isset($task['enabled'])): ?><?= $task['enabled'] ? badge('ok', t('templates.preview.enabled')) : badge('disabled') ?><?php endif ?>
    <?php if (isset($task['revision'])): ?><span class="note"><?= e(t('tasks.col.revision')) ?> <?= (int) $task['revision'] ?></span><?php endif ?>
</div>
<div><?= e(schedule_label($schedule)) ?></div>
<?php if (isset($schedule['catch_up']) && ($schedule['type'] ?? '') !== 'manual'): ?>
    <div class="note"><?= e(t($schedule['catch_up'] ? 'templates.preview.catch_up' : 'templates.preview.skip')) ?></div>
<?php endif ?>
<div class="gap-top"><?= e(t('summary.type.' . $type)) ?> · <?= e(t($retention, $params)) ?></div>
<div class="note"><?= e(t('templates.preview.sources', [
    'files' => count((array) ($task['sources'] ?? [])), 'db' => count((array) ($task['db_servers'] ?? [])),
])) ?></div>
<div class="note"><?= e(t('task_form.section.destinations')) ?> · <?= e(implode(', ', $destinations)) ?></div>
<?php foreach (['pre', 'post'] as $when):
    $kinds = [];
    foreach ((array) ($actions[$when] ?? []) as $event) {
        $kind = $event['kind'] ?? '';
        $kinds[] = in_array($kind, TaskForm::EVENT_KINDS, true) ? t('task_form.event.kind.' . $kind) : '—';
    }
    if ($kinds !== []): ?>
        <div><?= e(t('task_form.events.' . $when)) ?> · <?= e(implode(', ', $kinds)) ?></div>
    <?php endif ?>
<?php endforeach ?>
<?php if (in_array($actions['after'] ?? 'none', TaskForm::AFTER, true) && ($actions['after'] ?? 'none') !== 'none'): ?>
    <div class="bad-text"><?= e(t('task_form.events.after')) ?> · <?= e(t('task_form.events.after.' . $actions['after'])) ?></div>
<?php endif ?>
