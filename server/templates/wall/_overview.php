<section data-wall-overview aria-label="<?= e(t('wall.overview')) ?>">
    <div class="wall-section-head">
        <h2><?= e(t('wall.overview')) ?></h2>
        <div class="wall-week">
            <span><?= e(t('wall.week')) ?></span>
            <?php foreach ($days as $day => $number): ?>
                <span data-wall-day="<?= e($day) ?>"<?= $number ? ' class="wall-day-bad"' : '' ?>><?= e(fmt_day($day)) ?> <strong><?= $number ?? '—' ?></strong></span>
            <?php endforeach ?>
        </div>
    </div>
    <div class="wall-tiles">
        <div class="wall-tile" data-wall-metric="online" data-count="<?= $online ?>">
            <span class="wall-tile-label"><?= e(t('wall.online')) ?></span>
            <span class="wall-tile-value"><?= $online ?><small> / <?= $machineCount ?></small></span>
        </div>
        <div class="wall-tile<?= $machineCount > $online ? ' wall-tile-warn' : '' ?>" data-wall-metric="offline" data-count="<?= $machineCount - $online ?>">
            <span class="wall-tile-label"><?= e(t('wall.offline_machines')) ?></span>
            <span class="wall-tile-value"><?= $machineCount - $online ?></span>
        </div>
        <div class="wall-tile<?= $incidentCount ? ' wall-tile-bad' : '' ?>" data-wall-metric="incidents" data-count="<?= $incidentCount ?>">
            <span class="wall-tile-label"><?= e(t('wall.incidents')) ?></span>
            <span class="wall-tile-value"><?= $incidentCount ?></span>
            <span class="wall-tile-note" data-wall-space-incidents="<?= $spaceIncidents ?>"><?= e(t('wall.space_incidents', ['n' => $spaceIncidents])) ?></span>
        </div>
        <div class="wall-tile wall-tile-results">
            <span class="wall-tile-label"><?= e(t('wall.runs_24h')) ?></span>
            <div class="wall-results">
                <?php foreach ($results as $key => $n): ?>
                    <span class="wall-result" data-wall-result="<?= e($key) ?>" data-count="<?= $n ?>">
                        <strong><?= $n ?></strong> <?= e(t('wall.result.' . $key)) ?>
                    </span>
                <?php endforeach ?>
            </div>
        </div>
    </div>

    <?php if (array_sum($soft) > 0): ?>
        <div class="wall-soft-strip">
            <?php foreach (array_filter($soft) as $kind => $n): ?>
                <span data-wall-soft="<?= e($kind) ?>"><?= e(t('wall.mark.' . $kind, ['n' => $n])) ?></span>
            <?php endforeach ?>
        </div>
    <?php endif ?>

    <div class="wall-overview-panels">
        <section class="wall-panel" data-wall-panel="incidents" data-wall-list="incidents" data-limit="<?= $limit ?>">
            <h2><?= e(t('wall.incidents')) ?> <small data-wall-range data-template="<?= e(t('wall.range')) ?>"><?= $incidentCount <= $limit ? $incidentCount : e(t('wall.range', ['from' => 1, 'to' => $limit, 'all' => $incidentCount])) ?></small></h2>
            <?php if ($incidentCount === 0): ?>
                <p class="wall-empty"><?= e(t($machineCount ? 'wall.all_good' : 'wall.no_machines')) ?></p>
            <?php else: ?>
                <ul class="wall-list">
                    <?php foreach ($problems as $i => $p): ?>
                        <li class="wall-list-item" data-kind="<?= e($p['kind']) ?>" data-wall-item="<?= e($p['key']) ?>"<?= $i >= $limit ? ' hidden' : '' ?>>
                            <strong><?= e($p['name']) ?><?php if ($p['task'] !== null): ?> · <?= e($p['task']) ?><?php endif ?></strong>
                            <div class="wall-detail"><?= e($p['details'] === null ? t('wall.reason.' . $p['kind']) : $publicText(problem_text($p['details']))) ?></div>
                            <div class="wall-meta"><?= e(t('wall.opened', ['ago' => fmt_ago($p['opened'])])) ?> · <?= e(fmt_time($p['event'])) ?></div>
                        </li>
                    <?php endforeach ?>
                </ul>
            <?php endif ?>
        </section>

        <section class="wall-panel" data-wall-panel="running" data-wall-list="running" data-limit="<?= $limit ?>">
            <h2><?= e(t('dashboard.running')) ?> <small data-wall-range data-template="<?= e(t('wall.range')) ?>"><?= count($running) ?></small></h2>
            <?php if ($running === []): ?>
                <p class="wall-empty"><?= e(t('dashboard.running.none')) ?></p>
            <?php else: ?>
                <ul class="wall-list">
                    <?php foreach (array_values($running) as $i => $machine): ?>
                        <li class="wall-list-item wall-run" data-wall-item="<?= e($machine['id']) ?>"<?= $i >= $limit ? ' hidden' : '' ?>>
                            <strong><?= e($machine['name']) ?></strong>
                            <div class="wall-detail"><?= e($machine['run_name']) ?></div>
                            <?php include __DIR__ . '/_progress.php' ?>
                        </li>
                    <?php endforeach ?>
                </ul>
            <?php endif ?>
        </section>

        <section class="wall-panel" data-wall-panel="storage">
            <h2><?= e(t('wall.storage')) ?></h2>
            <?php if ($storage['least'] === null): ?>
                <p class="wall-empty"><?= e(t('wall.no_space_data')) ?></p>
            <?php else: ?>
                <ul class="wall-list">
                    <?php foreach ($storage as $kind => $row): ?>
                        <?php if ($row === null || ($kind === 'soonest' && $row === $storage['least'])) { continue; } ?>
                        <li class="wall-list-item">
                            <span class="wall-meta"><?= e(t('wall.storage.' . $kind)) ?></span>
                            <div class="wall-detail"><strong><?= e($row['name']) ?> · <?= e($row['location']) ?></strong></div>
                            <?php if ((float) $row['total_bytes'] > 0): ?>
                                <?php $used = max(0, min(100, (int) round(100 * (1 - (float) $row['free_bytes'] / (float) $row['total_bytes'])))); ?>
                                <div class="wall-space-reading"><?= e(t('wall.free_total', ['free' => fmt_bytes($row['free_bytes']), 'total' => fmt_bytes($row['total_bytes'])])) ?></div>
                                <meter class="wall-storage-meter" min="0" max="100" value="<?= $used ?>" aria-label="<?= e(t('wall.used', ['n' => $used])) ?>"><?= $used ?> %</meter>
                            <?php else: ?>
                                <div class="wall-space-reading"><?= e(t('wall.free', ['size' => fmt_bytes($row['free_bytes'])])) ?></div>
                            <?php endif ?>
                            <div class="wall-forecast" data-state="<?= e($row['state'] ?? 'unknown') ?>" data-soon="<?= (int) $row['soon'] ?>">
                                <strong><?= e(($row['state'] ?? 'unknown') === 'unknown' ? t('wall.no_forecast') : forecast_text($row)) ?></strong><?php if ($row['state'] === 'filling'): ?> <span class="wall-forecast-note"><?= e(t('wall.current_rate')) ?></span><?php endif ?>
                            </div>
                            <div class="wall-meta"><?= e(t('wall.measured', ['time' => fmt_time($row['recorded_at'])])) ?></div>
                        </li>
                    <?php endforeach ?>
                </ul>
            <?php endif ?>
        </section>
    </div>
    <?php if ($destinations['pages'] !== []): ?>
        <section class="wall-targets" data-wall-list="targets" data-limit="1" aria-label="<?= e(t('wall.targets')) ?>">
            <div class="wall-target-count">
                <strong><?= e(t('wall.targets')) ?></strong>
                <span data-wall-issues="<?= $destinations['issues'] ?? '' ?>"><?= e(t('wall.target_problems', ['n' => $destinations['issues'] ?? '—'])) ?></span>
            </div>
            <?php foreach ($destinations['pages'] as $i => $page): ?>
                <?php $machine = $machines[$page['agent']]; ?>
                <div class="wall-target-page" data-wall-item="<?= e($page['key']) ?>"<?= $i ? ' hidden' : '' ?>>
                    <div>
                        <strong><?= e($machine['name']) ?> · <?= e($page['title']) ?></strong>
                        <span><?= e(t('wall.last_seen', ['ago' => fmt_ago($machine['last_heartbeat_at'])])) ?></span>
                    </div>
                    <?php foreach ($page['targets'] as $target): ?>
                        <div data-wall-target="<?= $target['number'] ?>"<?= $target['issue'] ? ' class="wall-target-issue"' : '' ?>>
                            <strong>
                                <?= e(t('wall.target.' . $target['kind'])) ?> #<?= $target['number'] ?> ·
                                <?= e(match ($target['write']) {
                                    'unknown' => t('wall.target_unknown'),
                                    'no_set' => t('machine.copies.no_set'),
                                    'incomplete' => t('application.state.incomplete'),
                                    default => t('status.' . $target['write']),
                                }) ?>
                                <?php if ($target['at'] !== null): ?> · <?= e(fmt_time($target['at'])) ?><?php endif ?>
                            </strong>
                            <span>
                                <?php if ($target['failures'] > 1): ?><?= e(t('wall.failures', ['n' => $target['failures']])) ?> · <?php endif ?>
                                <?= e($target['check'] === 'bytes_only' ? t('storage.set.bytes_only') : t('wall.check', ['state' => t('application.state.' . $target['check'])])) ?>
                                <?php if ($target['checked'] !== null): ?> · <?= e(fmt_time($target['checked'])) ?><?php endif ?>
                            </span>
                        </div>
                    <?php endforeach ?>
                </div>
            <?php endforeach ?>
        </section>
    <?php endif ?>
</section>
