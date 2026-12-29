<section data-wall-fleet hidden aria-label="<?= e(t('wall.fleet')) ?>">
    <div class="wall-fleet-head">
        <h2 class="wall-fleet-title"><?= e(t('wall.fleet')) ?> <small><?= $machineCount ?></small></h2>
        <span data-wall-page data-template="<?= e(t('wall.page')) ?>"></span>
    </div>
    <div data-wall-grid>
        <?php foreach ($machines as $machine): ?>
            <?php
            $state = match (true) {
                $machine['incident_count'] > 0, isset($machine['marks']['error']) => 'error',
                !$machine['online'] => 'offline',
                $machine['paused'] => 'paused',
                $machine['running_task'] !== null => 'running',
                $machine['marks'] !== [] => 'warning',
                !$machine['task_count'] || $machine['last_success'] === null => 'online',
                default => 'ok',
            };
            $notes = [];
            if ($machine['incident_count'] > 0) {
                $notes[] = t('problem.kind.' . $machine['first_problem']) . ' · ' . t('wall.incident_count', ['n' => $machine['incident_count']]);
            }
            foreach ($machine['marks'] as $kind => $n) {
                $notes[] = t('wall.mark.' . $kind, ['n' => $n]);
            }
            ?>
            <article class="wall-machine" data-wall-machine="<?= e($machine['id']) ?>" data-state="<?= e($state) ?>">
                <div class="wall-machine-head">
                    <h3 class="wall-machine-name"><?= e($publicText($machine['name'])) ?></h3>
                    <span class="wall-machine-status"><?= e(t($machine['online'] ? 'status.online' : 'status.offline')) ?></span>
                </div>
                <?php if ($machine['running_task'] !== null): ?>
                    <div class="wall-machine-detail"><?= e($taskName($machine['run_name'])) ?></div>
                    <?php include __DIR__ . '/_progress.php' ?>
                <?php else: ?>
                    <div class="wall-machine-detail"><?php if (($machine['group_name'] ?? '') !== ''): ?><?= e($publicText($machine['group_name'])) ?> · <?php endif ?><?= e(t('wall.tasks', ['n' => $machine['task_count']])) ?></div>
                    <div class="wall-machine-facts">
                        <?php if (!$machine['online']): ?>
                            <?= e(t('wall.last_seen', ['ago' => fmt_ago($machine['last_heartbeat_at'])])) ?>
                        <?php elseif ($machine['last_success'] !== null): ?>
                            <?= e(t('wall.last_success', ['ago' => fmt_ago($machine['last_success'])])) ?>
                        <?php else: ?>
                            <?= e(t('wall.no_success')) ?>
                        <?php endif ?>
                    </div>
                <?php endif ?>
                <?php if ($notes !== []): ?><div class="wall-machine-facts wall-machine-marks"><?= e(implode(' · ', $notes)) ?></div><?php endif ?>
            </article>
        <?php endforeach ?>
    </div>
</section>
