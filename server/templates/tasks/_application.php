<?php
/** @var array $agent @var ?array $check @var string $taskUrl @var array<string, string> $copyRuns */
use Custos\Domain\ApplicationTasks;

$readiness = $check['readiness'] ?? 'unknown';
$attempt = $check['last_attempt'] ?? null;
$reference = $def['application'];
$supported = ApplicationTasks::supported($reference);
$carbonio = $supported && $reference['kind'] === 'carbonio';
$profile = $supported && $reference['version'] === ApplicationTasks::PROFILE_VERSION;
// A local recheck can change the verification time. Keep the ID visible even without a report.
$runDetails = static function (?string $id) use ($copyRuns): string {
    if ($id === null) {
        return '';
    }
    $html = '<div class="note">' . e(t('application.run_id')) . ' <code>' . e($id) . '</code></div>';
    if (isset($copyRuns[$id])) {
        $html .= '<div><a href="' . e(url('/runs/' . $id)) . '">' . e(t('run.report', ['time' => fmt_time($copyRuns[$id])])) . '</a></div>';
    }
    return $html;
};
?>
<section class="panel" id="application">
    <h2><?= e(t('application.title')) ?></h2>
    <?php if ($attempt !== null): ?>
        <h3><?= e(t('application.attempt')) ?></h3>
        <?= badge($attempt['status'] === 'aborted' ? 'warning' : $attempt['status'], t('status.' . $attempt['status'])) ?>
        <?= e(fmt_time($attempt['started_at'])) ?>
        <?php if ($attempt['status'] !== 'running' && !$task['last_attempt_reported'] && !isset($copyRuns[$attempt['run_id']])): ?>
            <span class="note"><?= e(t('application.no_report')) ?></span>
        <?php endif ?>
        <?= $runDetails($attempt['run_id']) ?>
        <?php if ($attempt['status'] === 'aborted'): ?>
            <p class="alert alert-warn"><?= e(t('application.interrupted')) ?></p>
        <?php endif ?>
        <h3><?= e(t('application.readiness')) ?></h3>
    <?php endif ?>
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
                    <?php
                    $verified = isset($d['verified_run_id'], $d['verified_at']);
                    $state = ApplicationTasks::copyState($d);
                    ?>
                    <tr>
                        <td>
                            <details>
                                <summary><code><?= e(substr($d['destination_id'], 0, 8)) ?></code></summary>
                                <code><?= e($d['destination_id']) ?></code>
                            </details>
                        </td>
                        <td data-label="<?= e(t('application.result')) ?>">
                            <?= badge(match ($state) { 'verified' => 'success', 'unknown' => 'unknown', default => 'warning' },
                                t('application.state.' . $state)) ?>
                            <div class="note"><?= e(fmt_time($d['checked_at'])) ?></div>
                            <?= $runDetails($d['run_id']) ?>
                        </td>
                        <td data-label="<?= e(t('application.verified')) ?>">
                            <?php if ($verified && $state !== 'verified' && $d['run_id'] === $d['verified_run_id']): ?>
                                <div><strong><?= e(t('application.historical')) ?></strong></div>
                            <?php elseif ($attempt !== null): ?>
                                <div><strong><?= e(t(match (true) {
                                    !$verified => 'application.no_verification',
                                    $d['verified_run_id'] === $attempt['run_id'] => 'application.same_attempt',
                                    default => 'application.other_attempt',
                                })) ?></strong></div>
                            <?php endif ?>
                            <?= e(fmt_time($d['verified_at'])) ?>
                            <?= $runDetails($d['verified_run_id']) ?>
                        </td>
                    </tr>
                <?php endforeach ?>
                </tbody>
            </table>
        </div>
        <?php if (!empty($task['copy_issues'])): ?>
            <p class="alert alert-warn"><?= e(t('application.check_again', ['n' => $task['copy_issues']])) ?></p>
        <?php endif ?>
        <?php if (!$carbonio): ?><p class="note"><?= e(t('application.scope')) ?></p><?php endif ?>
    <?php elseif ($attempt !== null): ?>
        <p><?= e(t('application.no_verification')) ?></p>
    <?php endif ?>
</section>
