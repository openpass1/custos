<?php
$words = ['selected', 'range', 'no_results', 'invalid', 'request', 'placed', 'changes', 'unsupported', 'pending', 'empty',
    'duration', 'window', 'conflict', 'duplicate', 'no_dates', 'problems', 'cancelled', 'failed', 'rejected', 'expired',
    'done', 'queued', 'delivered', 'undo_done', 'undo_queued', 'revision_conflict', 'saved', 'start', 'machine',
    'auto_machine', 'auto_slot', 'collapse_all', 'expand_all', 'collapse', 'expand', 'minutes', 'last', 'undone', 'busy', 'stale'];
$messages = [];
foreach ($words as $word) {
    $messages[$word] = t('analytics.plan.' . $word);
}
$json = static fn(mixed $value) => e(json_encode($value, JSON_INVALID_UTF8_SUBSTITUTE | JSON_THROW_ON_ERROR));
?>
<section class="panel analytics-planner" data-planner data-machines="<?= $json($machines) ?>"
    data-messages="<?= $json((object) $messages) ?>" data-group="<?= e($group) ?>"
    data-api="<?= e(url('/analytics/plan/')) ?>">
    <div class="analytics-heading">
        <div><h2><?= e(t('analytics.view.planner')) ?></h2><p class="hint"><?= e(t('analytics.plan.horizon', ['days' => $horizon])) ?></p></div>
        <button type="button" class="primary" data-bulk disabled><?= e(t('analytics.plan.bulk')) ?></button>
    </div>
    <div class="analytics-actions">
        <label><input type="checkbox" data-all checked> <?= e(t('analytics.plan.all')) ?></label>
        <span class="hint" data-selected></span>
        <label class="analytics-machine-search"><?= e(t('analytics.plan.search')) ?> <input type="search" data-search></label>
    </div>
    <div class="analytics-plan-grid">
        <div class="analytics-toggle-row"><button type="button" class="link" data-toggle-all></button></div>
        <div data-machines-list></div>
    </div>
    <div class="analytics-actions analytics-pagination">
        <button type="button" class="secondary" data-prev aria-label="<?= e(t('analytics.page.previous')) ?>">‹</button>
        <span class="hint" data-range></span>
        <button type="button" class="secondary" data-next aria-label="<?= e(t('analytics.page.next')) ?>">›</button>
        <label><?= e(t('analytics.page.size')) ?> <select data-page-size>
            <?php foreach ([5,10,25,50] as $count): ?><option value="<?= $count ?>"><?= $count ?></option><?php endforeach ?>
            <option value="all"><?= e(t('analytics.page.all')) ?></option>
        </select></label>
    </div>
    <div data-feedback role="status" aria-live="polite"></div>
    <div class="analytics-actions analytics-apply">
        <span data-changes></span>
        <button type="button" class="primary" data-apply disabled><?= e(t('analytics.plan.apply')) ?></button>
        <button type="button" class="secondary" data-reset disabled><?= e(t('analytics.plan.reset')) ?></button>
    </div>
    <div data-last hidden>
        <details><summary data-status-title></summary><ul class="analytics-conflicts" data-command-status></ul></details>
        <button type="button" class="secondary" data-undo><?= e(t('analytics.plan.undo')) ?></button>
    </div>
    <dialog data-confirm aria-labelledby="analytics-confirm-title">
        <h2 id="analytics-confirm-title"><?= e(t('analytics.plan.apply')) ?></h2>
        <p><?= e(t('analytics.plan.warning')) ?></p>
        <ul class="analytics-confirm-list" data-confirm-list></ul>
        <div class="analytics-actions">
            <button type="button" class="secondary" data-close><?= e(t('common.cancel')) ?></button>
            <button type="button" class="primary" data-commit><?= e(t('analytics.plan.apply')) ?></button>
        </div>
    </dialog>
    <div class="analytics-toast" role="status" data-undo-toast hidden>
        <span><?= e(t('analytics.plan.queued_message')) ?></span>
        <button type="button" class="secondary" data-toast-undo><?= e(t('analytics.plan.undo')) ?></button>
    </div>
</section>
