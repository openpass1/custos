<?php
/**
 * @var array $runs @var array $filter @var ?array $task @var array $agents @var int $page @var int $pages @var int $total
 * @var int $written bytes written by all runs of the filter
 * @var ?\Custos\Domain\RunDay $day @var string $zone @var ?string $groupName
 */
use Custos\Domain\Agents;

$statuses = ['success', 'warning', 'error', 'aborted', 'running', 'no_finish'];
$title = [t('runs.title')];
if ($task !== null) {
    $title[] = $task['name'];
}
if ($day !== null) {
    $title[] = (new DateTimeImmutable($filter['from']))->format(t('runs.day.date'));
}
if ($filter['hours'] !== '') {
    $title[] = t('runs.filter.hours', ['n' => (int) $filter['hours']]);
}
?>
<?php if ($day !== null): ?>
    <p class="crumbs"><a href="<?= e(url('/')) ?>#fleet-list"><?= e(t('runs.day.back')) ?></a> · <?= e(t('runs.day.zone', ['zone' => $zone])) ?></p>
<?php endif ?>
<h1 class="run-journal-title"><?= e(implode(' · ', $title)) ?></h1>
<?php if ($groupName !== null): ?>
    <p class="hint run-journal-title"><?= e(t('agents.filter.group')) ?> · <?= e($groupName) ?></p>
<?php endif ?>

<form method="get" action="<?= e(url('/runs')) ?>" class="filters run-filters">
    <?php if ($filter['task'] !== ''): ?><input type="hidden" name="task" value="<?= e($filter['task']) ?>"><?php endif ?>
    <?php if ($filter['hours'] !== ''): ?><input type="hidden" name="hours" value="<?= e($filter['hours']) ?>"><?php endif ?>
    <?php if ($filter['fleet'] === '1'): ?><input type="hidden" name="fleet" value="1"><?php endif ?>
    <?php if ($groupName !== null): ?><input type="hidden" name="fleet_group" value="<?= e($filter['fleet_group']) ?>"><?php endif ?>
    <label><?= e(t('runs.filter.agent')) ?>
        <select name="agent">
            <option value=""><?= e(t($groupName === null && $filter['fleet'] === '1' ? 'runs.day.fleet' : 'common.all')) ?></option>
            <?php foreach ($agents as $a): ?>
                <option value="<?= e($a['id']) ?>"<?= $filter['agent'] === $a['id'] ? ' selected' : '' ?>><?= e(Agents::name($a)) ?></option>
            <?php endforeach ?>
        </select>
    </label>
    <label><?= e(t('runs.filter.status')) ?>
        <select name="status">
            <option value=""><?= e(t('common.all')) ?></option>
            <?php foreach ($statuses as $s): ?>
                <option value="<?= e($s) ?>"<?= $filter['status'] === $s ? ' selected' : '' ?>><?= e(t('status.' . $s)) ?></option>
            <?php endforeach ?>
        </select>
    </label>
    <label><?= e(t('common.from')) ?> <input type="date" name="from" value="<?= e($filter['from']) ?>"></label>
    <label><?= e(t('common.to')) ?> <input type="date" name="to" value="<?= e($filter['to']) ?>"></label>
    <button type="submit" class="secondary"><?= e(t('common.apply')) ?></button>
    <?php if (array_filter($filter) !== []): ?><a href="<?= e(url('/runs')) ?>"><?= e(t('common.reset')) ?></a><?php endif ?>
    <a class="button-link" href="<?= e(url('/runs/export', $filter)) ?>" title="<?= e(t('runs.export.hint')) ?>"><?= icon('download') ?><?= e(t('runs.export')) ?></a>
</form>

<?php /* Live part: new runs and the end of a running one show up by themselves (app.js); the filter stays as chosen. */ ?>
<div data-part="list" class="run-journal">
<?php if ($day !== null): ?>
    <p class="hint">
        <a href="#expected"><?= e(t('runs.day.expected')) ?> · <?= $day->total ?></a>
        (<?= e(t('runs.day.missed', ['n' => $day->missed])) ?>) ·
        <a href="#actual"><?= e(t('runs.day.actual')) ?> · <?= $total ?></a>
    </p>
    <?php include __DIR__ . '/_expected.php' ?>
<?php endif ?>
<?php if ($runs === []): ?>
    <?php if ($day !== null): ?>
        <section class="panel" id="actual">
            <h2><?= e(t('runs.day.actual')) ?></h2>
            <p class="empty"><?= e(t('runs.day.empty')) ?></p>
        </section>
    <?php else: ?>
        <p class="empty"><?= e(t('runs.empty')) ?></p>
    <?php endif ?>
<?php else: ?>
    <section class="panel" id="actual">
        <?php if ($day !== null): ?><h2><?= e(t('runs.day.actual')) ?></h2><?php endif ?>
        <p class="note"><?= e(t('runs.total', ['n' => $total])) ?><?php if ($written > 0): ?> · <?= e(t('runs.total.written', ['bytes' => fmt_bytes($written)])) ?><?php endif ?></p>
        <?php $showAgent = true; include __DIR__ . '/_table.php'; ?>
    </section>
    <?= pager($page, $pages, '/runs', $filter + ['slots_page' => ($day?->page ?? 1) > 1 ? $day->page : null]) ?>
<?php endif ?>
</div>
