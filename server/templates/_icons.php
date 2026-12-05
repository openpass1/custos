<?php
$iconDirectory = $app->root() . '/public/';
$iconUrl = static function (string $file) use ($iconDirectory): string {
    $hash = @hash_file('sha256', $iconDirectory . $file);
    return url('/' . $file, ['v' => $hash === false ? null : substr($hash, 0, 12)]);
};
$brandIconUrl = $iconUrl('favicon.svg');
?>
<link rel="icon" href="<?= e($brandIconUrl) ?>" type="image/svg+xml" sizes="any">
    <link rel="icon" href="<?= e($iconUrl('favicon.ico')) ?>" sizes="16x16 20x20 24x24 32x32 40x40 48x48 64x64 256x256">
    <link rel="apple-touch-icon" href="<?= e($iconUrl('apple-touch-icon.png')) ?>" sizes="180x180">
