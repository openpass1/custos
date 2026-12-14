<?php
/** @var array $a */
$fullOs = trim($a['os']);
$shortOs = os_summary($fullOs);
?>
<?php if ($fullOs === '' || $shortOs === $fullOs): ?>
    <?= e($shortOs) ?>
<?php else: ?>
    <details class="machine-os" id="os-<?= e($a['id']) ?>">
        <summary title="<?= e($fullOs) ?>"><?= e($shortOs) ?><?= icon('chevron') ?></summary>
        <div class="note"><?= e($fullOs) ?></div>
    </details>
<?php endif ?>
