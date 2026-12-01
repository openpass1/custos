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
<header class="analytics-heading analytics-title"><h1><?= e(t('nav.analytics')) ?></h1>
<?php if (in_array($mode, ['calendar', 'planner', 'duration'], true)): ?>
<form class="filters analytics-filters analytics-storage" method="get" action="<?= e(url('/analytics')) ?>">
    <input type="hidden" name="view" value="<?= e($mode) ?>">
    <input type="hidden" name="date" value="<?= e($day->format('Y-m-d')) ?>">
    <label><?= e(t('analytics.storage')) ?><select name="group" data-autosubmit>
        <option value="all"<?= $group === 'all' ? ' selected' : '' ?>><?= e(t('analytics.storage.all')) ?></option>
        <?php foreach ($analytics->groups as $id => $label): ?>
        <option value="<?= e($id) ?>"<?= $id === $group ? ' selected' : '' ?>><?= e($label) ?></option>
        <?php endforeach ?>
    </select></label>
    <noscript><button class="secondary"><?= e(t('common.apply')) ?></button></noscript>
</form>
<?php endif ?>
</header>
<nav class="tabs analytics-tabs" aria-label="<?= e(t('nav.analytics')) ?>">
<?php foreach ($views as $tab): ?>
    <a class="<?= $tab === $mode ? 'active' : '' ?>"<?= $tab === $mode ? ' aria-current="page"' : '' ?>
       href="<?= e(url('/analytics', ['view' => $tab, 'group' => $group, 'date' => $day->format('Y-m-d')])) ?>"><?= e(t('analytics.view.' . $tab)) ?></a>
<?php endforeach ?>
</nav>
<?php if (in_array($mode, ['calendar', 'planner'], true)): ?>
<?php require __DIR__ . '/_window.php'; ?>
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
    <?php if (!$coverage): ?><p><?= e(t('analytics.copies.empty')) ?></p><?php else: ?>
    <div class="table-wrap"><table><thead><tr>
        <?php foreach (['task','destination','last.success','verified.copy','last.check','bad'] as $col): ?><th><?= e(t('analytics.' . $col)) ?></th><?php endforeach ?>
    </tr></thead><tbody><?php foreach ($coverage as $task => $rows): foreach ($rows as $i => $row): ?>
        <tr><?php if ($i === 0): ?><th scope="rowgroup" rowspan="<?= count($rows) ?>"><a href="<?= e(url($taskPath($task))) ?>"><?= e($caption($task)) ?></a></th><?php endif ?>
        <td><?= e($row['dest'] ? $row['dest']['default'] . ' · ' . $row['dest']['path'] : '—') ?></td>
        <?php foreach (['success','verified_copy','verified'] as $field): ?><td><?= e($row[$field] ? fmt_time($row[$field]) : t('analytics.no.report')) ?>
        <?php if ($row[$field]): ?><div class="hint"><?= e(fmt_ago($row[$field])) ?></div><?php endif ?></td><?php endforeach ?>
        <td><?= e($row['bad'] ?? '—') ?></td></tr>
    <?php endforeach; endforeach ?></tbody></table></div><?php endif ?>
</section>
<?php endif ?>
<?php if ($unmapped): ?><p class="hint"><?= e(t('analytics.unmapped', ['n' => $unmapped])) ?></p><?php endif ?>
<?php if ($mode === 'settings'): ?>
<section class="panel"><h2><?= e(t('analytics.groups')) ?></h2>
    <p><?= e(t('analytics.groups.hint')) ?></p>
    <?php if (!$analytics->locations): ?><p class="empty"><?= e(t('analytics.groups.empty')) ?></p><?php endif ?>
    <?php foreach ($analytics->locations as $loc): ?>
    <form class="filters analytics-filters" method="post" action="<?= e(url('/analytics/settings')) ?>">
        <?= csrf_field() ?><input type="hidden" name="change" value="alias"><input type="hidden" name="key" value="<?= e($loc['key']) ?>">
        <label><?= e($loc['default'] . ' · ' . $loc['path']) ?><input type="text" name="alias" maxlength="120" value="<?= e($loc['alias']) ?>" placeholder="<?= e(t('analytics.group.name')) ?>"></label>
        <button class="secondary"><?= e(t('common.save')) ?></button>
    </form>
    <?php endforeach ?>
</section>
<?php endif ?>
