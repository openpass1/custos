<?php
/** Match agent-approved IDs to the current signed configuration. Never echo a submitted host or path. */
$describeSftp = static function (array $row) use ($machine): void {
    $target = $row['target'];
    $destination = $row['destination'];
    ?>
    <p>
        <a href="<?= e(url($machine . '/tasks/' . $target['task_id'])) ?>#sftp"><?= e($row['name']) ?></a>
        · <?= e(t('workspace.app_revision', ['version' => $target['task_revision']])) ?>
    </p>
    <p><code><?= e($destination['host']) ?></code> · <?= e(t('workspace.port')) ?> <?= e($destination['port'] ?? 22) ?>
        · <code><?= e($destination['path'] === '' ? '.' : $destination['path']) ?></code></p>
<?php }; ?>
<?php if ($action === 'sftplist'): ?>
    <p><?= e(t('workspace.sftp_probe')) ?></p>
    <?php if (!$reply['targets']): ?><p class="hint"><?= e(t('workspace.sftp_empty')) ?></p><?php endif ?>
    <?php if (count($reply['targets']) !== count($sftpTargets)): ?><p class="hint"><?= e(t('workspace.sftp_sync')) ?></p><?php endif ?>
    <?php foreach ($sftpTargets as $row): ?>
        <div class="workspace-db-row">
            <div>
                <?php $describeSftp($row) ?>
                <?php if (isset($row['destination']['server_fingerprint'])): ?>
                    <p><?= e(t('workspace.sftp_saved')) ?> <code><?= e($row['destination']['server_fingerprint']) ?></code></p>
                <?php else: ?>
                    <p><?= badge('warning', t('workspace.sftp_first')) ?></p>
                <?php endif ?>
            </div>
            <?php if ($fresh): ?>
                <?= $start('sftpcheck', $row['target']) ?><?= $submit('sftpcheck') ?>
            <?php endif ?>
        </div>
    <?php endforeach ?>
    <?php if (!$fresh): ?><p class="hint"><?= e(t('workspace.error.expired')) ?></p><?php endif ?>
<?php elseif ($reply['state'] === 'new'): ?>
    <?php if (!$sftpTargets || isset($sftpTargets[0]['destination']['server_fingerprint'])): ?>
        <p class="hint"><?= e(t('workspace.sftp_sync')) ?></p>
    <?php else: ?>
        <?php $describeSftp($sftpTargets[0]) ?>
        <p><?= e(t('workspace.sftp_seen')) ?><br><code dir="ltr"><?= e($reply['fingerprint']) ?></code></p>
        <?php if ($fresh && empty($reply['used'])): ?>
            <p class="hint"><?= e(t('workspace.sftp_verify', ['time' => fmt_time($operation['expires_at'], true)])) ?></p>
            <?= $start('sftpconfirm', ['parent' => $operation['id']], 'stack') ?>
                <label><?= e(t('workspace.sftp_type')) ?>
                    <input type="text" name="fingerprint" class="mono" autocomplete="off" spellcheck="false"
                           required minlength="50" maxlength="50" placeholder="SHA256:…">
                </label>
            <?= $submit('sftpconfirm', '') ?>
        <?php else: ?><p class="hint"><?= e(t('workspace.sftp_repeat')) ?></p><?php endif ?>
    <?php endif ?>
<?php else: ?>
    <?php if ($sftpTargets): ?><?php $describeSftp($sftpTargets[0]) ?><?php endif ?>
    <p><?= e(t($reply['state'] === 'confirmed' ? 'workspace.sftp_confirmed' : 'workspace.sftp_checked')) ?></p>
    <p><?= e(t('workspace.sftp_saved')) ?> <code><?= e($reply['fingerprint']) ?></code></p>
    <p class="hint"><?= e(fmt_time($operation['result_at'], true)) ?> ·
        <?= e(isset($reply['free_bytes']) ? t('workspace.sftp_space', ['space' => fmt_bytes($reply['free_bytes'])]) : t('workspace.sftp_no_space')) ?>
    </p>
<?php endif ?>
