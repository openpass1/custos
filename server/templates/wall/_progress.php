<?php
$progress = $machine['progress'];
$percent = $progress['percent'] ?? null;
$percent = $percent === null ? null : max(0, min(100, (int) round((float) $percent)));
$paused = $machine['paused'];
$stale = $progress['stale'] ?? false;
?>
<div class="wall-meta wall-run-state"<?= $stale ? ' data-stale' : '' ?>>
    <?php if ($paused): ?>
        <?= e(t('status.paused')) ?> ·
    <?php elseif ($progress !== null): ?>
        <span data-wall-report="<?= (int) $progress['age'] ?>" data-template="<?= e(t('wall.last_report')) ?>"<?= $stale ? '' : ' hidden' ?>><?= e(t('wall.last_report', ['ago' => fmt_ago($progress['updated_at'])])) ?> · </span>
    <?php endif ?>
    <?= e($percent === null ? t('wall.progress_unknown') : $percent . ' %') ?>
    <?php if (!$paused && !$stale && isset($progress['eta_s'])): ?>
        <span class="wall-eta"> · <?= e(t('agent.eta', ['time' => fmt_duration($progress['eta_s'])])) ?></span>
    <?php endif ?>
</div>
<?php if ($percent !== null || (!$stale && !$paused)): ?>
    <progress max="100"<?php if ($percent !== null): ?> value="<?= $percent ?>"<?php endif ?> aria-label="<?= e(t('wall.progress')) ?>"></progress>
<?php endif ?>
