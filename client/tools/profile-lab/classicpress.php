<?php
// Driven through stdin. No probe, receipt or token file is installed in the site.
$seed = $argv[1] === 'seed';
$token = getenv('LAB_TOKEN');
if ($seed) {
    define('WP_INSTALLING', true);
    $config = strtr(file_get_contents('wp-config-sample.php'), [
        "'database_name_here'" => "'custoslab'",
        "'username_here'" => "'custoslab'",
        "'password_here'" => "'Lab-Db-1-local'",
        "'localhost'" => "'127.0.0.1:14306'",
        "/* That's all, stop editing! Happy publishing. */" => <<<'EXTRA'
define('DISABLE_WP_CRON', true);
define('WP_HTTP_BLOCK_EXTERNAL', true);
define('DISALLOW_FILE_MODS', true);
define('AUTOMATIC_UPDATER_DISABLED', true);
define('UPLOADS', 'wp-content/uploads');
EXTRA
    ]);
    $config = preg_replace_callback('/put your unique phrase here/', fn() => bin2hex(random_bytes(32)), $config);
    if (!file_put_contents('wp-config.php', $config)) {
        throw new RuntimeException('ClassicPress configuration failed');
    }
}

$_SERVER['HTTP_HOST'] = '127.0.0.1:18080';
$_SERVER['SERVER_PROTOCOL'] = 'HTTP/1.1';
$_SERVER['REQUEST_URI'] = '/';
require_once 'wp-load.php';
if (classicpress_version() !== '2.8.0' || $wpdb->prefix !== 'cp_') {
    throw new RuntimeException('Unexpected ClassicPress version or database prefix');
}

if ($seed) {
    require_once ABSPATH . 'wp-admin/includes/upgrade.php';
    $owner = wp_install('CUSTOS ClassicPress', 'editor', 'lab@example.invalid', false, '', wp_generate_password(40));
    wp_set_current_user($owner['user_id']);
    update_option('siteurl', 'http://127.0.0.1:18080');
    update_option('home', 'http://127.0.0.1:18080');
    update_option('permalink_structure', '');
    $page = wp_insert_post([
        'post_type' => 'page',
        'post_title' => 'ClassicPress recovery',
        'post_name' => 'custos-recovery',
        'post_status' => 'publish',
    ]);
    if (!$page) {
        throw new RuntimeException('ClassicPress failed to publish the page');
    }
    $upload = wp_upload_bits('evidence.txt', null, 'file-' . $token);
    if ($upload['error']) {
        throw new RuntimeException('ClassicPress upload failed');
    }
    $media = wp_insert_attachment([
        'post_mime_type' => 'text/plain',
        'post_title' => 'Evidence',
        'post_status' => 'inherit',
    ], $upload['file'], $page);
    if (!$media || !wp_update_post([
        'ID' => $page,
        'post_content' => 'page-' . $token . ' <a href="' . wp_get_attachment_url($media) . '">Evidence</a>',
    ])) {
        throw new RuntimeException('ClassicPress attachment failed');
    }
    exit;
}

$page = get_page_by_path('custos-recovery');
if (!$page || $page->post_status !== 'publish' || !str_contains($page->post_content, 'page-' . $token)) {
    throw new RuntimeException('ClassicPress page missing');
}
$media = get_attached_media('text/plain', $page);
if (count($media) !== 1) {
    throw new RuntimeException('ClassicPress media relationship missing');
}
$id = reset($media)->ID;
if (!str_contains($page->post_content, wp_get_attachment_url($id))
    || hash_file('sha256', get_attached_file($id)) !== hash('sha256', 'file-' . $token)) {
    throw new RuntimeException('ClassicPress media content mismatch');
}
echo $page->ID;
