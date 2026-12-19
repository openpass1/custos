<?php
/** @var array $def @var array $agent @var string $taskUrl @var bool $canSave */
use Custos\Domain\ServiceSettings;
use Custos\Domain\TaskRetention;

[$rotation, $details] = TaskRetention::describe($def);
$policy = ServiceSettings::values($agent);
$inherited = ($def['log_level'] ?? 'inherit') === 'inherit';
$level = $inherited ? ($policy['default_log_level'] ?? null) : $def['log_level'];
?>
<p class="page-meta">
    <?php if ($canSave): ?>
        <a href="<?= e(url($taskUrl . '/edit')) ?>#task-retention"><?= e(t('task_form.section.retention')) ?></a>
    <?php else: ?>
        <span><?= e(t('task_form.section.retention')) ?></span>
    <?php endif ?>
    <span><?= e(t($rotation, $details)) ?></span>
    <?php if (in_array($level, ['summary', 'files'], true)): ?>
        <span><?= e(t($inherited ? 'task.rotation.inherit' : 'task.rotation.override', ['level' => t('task_form.log_level.' . $level)])) ?></span>
    <?php endif ?>
    <?php if (isset($policy['log_retention_days'])): ?>
        <a href="<?= e(url('/agents/' . $agent['id'] . '/settings')) ?>#service-retention"><?= e(t('task.rotation.logs', ['days' => $policy['log_retention_days']])) ?></a>
    <?php endif ?>
</p>
