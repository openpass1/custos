<?php
use Custos\Domain\Agents;

/** Only labels are displayed. Connection and database choices use the executor's opaque IDs. */
$parent = ['parent' => $operation['id']];
$engine = static fn(array $instance): string => match ($instance['engine']) {
    'mysql' => 'MySQL', 'mariadb' => 'MariaDB', 'postgresql' => 'PostgreSQL',
} . ' ' . $instance['version'] . ' · ' . t('workspace.db_port', ['port' => $instance['port']]);
$step = match ($action) {
    'dbdiscover' => 1,
    'dbinspect', 'dbtrial' => 2,
    'dbplan' => 3,
    default => 4,
};
?>
<ol class="workspace-db-steps">
    <?php for ($i = 1; $i <= 4; $i++): ?>
        <li<?= $i === $step ? ' aria-current="step"' : '' ?>><?= $i ?>. <?= e(t('workspace.db_step.' . $i)) ?></li>
    <?php endfor ?>
</ol>
<?php if ($action === 'dbdiscover'): ?>
    <p><?= e(t('workspace.db_intro')) ?></p>
    <?php if (!$reply['instances']): ?><p class="hint"><?= e(t('workspace.db_empty')) ?></p><?php endif ?>
    <?php foreach ($reply['instances'] as $instance): ?>
        <div class="workspace-db-row">
            <div>
                <strong><?= e($engine($instance)) ?></strong>
                <?= badge($instance['ready'] ? 'ok' : 'warn', t($instance['ready'] ? 'workspace.db_ready' : 'workspace.db_tools')) ?>
            </div>
            <?php if ($instance['ready'] && $fresh): ?>
                <?= $start('dbinspect', $parent + ['instance_id' => $instance['id']]) ?><?= $submit('dbinspect') ?>
            <?php elseif (!$instance['ready']): ?>
                <span class="hint"><?= e(t('workspace.error.' . ($instance['code'] ?? 'unavailable'))) ?></span>
            <?php endif ?>
        </div>
    <?php endforeach ?>
    <?php if (!$fresh): ?><p class="hint"><?= e(t('workspace.consumed')) ?></p><?php endif ?>
<?php elseif ($action === 'dbinspect' || $action === 'dbtrial'): ?>
    <?php if ($action === 'dbtrial'): ?>
        <p class="good-text" data-trial-result><?= e(t('workspace.db_trial_ok')) ?></p>
    <?php endif ?>
    <h3><?= e($engine($reply['instance'])) ?></h3>
    <?php if (!$reply['databases']): ?>
        <p><?= e(t('workspace.db_no_names')) ?></p>
    <?php elseif (!$fresh || (!$rights['check'] && (!$rights['run_database'] || $action === 'dbtrial'))): ?>
        <ul><?php foreach ($reply['databases'] as $entry): ?><li><bdi><?= e($entry['name']) ?></bdi></li><?php endforeach ?></ul>
        <p class="hint"><?= e(t($fresh ? 'workspace.db_permission' : 'workspace.consumed')) ?></p>
    <?php else: ?>
        <?php $primary = $rights['check'] ? 'dbplan' : 'dbtrial'; ?>
        <?= $start($primary, $parent, 'workspace-db-form') ?>
            <div class="workspace-grid">
                <div>
                    <h3><?= e(t('workspace.db_names')) ?></h3>
                    <p class="hint"><?= e(t('workspace.db_choose')) ?></p>
                    <?php if (count($reply['databases']) > 8): ?>
                        <input type="search" data-db-filter aria-label="<?= e(t('workspace.db_search')) ?>" placeholder="<?= e(t('workspace.db_search')) ?>">
                    <?php endif ?>
                    <div class="workspace-db-list">
                        <?php foreach ($reply['databases'] as $entry): ?>
                            <label class="check">
                                <input name="ids[]" type="checkbox" value="<?= e($entry['id']) ?>"<?= ($draft ? in_array($entry['id'], $draft['ids'], true) : $action === 'dbtrial') ? ' checked' : '' ?>>
                                <bdi><?= e($entry['name']) ?></bdi>
                            </label>
                        <?php endforeach ?>
                    </div>
                    <?php if ($rights['run_database'] && $action === 'dbinspect'): ?>
                        <p class="hint"><?= e(t('workspace.db_trial_hint')) ?></p>
                        <?php if ($rights['check']): ?>
                            <button type="button" class="secondary" data-db-call="dbtrial"><?= e(t('workspace.action.dbtrial')) ?></button>
                        <?php endif ?>
                    <?php endif ?>
                    <?php if (!$rights['check']): ?><p class="hint"><?= e(t('workspace.db_permission')) ?></p><?php endif ?>
                </div>
                <?php if ($rights['check']): ?>
                    <div class="workspace-db-settings">
                        <label><?= e(t('workspace.name')) ?>
                            <input name="name" type="text" required maxlength="128" value="<?= e($draft['name'] ?? '') ?>" placeholder="<?= e(t('workspace.db_example')) ?>" autocomplete="off">
                        </label>
                        <div>
                            <strong><?= e(t('workspace.db_destinations')) ?></strong>
                            <p class="hint"><?= e(t('workspace.db_dest_hint')) ?></p>
                            <?php for ($n = 1; $n <= 4; $n++): ?>
                                <?php if ($n === 2): ?><details<?= isset($draft['destinations'][1]) ? ' open' : '' ?>><summary><?= e(t('workspace.db_add_destination')) ?></summary><?php endif ?>
                                <div class="workspace-db-path">
                                    <input type="text" name="destinations[]" aria-label="<?= e(t('workspace.destination')) ?> <?= $n ?>"
                                           value="<?= e($draft['destinations'][$n - 1] ?? '') ?>" placeholder="<?= $n === 1 ? '/srv/backup' : e(t('workspace.db_optional')) ?>" maxlength="1024" spellcheck="false" autocomplete="off"<?= $n === 1 ? ' required' : '' ?>>
                                    <?php if ($rights['browse']): ?>
                                        <button type="button" class="secondary small" data-db-call="list"><?= icon('folder') ?><?= e(t('workspace.db_browse')) ?></button>
                                    <?php endif ?>
                                </div>
                            <?php endfor ?>
                            </details>
                        </div>
                        <div class="workspace-db-options">
                            <label><?= e(t('workspace.hour', ['zone' => $agent['time_zone']])) ?>
                                <select name="hour">
                                    <option value="-1"><?= e(t('workspace.manual')) ?></option>
                                    <?php if ($rights['run_database']): ?>
                                        <?php for ($hour = 0; $hour < 24; $hour++): ?><option value="<?= $hour ?>"<?= ($draft['hour'] ?? null) === $hour ? ' selected' : '' ?>><?= sprintf('%02d:00', $hour) ?></option><?php endfor ?>
                                    <?php endif ?>
                                </select>
                            </label>
                            <label><?= e(t('workspace.db_format')) ?>
                                <select name="format">
                                    <option value="zip">ZIP</option>
                                    <option value="none"<?= ($draft['format'] ?? null) === 'none' ? ' selected' : '' ?>><?= e(t('workspace.db_folder')) ?></option>
                                </select>
                            </label>
                        </div>
                        <p class="hint"><?= e(t('workspace.db_retention')) ?></p>
                    </div>
                <?php endif ?>
            </div>
            <div class="workspace-db-feedback" aria-live="polite" role="status" data-db-feedback
                 data-wait="<?= e(t('workspace.db_wait')) ?>" data-lost="<?= e(t('workspace.db_lost')) ?>"
                 data-empty="<?= e(t('workspace.empty')) ?>" data-select="<?= e(t('workspace.db_select')) ?>"
                 data-roots="<?= e(t('workspace.roots')) ?>" data-partial="<?= e(t('workspace.truncated')) ?>"
                 data-invalid="<?= e(t('workspace.db_invalid')) ?>"></div>
            <?= $submit($primary, '') ?>
    <?php endif ?>
<?php elseif ($action === 'dbplan'): ?>
    <h3><?= e($reply['name']) ?></h3>
    <div class="workspace-grid">
        <div>
            <strong><?= e($engine($reply['instance'])) ?></strong>
            <ol>
                <?php foreach ($reply['databases'] as $entry): ?><li><bdi><?= e($entry['name']) ?></bdi></li><?php endforeach ?>
            </ol>
            <p class="hint"><?= e(t('workspace.db_order')) ?></p>
        </div>
        <div>
            <strong><?= e(t('workspace.db_destinations')) ?></strong>
            <ol>
                <?php foreach ($reply['destinations'] as $i => $path): ?>
                    <li><code><?= e($path) ?></code> · <?= e(t('workspace.db_free', ['free' => fmt_bytes($reply['free_bytes'][$i])])) ?></li>
                <?php endforeach ?>
            </ol>
        </div>
    </div>
    <p><?= e($reply['format'] === 'zip' ? 'ZIP' : t('workspace.db_folder')) ?> · <?= e(t('workspace.db_retention')) ?></p>
    <p><?= e($reply['hour'] === -1 ? t('workspace.manual') : t('workspace.daily',
        ['time' => sprintf('%02d:00', $reply['hour']), 'zone' => $reply['zone']])) ?>
        <?php if (isset($reply['next_utc'])): ?>
            · <?= e(t('workspace.db_next', ['time' => fmt_local($reply['next_utc'], $reply['zone']) . ' (' . $reply['zone'] . ')'])) ?>
        <?php endif ?>
    </p>
    <?php if ($fresh && isset($reply['confirmation'])): ?>
        <p class="hint"><?= e(t('workspace.db_save_hint', ['time' => fmt_time($operation['expires_at'], true)])) ?></p>
        <?= $start('dbsave', $parent) ?><?= $submit('dbsave', '') ?>
    <?php else: ?><p class="hint"><?= e(t('workspace.consumed')) ?></p><?php endif ?>
<?php else: ?>
    <?php $taskId = $reply['task_id'] ?? $operation['payload']['database']['task_id']; ?>
    <p><?= e(t('workspace.complete.' . $action)) ?></p>
    <?php if (isset($databaseTasks[$taskId])): ?>
        <a class="button-link primary" href="<?= e(url($machine . '/tasks/' . $taskId)) ?>"><?= icon('clock') ?><?= e(t('workspace.db_follow')) ?></a>
        <?php if ($action === 'dbsave' && $rights['run_database']): ?>
            <a class="button-link" href="#database-<?= e($taskId) ?>"><?= icon('play') ?><?= e(t('workspace.action.dbrun')) ?></a>
        <?php endif ?>
    <?php else: ?>
        <p class="hint"><?= e(t('workspace.db_config_wait')) ?></p>
    <?php endif ?>
<?php endif ?>
