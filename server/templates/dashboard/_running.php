<?php
/** @var list<array> $running @var list<array> $issues */
$kinds = array_count_values(array_column(array_column($issues, 'problem'), 'kind'));
?>
<?php if ($cronLate): ?>
    <div class="alert alert-bad"><?= e($cronLast === null ? t('dashboard.cron.never') : t('dashboard.cron.late', ['time' => fmt_time($cronLast)])) ?></div>
<?php endif ?>
<div class="dashboard-now">
<section class="panel">
    <h2 class="with-link"><?= e(t('dashboard.attention')) ?>
        <a class="h2-link" href="<?= e(url('/problems')) ?>"><?= e(t('dashboard.incidents', ['n' => count($issues)])) ?></a>
    </h2>
    <?php if (!$issues): ?>
        <p class="empty"><?= e(t('dashboard.no_problems')) ?></p>
    <?php else: ?>
        <div class="incident-counts">
            <?php foreach ($kinds as $kind => $number): ?>
                <span><?= e(t('problem.kind.' . $kind)) ?> <b><?= (int) $number ?></b></span>
            <?php endforeach ?>
        </div>
        <?php foreach (array_slice($issues, 0, 3) as $issue): ?>
            <?php
            $p = $issue['problem'];
            $task = $issue['task'];
            $link = '/agents/' . $issue['agent_id'] . ($task ? '/tasks/' . $p['task_id'] : '');
            $last = $task['last_success_at'] ?? null;
            ?>
            <div class="dashboard-incident" data-key="incident-<?= (int) $p['id'] ?>">
                <div>
                    <a href="<?= e(url($link)) ?>"><strong><?= e($issue['name']) ?></strong><?= $task ? ' · ' . e($task['name']) : '' ?></a>
                    <div class="bad-text"><?= e(problem_text($p)) ?></div>
                    <?php if ($task): ?>
                        <div class="note"><?= e($last ? t('dashboard.soft.last_success', ['time' => fmt_time($last)]) : t('dashboard.soft.never_success')) ?></div>
                    <?php endif ?>
                </div>
                <time class="note"><?= e(fmt_time($p['last_at'])) ?></time>
            </div>
        <?php endforeach ?>
    <?php endif ?>
</section>
<section class="panel">
    <h2><?= e(t('dashboard.running')) ?> <span class="count"><?= count($running) ?></span></h2>
    <?php if ($running === []): ?>
        <p class="empty"><?= e(t('dashboard.running.none')) ?></p>
    <?php else: ?>
        <?php foreach ($running as $item): ?>
            <?php include __DIR__ . '/../agents/_progress.php' ?>
        <?php endforeach ?>
    <?php endif ?>
</section>
</div>
