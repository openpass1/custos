<?php if (!empty($workspace['rights']['database'])): ?>
    <form method="post" class="inline" action="<?= e(url('/agents/' . $agent['id'] . '/workspace/dbdiscover')) ?>">
        <?= csrf_field() ?>
        <input type="hidden" name="revision" value="<?= e($workspace['revision']) ?>">
        <input type="hidden" name="request_id" value="<?= e(\Custos\Infra\Crypto::uuid4()) ?>">
        <button type="submit" class="secondary"><?= icon('server') ?><?= e(t('workspace.db_title')) ?></button>
    </form>
<?php endif ?>
