<?php
use Custos\Domain\Agents;
use Custos\Domain\Workspace;
use Custos\Domain\WorkspaceProtocol;
use Custos\Infra\Crypto;
use Custos\Infra\Time;

$machine = '/agents/' . $agent['id'];
$base = $machine . '/workspace';
$detail = $database || $application || $cloud || $sftp;
$hidden = static fn(string $key, string $value): string =>
    '<input type="hidden" name="' . e($key) . '" value="' . e($value) . '">';
$start = static function (string $action, array $fields = [], string $layout = 'inline') use ($base, $access, $hidden): string {
    $out = '<form method="post" class="' . e($layout) . '" action="' . e(url($base . '/' . $action)) . '">'
        . csrf_field() . $hidden('revision', $access['revision']);
    if ($action !== 'grant') {
        $out .= $hidden('request_id', Crypto::uuid4());
    }
    foreach ($fields as $key => $value) {
        $out .= $hidden($key, $value);
    }
    return $out;
};
$submit = static function (string $action, string $style = 'secondary', ?string $label = null): string {
    $password = in_array($action, ['grant', 'release'], true) || in_array($action, WorkspaceProtocol::CONFIRM, true);
    return ($password ? '<label>' . e(t('workspace.password'))
        . ' <input type="password" name="current" required autocomplete="current-password"></label>' : '')
        . '<button type="submit" class="' . e($style) . '">' . e($label ?? t('workspace.action.' . $action)) . '</button></form>';
};
$state = static function (array $row) use ($online): string {
    if (isset($row['result']['application']['plan']['blocked']) || !empty($row['app_blocked'])) {
        return badge('warning', t('workspace.app_attention'));
    }
    if ($row['delivered_at'] && (($row['status'] === 'delivered' && (!$online || Time::unix($row['delivered_at']) < time() - 60))
            || $row['status'] === 'expired' || ($row['result']['code'] ?? $row['result_code'] ?? null) === 'unknown')) {
        return badge('warn', t('workspace.unknown'));
    }
    return $row['status'] === 'queued' ? badge('queued', t('workspace.queued')) : badge($row['status']);
};
?>
<p class="crumbs"><a href="<?= e(url('/agents')) ?>"><?= e(t('agents.title')) ?></a> ›
    <a href="<?= e(url($machine)) ?>"><?= e(Agents::name($agent)) ?></a>
    <?php if ($detail): ?> › <a href="<?= e(url($base)) ?>"><?= e(t('workspace.title')) ?></a><?php endif ?></p>
<div class="page-head">
    <h1><?= e($title) ?></h1>
    <div class="page-tools">
        <a class="button-link" href="#history"><?= icon('clock') ?><?= e(t('workspace.history')) ?></a>
        <?php if ($delegates): ?><a class="button-link" href="#access"><?= icon('key') ?><?= e(t('workspace.permissions')) ?></a><?php endif ?>
    </div>
    <?php if (!$detail && $access['caps']): ?>
        <div data-part="workspace-intro">
            <?= e(t($rights['browse'] && $rights['check'] ? 'workspace.intro' : 'workspace.intro_limited')) ?>
            <details class="note" id="workspace-help">
                <summary><?= e(t('workspace.grant_where')) ?></summary>
                <p><?= e(t('workspace.lock.local')) ?></p>
                <?php if (!$access['owner']): ?><p><?= e(t('workspace.ask_owner')) ?></p><?php endif ?>
            </details>
        </div>
    <?php endif ?>
    <p class="page-meta" data-part="executor">
        <span><?= icon('server') ?> <?= e(Agents::name($agent)) ?> · <?= e($agent['os']) ?></span>
        <span><?= $online ? badge('online') : badge('offline') ?></span>
        <span><?= e(t('workspace.contact', ['time' => fmt_time($agent['last_heartbeat_at'], true)])) ?></span>
        <?php if (!$online): ?><span><?= e(t('workspace.lock.offline')) ?></span><?php endif ?>
    </p>
</div>
<p class="alert alert-warn" data-live-offline hidden><?= e(t('workspace.disconnected')) ?></p>
<div class="workspace">
<?php if (!$access['caps']): ?>
    <section class="panel">
        <h2><?= e(t('workspace.not_enabled')) ?></h2>
        <?php if ($agent['workspace_managed'] && $agent['workspace_revoked'] && Agents::isOnline($agent, 2)): ?>
            <p><?= e(t('workspace.release_hint')) ?></p>
            <?= $start('release') ?><?= $submit('release', 'danger') ?>
        <?php elseif ($agent['workspace_managed']): ?>
            <p><?= e(t('workspace.release_off')) ?></p>
        <?php endif ?>
        <p><?= e(t('workspace.install_hint')) ?></p>
        <a class="button-link" href="<?= e(url('/install', ['tab' => 'linux'])) ?>"><?= e(t('nav.install')) ?></a>
    </section>
<?php elseif (!$detail): ?>
    <div class="panel workspace-rights" data-part="rights">
        <strong><?= e(t($access['owner'] ? 'workspace.owner' : 'workspace.mine')) ?></strong>
        <?php foreach (Workspace::RIGHTS as $ability): ?>
            <?= badge($rights[$ability] ? 'ok' : 'muted', t('workspace.right.' . $ability) .
                ($rights[$ability] ? '' : ' · ' . t(($access['caps'][Workspace::capability($ability)] ?? false)
                    ? 'workspace.not_granted' : 'workspace.local_off'))) ?>
        <?php endforeach ?>
    </div>
<?php endif ?>
<?php if ($access['caps']): ?>
    <div data-part="operation" aria-live="polite">
        <?php if ($operation): ?>
            <section class="panel" data-key="<?= e($operation['id']) ?>" data-sig="<?= e($operation['status']) ?>"
                     data-workspace-action="<?= e($operation['action']) ?>">
                <h2><?= e(t('workspace.action.' . $operation['action'])) ?> <?= $state($operation) ?></h2>
                <p class="note"><?= e(fmt_time($operation['created_at'], true)) ?> · <span title="<?= e($operation['id']) ?>">№ <?= e(substr($operation['id'], 0, 8)) ?></span></p>
                <?php if (in_array($operation['status'], ['queued', 'delivered'], true)): ?>
                    <p><?= e(t('workspace.pending', ['time' => fmt_time($operation['expires_at'], true)])) ?></p>
                <?php elseif ($operation['status'] === 'done'): ?>
                    <?php $data = $operation['result']; $action = $operation['action']; $fresh = $operation['expires_at'] > Time::now(); ?>
                    <?php if ($action === 'list'): ?>
                        <p class="mono"><?= e($operation['payload']['path'] ?: t('workspace.roots')) ?></p>
                        <?php if (!$data['entries']): ?><p><?= e(t('workspace.empty')) ?></p><?php endif ?>
                        <div class="workspace-folders">
                            <?php foreach ($data['entries'] as $entry): ?>
                                <div class="workspace-folder">
                                    <?= $start('list', ['path' => $entry['path']]) ?>
                                    <button type="submit" class="link"><?= icon('folder') ?><?= e($entry['path']) ?></button></form>
                                    <?php if ($rights['check']): ?>
                                        <?= $start('check', ['path' => $entry['path']]) ?><?= $submit('check', 'small secondary') ?>
                                    <?php endif ?>
                                </div>
                            <?php endforeach ?>
                        </div>
                        <?php if ($data['truncated']): ?><p class="hint" data-truncated><?= e(t('workspace.truncated')) ?></p><?php endif ?>
                    <?php elseif ($action === 'check'): ?>
                        <p class="mono"><?= e($data['path']) ?></p>
                        <p><?= e(t('workspace.write_ok', ['free' => fmt_bytes($data['free_bytes']), 'time' => fmt_time($operation['result_at'], true)])) ?></p>
                        <details class="note"><summary><?= e(t('workspace.volume')) ?></summary><code><?= e($data['volume']) ?></code></details>
                    <?php elseif ($database): ?>
                        <?php $reply = $data['database']; include __DIR__ . '/_workspace-database.php'; ?>
                    <?php elseif ($application): ?>
                        <?php $reply = $data['application']; include __DIR__ . '/_workspace-application.php'; ?>
                    <?php elseif ($cloud): ?>
                        <?php $reply = $data['cloud']; include __DIR__ . '/_workspace-cloud.php'; ?>
                    <?php elseif ($sftp): ?>
                        <?php $reply = $data['sftp']; include __DIR__ . '/_workspace-sftp.php'; ?>
                    <?php else: ?>
                        <?php $reply = $data['helper']; include __DIR__ . '/_workspace-helper.php'; ?>
                    <?php endif ?>
                <?php elseif (isset($operation['result']['code'])): ?>
                    <p class="bad-text" data-workspace-error><?= e($operation['result']['error'] ?? t('workspace.error.' . $operation['result']['code'])) ?></p>
                    <?php
                    $advice = match ($operation['result']['code']) {
                        'unsafe_path' => 'workspace.retry.root',
                        'not_writable' => 'workspace.retry.write',
                        'not_allowed' => 'workspace.retry.permission',
                        'sftp_unreachable' => 'workspace.retry.network',
                        'unavailable' => $operation['kind'] === 'workspace.helper' ? 'workspace.retry.network' : null,
                        default => null,
                    };
                    ?>
                    <?php if ($advice !== null): ?><p><?= e(t($advice)) ?></p><?php endif ?>
                <?php elseif ($operation['delivered_at']): ?>
                    <p><?= e(t('workspace.error.unknown')) ?></p>
                <?php else: ?>
                    <p><?= e(t('workspace.error.expired')) ?></p>
                <?php endif ?>
                <?php if ($operation['action'] === 'dbplan' && !in_array($operation['status'], ['queued', 'delivered'], true)
                    && ($operation['status'] !== 'done' || ($fresh && isset($reply['confirmation'])))): ?>
                    <p class="workspace-db-edit"><a href="<?= e(url($base, ['operation' => $operation['workspace_parent'], 'edit' => $operation['id']])) ?>"><?= e(t('workspace.db_edit')) ?></a></p>
                <?php endif ?>
                <?php if ($database && !$databaseTasks && !in_array($operation['status'], ['queued', 'delivered'], true)
                    && ($operation['status'] !== 'done' || !$fresh || empty($reply['instances']) && $operation['action'] === 'dbdiscover')): ?>
                    <?= $start('dbdiscover') ?><?= $submit('dbdiscover') ?>
                <?php endif ?>
                <?php if ($application && !in_array($operation['status'], ['queued', 'delivered'], true)): ?>
                    <div class="buttons workspace-app-nav">
                        <?php if ($canEditApplication): ?>
                            <a href="<?= e(url($base, ['operation' => $operation['workspace_parent'], 'edit' => $operation['id']])) ?>"><?= e(t('workspace.app_edit')) ?></a>
                        <?php endif ?>
                        <?= $start('appdiscover') ?><?= $submit('appdiscover', 'small secondary', t('workspace.app_refresh')) ?>
                    </div>
                <?php endif ?>
                <?php if ($cloud && !in_array($operation['status'], ['queued', 'delivered'], true)): ?>
                    <div class="buttons">
                        <?= $start('cloudlist') ?><?= $submit('cloudlist', 'small secondary') ?>
                        <a href="<?= e(url($machine . '/tasks/new')) ?>"><?= e(t('workspace.cloud_task')) ?></a>
                    </div>
                <?php endif ?>
                <?php if ($sftp && !in_array($operation['status'], ['queued', 'delivered'], true)): ?>
                    <div class="buttons">
                        <?= $start('sftplist') ?><?= $submit('sftplist', 'small secondary') ?>
                        <?php if (isset($operation['payload']['sftp']['task_id'])): ?>
                            <a href="<?= e(url($machine . '/tasks/' . $operation['payload']['sftp']['task_id'])) ?>#sftp"><?= e(t('workspace.open_task')) ?></a>
                        <?php endif ?>
                    </div>
                <?php endif ?>
            </section>
        <?php endif ?>
    </div>

    <?php if (!$detail && $rights['application']): ?>
        <section class="panel">
            <h2><?= e(t('workspace.app_title')) ?></h2>
            <p class="hint"><?= e(t('workspace.app_intro')) ?></p>
            <?= $start('appdiscover') ?><?= $submit('appdiscover', '') ?>
        </section>
    <?php endif ?>
    <?php if (!$application && !$cloud && !$sftp && $rights['database']): ?>
    <div data-part="database-tasks">
    <?php if (!$database || $databaseTasks): ?>
    <section class="panel" id="database">
        <h2><?= e(t($database ? 'workspace.db_tasks' : 'workspace.db_title')) ?></h2>
        <?php if (!$database): ?><p class="hint"><?= e(t('workspace.db_intro')) ?></p><?php endif ?>
        <div>
            <?php foreach ($databaseTasks as $task): ?>
                <?php
                $taskUrl = $machine . '/tasks/' . $task['id'];
                $busy = $runningTask === $task['id'];
                $queued = in_array($task['id'], $queuedTasks, true);
                $opAction = $busy ? 'dbstop' : 'dbrun';
                ?>
                <div class="workspace-db-row" id="database-<?= e($task['id']) ?>">
                    <div>
                        <a href="<?= e(url($taskUrl)) ?>"><?= e($task['name']) ?></a>
                        <?php if ($busy): ?><?= badge('running') ?>
                        <?php elseif ($queued): ?><?= badge('queued') ?>
                        <?php elseif ($task['last_run_id']): ?>
                            <a href="<?= e(url('/runs/' . $task['last_run_id'])) ?>"><?= badge($task['last_run_status']) ?> <?= e(fmt_time($task['last_run_at'])) ?></a>
                        <?php else: ?><span class="note"><?= e(t('tasks.never')) ?></span><?php endif ?>
                        <?php if ($access['owner'] && Agents::canRemoteRestore($agent)): ?>
                            <p><a href="<?= e(url($taskUrl . '/backup-restore')) ?>"><?= e(t('workspace.db_restore')) ?></a></p>
                        <?php endif ?>
                    </div>
                    <?php if ($rights['run_database'] && (!$queued || $busy)): ?>
                        <?= $start($opAction, ['task_id' => $task['id']]) ?><?= $submit($opAction, $busy ? 'danger' : 'secondary') ?>
                    <?php endif ?>
                </div>
            <?php endforeach ?>
        </div>
        <?= $start('dbdiscover') ?><?= $submit('dbdiscover', $database ? 'secondary' : '') ?>
    </section>
    <?php endif ?>
    </div>
    <?php elseif (!$application && !$cloud && !$sftp && $access['owner']): ?>
        <p class="hint"><?= e(t('workspace.db_off')) ?></p>
    <?php endif ?>
    <?php if (!$detail): ?>
    <div class="workspace-grid">
        <?php if ($rights['browse']): ?>
            <section class="panel">
                <h2><?= e(t('workspace.right.browse')) ?></h2>
                <p class="hint"><?= e(t('workspace.browse_hint')) ?></p>
                <?= $start('list', ['path' => '']) ?><?= $submit('list', '') ?>
                <details>
                    <summary><?= e(t('workspace.by_path')) ?></summary>
                    <?= $start('list') ?>
                    <label><?= e(t('workspace.path')) ?> <input name="path" type="text" required maxlength="1024" placeholder="/srv/data"></label>
                    <?= $submit('list') ?>
                </details>
            </section>
        <?php endif ?>
        <?php if ($rights['check']): ?>
            <section class="panel">
                <h2><?= e(t('workspace.right.check')) ?></h2>
                <p class="hint"><?= e(t('workspace.check_hint')) ?></p>
                <?= $start('check') ?>
                <label><?= e(t('workspace.destination')) ?> <input name="path" type="text" required maxlength="1024" placeholder="/srv/backup"></label>
                <?= $submit('check') ?>
            </section>
        <?php endif ?>
        <?php if ($access['owner']): ?>
            <?php foreach (['cloud', 'sftp'] as $feature): ?>
                <section class="panel" id="<?= e($feature) ?>">
                    <h2><?= e(t('workspace.' . $feature . '_title')) ?></h2>
                    <p class="hint"><?= e(t('workspace.' . $feature . ($rights[$feature] ? '_hint' : '_off'))) ?></p>
                    <?php if ($rights[$feature]): ?>
                        <?= $start($feature . 'list') ?><?= $submit($feature . 'list', 'secondary') ?>
                    <?php endif ?>
                </section>
            <?php endforeach ?>
        <?php endif ?>
    </div>
    <?php if ($rights['helper']): ?>
        <section class="panel">
            <h2><?= e(t('workspace.right.helper')) ?></h2>
            <p class="hint"><?= e(t('workspace.helper_hint')) ?></p>
            <div class="buttons">
                <?= $start('connections') ?><?= $submit('connections') ?>
                <a class="button-link" href="<?= e(url($base, ['helper' => 'prepare'])) ?>"><?= e(t('workspace.add')) ?></a>
            </div>
        </section>
    <?php endif ?>
    <div data-part="helper-tasks">
    <?php if ($tasks): ?>
        <section class="panel">
            <h2><?= e(t('workspace.tasks')) ?></h2>
            <p class="hint"><?= e(t('workspace.run_hint')) ?></p>
            <?php foreach ($tasks as $task): ?>
                <details id="helper-<?= e($task['id']) ?>">
                    <summary><?= e($task['name']) ?></summary>
                    <?= $start('run', ['task_id' => $task['id']]) ?><?= $submit('run') ?>
                    <?php if ($rights['helper']): ?><?= $start('review', ['task_id' => $task['id']]) ?><?= $submit('review') ?><?php endif ?>
                    <?php $taskUrl = $machine . '/tasks/' . $task['id']; ?>
                    <p><a href="<?= e(url($taskUrl)) ?>"><?= e(t('workspace.open_task')) ?></a>
                        · <a href="<?= e(url($taskUrl)) ?>#restore-local"><?= e(t('restore.local_title')) ?></a></p>
                </details>
            <?php endforeach ?>
        </section>
    <?php endif ?>
    </div>
    <?php endif ?>
<?php endif ?>
    <section class="panel" id="history" data-part="history">
        <h2><?= e(t('workspace.history')) ?></h2>
        <?php if ($history): ?>
            <div class="table-wrap">
                <table>
                    <thead><tr><th><?= e(t('commands.col.created')) ?></th><th><?= e(t('commands.col.command')) ?></th>
                        <th><?= e(t('commands.col.status')) ?></th><th><?= e(t('commands.col.result')) ?></th></tr></thead>
                    <tbody>
                    <?php foreach ($history as $op): ?>
                        <tr data-key="<?= e($op['id']) ?>" data-sig="<?= e($op['status']) ?>">
                            <td><?= e(fmt_time($op['created_at'], true)) ?></td>
                            <td><a href="<?= e(url($base, ['operation' => $op['id']])) ?>"><?= e(t('workspace.action.' . $op['action'])) ?></a>
                                <span class="note"><?= e($op['payload']['path'] ?? '') ?></span></td>
                            <td><?= $state($op) ?></td>
                            <td><?= e(fmt_time($op['result_at'], true)) ?></td>
                        </tr>
                    <?php endforeach ?>
                    </tbody>
                </table>
            </div>
        <?php else: ?><p class="hint"><?= e(t('workspace.no_history')) ?></p><?php endif ?>
    </section>
    <?php if ($delegates): ?>
        <section class="panel" id="access">
            <h2><?= e(t('workspace.permissions')) ?></h2>
            <p class="hint"><?= e(t('workspace.grant_hint')) ?></p>
            <?php if ($rights['application']): ?><p class="hint"><?= e(t('workspace.app_grant')) ?></p><?php endif ?>
            <?php if ($rights['helper']): ?><p class="hint"><?= e(t('workspace.scope_rights')) ?></p><?php endif ?>
            <?php foreach ($delegates as $delegate): ?>
                <details>
                    <summary><?= e($delegate['login']) ?> · <?= e(implode(', ', array_map(fn($k) => t('workspace.right.' . $k),
                        array_filter(Workspace::RIGHTS, fn($k) => $delegate[$k]))) ?: t('workspace.not_granted')) ?></summary>
                    <?= $start('grant', ['user_id' => (string) $delegate['id']], 'stack') ?>
                    <?php foreach (Workspace::RIGHTS as $ability): ?>
                        <label class="check"><input type="checkbox" name="<?= e($ability) ?>" value="1"<?= $delegate[$ability] ? ' checked' : '' ?>
                            <?= $rights[$ability] ? '' : 'disabled' ?>> <?= e(t('workspace.right.' . $ability)) ?></label>
                    <?php endforeach ?>
                    <?= $submit('grant') ?>
                </details>
            <?php endforeach ?>
        </section>
    <?php endif ?>
</div>
