<?php
/** @var \Custos\Domain\DashboardFleet $fleet @var bool $cronLate @var ?string $cronLast @var string $revision */
$filters = ['' => 'agents.chip.all', 'attention' => 'dashboard.attention', 'watch' => 'dashboard.soft'];
?>
<?php if ($cronLate): ?>
    <div class="alert alert-bad">
        <?= e($cronLast === null ? t('dashboard.cron.never') : t('dashboard.cron.late', ['time' => fmt_time($cronLast)])) ?>
    </div>
<?php endif ?>
<div class="chips" data-fleet-revision="<?= e($revision) ?>" role="group" aria-label="<?= e(t('agents.chips')) ?>" hidden>
    <?php foreach ($filters as $key => $label): ?>
        <button type="button" class="chip" data-filter="<?= $key ?>" aria-pressed="<?= $key === '' ? 'true' : 'false' ?>">
            <?php if ($key !== ''): ?><i class="dot dot-<?= $key === 'attention' ? 'bad' : 'warn' ?>"></i><?php endif ?>
            <?= e(t($label)) ?> <b><?= $fleet->counts[$key] ?></b>
        </button>
    <?php endforeach ?>
</div>
<?php if ($fleet->machines === []): ?>
    <p class="empty"><?= e(t('heatmap.empty')) ?></p>
<?php else: ?>
    <p class="empty" data-list-empty hidden><?= e(t('dashboard.fleet.empty')) ?></p>
    <?php include __DIR__ . '/_heatmap.php' ?>
<?php endif ?>
