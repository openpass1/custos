<?php /** @var array<string, ?string> $componentVersions @var array<string, string> $componentTargets */ ?>
<details class="panel facts fold" id="components">
    <summary><?= icon('chevron') ?><h2><?= e(t('components.title')) ?></h2>
        <small class="fold-summary"><?= e(implode(' · ', array_keys($componentVersions))) ?></small></summary>
    <div class="updates-panel" data-part="components">
        <dl class="props">
            <dt><?= e(t('components.installed')) ?></dt>
            <dd><strong><?= e(\Custos\App::VERSION) ?></strong></dd>
            <?php foreach ($componentVersions as $name => $version): ?>
                <dt><?= e($name) ?></dt>
                <dd><?= e($version ?? t('components.unknown')) ?>
                    <?php if (isset($componentTargets[$name])):
                        $target = $componentTargets[$name];
                        $older = $version !== null && preg_match('/^\d+\.\d+\.\d+$/D', $version) && version_compare($target, $version, '<');
                        $key = $older ? 'components.older' : ($version === $target ? 'components.same' : 'components.target');
                    ?>
                        <span class="note<?= $older ? ' bad-text' : '' ?>"><?= e(t($key, ['release' => $siteNewer['version'], 'version' => $target])) ?></span>
                    <?php endif ?>
                </dd>
            <?php endforeach ?>
            <dt><?= e(t('releases.channel')) ?></dt>
            <dd><?= e(t('releases.channel.' . $releaseChannel)) ?></dd>
            <dt><?= e(t('components.latest')) ?></dt>
            <dd>
                <?php if ($siteLatest !== null): ?>
                    <strong><?= e($siteLatest['version']) ?></strong> <?= $preview($siteLatest) ?>
                    <?php if ($siteNewer !== null): ?>
                        <?= badge('warning', t('site.newer')) ?>
                        <?php if ($siteInstallerManaged && $siteInstallerUrl === null): ?>
                            <span class="note"><?= e(t('components.no_installer')) ?></span>
                        <?php endif ?>
                    <?php endif ?>
                <?php else: ?>
                    <?= e(t($releasesSuccessAt === '' ? 'components.unknown' : 'site.latest.none')) ?>
                <?php endif ?>
            </dd>
            <dt><?= e(t('components.checked')) ?></dt>
            <dd><?= e($releasesSuccessAt === '' ? t('components.unknown') : fmt_time($releasesSuccessAt)) ?>
                <?php if (!$releasesOn): ?><span class="note"><?= e(t('components.disabled')) ?></span><?php endif ?>
                <?php if ($releasesError !== ''): ?><div class="note bad-text"><?= e(t('components.stale')) ?></div><?php endif ?>
            </dd>
            <dt><?= e(t('components.update')) ?></dt>
            <dd><?= e(t($siteInstallerManaged ? 'components.update.windows' : 'components.update.zip')) ?></dd>
            <dt><?= e(t('components.restart')) ?></dt>
            <dd><?= e(t($siteInstallerManaged ? 'components.restart.windows' : 'components.restart.zip')) ?></dd>
        </dl>
        <p class="note"><?= e(t($componentTargets ? 'components.inventory' : 'components.scope')) ?></p>
    </div>
</details>
