<?php use Custos\Domain\ScheduleHistory; ?>
<section class="panel">
    <h2><?= e(t('analytics.history.title')) ?></h2>
    <p class="hint"><?= e(t('analytics.history.hint')) ?></p>
    <?php if (!$batches): ?><p class="empty"><?= e(t('analytics.history.empty')) ?></p><?php endif ?>
    <?php foreach ($batches as $batch):
        $revisions = $lines = [];
        foreach ($batch['entries'] as $key => $entry) {
            $task = $analytics->tasks[$key] ?? null;
            $revisions[$key] = $task['revision'] ?? 0;
            $current = implode(', ', $task['schedule']['times'] ?? []) ?: '—';
            $lines[] = $entry['caption'] . ' · ' . $current . ' → ' . implode(', ', $entry['old']);
        }
        $heading = $batch['scope'] === 'bulk' ? t('analytics.history.bulk', ['n' => count(array_unique(array_column($batch['entries'], 'agent')))])
            : reset($batch['entries'])['machine'];
    ?>
    <div class="history-batch"><div class="analytics-actions">
        <details><summary><strong><?= e($heading) ?></strong> · <?= e(fmt_time($batch['created'])) ?> · <?= e($batch['author']) ?>
            <span class="hint"><?= e(t('analytics.plan.machine', ['n' => count($batch['entries'])])) ?></span>
        </summary><ul>
            <?php foreach ($batch['entries'] as $key => $entry): ?>
            <li><strong><?= e($entry['caption']) ?></strong> · <?= e(implode(', ', $entry['old']) . ' → ' . implode(', ', $entry['new'])) ?>
                <small class="history-current"><?= e(t('analytics.history.current', [
                    'times' => implode(', ', $analytics->tasks[$key]['schedule']['times'] ?? []) ?: '—'])) ?>
                <?php if ($entry['state']): ?> · <?= e(t('analytics.plan.' . $entry['state'])) ?><?php endif ?></small></li>
            <?php endforeach ?>
        </ul></details>
        <form method="post" action="<?= e(url('/analytics/plan/restore')) ?>"
              data-confirm="<?= e(t('analytics.history.confirm') . "\n" . implode("\n", $lines)) ?>">
            <?= csrf_field() ?><input type="hidden" name="scope" value="<?= e($batch['scope']) ?>">
            <input type="hidden" name="batch" value="<?= e($batch['id']) ?>">
            <input type="hidden" name="revision" value="<?= e(ScheduleHistory::revisionToken($revisions)) ?>">
            <button type="submit" class="secondary"><?= e(t('analytics.history.restore')) ?></button>
        </form>
    </div></div>
    <?php endforeach ?>
</section>
