<?php
use Custos\Domain\TaskEdits;
use Custos\Domain\WorkspaceCloud;
use Custos\Infra\Time;

$request = $operation['payload']['cloud'];
$credentials = TaskEdits::credentials($agent);
$parent = ['parent' => $operation['id']];
$label = static function (string $id, string $kind) use ($credentials): string {
    $credential = $credentials[$id] ?? null;
    return $credential && $credential['kind'] === $kind && !empty($credential['user'])
        ? $credential['user'] . ' · ' . substr($id, 0, 8) : $id;
};
$provider = $request['provider'] ?? '';
$providerName = $provider === '' ? '' : t('credential.kind.' . $provider);
$account = $request['account'] ?? '';
?>
<?php if ($fresh && ($action === 'cloudlist' || isset($reply['login']))): ?>
    <p class="alert alert-warn" data-cloud-seconds="<?= max(0, Time::unix($operation['expires_at']) - time()) ?>" hidden>
        <?= e(t($action === 'cloudlist' ? 'workspace.cloud_stale' : 'workspace.error.cloud_expired')) ?>
    </p>
<?php endif ?>
<?php if ($action === 'cloudlist'): ?>
    <p><?= e(t('workspace.cloud_info')) ?></p>
    <?php if (!$fresh): ?><p class="alert alert-warn"><?= e(t('workspace.cloud_stale')) ?></p><?php endif ?>
    <div class="workspace-cloud-grid">
        <?php foreach (WorkspaceCloud::PROVIDERS as $kind): ?>
            <?php $ready = $reply['providers'][$kind]; $selection = $parent + ['provider' => $kind]; ?>
            <section>
                <h3><?= e(t('credential.kind.' . $kind)) ?></h3>
                <?php if (!$ready): ?>
                    <p class="hint"><?= e(t('workspace.cloud_missing')) ?></p>
                    <code>sudo custos cloud app <?= e($kind) ?></code>
                <?php endif ?>
                <?php if ($kind === 'gdrive'): ?>
                    <p class="hint"><?= e(t('workspace.cloud_google')) ?></p>
                    <code>sudo custos cloud login gdrive</code>
                <?php elseif ($fresh && $ready): ?>
                    <details>
                        <summary><?= e(t('workspace.cloud_connect')) ?></summary>
                        <?= $start('cloudbegin', $selection + ['account' => ''], 'stack') ?>
                        <?= $submit('cloudbegin', 'primary') ?>
                    </details>
                <?php endif ?>
                <?php foreach ($reply['accounts'] as $entry): ?>
                    <?php if ($entry['provider'] !== $kind) continue; ?>
                    <?php $fields = $selection + ['account' => $entry['id']]; ?>
                    <div class="workspace-cloud-account">
                        <strong><?= e($label($entry['id'], $kind)) ?></strong>
                        <p class="note"><?= e(t($entry['used'] ? 'workspace.cloud_used' : 'workspace.cloud_unused')) ?></p>
                        <?php if ($fresh): ?>
                            <details>
                                <summary><?= e(t('workspace.action.cloudcheck')) ?></summary>
                                <?= $start('cloudcheck', $fields, 'stack') ?><?= $submit('cloudcheck') ?>
                            </details>
                            <?php if ($entry['renewable']): ?>
                                <details>
                                    <summary><?= e(t('workspace.cloud_renew')) ?></summary>
                                    <p class="hint"><?= e(t('workspace.cloud_same')) ?></p>
                                    <?= $start('cloudbegin', $fields, 'stack') ?><?= $submit('cloudbegin') ?>
                                </details>
                            <?php elseif ($kind !== 'gdrive' && !$entry['used'] && $ready): ?>
                                <p class="hint"><?= e(t('workspace.cloud_first_check')) ?></p>
                            <?php endif ?>
                            <?php if (!$entry['used']): ?>
                                <details>
                                    <summary><?= e(t('workspace.action.cloudremove')) ?></summary>
                                    <p class="hint"><?= e(t('workspace.cloud_remove_hint')) ?></p>
                                    <?= $start('cloudremove', $fields, 'stack') ?><?= $submit('cloudremove', 'danger') ?>
                                </details>
                            <?php endif ?>
                        <?php endif ?>
                    </div>
                <?php endforeach ?>
            </section>
        <?php endforeach ?>
    </div>
    <p class="hint"><?= e(t('workspace.cloud_replace')) ?></p>
<?php elseif ($action === 'cloudbegin'): ?>
    <?php if ($fresh && isset($reply['login'])): ?>
        <?php $login = $reply['login']; ?>
        <p><?= e(t('workspace.cloud_code_help', ['name' => $providerName, 'time' => fmt_time($operation['expires_at'], true)])) ?></p>
        <?php if ($account !== ''): ?>
            <p><strong><?= e($label($account, $provider)) ?></strong> · <?= e(t('workspace.cloud_same')) ?></p>
        <?php endif ?>
        <p><a class="button-link primary" target="_blank" rel="noopener noreferrer" referrerpolicy="no-referrer" data-cloud-link
              href="<?= e(WorkspaceCloud::authorize($provider, $login)) ?>"><?= e(t('workspace.cloud_open', ['name' => $providerName])) ?></a></p>
        <?= $start('cloudfinish', $parent, 'stack workspace-cloud-finish') ?>
            <label><?= e(t('workspace.cloud_code')) ?>
                <?php /* Deliberately unnamed. Even a native form submission can never send the cleartext code. */ ?>
                <input type="password" maxlength="256" required autocomplete="off" spellcheck="false"
                       data-cloud-key="<?= e($login['public_key']) ?>" disabled>
            </label>
            <p role="alert" class="bad-text" data-cloud-error><?= e(t('workspace.cloud_crypto')) ?></p>
            <label><?= e(t('workspace.password')) ?>
                <input type="password" name="current" required autocomplete="current-password">
            </label>
            <button type="submit" class="primary" disabled><?= e(t('workspace.action.cloudfinish')) ?></button>
        </form>
    <?php else: ?>
        <p><?= e(t('workspace.error.cloud_expired')) ?></p>
    <?php endif ?>
<?php elseif ($action === 'cloudcheck'): ?>
    <p><strong><?= e($label($account, $provider)) ?></strong> · <?= e($providerName) ?></p>
    <p><?= e(t('workspace.cloud_checked', ['time' => fmt_time($operation['result_at'], true)])) ?></p>
<?php elseif ($action === 'cloudfinish'): ?>
    <p><strong><?= e($label($reply['id'], $provider)) ?></strong> · <?= e($providerName) ?></p>
    <p><?= e(t('workspace.cloud_connected')) ?></p>
<?php elseif ($action === 'cloudremove'): ?>
    <p><strong><?= e($providerName) ?></strong> · <?= e($account) ?></p>
    <p><?= e(t('workspace.cloud_removed')) ?></p>
<?php endif ?>
