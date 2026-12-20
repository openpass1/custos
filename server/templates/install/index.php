<?php
use Custos\Domain\Installers;

$copy = fn(string $id, string $value, int $size = 72): string => '<span class="copy-row">'
    . '<input type="text" id="' . e($id) . '" class="mono" value="' . e($value) . '" readonly size="' . $size . '" spellcheck="false">'
    . '<button type="button" class="secondary" data-copy="' . e($id) . '" data-copied="' . e(t('common.copied')) . '">'
    . icon('copy') . e(t('common.copy')) . '</button></span>';
?>
<h1><?= e(t('install.title')) ?></h1>
<nav class="tabs connect-tabs" aria-label="<?= e(t('install.title')) ?>">
    <?php foreach (['desktop' => 'desktop', 'linux' => 'server'] as $tab => $icon): ?>
        <?php $active = ($tab === 'linux') === $linux; ?>
        <a href="<?= e(url('/install', $tab === 'linux' ? ['tab' => 'linux'] : [])) ?>"<?= $active ? ' class="active" aria-current="page"' : '' ?>>
            <?= icon($icon) ?><?= e(t('connect.tab.' . $tab)) ?>
        </a>
    <?php endforeach ?>
</nav>
<?php if ($linux): ?>
<section class="panel" id="linux">
    <h2><?= e(t('connect.headless')) ?></h2>
    <?php if ($package === null): ?>
        <p><?= e(t('install.linux.no_package')) ?></p>
        <a class="button-link" href="<?= e(url('/updates')) ?>#package-catalog-title"><?= e(t('install.linux.to_updates')) ?></a>
    <?php elseif ($commands === null): ?>
        <p class="alert alert-warn"><?= e(t('install.no_command', ['why' => t($connectionProblem)])) ?></p>
    <?php else: ?>
        <p><?= e(t('install.linux.run')) ?></p>
        <?php $workspaceAvailable = $workspaceInstall && str_starts_with($connection ?? '', 'https://'); ?>
        <?php if ($workspaceAvailable): ?>
        <div class="workspace connect-details" id="install-workspace" hidden>
            <label><?= e(t('workspace.install')) ?>
                <select autocomplete="off">
                    <option value="keep"><?= e(t('workspace.bootstrap_keep')) ?></option>
                    <option value="grant"><?= e(t('workspace.bootstrap_grant')) ?></option>
                    <option value="off"><?= e(t('workspace.bootstrap_off')) ?></option>
                </select>
            </label>
            <label hidden><?= e(t('workspace.bootstrap_paths')) ?>
                <textarea class="mono" rows="2" placeholder="/srv/backup" autocomplete="off" spellcheck="false"
                          aria-describedby="install-workspace-help"></textarea>
                <span class="hint" id="install-workspace-help"><?= e(t('workspace.bootstrap_help')) ?></span>
            </label>
            <label hidden><input type="checkbox" autocomplete="off" data-workspace-helper> <?= e(t('workspace.bootstrap_helper')) ?></label>
            <label hidden><input type="checkbox" autocomplete="off" data-workspace-database> <?= e(t('workspace.bootstrap_database')) ?></label>
            <label hidden><input type="checkbox" autocomplete="off" data-workspace-cloud> <?= e(t('workspace.bootstrap_cloud')) ?></label>
            <p class="hint" role="alert" hidden><?= e(t('workspace.bootstrap_invalid')) ?></p>
        </div>
        <?php endif ?>
        <?= $copy('install-curl', $commands['curl'], 90) ?>
        <details class="connect-details"><summary><?= e(t('connect.wget')) ?></summary>
            <?= $copy('install-wget', $commands['wget'], 90) ?>
        </details>
        <p class="hint"><?= e(t($packageCurrent ? 'install.linux.version' : 'install.linux.version_newest', [
            'version' => $package['version'], 'arch' => implode(', ', $archives) ?: '—'])) ?>
            <a href="<?= e(url('/updates')) ?>#package-catalog-title"><?= e(t('connect.manage')) ?></a></p>
        <?php if ($workspaceAvailable): ?>
        <details class="connect-details">
            <summary><?= e(t('workspace.install')) ?></summary>
            <p><?= e(t('workspace.install_hint')) ?></p>
            <code>--workspace-root /srv/backup --workspace-database</code>
            <p class="hint"><?= e(t('workspace.app_grant_local')) ?></p>
            <p class="hint"><?= e(t('workspace.install_off')) ?></p>
        </details>
        <?php else: ?>
            <p class="hint"><?= e(t($workspaceInstall ? 'workspace.https' : 'workspace.install_update')) ?></p>
        <?php endif ?>
        <details><summary><?= e(t('connect.requirements')) ?></summary>
            <p><?= e(t('install.linux.step.root')) ?> <?= e(t('install.linux.step.reach')) ?></p>
            <p><?= e(t('install.linux.systems')) ?></p>
            <p><?= e(t('install.linux.key')) ?> <a href="<?= e(url('/settings')) ?>"><?= e(t('nav.settings')) ?></a></p>
        </details>
    <?php endif ?>
</section>
<?php else: ?>
<section class="panel" id="desktop">
    <h2><?= e(t('settings.connection')) ?></h2>
    <p><?= e(t('connect.paste')) ?></p>
    <?php if ($connection === null): ?>
        <div class="alert alert-warn"><?= e(t($connectionProblem)) ?> <a href="<?= e(url('/settings')) ?>"><?= e(t('nav.settings')) ?></a></div>
    <?php else: ?>
        <?= $copy('connection-string', $connection) ?>
    <?php endif ?>
</section>
<section class="panel" id="clients">
    <div class="connect-head"><h2><?= e(t('connect.download')) ?></h2>
        <a href="<?= e(url('/updates', ['installers' => '1'])) ?>#new-machines"><?= e(t('connect.manage')) ?> <?= icon('forward') ?></a></div>
    <p class="hint"><?= e(t('connect.local')) ?></p>
    <div class="connect-platforms">
        <?php foreach (['Windows' => ['windows', 'legacy'], 'macOS' => ['macos'], 'Linux Desktop' => Installers::PARTS['desktop']] as $platform => $variants): ?>
            <section class="connect-platform" data-scope>
                <h3><?= e($platform) ?></h3>
                <?php $available = array_values(array_filter($variants, fn($v) => isset($saved[$v])));
                      $default = $available[0] ?? $variants[0]; ?>
                <?php if (count($variants) > 1): ?>
                    <select name="variant" aria-label="<?= e($platform) ?>">
                        <?php foreach ($variants as $variant): ?><option value="<?= e($variant) ?>"<?= selected($default, $variant) ?>><?= e(t('connect.' . $variant)) ?></option><?php endforeach ?>
                    </select>
                <?php else: ?><p><?= e(t('connect.' . $variants[0])) ?></p><?php endif ?>
                <?php foreach ($variants as $variant): ?>
                    <div<?= count($variants) === 1 ? '' : ' data-show-if="variant=' . e($variant) . '"' ?>>
                        <?php if (isset($saved[$variant])): ?>
                            <?php $file = $saved[$variant]; ?>
                            <p class="note"><?= e(t('connect.version', ['version' => $file['version']])) ?></p>
                            <a class="button-link" href="<?= e(url('/install/files/' . $file['name'])) ?>">
                                <?= icon('download') ?><?= e(t('connect.get', ['format' => strtoupper(pathinfo($file['name'], PATHINFO_EXTENSION))])) ?></a>
                            <?php if ($variant === 'macos'): ?><p class="note connect-permission"><?= e(t('connect.mac_access')) ?></p><?php endif ?>
                        <?php else: ?>
                            <p class="note"><?= e(t('connect.missing', ['variant' => t('connect.' . $variant)])) ?></p>
                            <a href="<?= e(url('/updates', ['installers' => '1'])) ?>#new-machines"><?= e(t('install.linux.to_updates')) ?></a>
                        <?php endif ?>
                    </div>
                <?php endforeach ?>
            </section>
        <?php endforeach ?>
    </div>
</section>
<?php endif ?>
