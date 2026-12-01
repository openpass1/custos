<?php
$calendarUrl = static fn(DateTimeImmutable|string $date) => url('/analytics', ['group' => $group, 'date' => is_string($date) ? $date : $date->format('Y-m-d')]);
$month = $day->modify('first day of this month');
$previous = $month->modify('-1 day');
$next = $month->modify('+1 month');
$clock = static fn(int $at) => (new DateTimeImmutable('@' . $at))->setTimezone($day->getTimezone())->format('H:i');
$today = (new DateTimeImmutable('@' . $now))->setTimezone($day->getTimezone())->format('Y-m-d');
$monthName = explode('|', t('analytics.month.names'))[(int) $month->format('n') - 1];
$storageNames = static fn(array $ids) => implode(', ', array_map(static fn($id) => $analytics->groups[$id], $ids));
$start = $detail['start'];
$end = $detail['end'];
?>
<div class="analytics-calendar">
<section class="panel calendar-panel">
    <div class="analytics-heading">
        <h2><?= e($monthName . ' ' . $month->format('Y')) ?></h2>
        <div class="analytics-actions calendar-nav">
            <?php foreach ([[$previous, 'previous', '‹', $previous >= $first], [$next, 'next', '›', $next <= $last]] as [$target, $key, $arrow, $active]): ?>
                <?php if ($active): ?><a class="secondary" aria-label="<?= e(t('analytics.month.' . $key)) ?>" href="<?= e($calendarUrl($target)) ?>"><?= $arrow ?></a>
                <?php else: ?><span class="secondary" aria-hidden="true"><?= $arrow ?></span><?php endif ?>
            <?php endforeach ?>
            <a class="link" href="<?= e($calendarUrl($today)) ?>"><?= e(t('analytics.today')) ?></a>
        </div>
    </div>
    <div class="analytics-month">
        <?php for ($i = 1; $i <= 7; $i++): ?><span class="calendar-weekday"><?= e(t('weekday.' . $i)) ?></span><?php endfor ?>
        <?php for ($i = 1; $i < (int) $month->format('N'); $i++): ?><span aria-hidden="true"></span><?php endfor ?>
        <?php foreach ($dates as $date => $entry):
            $number = (int) substr($date, -2);
            if ($entry === null): ?><span class="calendar-disabled"><?= $number ?></span><?php continue; endif;
            $pairs = count($entry['pairs']);
            $late = $entry['late'];
            $runs = count($entry['timeline']);
            $tips = [fmt_day($date), t($entry['end'] <= $now ? 'analytics.calendar.fact' : ($entry['start'] > $now ? 'analytics.calendar.forecast' : 'analytics.calendar.mixed')),
                t('analytics.calendar.runs', ['n' => $runs])];
            if ($pairs) {
                $tips[] = t('analytics.calendar.conflicts', ['n' => $pairs > 100 ? '100+' : $pairs]);
            }
            if ($late) {
                $tips[] = t('analytics.calendar.late', ['n' => $late]);
            }
            $description = implode(' · ', $tips); ?>
            <a class="calendar-date<?= $date === $today ? ' today' : '' ?>" href="<?= e($calendarUrl($date)) ?>"
                aria-label="<?= e($description) ?>" title="<?= e($description) ?>"
                <?= $date === $day->format('Y-m-d') ? 'aria-current="date"' : '' ?>>
                <span><?= $number ?></span><span class="calendar-signals" aria-hidden="true">
                    <?php if ($runs): ?><i class="signal-load"></i><?php endif ?>
                    <?php if ($pairs): ?><i class="signal-overlap"></i><?php endif ?>
                    <?php if ($late): ?><i class="signal-late"></i><?php endif ?>
                </span>
            </a>
        <?php endforeach ?>
    </div>
    <div class="calendar-legend">
        <?php foreach (['load', 'overlap', 'late'] as $signal): ?><span><i class="signal-<?= $signal ?>"></i><?= e(t('analytics.signal.' . $signal)) ?></span><?php endforeach ?>
    </div>
</section>
<section class="panel calendar-detail">
    <div class="analytics-heading">
        <h2><?= e(t('analytics.calendar.day', ['date' => fmt_day($day->format('Y-m-d'))])) ?></h2>
        <span class="calendar-period"><?= e(t($end <= $now ? 'analytics.calendar.fact' : ($start > $now ? 'analytics.calendar.forecast' : 'analytics.calendar.mixed'))) ?></span>
    </div>
    <p><?= e($from === $to ? t('analytics.window.full') : $from . ' → ' . $to) ?><?php if ($to < $from): ?> · <?= e(t('analytics.window.tomorrow')) ?><?php endif ?></p>
    <?php if ($detail['last']): $finish = $detail['last']; ?>
        <p><?= e(t($finish['run'] === null ? 'analytics.calendar.expected_finish' : 'analytics.calendar.actual_finish', ['time' => $clock($finish['end'])])) ?> · <?= $link($finish) ?></p>
    <?php endif ?>
    <?php if ($detail['late']): ?><p><?= badge('warning', t('analytics.calendar.late', ['n' => $detail['late']])) ?></p><?php endif ?>
    <p><?= e(t('analytics.calendar.conflicts', ['n' => min(count($detail['pairs']), 100) . (count($detail['pairs']) > 100 ? '+' : '')])) ?></p>
    <?php if ($detail['pairs']): ?>
    <ul class="analytics-conflicts">
        <?php foreach (array_slice($detail['pairs'], 0, 100) as $pair): ?>
        <li><?= $link($pair['a']) ?> / <?= $link($pair['b']) ?> · <?= e($pair['uncertain'] ? t('analytics.unknown') : t($pair['seconds'] > 0 ? 'analytics.overlap' : 'analytics.gap', ['time' => fmt_duration(abs($pair['seconds']))])) ?>
            <?php if (isset($pair['a']['groups'])): ?><small><?= e($storageNames(array_intersect($pair['a']['groups'], $pair['b']['groups']))) ?></small><?php endif ?></li>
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
                · <?= e(t($event['run'] === null ? 'analytics.calendar.forecast' : 'analytics.calendar.fact')) ?>
                <?php if (isset($event['groups'])): ?> · <?= e($storageNames($event['groups'])) ?><?php endif ?></span>
            </div>
            <svg viewBox="0 0 1000 8" preserveAspectRatio="none" aria-hidden="true"><rect x="<?= e(round($x, 2)) ?>" width="<?= e(round($width, 2)) ?>" height="8" rx="2"/></svg>
        </div>
    <?php endforeach ?>
    <?php endif ?>
</section>
