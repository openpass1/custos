<?php
/** @var \Custos\Domain\RunDay $day @var array $filter @var int $page */
use Custos\Domain\Agents;
?>
<section class="panel" id="expected">
    <h2><?= e(t('runs.day.expected')) ?></h2>
    <p class="note"><?= e(t('runs.day.hint')) ?></p>
    <?php if ($day->slots === []): ?>
        <p class="empty"><?= e(t('runs.day.no_slots')) ?></p>
    <?php else: ?>
        <div class="table-wrap">
            <table class="cards">
                <thead>
                <tr>
                    <th scope="col"><?= e(t('runs.day.when')) ?></th>
                    <th scope="col"><?= e(t('runs.col.agent')) ?></th>
                    <th scope="col"><?= e(t('runs.col.task')) ?></th>
                    <th scope="col"><?= e(t('runs.day.start')) ?></th>
                    <th scope="col"><?= e(t('runs.day.closed')) ?></th>
                </tr>
                </thead>
                <tbody>
                <?php foreach ($day->slots as $slot): ?>
                    <?php
                    $missed = in_array($slot['result'], ['missed', 'missed_offline'], true);
                    $reason = match (true) {
                        $slot['closed_by'] === null => t('task.slot.run'),
                        $slot['closed_by'] === 'run' && $slot['linked_status'] === 'warning' => t('runs.day.warning'),
                        default => t('closed_by.' . $slot['closed_by']),
                    };
                    ?>
                    <tr>
                        <td class="nowrap"><?= e(fmt_time($slot['slot_at'])) ?>
                            <?php if ($slot['kind'] === 'interval'): ?><div class="note"><?= e(t('task.slot.interval')) ?></div><?php endif ?>
                        </td>
                        <td data-label="<?= e(t('runs.col.agent')) ?>"><a href="<?= e(url('/agents/' . $slot['agent_id'])) ?>"><?= e(Agents::name($slot)) ?></a></td>
                        <td data-label="<?= e(t('runs.col.task')) ?>">
                            <?php if ($slot['task_name'] !== null): ?>
                                <a href="<?= e(url('/agents/' . $slot['agent_id'] . '/tasks/' . $slot['task_id'])) ?>"><?= e($slot['task_name']) ?></a>
                            <?php else: ?>
                                <?= e(t('runs.unknown_task')) ?>
                            <?php endif ?>
                        </td>
                        <td class="card-side">
                            <?= badge($slot['result'], t('runs.day.result.' . $slot['result'])) ?>
                            <?php if (!$missed && $slot['linked_run'] !== null): ?>
                                <a href="<?= e(url('/runs/' . $slot['linked_run'])) ?>"><?= e(t('task.slot.run')) ?></a>
                            <?php endif ?>
                        </td>
                        <td data-label="<?= e(t('runs.day.closed')) ?>">
                            <?php if ($slot['closed_at'] !== null): ?>
                                <?= e(fmt_time($slot['closed_at'])) ?>
                                <?php if ($slot['linked_run'] !== null): ?>
                                    · <a href="<?= e(url('/runs/' . $slot['linked_run'])) ?>"><?= e($reason) ?></a>
                                <?php elseif ($slot['closed_by'] !== null): ?>
                                    · <?= e($reason) ?>
                                <?php endif ?>
                            <?php elseif ($missed): ?>
                                <?= e(t('runs.day.open')) ?>
                            <?php else: ?>
                                —
                            <?php endif ?>
                        </td>
                    </tr>
                <?php endforeach ?>
                </tbody>
            </table>
        </div>
        <?php if ($day->pages > 1): ?>
            <nav class="pager" aria-label="<?= e(t('runs.day.expected')) ?>">
                <?php for ($i = max(1, $day->page - 5); $i <= min($day->pages, $day->page + 5); $i++): ?>
                    <?php if ($i === $day->page): ?>
                        <span class="current" aria-current="page"><?= $i ?></span>
                    <?php else: ?>
                        <a href="<?= e(url('/runs', $filter + ['page' => $page, 'slots_page' => $i])) ?>#expected"><?= $i ?></a>
                    <?php endif ?>
                <?php endfor ?>
            </nav>
        <?php endif ?>
    <?php endif ?>
</section>
