<?php
/** @var list<array> $tasks Board rows @var array<string, list<array>> $copies MachineCopies::forAgent */
use Custos\Domain\Agents;
use Custos\Domain\ApplicationTasks;
use Custos\Domain\Reports;
use Custos\Domain\Workspace;

$unknown = t('machine.copies.unknown');
$copyDate = static function (?string $date, ?string $runId = null) use ($unknown): string {
    $label = e($date === null ? $unknown : fmt_time($date));
    if ($runId === null) {
        return $label;
    }
    $label .= ' · <code>' . e(substr($runId, 0, 8)) . '</code>';
    return $date === null ? $label : '<a href="' . e(url('/runs/' . $runId)) . '" title="'
        . e(t('machine.copies.run', ['id' => $runId])) . '">' . $label . '</a>';
};
?>
<section class="panel" id="machine-copies">
    <h2><?= e(t('machine.copies')) ?></h2>
    <p class="hint"><?= e(t('machine.copies.note')) ?></p>
    <div class="table-wrap">
        <table class="cards compact">
            <thead><tr>
                <th><?= e(t('run.destination')) ?></th>
                <th><?= e(t('machine.copies.attempt')) ?></th>
                <th><?= e(t('machine.copies.write')) ?></th>
                <th><?= e(t('machine.copies.set')) ?></th>
                <th><?= e(t('storage.set.verified')) ?></th>
                <th><?= e(t('machine.copies.observed')) ?></th>
            </tr></thead>
            <?php foreach ($tasks as $task): ?>
                <?php
                $taskUrl = $base . '/tasks/' . $task['id'];
                $application = isset($task['def']['application']);
                $database = Workspace::databaseTask($task);
                $remote = ordinary_controls($agent) && Agents::canRemoteRestore($agent)
                    && (!ApplicationTasks::protectedTask($task) || ($database && $agent['workspace_managed']
                        && !empty($workspace['owner']) && $workspace['rights']['database']));
                ?>
                <tbody id="copies-<?= e($task['id']) ?>">
                <?php foreach ($copies[$task['id']] as $i => $copy): ?>
                    <?php
                    $attempt = $copy['attempt'];
                    $write = $copy['write'];
                    $state = $copy['state'];
                    $issue = !in_array($state, ['verified', 'unknown'], true);
                    $previous = $copy['historical'];
                    ?>
                    <tr<?= $issue ? ' class="warn-row"' : '' ?>>
                        <td>
                            <a href="<?= e(url($taskUrl)) ?>"><strong><?= e($task['name']) ?></strong></a>
                            <?php if ($copy['position'] !== null): ?>
                                <div class="note"><?= e(t('machine.copies.target', ['n' => $copy['position']])) ?></div>
                            <?php elseif ($copy['id'] !== ''): ?>
                                <details class="note" id="target-<?= e($task['id'] . '-' . $copy['id']) ?>">
                                    <summary><?= e(t('machine.copies.target', ['n' => $i + 1])) ?>
                                        <?php if ($copy['kind'] !== null): ?> · <?= e(t('task_form.destination.kind.' . $copy['kind'])) ?><?php endif ?>
                                        · <code><?= e(substr($copy['id'], 0, 8)) ?></code>
                                    </summary>
                                    <code><?= e($copy['id']) ?></code>
                                </details>
                            <?php else: ?>
                                <div class="note"><?= e($unknown) ?></div>
                            <?php endif ?>
                            <?php if (ApplicationTasks::hasLocalRestoreGuide($task['def'])): ?>
                                <a class="note" href="<?= e(url($taskUrl)) ?>#restore-local"><?= e(t('restore.local_title')) ?></a>
                            <?php elseif ($remote): ?>
                                <a class="note" href="<?= e(url($taskUrl . '/backup-restore')) ?>"><?= e(t('restore.title')) ?></a>
                            <?php elseif ($copy['storage']): ?>
                                <a class="note" href="#<?= e(storage_anchor(['task_id' => $task['id'], 'destination_id' => $copy['id']])) ?>"><?= e(t('storage.title')) ?></a>
                            <?php endif ?>
                        </td>
                        <td data-label="<?= e(t('machine.copies.attempt')) ?>">
                            <?php if ($attempt !== null): ?>
                                <a href="<?= e(url('/runs/' . $attempt['id'])) ?>"><?= e(fmt_time($attempt['started_at'])) ?></a>
                                <?php if ($attempt['dump_failed'] || $attempt['incomplete']): ?>
                                    <div class="bad-text"><?= e(t($attempt['dump_failed'] ? 'run.dump_failed' : 'storage.set.write_failed')) ?></div>
                                <?php elseif ($attempt['status'] === 'success' && !$attempt['has_set']): ?>
                                    <div class="note"><?= e($attempt['has_set'] === null ? $unknown : t('machine.copies.no_set')) ?></div>
                                <?php elseif (in_array($attempt['status'], Reports::FINAL_STATUSES, true)): ?>
                                    <?= badge($attempt['status']) ?>
                                <?php else: ?>
                                    <?= e($unknown) ?>
                                <?php endif ?>
                            <?php elseif (!$task['last_attempt_reported'] && $task['last_attempt_status'] !== null): ?>
                                <?php if (isset($task['application_check']['last_attempt'])): ?>
                                    <?= application_attempt_link($task, $task['application_check']['last_attempt']) ?>
                                    <?php if ($task['last_attempt_status'] !== 'running'): ?>
                                        <div class="note"><?= e(t('application.no_report')) ?></div>
                                    <?php endif ?>
                                <?php elseif (isset($task['unreported'])): ?>
                                    <?= $copyDate($task['unreported']['started_at'], $task['unreported']['id']) ?>
                                    <?= badge('no_finish') ?>
                                <?php else: ?>
                                    <?= badge($task['status'] === 'paused' ? 'paused' : $task['last_attempt_status']) ?>
                                <?php endif ?>
                            <?php else: ?>
                                <span class="note"><?= e($task['last_run_id'] === null ? $unknown : t('run.no_destination')) ?></span>
                            <?php endif ?>
                            <?php if ($task['next_at'] !== null): ?>
                                <div class="note"><?= e(t('task.meta.next', ['time' => fmt_unix($task['next_at'])])) ?></div>
                            <?php endif ?>
                        </td>
                        <td data-label="<?= e(t('machine.copies.write')) ?>">
                            <?= $copyDate($write['finished_at'] ?? null, $write['id'] ?? null) ?>
                            <?php if ($copy['errors']): ?>
                                <div class="note"><?= e(t('machine.copies.errors', ['n' => $copy['errors']])) ?></div>
                            <?php endif ?>
                        </td>
                        <td data-label="<?= e(t('machine.copies.set')) ?>">
                            <?= $copyDate($copy['set_at'], $copy['set_id']) ?>
                            <?php if (!empty($copy['bytes_only'])): ?>
                                <?= badge('error', t('application.state.incomplete')) ?>
                            <?php elseif (!$application && $state !== 'incomplete' && !($state === 'verified' && $copy['composition'] === null)): ?>
                                <div class="note"><?= e(t($copy['composition'] === null ? 'machine.copies.composition' : 'machine.copies.complete')) ?></div>
                            <?php endif ?>
                            <?php if ($issue): ?><div class="bad-text"><?= e(t('machine.copies.review')) ?></div><?php endif ?>
                        </td>
                        <td data-label="<?= e(t('storage.set.verified')) ?>">
                            <?php if (!empty($copy['bytes_only'])): ?>
                                <div class="note"><?= e(t('run.verify.partial')) ?></div>
                            <?php elseif (!$application && $state === 'verified' && $copy['composition'] === null): ?>
                                <span class="note"><?= e(t('storage.set.bytes_only')) ?></span>
                            <?php else: ?>
                                <?= badge($issue ? 'warning' : ($state === 'verified' ? 'success' : 'unknown'), t('application.state.' . $state)) ?>
                            <?php endif ?>
                            <?php if ($copy['verified_at'] !== null): ?><div><?= e(fmt_time($copy['verified_at'])) ?></div><?php endif ?>
                            <?php if ($previous): ?>
                                <div class="note"><?= e(t('machine.copies.history')) ?> · <?= e(fmt_time($previous['verified_at'])) ?></div>
                                <div><?= $copyDate($previous['set_at'], $previous['id']) ?></div>
                            <?php endif ?>
                        </td>
                        <td data-label="<?= e(t('machine.copies.observed')) ?>">
                            <?php if ($copy['observed'] !== null): ?>
                                <?= e(fmt_time($copy['observed'])) ?>
                                <div class="note"><?= e(fmt_ago($copy['observed'])) ?></div>
                            <?php else: ?><?= e($unknown) ?><?php endif ?>
                        </td>
                    </tr>
                <?php endforeach ?>
                </tbody>
            <?php endforeach ?>
        </table>
    </div>
</section>
