<?php
/** @var array<string, string> $parts @var int $refresh */
?>
<h1><?= e(t('dashboard.title')) ?></h1>
<div data-live="<?= e(url('/dashboard/live')) ?>" data-live-every="<?= (int) $refresh ?>">
    <div data-part="summary"><?= $parts['summary'] ?></div>
    <?php if ($storageConflict !== null): ?>
        <section class="panel"><a href="<?= e(url('/analytics', ['group' => $storageConflict['group'], 'date' => $storageConflict['date']])) ?>">
            <?= e(t('analytics.dashboard', ['storage' => $storageConflict['label'], 'time' => fmt_unix($storageConflict['time'])])) ?>
        </a></section>
    <?php endif ?>
    <section class="panel fleet" data-list-filter="fleet-list">
        <div class="fleet-head">
            <h2><?= e(t('dashboard.fleet')) ?></h2>
            <button type="button" class="chip" data-fleet-history aria-pressed="false" aria-controls="fleet-list" hidden>
                <?= icon('calendar') ?><?= e(t('heatmap.title', ['days' => \Custos\Domain\Analytics::HEATMAP_DAYS])) ?>
            </button>
        </div>
        <div id="fleet-list" data-part="attention"><?= $parts['attention'] ?></div>
    </section>
    <div class="dashboard-grid">
        <?php foreach (['running', 'notices', 'versions'] as $name): ?>
            <div data-part="<?= $name ?>"><?= $parts[$name] ?></div>
        <?php endforeach ?>
    </div>
</div>
