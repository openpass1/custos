<h1><?= icon('lock') ?> <?= e(t('workspace.title')) ?></h1>
<section class="panel">
    <h2><?= e(t('workspace.lock.https')) ?></h2>
    <p><?= e(t('workspace.lock.tls')) ?></p>
    <a class="button-link" href="<?= e(url('/agents/' . $machineId)) ?>"><?= icon('back') ?><?= e(t('workspace.back_machine')) ?></a>
</section>
