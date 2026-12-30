<?php
/** @var array<string, string> $parts @var int $refresh @var string $historyScope */
?>
<h1><?= e(t('dashboard.title')) ?></h1>
<div class="dashboard" data-live="<?= e(url('/dashboard/live')) ?>" data-live-every="<?= (int) $refresh ?>">
    <div data-part="running"><?= $parts['running'] ?></div>
    <div data-part="summary"><?= $parts['summary'] ?></div>
    <?php if ($storageConflict !== null): ?>
        <section class="panel"><a href="<?= e(url('/analytics', ['group' => $storageConflict['group'], 'date' => $storageConflict['date']])) ?>">
            <?= e(t('analytics.dashboard', ['storage' => $storageConflict['label'], 'time' => fmt_unix($storageConflict['time'])])) ?>
        </a></section>
    <?php endif ?>
    <section class="panel fleet" data-list-filter="fleet-list">
        <div class="fleet-head">
            <h2><?= e(t('dashboard.fleet')) ?></h2>
            <div class="fleet-period" data-fleet-history="<?= e($historyScope) ?>" hidden>
                <span id="fleet-days"><?= e(t('heatmap.days')) ?></span>
                <div role="radiogroup" aria-labelledby="fleet-days" aria-controls="fleet-list">
                    <?php foreach (['auto', 7, 14, \Custos\Domain\Analytics::HEATMAP_DAYS] as $days): ?>
                        <label>
                            <input type="radio" name="fleet-days" value="<?= $days ?>" autocomplete="off"
                                   aria-label="<?= e($days === 'auto' ? t('heatmap.auto_hint') : t('heatmap.title', ['days' => $days])) ?>"
                                   <?= $days === 'auto' ? 'checked' : '' ?>>
                            <span><?= $days === 'auto' ? e(t('heatmap.auto')) : $days ?></span>
                        </label>
                    <?php endforeach ?>
                </div>
            </div>
        </div>
        <div id="fleet-list" data-part="attention"><?= $parts['attention'] ?></div>
        <div class="fleet-preview" aria-hidden="true" hidden></div>
    </section>
    <div class="dashboard-grid">
        <?php foreach (['notices', 'versions'] as $name): ?>
            <div data-part="<?= $name ?>"><?= $parts[$name] ?></div>
        <?php endforeach ?>
    </div>
</div>
