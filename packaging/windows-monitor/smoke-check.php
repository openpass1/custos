<?php
// Assertions for the Windows installer CI. Run only on the disposable runner.
declare(strict_types=1);

use Custos\App;
use Custos\Domain\RegistrationKey;

$site = $argv[1];
require $site . '/vendor/autoload.php';
$app = App::boot($site);
if ($argv[2] === 'connection') {
    echo RegistrationKey::connection($app->config->url(), RegistrationKey::code(
        $app->settings()->get('registration_key'), $app->keys()->fingerprint()
    ));
    exit;
}
if ($argv[2] === 'agent') {
    echo (int) $app->db()->value('SELECT COUNT(*) FROM agents WHERE hostname = ? AND agent_version = ?', [getenv('COMPUTERNAME'), '1.6.0']);
    exit;
}
if (Custos\Http\Request::basePath('/index.php') !== '' || Custos\Http\Request::basePath('/monitor/index.php') !== '/monitor') {
    throw new RuntimeException('Invalid base path for Windows web sessions');
}
if (!$app->siteUpdate()->installerManaged) {
    exit(1);
}
try {
    $app->siteUpdate()->request('admin');
    exit(1);
} catch (InvalidArgumentException $e) {
    if ($e->getMessage() !== 'site.installer_managed') {
        throw $e;
    }
}
if ($app->users()->verify('admin', getenv('SMOKE_ADMIN_PASSWORD')) === null ||
    PHP_VERSION_ID < 80513 || !PHP_ZTS ||
    !str_starts_with((string) $app->db()->value('SELECT VERSION()'), '11.8.10-MariaDB')) {
    exit(1);
}
