<?php
/** @var \Custos\Domain\DashboardFleet $fleet @var bool $cronLate @var ?string $cronLast @var string $revision */
$filters = ['' => 'agents.chip.all', 'attention' => 'dashboard.attention', 'watch' => 'dashboard.soft'];
?>
<div class="chips" data-fleet-revision="<?= e($revision) ?>" role="group" aria-label="<?= e(t('agents.chips')) ?>" hidden>
    <?php foreach ($filters as $key => $label): ?>
        <button type="button" class="chip" data-filter="<?= $key ?>" aria-pressed="<?= $key === '' ? 'true' : 'false' ?>">
            <?php if ($key !== ''): ?><i class="dot dot-<?= $key === 'attention' ? 'bad' : 'warn' ?>"></i><?php endif ?>
            <?= e(t($label)) ?> <b><?= $fleet->counts[$key] ?></b>
        </button>
    <?php endforeach ?>
    <?php if (count($fleet->groups ?? []) > 1): ?>
        <select data-fleet-group aria-label="<?= e(t('groups.title')) ?>">
            <option value=""><?= e(t('dashboard.all_groups')) ?></option>
            <?php foreach ($fleet->groups as $id => $name): ?>
                <option value="<?= e((string) $id) ?>"><?= e($name === '' ? t('groups.none') : $name) ?></option>
            <?php endforeach ?>
        </select>
    <?php endif ?>
    <button type="button" class="chip" data-fleet-repeated aria-pressed="false" aria-describedby="fleet-repeat-hint">
        <?= e(t('dashboard.repeated')) ?>
    </button>
    <span id="fleet-repeat-hint" class="visually-hidden"><?= e(t('dashboard.repeat_hint')) ?></span>
</div>
<?php if ($fleet->machines === []): ?>
    <p class="empty"><?= e(t('heatmap.empty')) ?></p>
<?php else: ?>
    <p class="empty" data-list-empty hidden><?= e(t('dashboard.fleet.empty')) ?></p>
    <?php include __DIR__ . '/_heatmap.php' ?>
<?php endif ?>
