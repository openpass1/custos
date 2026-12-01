<?php
$calendarUrl = static fn(DateTimeImmutable|string $date) => url('/analytics', ['group' => $group, 'date' => is_string($date) ? $date : $date->format('Y-m-d')]);
$month = $day->modify('first day of this month');
$previous = $month->modify('-1 day');
$next = $month->modify('+1 month');
$clock = static fn(int $at) => (new DateTimeImmutable('@' . $at))->setTimezone($day->getTimezone())->format('H:i');
$counts = array_count_values(array_map(static fn(array $item) => (int) ($item['pairs'] !== [] || $item['late'] > 0), array_filter($dates)));
$start = $detail['start'];
$end = $detail['end'];
?>
<div class="analytics-calendar">
<section class="panel">
    <div class="analytics-heading">
        <h2><?= e($month->format('m.Y')) ?></h2>
        <div class="analytics-actions">
            <?php if ($previous >= $first): ?><a class="secondary" aria-label="<?= e(t('analytics.month.previous')) ?>" href="<?= e($calendarUrl($previous)) ?>">‹</a><?php endif ?>
            <?php if ($next <= $last): ?><a class="secondary" aria-label="<?= e(t('analytics.month.next')) ?>" href="<?= e($calendarUrl($next)) ?>">›</a><?php endif ?>
        </div>
    </div>
    <div class="analytics-month">
        <?php for ($i = 1; $i <= 7; $i++): ?><span class="hint"><?= e(t('weekday.' . $i)) ?></span><?php endfor ?>
        <?php for ($i = 1; $i < (int) $month->format('N'); $i++): ?><span aria-hidden="true"></span><?php endfor ?>
        <?php foreach ($dates as $date => $entry):
            $number = (int) substr($date, -2);
            $alert = $entry && ($entry['pairs'] || $entry['late']); ?>
            <?php if ($entry === null): ?><span class="hint"><?= $number ?></span><?php else: ?>
                <a class="<?= $alert ? 'attention' : '' ?>" href="<?= e($calendarUrl($date)) ?>"
                    aria-label="<?= e(fmt_day($date) . ($alert ? ' · ' . t('analytics.calendar.alert') : '')) ?>"
                    <?= $date === $day->format('Y-m-d') ? 'aria-current="date"' : '' ?>><?= $number ?><?= $alert ? ' !' : '' ?></a>
            <?php endif ?>
        <?php endforeach ?>
    </div>
    <p class="hint"><?= e(t('analytics.calendar.marked', ['n' => $counts[1] ?? 0])) ?></p>
</section>
<section class="panel">
    <h2><?= e(t('analytics.calendar.day', ['date' => fmt_day($day->format('Y-m-d'))])) ?></h2>
    <p class="hint"><?= e(t($end <= $now ? 'analytics.calendar.fact' : ($start > $now ? 'analytics.calendar.forecast' : 'analytics.calendar.mixed'))) ?></p>
    <p><?= e($from . ' → ' . $to) ?><?php if ($to < $from): ?> · <?= e(t('analytics.window.tomorrow')) ?><?php endif ?></p>
    <?php if ($detail['last']): $finish = $detail['last']; ?>
        <p><?= e(t($finish['run'] === null ? 'analytics.calendar.expected_finish' : 'analytics.calendar.actual_finish', ['time' => $clock($finish['end'])])) ?> · <?= $link($finish) ?></p>
    <?php endif ?>
    <?php if ($detail['late']): ?><p><?= badge('warning', t('analytics.calendar.late', ['n' => $detail['late']])) ?></p><?php endif ?>
    <p><?= e(t('analytics.calendar.conflicts', ['n' => min(count($detail['pairs']), 100) . (count($detail['pairs']) > 100 ? '+' : '')])) ?></p>
    <?php if ($detail['pairs']): ?>
    <ul class="analytics-conflicts">
        <?php foreach (array_slice($detail['pairs'], 0, 100) as $pair): ?>
        <li><?= $link($pair['a']) ?> / <?= $link($pair['b']) ?> · <?= e($pair['uncertain'] ? t('analytics.unknown') : t($pair['seconds'] > 0 ? 'analytics.overlap' : 'analytics.gap', ['time' => fmt_duration(abs($pair['seconds']))])) ?></li>
        <?php endforeach ?>
    </ul>
    <?php endif ?>
    <a class="secondary" href="<?= e(url('/analytics', ['view' => 'planner', 'group' => $group, 'date' => $day->format('Y-m-d')])) ?>"><?= e(t('analytics.view.planner')) ?></a>
</section>
</div>
<section class="panel">
    <h2><?= e(t('analytics.load')) ?></h2>
    <p class="hint"><?= e(t('analytics.intervals', ['zone' => $zone])) ?> <?= e(t('analytics.margin')) ?></p>
    <details><summary><?= e(t('analytics.estimates.title')) ?></summary><p class="hint"><?= e(t('analytics.estimates')) ?></p></details>
    <?php if (!$detail['timeline']): ?><p class="empty"><?= e(t('analytics.day.empty')) ?></p><?php else: ?>
    <div class="analytics-scale" aria-hidden="true"><span><?= e($clock($start)) ?></span><span><?= e($clock((int) (($start + $end) / 2))) ?></span><span><?= e($clock($end)) ?></span></div>
    <?php foreach ($detail['timeline'] as $event):
        $x = 1000 * max(0, $event['start'] - $start) / ($end - $start);
        $width = max(2, 1000 * (min($end, $event['end'] ?? $event['start']) - $start) / ($end - $start) - $x); ?>
        <div class="analytics-slot<?= $event['run'] === null ? ' estimate' : '' ?>">
            <div class="analytics-caption"><?= $link($event) ?>
                <span><?= e($clock($event['start'])) ?> – <?= e($event['end'] === null ? t('analytics.end.unknown') : $clock($event['end'])) ?>
                · <?= e(t($event['run'] === null ? 'analytics.calendar.forecast' : 'analytics.calendar.fact')) ?></span>
            </div>
            <svg viewBox="0 0 1000 8" preserveAspectRatio="none" aria-hidden="true"><rect x="<?= e(round($x, 2)) ?>" width="<?= e(round($width, 2)) ?>" height="8" rx="2"/></svg>
        </div>
    <?php endforeach ?>
    <?php endif ?>
</section>
