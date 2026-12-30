<?php
/** @var array $summary @var int $written @var array{least: ?array, soonest: ?array} $storage */
?>
<div class="tiles">
    <a class="tile" href="<?= e(url('/agents')) ?>">
        <span class="tile-label"><?= e(t('dashboard.machines')) ?></span>
        <span class="tile-icon"><?= icon('desktop') ?></span>
        <?php $monitored = $summary['agents'] - $summary['disabled_agents']; ?>
        <span class="tile-value"><?= (int) $summary['online'] ?> <small>/ <?= (int) $monitored ?></small></span>
        <span class="tile-note"><?= e(t('dashboard.machines.online')) ?><?php if ($summary['pending'] > 0): ?>
            · <span class="info-text"><?= e(t('dashboard.machines.pending', ['n' => $summary['pending']])) ?></span><?php endif ?></span>
        <span class="tile-note"><?= e(t('dashboard.machine_counts', ['off' => $monitored - $summary['online'], 'disabled' => $summary['disabled_agents']])) ?></span>
        <?php if ($monitored > 0): ?>
            <svg class="seg-bar" viewBox="0 0 100 6" preserveAspectRatio="none" aria-hidden="true">
                <rect class="seg-ok" width="<?= round(100 * $summary['online'] / $monitored, 2) ?>" height="6"/>
            </svg>
        <?php endif ?>
    </a>
    <a class="tile" href="<?= e(url('/tasks')) ?>">
        <span class="tile-label"><?= e(t('dashboard.tasks')) ?></span>
        <span class="tile-icon<?= (int) $summary['error'] + (int) $summary['missed'] > 0 ? ' bad' : '' ?>"><?= icon('task') ?></span>
        <?php
        // A bar of the task states with a textual breakdown. Widths are SVG
        // attributes: the page allows no inline styles.
        $segments = ['ok' => (int) $summary['ok'], 'warn' => (int) $summary['warning'], 'bad' => (int) $summary['error'] + (int) $summary['missed'],
                  'info' => (int) $summary['running']];
        $total = (int) $summary['tasks'];
        $segments['muted'] = max(0, $total - array_sum($segments));
        $x = 0.0;
        ?>
        <span class="tile-value"><?= $segments['ok'] ?> <small>/ <?= $total ?></small></span>
        <?php if ($total > 0): ?>
            <svg class="seg-bar" viewBox="0 0 100 6" preserveAspectRatio="none" aria-hidden="true">
                <?php foreach ($segments as $kind => $n): ?>
                    <?php if ($n > 0): ?>
                        <?php $width = 100 * $n / $total; ?>
                        <rect class="seg-<?= $kind ?>" x="<?= round($x, 3) ?>" y="0" width="<?= round(max(0.0, $width - ($x + $width < 99.99 ? 0.8 : 0)), 3) ?>" height="6"/>
                        <?php $x += $width; ?>
                    <?php endif ?>
                <?php endforeach ?>
            </svg>
        <?php endif ?>
        <?php $note = t('dashboard.tasks.note', [
            'ok' => $summary['ok'], 'warning' => $summary['warning'], 'error' => $summary['error'],
            'missed' => $summary['missed'], 'running' => $summary['running'],
        ]); ?>
        <span class="tile-note" title="<?= e($note) ?>"><?= e(t('dashboard.tasks.ok')) ?>
            <?php if ($segments['bad']): ?><span class="bad-text"> · <?= e(t('dashboard.tasks.bad')) ?>: <?= $segments['bad'] ?></span><?php endif ?>
            <span class="visually-hidden"><?= e($note) ?></span>
        </span>
    </a>
    <?php $least = $storage['least']; $soonest = $storage['soonest']; ?>
    <?php // The machine page with that destination in view (its storage block, _storage.php, gives each one an id). ?>
    <a class="tile" href="<?= e($least === null ? url('/agents') : url('/agents/' . $least['agent_id']) . '#' . storage_anchor($least)) ?>">
        <span class="tile-label"><?= e(t('dashboard.storage')) ?></span>
        <span class="tile-icon<?= $least !== null && $least['soon'] ? ' bad' : '' ?>"><?= icon('hdd') ?></span>
        <?php if ($least === null): ?>
            <span class="tile-value">—</span>
            <span class="tile-note"><?= e(t('dashboard.storage.none')) ?></span>
        <?php else: ?>
            <span class="tile-value"><?= e(fmt_bytes($least['free_bytes'])) ?></span>
            <?php
            $path = trim((string) $least['path']);
            $name = \Custos\Domain\Agents::name($least);
            $where = t('dashboard.storage.where', ['path' => $path ?: $least['kind'], 'machine' => $name]);
            $totalBytes = (int) $least['total_bytes'];
            $used = $totalBytes > 0 ? max(0, min(100, 100 - 100 * $least['free_bytes'] / $totalBytes)) : null;
            ?>
            <span class="tile-note tile-location" title="<?= e($where) ?>"><?= e($least['label']) ?> ·
                <span<?= $least['soon'] ? ' class="bad-text"' : '' ?>><?= e(forecast_text($least)) ?></span>
            </span>
            <?php if ($used !== null): ?>
                <svg class="seg-bar" viewBox="0 0 100 6" preserveAspectRatio="none" role="img" aria-label="<?= e(t('dashboard.storage.used', ['n' => round($used)])) ?>">
                    <rect class="<?= $least['soon'] ? 'seg-warn' : 'seg-info' ?>" width="<?= round($used, 2) ?>" height="6"/>
                </svg>
            <?php endif ?>
        <?php endif ?>
    </a>
    <?php // The runs of the same 24 hours; the run list sums up what they wrote. ?>
    <a class="tile" href="<?= e(url('/runs', ['hours' => 24])) ?>">
        <span class="tile-label"><?= e(t('dashboard.written')) ?></span>
        <span class="tile-icon"><?= icon('cloud-upload') ?></span>
        <span class="tile-value"><?= e(fmt_bytes($written)) ?></span>
        <span class="tile-note"><?= e(t('dashboard.written.note')) ?></span>
    </a>
</div>
<?php if ($soonest !== null && $soonest !== $least): ?>
    <p class="storage-soon"><a href="<?= e(url('/agents/' . $soonest['agent_id']) . '#' . storage_anchor($soonest)) ?>">
        <?= e(t('dashboard.storage.soonest', [
            'path' => $soonest['path'] ?? $soonest['kind'], 'machine' => \Custos\Domain\Agents::name($soonest),
            'forecast' => forecast_text($soonest),
        ])) ?>
    </a></p>
<?php endif ?>
