<?php
$percent = $machine['progress']['percent'] ?? null;
$percent = $percent === null ? null : max(0, min(100, (int) round((float) $percent)));
$progressParts = [];
if ($machine['paused']) {
    $progressParts[] = t('status.paused');
}
$progressParts[] = $percent === null ? t('wall.progress_unknown') : $percent . ' %';
if (!$machine['paused'] && isset($machine['progress']['eta_s'])) {
    $progressParts[] = t('agent.eta', ['time' => fmt_duration($machine['progress']['eta_s'])]);
}
?>
<div class="wall-meta wall-run-state"><?= e(implode(' · ', $progressParts)) ?></div>
<progress max="100"<?php if ($percent !== null): ?> value="<?= $percent ?>"<?php endif ?> aria-label="<?= e(t('wall.progress')) ?>"></progress>
