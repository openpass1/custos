<?php
$taskPath = static function (string $key) use ($analytics): string {
    $task = $analytics->tasks[$key];
    return '/agents/' . $task['agent'] . '/tasks/' . $task['id'];
};
$caption = static function (string $key) use ($analytics): string {
    $task = $analytics->tasks[$key];
    return $task['machine'] . ' · ' . $task['name'];
};
$link = static function (array $event) use ($taskPath, $caption): string {
    $path = $event['run'] !== null ? '/runs/' . $event['run'] : $taskPath($event['task']);
    return '<a href="' . e(url($path)) . '">' . e($event['caption'] ?? $caption($event['task'])) . '</a>';
};
?>
<h1><?= e(t('nav.analytics')) ?></h1>
<nav class="tabs analytics-tabs" aria-label="<?= e(t('nav.analytics')) ?>">
<?php foreach ($views as $tab): ?>
    <a class="<?= $tab === $mode ? 'active' : '' ?>"<?= $tab === $mode ? ' aria-current="page"' : '' ?>
       href="<?= e(url('/analytics', ['view' => $tab, 'group' => $group])) ?>"><?= e(t('analytics.view.' . $tab)) ?></a>
<?php endforeach ?>
</nav>
<?php if (!$analytics->groups): ?>
<section class="panel"><p><?= e(t('analytics.empty')) ?></p></section>
<?php else: ?>
<form class="filters analytics-filters" method="get" action="<?= e(url('/analytics')) ?>">
    <input type="hidden" name="view" value="<?= e($mode) ?>">
    <input type="hidden" name="date" value="<?= e($day->format('Y-m-d')) ?>">
    <label><?= e(t('analytics.storage')) ?><select name="group">
        <?php foreach ($analytics->groups as $id => $label): ?>
        <option value="<?= e($id) ?>"<?= $id === $group ? ' selected' : '' ?>><?= e($label) ?></option>
        <?php endforeach ?>
    </select></label>
    <button class="secondary"><?= e(t('common.apply')) ?></button>
</form>
<?php if (in_array($mode, ['calendar', 'planner'], true)): ?>
<form class="filters analytics-filters" id="analytics-window" method="post" action="<?= e(url('/analytics/settings')) ?>">
    <?= csrf_field() ?>
    <input type="hidden" name="change" value="window">
    <input type="hidden" name="view" value="<?= e($mode) ?>">
    <input type="hidden" name="group" value="<?= e($group) ?>">
    <input type="hidden" name="date" value="<?= e($day->format('Y-m-d')) ?>">
    <label><?= e(t('analytics.window.from')) ?><input name="from" type="time" required value="<?= e($from) ?>"></label>
    <label><?= e(t('analytics.window.to')) ?><input name="to" type="time" required value="<?= e($to) ?>"></label>
    <button class="secondary"><?= e(t('common.save')) ?></button>
    <span class="hint"><?= e($zone) ?></span>
</form>
<?php endif ?>
<?php if ($mode === 'calendar'): ?>
    <?php require __DIR__ . '/_calendar.php'; ?>
<?php elseif ($mode === 'planner'): ?>
    <?php require __DIR__ . '/_planner.php'; ?>
<?php elseif ($mode === 'duration'): ?>
<section class="panel"><h2><?= e(t('analytics.slow')) ?></h2>
    <p class="hint"><?= e(t('analytics.slow.hint')) ?></p>
    <?php if (!$slow): ?><p><?= e(t('analytics.slow.empty')) ?></p><?php else: ?>
    <div class="table-wrap"><table><thead><tr>
        <?php foreach (['task','duration.actual','duration.typical','volume','concurrent'] as $col): ?><th><?= e(t('analytics.' . $col)) ?></th><?php endforeach ?>
    </tr></thead><tbody><?php foreach ($slow as $row): ?>
        <tr><td><?= $link($row['run']) ?><div class="hint"><?= e(fmt_unix($row['run']['start'])) ?> · <?= e(t('backup.' . $row['type'])) ?></div></td>
        <td><?= e(fmt_duration($row['duration'])) ?></td><td><?= e(fmt_duration($row['typical'])) ?></td>
        <td><?= e(fmt_bytes($row['bytes'])) ?> / <?= e(fmt_bytes($row['typical_bytes'])) ?></td><td><?= (int) $row['others'] ?></td></tr>
    <?php endforeach ?></tbody></table></div><?php endif ?>
</section>
<?php elseif ($mode === 'protection'): ?>
<section class="panel"><h2><?= e(t('analytics.copies')) ?></h2>
    <p class="hint"><?= e(t('analytics.copies.hint')) ?></p>
    <?php if (!$coverage): ?><p><?= e(t('analytics.empty')) ?></p><?php else: ?>
    <div class="table-wrap"><table><thead><tr>
        <?php foreach (['task','last.success','verified.copy','last.check','bad'] as $col): ?><th><?= e(t('analytics.' . $col)) ?></th><?php endforeach ?>
    </tr></thead><tbody><?php foreach ($coverage as $row): ?>
        <tr><td><a href="<?= e(url($taskPath($row['task']))) ?>"><?= e($caption($row['task'])) ?></a><div class="hint"><?= e($row['dest']['default'] . ' · ' . $row['dest']['path']) ?></div></td>
        <?php foreach (['success','verified_copy','verified'] as $field): ?><td><?= e($row[$field] ? fmt_time($row[$field]) : t('analytics.no.report')) ?>
        <?php if ($row[$field]): ?><div class="hint"><?= e(fmt_ago($row[$field])) ?></div><?php endif ?></td><?php endforeach ?>
        <td><?= e($row['bad'] ?? '—') ?></td></tr>
    <?php endforeach ?></tbody></table></div><?php endif ?>
</section>
<?php endif ?>
<?php if ($unmapped): ?><p class="hint"><?= e(t('analytics.unmapped', ['n' => $unmapped])) ?></p><?php endif ?>
<?php endif ?>
<?php if ($analytics->locations): ?>
<details class="panel"><summary><?= e(t('analytics.groups')) ?></summary>
    <p><?= e(t('analytics.groups.hint')) ?></p>
    <?php foreach ($analytics->locations as $loc): ?>
    <form class="filters analytics-filters" method="post" action="<?= e(url('/analytics/settings')) ?>">
        <?= csrf_field() ?><input type="hidden" name="change" value="alias"><input type="hidden" name="key" value="<?= e($loc['key']) ?>">
        <label><?= e($loc['default'] . ' · ' . $loc['path']) ?><input type="text" name="alias" maxlength="120" value="<?= e($loc['alias']) ?>" placeholder="<?= e(t('analytics.group.name')) ?>"></label>
        <button class="secondary"><?= e(t('common.save')) ?></button>
    </form>
    <?php endforeach ?>
</details>
<?php endif ?>
