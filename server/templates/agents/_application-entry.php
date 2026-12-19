<?php if (!empty($workspace['rights']['application'])): ?>
    <form method="post" class="inline" action="<?= e(url('/agents/' . $agent['id'] . '/workspace/appdiscover')) ?>">
        <?= csrf_field() ?>
        <input type="hidden" name="revision" value="<?= e($workspace['revision']) ?>">
        <input type="hidden" name="request_id" value="<?= e(\Custos\Infra\Crypto::uuid4()) ?>">
        <button type="submit" class="secondary" title="<?= e(t('workspace.app_title')) ?>"><?= icon('box') ?><?= e(t('workspace.app_short')) ?></button>
    </form>
<?php endif ?>
