<details class="panel analytics-window"<?= $mode === 'planner' ? ' open' : '' ?>>
<summary><?= e(t('analytics.window.title')) ?> <span class="window-caption">
    <span data-window-summary data-overnight="<?= e(t('analytics.window.tomorrow')) ?>" data-full="<?= e(t('analytics.window.full')) ?>"><?= e($from === $to ? t('analytics.window.full') : "$from → $to") ?></span> · <?= e($zone) ?>
</span></summary>
<form id="analytics-window" method="post" action="<?= e(url('/analytics/settings')) ?>">
    <?= csrf_field() ?>
    <input type="hidden" name="change" value="window">
    <input type="hidden" name="view" value="<?= e($mode) ?>">
    <input type="hidden" name="group" value="<?= e($group) ?>">
    <input type="hidden" name="date" value="<?= e($day->format('Y-m-d')) ?>">
    <div class="window-editor">
        <?php foreach (['from' => $from, 'to' => $to] as $name => $time): ?>
            <label for="window-<?= $name ?>"><?= e(t('analytics.window.' . $name)) ?></label>
            <input id="window-<?= $name ?>" class="clock-input" name="<?= $name ?>" type="text" required maxlength="5"
                pattern="([01][0-9]|2[0-3]):[0-5][0-9]" placeholder="HH:MM" value="<?= e($time) ?>">
            <input class="window-slider" type="range" min="0" max="1439" step="1" data-clock="<?= $name ?>"
                aria-label="<?= e(t('analytics.window.' . $name)) ?>" aria-valuetext="<?= e($time) ?>"
                value="<?= (int) substr($time, 0, 2) * 60 + (int) substr($time, 3) ?>" hidden>
        <?php endforeach ?>
        <div class="window-track" hidden>
            <div class="window-band" aria-hidden="true"></div>
            <div class="analytics-scale"><span>00:00</span><span>06:00</span><span>12:00</span><span>18:00</span><span>24:00</span></div>
        </div>
    </div>
    <div class="analytics-actions">
        <button class="secondary"><?= e(t('common.save')) ?></button>
    </div>
</form>
</details>
