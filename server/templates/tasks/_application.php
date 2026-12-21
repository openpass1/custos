<?php
/** @var array $agent @var ?array $check @var string $taskUrl @var array<string, string> $copyRuns */
use Custos\Domain\ApplicationTasks;

$readiness = $check['readiness'] ?? 'unknown';
$reference = $def['application'];
$supported = ApplicationTasks::supported($reference);
$carbonio = $supported && $reference['kind'] === 'carbonio';
$profile = $supported && $reference['version'] === ApplicationTasks::PROFILE_VERSION;
// A local recheck can change the verification time without changing the backup run.
$reportLink = static function (?string $id) use ($copyRuns): string {
    if (!isset($copyRuns[$id])) {
        return '';
    }
    return '<div><a href="' . e(url('/runs/' . $id)) . '">' . e(t('run.report', ['time' => fmt_time($copyRuns[$id])])) . '</a></div>';
};
?>
<section class="panel">
    <h2><?= e(t('application.title')) ?></h2>
    <p>
        <?= badge(match ($readiness) { 'ready' => 'success', 'blocked' => 'warning', default => 'unknown' }, t('application.readiness.' . $readiness)) ?>
        <?php if (isset($check['checked_at'])): ?><span class="note"><?= e(fmt_time($check['checked_at'])) ?></span><?php endif ?>
    </p>
    <?php if (!$supported): ?>
        <p><?= e(t('application.unsupported')) ?></p>
    <?php elseif ($check === null): ?>
        <p><?= e(t('application.no_check')) ?></p>
    <?php elseif ($check['reason'] !== null): ?>
        <p><?= e(t('application.reason.' . $check['reason'])) ?></p>
    <?php endif ?>
    <?php if (!empty($workspace['rights']['application']) && $supported && !$carbonio
        && ($reference['capture'] ?? '') !== 'lvm' && empty($task['deleted'])): ?>
        <p><?= e(t($profile ? 'workspace.app_profile_task' : 'workspace.app_compare_hint')) ?></p>
        <form method="post" action="<?= e(url('/agents/' . $agent['id'] . '/workspace/appdiscover', ['task' => $task['id']])) ?>">
            <?= csrf_field() ?>
            <input type="hidden" name="revision" value="<?= e($workspace['revision']) ?>">
            <input type="hidden" name="request_id" value="<?= e(\Custos\Infra\Crypto::uuid4()) ?>">
            <button type="submit" class="secondary"><?= e(t('workspace.app_compare')) ?></button>
        </form>
        <?php if ($applicationPlan !== null): ?>
            <p><a href="<?= e(url('/agents/' . $agent['id'] . '/workspace', ['operation' => $applicationPlan])) ?>"><?= e(t('workspace.db_saved_plan')) ?></a></p>
        <?php endif ?>
    <?php elseif ($profile): ?>
        <p><?= e(t('application.profile.' . $reference['capture'])) ?></p>
    <?php elseif ($carbonio): ?>
        <p><?= e(t('application.carbonio_scope')) ?></p>
    <?php else: ?>
        <p class="note"><?= e(t('application.local')) ?></p>
    <?php endif ?>
    <?php if (ordinary_controls($agent) && ApplicationTasks::canAnalyze($agent, $check)): ?>
        <form method="post" action="<?= e(url($taskUrl . '/analyze')) ?>">
            <?= csrf_field() . application_fields($check) ?>
            <button type="submit" class="secondary"><?= e(t('task.action.analyze')) ?></button>
        </form>
    <?php elseif (!$profile && !$carbonio && $check !== null && (!$check['remote'] || empty($agent['allow_remote_edit']))): ?>
        <p class="note"><?= e(t('application.remote_off')) ?></p>
    <?php endif ?>
    <?php if (!empty($check['destinations'])): ?>
        <h3><?= e(t('application.copies')) ?></h3>
        <div class="table-wrap">
            <table class="cards">
                <thead><tr>
                    <th><?= e(t('application.destination')) ?></th>
                    <th><?= e(t('application.result')) ?></th>
                    <th><?= e(t('application.verified')) ?></th>
                </tr></thead>
                <tbody>
                <?php foreach ($check['destinations'] as $d): ?>
                    <tr>
                        <td>
                            <details>
                                <summary><code><?= e(substr($d['destination_id'], 0, 8)) ?></code></summary>
                                <code><?= e($d['destination_id']) ?></code>
                            </details>
                        </td>
                        <td data-label="<?= e(t('application.result')) ?>">
                            <?= badge(match ($d['state']) { 'verified' => 'success', 'unknown' => 'unknown', default => 'warning' },
                                t('application.state.' . $d['state'])) ?>
                            <div class="note" title="<?= e($d['run_id']) ?>"><?= e(fmt_time($d['checked_at'])) ?></div>
                            <?= $reportLink($d['run_id']) ?>
                        </td>
                        <td data-label="<?= e(t('application.verified')) ?>" title="<?= e($d['verified_run_id']) ?>">
                            <?= e(fmt_time($d['verified_at'])) ?>
                            <?= $reportLink($d['verified_run_id']) ?>
                        </td>
                    </tr>
                <?php endforeach ?>
                </tbody>
            </table>
        </div>
        <?php if (!$carbonio): ?><p class="note"><?= e(t('application.scope')) ?></p><?php endif ?>
    <?php endif ?>
</section>
