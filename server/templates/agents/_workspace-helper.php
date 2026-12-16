<?php
use Custos\Domain\Agents;
// Scoped operator decisions reference a prior operation. No confirmation secret or full task crosses the browser.
$parent = ['parent' => $operation['id']];
$input = $operation['payload']['helper'];
$connections = $reply['connections'] ?? (isset($reply['connection']) ? [$reply['connection']] : []);
?>
<?php if ($action === 'connections' && !$connections): ?>
    <p><?= e(t('workspace.no_connections')) ?></p>
<?php endif ?>

<?php foreach ($connections as $connection): ?>
    <?php $ref = ['connection_id' => $connection['id']]; ?>
    <div class="workspace-connection">
        <h3><?= e($connection['host'] . ':' . $connection['port']) ?> <?= badge($connection['confirmed'] ? 'ok' : 'muted',
            t($connection['confirmed'] ? 'workspace.confirmed' : 'workspace.unconfirmed')) ?></h3>
        <?php if (isset($connection['scope'])): ?>
            <?php $scope = $connection['scope']; ?>
            <div class="workspace-scope-list">
                <div>
                    <strong><?= e(t('workspace.scope_folders')) ?> · <?= count($scope['roots']) ?></strong>
                    <?php if (!empty($connection['file_system'])): ?>
                        <span class="note"><?= e($connection['file_system']) ?> · <?= e($connection['mount'] ?? '') ?></span>
                    <?php endif ?>
                    <?php foreach ($scope['roots'] as $root): ?><code><?= e($root) ?></code><?php endforeach ?>
                </div>
                <div>
                    <strong><?= e(t('workspace.scope_omit')) ?> · <?= count($scope['excludes']) ?></strong>
                    <?php foreach ($scope['excludes'] as $pattern): ?><code><?= e($pattern) ?></code><?php endforeach ?>
                </div>
                <div>
                    <?php if ($scope['engine']): ?>
                        <?php if ($scope['engine'] === 'sqlite'): ?>
                            <strong><?= e(t('workspace.scope_sqlite_files')) ?> · <?= count($scope['databases']) ?></strong>
                            <span class="note"><?= e(t('workspace.scope_sqlite_limit')) ?></span>
                        <?php else: ?>
                            <strong><?= e(['postgresql' => 'PostgreSQL', 'mysql' => 'MySQL', 'mariadb' => 'MariaDB'][$scope['engine']]) ?>
                                · <?= e(t('workspace.db_port', ['port' => $scope['port']])) ?></strong>
                        <?php endif ?>
                        <?php foreach ($scope['databases'] as $name): ?><code><?= e($name) ?></code><?php endforeach ?>
                    <?php else: ?><strong><?= e(t('workspace.scope_none')) ?></strong><?php endif ?>
                </div>
            </div>
            <?php if ($scope['engine']): ?>
                <p class="hint"><?= e(t($scope['engine'] === 'sqlite' ? 'workspace.scope_sqlite_timing' : 'workspace.scope_timing')) ?></p>
            <?php endif ?>
        <?php else: ?>
            <p><?= e(t('workspace.source')) ?> · <code><?= e($connection['root']) ?></code>
                <?php if (!empty($connection['file_system'])): ?> · <?= e($connection['file_system']) ?> · <?= e($connection['mount'] ?? '') ?><?php endif ?></p>
        <?php endif ?>
        <?php if (!empty($connection['host_key_sha256'])): ?>
            <p class="note"><?= e(t('workspace.scope_host_key')) ?> · <code><?= e($connection['host_key_sha256']) ?></code></p>
        <?php endif ?>
        <?php if (isset($connection['checked_utc'])): ?><p class="note"><?= e(t('workspace.checked', ['time' => fmt_time($connection['checked_utc'], true)])) ?></p><?php endif ?>
        <?php if ($action === 'inspect'): ?>
            <h3><?= e(t('workspace.wp_title')) ?></h3>
            <p class="hint"><?= e(t('workspace.wp_scope')) ?></p>
            <?php if (($connection['scope']['engine'] ?? '') === 'sqlite'): ?>
                <p class="hint"><?= e(t('workspace.wp_sqlite')) ?></p>
            <?php endif ?>
            <?php foreach ($reply['applications'] as $index => $site): ?>
                <div class="workspace-db-row">
                    <div>
                        <code><?= e($connection['scope']['roots'][$index] ?? $connection['root']) ?></code>
                        <?php if ($site['state'] === 'matched'): ?>
                            <p><?= e(t('workspace.wp_database')) ?> · <code><?= e($connection['scope']['databases'][$site['database_index']]) ?></code></p>
                            <?php if ($site['default_uploads']): ?><p class="note"><?= e(t('workspace.wp_uploads')) ?></p><?php endif ?>
                        <?php elseif ($site['state'] === 'excluded'): ?>
                            <p class="note"><?= e(t('workspace.wp_excluded')) ?></p>
                        <?php elseif ($site['state'] === 'database'): ?>
                            <p class="note"><?= e(t('workspace.wp_socket')) ?> <code>localhost:/run/mysqld/mysqld.sock</code></p>
                        <?php endif ?>
                    </div>
                    <?= badge(match ($site['state']) { 'matched' => 'ok', 'missing' => 'muted', default => 'warning' },
                        t('workspace.wp_state.' . $site['state'])) ?>
                </div>
            <?php endforeach ?>
        <?php endif ?>
        <?php if ($action === 'prepare'): ?>
            <?php if ($fresh && isset($reply['install_block'])): ?>
                <p><?= e(t('workspace.install_block')) ?></p>
                <textarea id="workspace-install" class="mono" rows="6" readonly spellcheck="false" aria-label="<?= e(t('workspace.action.prepare')) ?>"><?= e($reply['install_block']) ?></textarea>
                <button type="button" class="secondary" data-copy="workspace-install" data-copied="<?= e(t('common.copied')) ?>"><?= icon('copy') ?><?= e(t('common.copy')) ?></button>
            <?php else: ?><p class="hint"><?= e(t('workspace.consumed')) ?></p><?php endif ?>
        <?php endif ?>
        <?php if ($action !== 'plan'): ?>
            <?php $test = $connection['confirmed'] ? 'test' : 'probe'; ?>
            <?= $start($test, $ref) ?><?= $submit($test) ?>
            <?php if ($connection['confirmed']): ?>
                <?= $start('inspect', $ref) ?><?= $submit('inspect') ?>
            <?php endif ?>
            <?php if ($connection['confirmed'] && $rights['check']): ?>
                <details>
                    <summary><?= e(t('workspace.new_task')) ?></summary>
                    <p class="hint"><?= e(t('workspace.plan_hint')) ?></p>
                    <?= $start('plan', $ref, 'stack') ?>
                    <label><?= e(t('workspace.name')) ?> <input name="name" type="text" required maxlength="128"></label>
                    <label><?= e(t('workspace.destination')) ?> <input name="destination" type="text" required maxlength="1024" placeholder="/srv/backup"></label>
                    <label><?= e(t('workspace.hour', ['zone' => $agent['time_zone']])) ?>
                        <select name="hour">
                            <option value="-1"><?= e(t('workspace.manual')) ?></option>
                            <?php if ($rights['run']): ?>
                            <?php for ($hour = 0; $hour < 24; $hour++): ?><option value="<?= $hour ?>"><?= sprintf('%02d:00', $hour) ?></option><?php endfor ?>
                            <?php endif ?>
                        </select>
                    </label>
                    <?= $submit('plan') ?>
                </details>
            <?php endif ?>
            <details>
                <summary><?= e(t('workspace.action.revoke')) ?></summary>
                <p><?= e(t('workspace.revoke_hint')) ?></p>
                <?= $start('revoke', $ref) ?><?= $submit('revoke', 'danger') ?>
            </details>
        <?php endif ?>
    </div>
<?php endforeach ?>

<?php if ($action === 'probe'): ?>
    <?php if ($fresh && isset($reply['host_key_sha256'])): ?>
        <p><?= e(t('workspace.verify_key')) ?></p>
        <p><code><?= e($reply['host_key_sha256']) ?></code></p>
        <?= $start('confirm', $parent) ?><?= $submit('confirm') ?>
    <?php else: ?><p class="hint"><?= e(t('workspace.consumed')) ?></p><?php endif ?>
<?php elseif ($action === 'plan' || $action === 'review'): ?>
    <?php if ($action === 'plan'): ?>
        <h3><?= e($reply['name']) ?></h3>
        <p><?= e(t('workspace.destination')) ?> · <?= e(Agents::name($agent)) ?> · <code><?= e($reply['destination']) ?></code></p>
        <p><?= e($reply['hour'] === -1 ? t('workspace.manual') : t('workspace.daily',
            ['time' => sprintf('%02d:00', $reply['hour']), 'zone' => $agent['time_zone']])) ?></p>
        <p><?= e(t('workspace.plan_hint')) ?></p>
    <?php else: ?>
        <?php $review = $reply['review']; ?>
        <p><?= e(t('workspace.changes', ['added' => $review['added'], 'changed' => $review['changed'], 'removed' => $review['removed'],
            'before' => fmt_bytes($review['previous_bytes']), 'after' => fmt_bytes($review['current_bytes'])])) ?></p>
        <?php if ($review['rollback']): ?><p class="bad-text"><?= e(t('workspace.rollback')) ?></p><?php endif ?>
        <?php if ($review['examples']): ?><ul><?php foreach ($review['examples'] as $example): ?><li><?= e($example) ?></li><?php endforeach ?></ul><?php endif ?>
        <p><?= e(t('workspace.approve_hint')) ?></p>
    <?php endif ?>
    <?php if ($fresh && isset($reply['confirmation'])): ?>
        <?php $next = $action === 'plan' ? 'save' : 'approve'; ?>
        <?= $start($next, $parent) ?><?= $submit($next) ?>
    <?php else: ?><p class="hint"><?= e(t('workspace.consumed')) ?></p><?php endif ?>
<?php elseif ($action === 'revoke'): ?>
    <p><?= e(t('workspace.revoked')) ?></p>
<?php elseif ($action === 'save' || $action === 'run' || $action === 'approve'): ?>
    <p><?= e(t('workspace.complete.' . $action)) ?></p>
    <a class="button-link" href="<?= e(url($machine . '/tasks/' . ($reply['task_id'] ?? $input['task_id']))) ?>"><?= e(t('workspace.open_task')) ?></a>
<?php endif ?>
