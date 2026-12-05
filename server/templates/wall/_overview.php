<section data-wall-overview aria-label="<?= e(t('wall.overview')) ?>">
    <div class="wall-section-head"><h2><?= e(t('wall.overview')) ?></h2></div>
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
        <section class="wall-panel" data-wall-panel="incidents">
            <h2><?= e(t('wall.incidents')) ?> <small><?= $incidentCount ?></small></h2>
            <?php if ($incidentCount === 0): ?>
                <p class="wall-empty"><?= e(t($machineCount ? 'wall.all_good' : 'wall.no_machines')) ?></p>
            <?php else: ?>
                <ul class="wall-list">
                    <?php foreach (array_slice($problems, 0, $limit) as $p): ?>
                        <li class="wall-list-item" data-kind="<?= e($p['kind']) ?>">
                            <strong><?= e($publicText($p['agent']['name'])) ?><?php if (($p['task_id'] ?? '') !== ''): ?> · <?= e($taskName($p['task_name'])) ?><?php endif ?></strong>
                            <div class="wall-detail"><?= e($publicText(problem_text($p))) ?></div>
                            <div class="wall-meta"><?= e(t('wall.opened', ['ago' => fmt_ago($p['opened_at'])])) ?></div>
                        </li>
                    <?php endforeach ?>
                </ul>
                <?php if ($incidentCount > $limit): ?><div class="wall-more"><?= e(t('wall.more', ['n' => $incidentCount - $limit])) ?></div><?php endif ?>
            <?php endif ?>
        </section>

        <section class="wall-panel" data-wall-panel="running">
            <h2><?= e(t('dashboard.running')) ?> <small><?= count($running) ?></small></h2>
            <?php if ($running === []): ?>
                <p class="wall-empty"><?= e(t('dashboard.running.none')) ?></p>
            <?php else: ?>
                <ul class="wall-list">
                    <?php foreach (array_slice($running, 0, $limit) as $machine): ?>
                        <li class="wall-list-item wall-run">
                            <strong><?= e($publicText($machine['name'])) ?></strong>
                            <div class="wall-detail"><?= e($taskName($machine['run_name'])) ?></div>
                            <?php include __DIR__ . '/_progress.php' ?>
                        </li>
                    <?php endforeach ?>
                </ul>
                <?php if (count($running) > $limit): ?><div class="wall-more"><?= e(t('wall.more', ['n' => count($running) - $limit])) ?></div><?php endif ?>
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
                            <div class="wall-detail"><strong><?= e($publicText(\Custos\Domain\Agents::name($row))) ?> · <?= e($publicText(trim((string) $row['path']) !== '' ? $row['path'] : t('wall.no_path'))) ?></strong></div>
                            <?php if ((float) $row['total_bytes'] > 0): ?>
                                <?php $used = max(0, min(100, (int) round(100 * (1 - (float) $row['free_bytes'] / (float) $row['total_bytes'])))); ?>
                                <div class="wall-space-reading"><?= e(t('wall.free_total', ['free' => fmt_bytes($row['free_bytes']), 'total' => fmt_bytes($row['total_bytes'])])) ?></div>
                                <meter class="wall-storage-meter" min="0" max="100" value="<?= $used ?>" aria-label="<?= e(t('wall.used', ['n' => $used])) ?>"><?= $used ?> %</meter>
                            <?php else: ?>
                                <div class="wall-space-reading"><?= e(t('wall.free', ['size' => fmt_bytes($row['free_bytes'])])) ?></div>
                            <?php endif ?>
                            <div class="wall-forecast" data-state="<?= e($row['state'] ?? 'unknown') ?>" data-soon="<?= (int) $row['soon'] ?>">
                                <strong><?= e(forecast_text($row)) ?></strong><?php if ($row['state'] === 'filling'): ?> <span class="wall-forecast-note"><?= e(t('wall.current_rate')) ?></span><?php endif ?>
                            </div>
                            <div class="wall-meta"><?= e(t('wall.measured', ['time' => fmt_time($row['recorded_at'])])) ?></div>
                        </li>
                    <?php endforeach ?>
                </ul>
            <?php endif ?>
        </section>
    </div>
</section>
