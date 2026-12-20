<?php if ($showWall): ?>
<a class="monitor-wall" href="<?= e(url('/settings/integrations/wall')) ?>" target="_blank" rel="noopener" title="<?= e(t('nav.wall')) ?>">
    <?= icon('desktop') ?><span><?= e(t('nav.wall')) ?></span>
</a>
<?php endif ?>
<div class="monitor-version"><span><?= e(t('product.name')) ?></span> <?= e(\Custos\App::VERSION) ?></div>
