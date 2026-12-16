<?php if (!empty($workspace['rights']['database'])): ?>
    <form method="post" class="inline" action="<?= e(url('/agents/' . $agent['id'] . '/workspace/dbdiscover')) ?>">
        <?= csrf_field() ?>
        <input type="hidden" name="revision" value="<?= e($workspace['revision']) ?>">
        <input type="hidden" name="request_id" value="<?= e(\Custos\Infra\Crypto::uuid4()) ?>">
        <button type="submit" class="secondary" title="<?= e(t('workspace.db_title')) ?>"><?= icon('server') ?><?= e(t(!empty($workspace['rights']['application']) ? 'workspace.db_short' : 'workspace.db_title')) ?></button>
    </form>
<?php endif ?>
