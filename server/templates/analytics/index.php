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
    <label><?= e(t('analytics.storage')) ?><select name="group">
        <?php foreach ($analytics->groups as $id => $label): ?>
        <option value="<?= e($id) ?>"<?= $id === $group ? ' selected' : '' ?>><?= e($label) ?></option>
        <?php endforeach ?>
    </select></label>
    <?php if ($mode === 'forecast' || $mode === 'history'): ?>
    <label><?= e(t('analytics.day')) ?><input type="date" name="date" required min="<?= e($first->format('Y-m-d')) ?>" max="<?= e($last->format('Y-m-d')) ?>" value="<?= e($day->format('Y-m-d')) ?>"></label>
    <?php endif ?>
    <button class="secondary"><?= e(t('common.apply')) ?></button>
</form>
<?php if ($mode === 'forecast' || $mode === 'history'): ?>
<section class="panel">
    <h2><?= e(t('analytics.load')) ?> · <?= e($analytics->groups[$group]) ?></h2>
    <p class="empty"><?= e(t('analytics.intervals', ['zone' => $zone])) ?></p>
    <?php if ($mode === 'forecast'): ?><p class="hint"><?= e(t('analytics.estimates')) ?></p><?php endif ?>
    <?php if ($timeline): ?>
    <div class="analytics-scale" aria-hidden="true"><span>00:00</span><span><?= e((new DateTimeImmutable('@' . (int) (($start + $end) / 2)))->setTimezone($day->getTimezone())->format('H:i')) ?></span><span>24:00</span></div>
    <?php foreach ($timeline as $event):
        $x = 1000 * max(0, $event['start'] - $start) / ($end - $start);
        $width = max(2, 1000 * (min($end, $event['end'] ?? $event['start']) - $start) / ($end - $start) - $x); ?>
        <div class="analytics-slot">
            <div class="analytics-caption"><?= $link($event) ?>
                <span><?= e(fmt_unix($event['start'])) ?> – <?= e($event['end'] === null ? t('analytics.end.unknown') : fmt_unix($event['end'])) ?>
                <?php if ($mode === 'forecast' && $event['samples'] < 3): ?> · <?= e(t('analytics.samples', ['n' => $event['samples']])) ?><?php endif ?></span>
            </div>
            <svg viewBox="0 0 1000 8" preserveAspectRatio="none" aria-hidden="true"><rect x="<?= e(round($x, 2)) ?>" width="<?= e(round($width, 2)) ?>" height="8" rx="2"/></svg>
        </div>
    <?php endforeach ?>
    <?php else: ?><p class="empty"><?= e(t('analytics.day.empty')) ?></p><?php endif ?>
</section>
<section class="panel">
    <h2><?= e(t('analytics.conflicts.' . $mode)) ?></h2>
    <p class="hint"><?= e(t('analytics.margin')) ?></p>
    <?php if (!$pairs): ?><p><?= e(t('analytics.clear')) ?></p><?php else: ?>
    <div class="table-wrap"><table><thead><tr>
        <th><?= e(t('analytics.first.task')) ?></th><th><?= e(t('analytics.second.task')) ?></th><th><?= e(t('analytics.spacing')) ?></th>
    </tr></thead><tbody>
    <?php foreach (array_slice($pairs, 0, 100) as $pair): ?>
        <tr><?php foreach (['a','b'] as $side): $ev = $pair[$side]; ?>
            <td><?= $link($ev) ?><div class="hint"><?= e(fmt_unix($ev['start'])) ?> – <?= e(fmt_unix($ev['end'])) ?></div></td>
        <?php endforeach ?>
        <td><?= e($pair['uncertain'] ? t('analytics.unknown') : t($pair['seconds'] > 0 ? 'analytics.overlap' : 'analytics.gap', ['time' => fmt_duration(abs($pair['seconds']))])) ?></td></tr>
    <?php endforeach ?>
    </tbody></table></div>
    <?php if (count($pairs) > 100): ?><p class="hint"><?= e(t('analytics.limit')) ?></p><?php endif ?>
    <?php endif ?>
</section>
<?php if ($choices): ?>
<section class="panel"><h2><?= e(t('analytics.planner')) ?></h2>
    <form method="get" class="filters analytics-filters" action="<?= e(url('/analytics')) ?>">
        <input type="hidden" name="group" value="<?= e($group) ?>">
        <label><?= e(t('analytics.slot')) ?><select name="plan">
        <?php foreach ($choices as $key => $choice): ?>
            <option value="<?= e($key) ?>"<?= $choice === $selected ? ' selected' : '' ?>><?= e($caption($choice['task']['key']) . ' · ' . $choice['slot'] . ' (' . $choice['task']['zone'] . ')') ?></option>
        <?php endforeach ?>
        </select></label>
        <label><?= e(t('analytics.try')) ?><input type="time" name="at" value="<?= e($requested) ?>"></label>
        <button class="secondary"><?= e(t('analytics.planner')) ?></button>
    </form>
    <?php if ($selected !== null): ?>
        <?php if ($suggestion === null): ?><p><?= e(t('analytics.no.slot')) ?></p><?php else: ?>
        <p><strong><?= e($selected['slot'] . ' → ' . $suggestion['time']) ?></strong> · <?= e($selected['task']['zone']) ?></p>
        <p><?= e(t('analytics.preview')) ?></p>
        <ul><?php foreach ($suggestion['events'] as $ev): ?><li><?= e(fmt_unix($ev['start'])) ?> – <?= e(fmt_unix($ev['end'])) ?> (<?= e($zone) ?>)</li><?php endforeach ?></ul>
        <a href="<?= e(url($taskPath($selected['task']['key']) . '/edit')) ?>"><?= e(t('analytics.edit')) ?></a>
        <?php endif ?>
    <?php endif ?>
</section>
<?php endif ?>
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
<?php else: ?>
<section class="panel"><h2><?= e(t('analytics.night.title')) ?></h2>
    <form class="filters analytics-filters" method="post" action="<?= e(url('/analytics/settings')) ?>">
        <?= csrf_field() ?><input type="hidden" name="change" value="deadline"><input type="hidden" name="group" value="<?= e($group) ?>">
        <label><?= e(t('analytics.deadline', ['zone' => $zone])) ?><input type="time" min="00:00" max="11:59" required name="deadline" value="<?= e($deadline) ?>"></label>
        <button class="secondary"><?= e(t('common.save')) ?></button>
    </form>
    <p class="hint"><?= e(t('analytics.night.hint')) ?></p>
    <?php if (!$nights): ?><p><?= e(t('analytics.night.empty')) ?></p><?php else: ?>
    <p><?= e(t('analytics.night.count', ['n' => count(array_filter($nights, fn($n) => $n['late'])), 'total' => count($nights)])) ?></p>
    <div class="table-wrap"><table><thead><tr>
        <?php foreach (['morning','last.task','finish','deadline.result'] as $col): ?><th><?= e(t('analytics.' . $col)) ?></th><?php endforeach ?>
    </tr></thead><tbody><?php foreach ($nights as $date => $night): ?>
        <tr><td><?= e(fmt_day($date)) ?></td><td><?= $link($night['run']) ?></td><td><?= e(fmt_unix($night['run']['end'])) ?></td>
            <td><?= badge($night['late'] ? 'warning' : 'success', t($night['late'] ? 'analytics.late' : 'analytics.on.time')) ?></td></tr>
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
