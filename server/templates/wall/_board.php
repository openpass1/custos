<?php
$incidentCount = count($problems);
$machineCount = count($machines);
$firstProblem = $incidentCount ? reset($problems) : null;
$healthState = match (true) {
    $machineCount === 0 => 'empty',
    $incidentCount > 0 => 'bad',
    $online === 0, $cronLate, array_sum($soft) > 0, $destinations['issues'] > 0 => 'warn',
    default => 'ok',
};
$health = match ($healthState) {
    'empty' => t('wall.no_machines'),
    'bad' => t('wall.incident_count', ['n' => $incidentCount]),
    'warn' => t($online === 0 ? 'wall.all_offline' : ($cronLate ? 'wall.checks_late' : 'wall.review')),
    default => t('wall.all_good'),
};
?>
<div data-wall-deck data-server="<?= e($serverName) ?>" data-mode="<?= e($mode) ?>" data-seconds="<?= (int) $seconds ?>">
    <div class="wall-topline">
        <h1 class="wall-title"><?= e(t('wall.backups')) ?></h1>
        <span class="wall-health" data-state="<?= e($healthState) ?>" data-incidents="<?= $incidentCount ?>"><?= e($health) ?></span>
        <?php if ($firstProblem !== null): ?>
            <div class="wall-first-problem">
                <span><?= e($firstProblem['name']) ?> · <?= e(t('problem.kind.' . $firstProblem['kind'])) ?><?php if ($firstProblem['task'] !== null): ?> · <?= e($firstProblem['task']) ?><?php endif ?></span>
                <?php if ($firstProblem['task'] !== null): ?>
                    <small><?= e($firstProblem['success'] === null ? t('wall.no_success') : t('wall.last_success', ['ago' => fmt_time($firstProblem['success'])])) ?></small>
                <?php endif ?>
            </div>
        <?php endif ?>
        <span class="wall-updated"><?= e(t('wall.updated', ['time' => fmt_time($updated, true)])) ?></span>
    </div>
    <?php if ($cronLate): ?>
        <div class="wall-alert"><?= e(t('wall.cron_late')) ?></div>
    <?php endif ?>
    <?php include __DIR__ . '/_overview.php' ?>
    <?php if ($mode === 'overview_fleet') { include __DIR__ . '/_fleet.php'; } ?>
</div>
