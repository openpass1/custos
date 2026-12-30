<?php
/** @var array{days: list<string>, total: array<string, array>, rows: list<array{agent: array, cells: array<string, array>}>} $heatmap */
$byId = [];
foreach ($heatmap['rows'] as $row) {
    $byId[$row['agent']['id']] = $row['cells'];
}
$days = $heatmap['days'];
$cell = function (array $c, string $day, ?string $agentId, ?string $group = null) {
    $title = fmt_day($day);
    foreach (\Custos\Domain\Analytics::DAY_ORDER as $result) {
        if (($c['counts'][$result] ?? 0) > 0) {
            $title .= ' · ' . t('heatmap.' . $result) . ': ' . (int) $c['counts'][$result];
        }
    }
    $class = 'heat heat-' . (in_array($c['worst'], ['aborted', 'no_finish'], true) ? 'warning' : ($c['worst'] ?? 'none'));
    if ($c['worst'] === null) {
        $title .= ' · ' . t('heatmap.none');
        return '<span class="' . $class . '" title="' . e($title) . '"><span class="visually-hidden">' . e($title) . '</span></span>';
    }
    $href = url('/runs', ['agent' => $agentId, 'from' => $day, 'to' => $day, 'fleet' => $agentId === null ? 1 : null, 'fleet_group' => $group]);
    return '<a class="' . $class . '" href="' . e($href) . '" title="' . e($title) . '"><span class="visually-hidden">' . e($title) . '</span></a>';
};
?>
<div class="table-wrap">
    <table class="heatmap">
        <thead>
        <tr>
            <th scope="col"><?= e(t('agents.col.name')) ?></th>
            <?php foreach ($days as $day): ?>
                <th scope="col" class="heat-day<?= (int) (new DateTimeImmutable($day))->format('N') >= 6 ? ' weekend' : '' ?>" title="<?= e(fmt_day($day)) ?>"><?= (int) substr($day, 8, 2) ?></th>
            <?php endforeach ?>
            <th scope="col" class="fleet-last" title="<?= e(t('dashboard.fleet.last_hint')) ?>"><?= e(t('dashboard.fleet.last')) ?></th>
        </tr>
        </thead>
        <?php foreach ($fleet->machines as $agentId => $machine): ?>
            <?php
            $flags = implode(' ', $machine['flags']);
            $first = $machine['problems'][0] ?? null;
            $mark = $machine['marks'] === [] ? null : reset($machine['marks'])[0];
            $label = match (true) {
                $first !== null => t('problem.kind.' . $first['kind']),
                !$machine['online'] => t('status.offline'),
                $mark !== null => t('status.' . $mark),
                $machine['running'] !== null => t('status.running'),
                default => t('status.online'),
            };
            $last = fmt_time($machine['last']);
            $expand = $flags !== '' || $machine['tasks'] !== [];
            $failures = '';
            foreach ($days as $day) {
                $counts = $byId[$agentId][$day]['counts'] ?? [];
                $failures .= !empty($counts['error']) || !empty($counts['missed']) ? '1' : '0';
            }
            ?>
            <tbody data-group data-fleet-id="<?= e((string) ($machine['group'] ?? 'none')) ?>" data-failures="<?= $failures ?>">
            <tr data-key="fleet-<?= e($agentId) ?>" data-sig="<?= e($flags . $label . $last) ?>" data-flags="<?= e($flags) ?>" data-search="">
                <th scope="row">
                    <a class="fleet-name" href="<?= e(url('/agents/' . $agentId)) ?>" title="<?= e($machine['name']) ?>"><?= e($machine['name']) ?></a>
                    <?php if ($expand): ?>
                        <button type="button" class="link fleet-toggle" aria-expanded="true" aria-controls="reasons-<?= e($agentId) ?>" hidden>
                            <?= e($label) ?><?= icon('drop') ?><span class="visually-hidden"><?= e($machine['name']) ?></span>
                        </button>
                    <?php else: ?>
                        <span class="note"><?= e($label) ?></span>
                    <?php endif ?>
                    <span class="fleet-narrow note"><?= e(t('dashboard.fleet.last')) ?> · <?= e($last) ?></span>
                </th>
                <?php foreach ($days as $day): ?>
                    <td><?= $cell($byId[$agentId][$day] ?? ['worst' => null], $day, $agentId) ?></td>
                <?php endforeach ?>
                <td class="fleet-last" title="<?= e(t('dashboard.fleet.last_hint')) ?>"><?= e($last) ?></td>
            </tr>
            <?php if ($expand): ?>
                <tr id="reasons-<?= e($agentId) ?>">
                    <td colspan="<?= count($days) + 2 ?>"><?php include __DIR__ . '/_machine.php' ?></td>
                </tr>
            <?php endif ?>
            </tbody>
        <?php endforeach ?>
        <?php foreach ($groupTotals ?? ['' => $heatmap['total']] as $group => $total): ?>
        <tbody class="fleet-total" data-total="<?= e((string) $group) ?>"<?= $group !== '' ? ' hidden' : '' ?>>
            <tr class="heat-total">
                <th scope="row"><?= e($group === '' ? t('heatmap.all') : ($fleet->groups[$group] ?: t('groups.none'))) ?></th>
                <?php foreach ($days as $day): ?><td><?= $cell($total[$day] ?? ['worst' => null], $day, null, $group === '' ? null : (string) $group) ?></td><?php endforeach ?>
                <td class="fleet-last"></td>
            </tr>
        </tbody>
        <?php endforeach ?>
    </table>
</div>
<div class="legend heat-legend">
    <?php foreach (['success', 'warning', 'missed_offline', 'missed', 'error', 'none'] as $result): ?>
        <span><span class="heat heat-<?= e($result) ?>"></span> <?= e(t($result === 'warning' ? 'heatmap.caution' : 'heatmap.' . $result)) ?></span>
    <?php endforeach ?>
</div>
