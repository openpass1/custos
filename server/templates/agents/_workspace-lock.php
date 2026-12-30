<?php
// A missing heartbeat or an unrecognised capability report does not prove that consent was revoked.
$reason = match (true) {
    !$securePanel => 'https',
    !empty($agent['workspace_revoked']) => 'revoked',
    $workspace['caps'] === null && preg_match('/^[01]\.\d+(?:\.\d+)*$/D', (string) $agent['agent_version']) => 'upgrade',
    $agent['allow_remote_edit'] !== null && !$agent['allow_remote_edit'] => 'edit',
    $workspace['caps'] !== null => 'roots',
    default => 'pending',
};
?>
<details class="alert alert-muted" id="workspace-lock">
    <summary><?= icon('lock') ?> <strong><?= e(t('workspace.title')) ?></strong> · <?= e(t('workspace.lock.' . $reason)) ?></summary>
    <?php if (!$securePanel): ?>
        <p><?= e(t('workspace.lock.tls')) ?></p>
    <?php else: ?>
        <?php if (!$online): ?><p><?= e(t('workspace.lock.offline')) ?></p><?php endif ?>
        <p><?= e(t('workspace.lock.local')) ?></p>
        <?php if ($agent['workspace_managed'] && $agent['workspace_revoked']): ?>
            <a href="<?= e(url($base . '/workspace')) ?>"><?= e(t('workspace.action.release')) ?></a>
        <?php else: ?>
            <a href="<?= e(url('/install', ['tab' => 'linux'])) ?>"><?= e(t('nav.install')) ?></a>
        <?php endif ?>
    <?php endif ?>
</details>
