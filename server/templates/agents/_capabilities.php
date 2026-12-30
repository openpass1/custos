<?php
use Custos\Domain\Agents;
use Custos\Domain\RestoreExport;
use Custos\Domain\TaskTests;

// Derive the list from the last signed report and this user's access, never a version threshold.
$ordinary = ordinary_controls($machine);
$canEdit = $ordinary && !empty($machine['allow_remote_edit']);
$linux = Agents::isLinux($machine);
$canRestore = $canEdit && Agents::canRemoteRestore($machine);
$rights = $securePanel ? ($workspace['rights'] ?? []) : [];
$owner = !empty($workspace['owner']);
$available = [
    'caps.tasks' => $canEdit,
    'task.test.action' => $ordinary && TaskTests::supported($machine),
];
if ($workspace !== null) {
    $available += [
        'workspace.right.browse' => !empty($rights['browse']),
        'workspace.right.check' => !empty($rights['check']),
        'workspace.right.helper' => !empty($rights['helper']),
        'workspace.right.database' => !empty($rights['database']),
        'workspace.right.application' => !empty($rights['application']),
        'workspace.sftp_title' => !empty($rights['sftp']),
        'caps.cloud' => !empty($rights['cloud']),
    ];
}
if ($linux) {
    $available += [
        'restore.title' => $canRestore,
        'caps.pickup' => $securePanel && $owner && $canRestore && !$machine['workspace_revoked']
            && RestoreExport::approval($machine['restore_export'] ?? null) !== null,
    ];
}
$hint = match (true) {
    !$machine['last_heartbeat_at'] || $machine['allow_remote_edit'] === null => 'caps.wait',
    !$machine['allow_remote_edit'] => 'caps.off',
    $linux && !$securePanel => 'workspace.https',
    $limited => 'caps.limited',
    $linux && $machine['workspace_managed'] && !$machine['workspace'] => 'caps.pending',
    $linux && $owner && !$workspace['caps'] => 'caps.grant',
    default => 'caps.hint',
};
?>
<details class="panel facts" id="agent-capabilities">
    <summary><?= icon('chevron') ?><?= e(t('caps.title')) ?>
        <small><?= e(t($online ? 'caps.online' : 'caps.offline', ['time' => fmt_time($machine['last_heartbeat_at'])])) ?></small>
    </summary>
    <p class="note"><?= e(t($hint)) ?></p>
    <ul class="agent-capabilities">
        <?php foreach ($available as $label => $enabled): ?>
            <li class="<?= $enabled ? 'available' : 'muted' ?>">
                <?= $enabled ? icon('check') : '<span aria-hidden="true" class="icon">−</span>' ?><span><?= e(t($label)) ?></span>
                <span class="visually-hidden"><?= e(t($enabled ? 'caps.yes' : 'caps.no')) ?></span>
            </li>
        <?php endforeach ?>
    </ul>
    <p class="note"><?= e(t('caps.legend')) ?></p>
    <?php if ($workspaceOpen): ?>
        <a href="<?= e(url($base . '/workspace')) ?>"><?= e(t('workspace.title')) ?></a>
    <?php endif ?>
</details>
