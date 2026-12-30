<?php
// Assertions for the Windows installer CI. Run only on the disposable runner.
declare(strict_types=1);

use Custos\App;
use Custos\Domain\Packages;
use Custos\Domain\RegistrationKey;
use Custos\Domain\Releases;
use Custos\Infra\Crypto;
use Custos\Infra\Time;

const CLIENT_VERSION = '1.7.3';
const CLIENT_ZIP_SHA = '944a077881e04cadb1446447db1f5734b5cd04bb23977ae818587efc146e4a97';
const CLIENT_EXE_SHA = '10fcdc912c84df33bce4e082924a36ee36c8c29bdbe5996b876f8751caf56360';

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
if ($argv[2] === 'pin-client-release') {
    // Keep the large Windows update from this specific release offered even after a newer version is published.
    $tag = 'client-v' . CLIENT_VERSION;
    $base = "https://github.com/openpass1/custos/releases/download/$tag/";
    $assets = [['name' => 'SHA256SUMS.txt', 'browser_download_url' => $base . 'SHA256SUMS.txt']];
    foreach (['custos-' . CLIENT_VERSION . '.zip' => CLIENT_ZIP_SHA, 'CUSTOS-Setup-' . CLIENT_VERSION . '.exe' => CLIENT_EXE_SHA] as $name => $sha) {
        $assets[] = ['name' => $name, 'browser_download_url' => $base . $name, 'digest' => 'sha256:' . $sha];
    }
    $release = Releases::pick([['tag_name' => $tag, 'assets' => $assets]], 'client');
    $app->settings()->set('releases_check', '0');
    $app->settings()->set('release_client', json_encode($release, JSON_THROW_ON_ERROR));
    echo Releases::selection(Releases::STABLE, $release);
    exit;
}
if ($argv[2] === 'check-client-download') {
    $packages = $app->packages();
    $zip = $packages->file('agent', CLIENT_VERSION);
    $row = $packages->find('agent', CLIENT_VERSION);
    if ($zip === null || hash_file('sha256', $zip) !== CLIENT_ZIP_SHA || $row['sha256'] !== CLIENT_ZIP_SHA) {
        throw new RuntimeException('The Windows update ZIP was not stored with the published checksum');
    }
    $key = Crypto::loadPublicKey($app->keys()->publicPem());
    if ($key === null || !Crypto::verify(Packages::signedString('agent', CLIENT_VERSION, CLIENT_ZIP_SHA), $row['signature'], $key)) {
        throw new RuntimeException('The Windows update signature does not match the Monitor public key');
    }
    $name = 'CUSTOS-Setup-' . CLIENT_VERSION . '.exe';
    $exe = $app->installers()->path($name);
    if ($exe === null || hash_file('sha256', $exe) !== CLIENT_EXE_SHA || !isset($app->installers()->saved()[$name])) {
        throw new RuntimeException('The checked Windows installer was not saved and listed');
    }
    echo CLIENT_EXE_SHA;
    exit;
}
if ($argv[2] === 'analytics-fixture') {
    // A reported task with a previous run gives the installed planner a duration to work with.
    $agent = Crypto::uuid4();
    $task = Crypto::uuid4();
    $now = time();
    $data = ['backup_type' => 'full', 'schedule' => ['type' => 'daily', 'times' => ['01:00']],
        'destinations' => [['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//smoke-nas/backups']]];
    $db = $app->db();
    $db->exec("INSERT INTO agents (id,status,hostname,time_zone,machine_guid,public_key,key_sha256,key_fingerprint,first_seen_at)
        VALUES (?,'approved','Analytics test agent',?,?,'test',?,'test',?)",
        [$agent, $app->config->timezone(), $agent, hash('sha256', $agent), Time::db($now)]);
    $db->exec("INSERT INTO tasks (agent_id,id,revision,name,enabled,data,first_seen_at)
        VALUES (?,?,1,'Night backup',1,?,?)", [$agent, $task, json_encode($data, JSON_THROW_ON_ERROR), Time::db($now)]);
    $db->exec("INSERT INTO runs (id,agent_id,task_id,task_revision,backup_type,started_at,finished_at,duration_s,status,received_at)
        VALUES (?,?,?,1,'full',?,?,180,'success',?)",
        [Crypto::uuid4(), $agent, $task, Time::db($now - 360), Time::db($now - 180), Time::db($now)]);
    echo $agent . '/' . $task;
    exit;
}
if (Custos\Http\Request::basePath('/index.php') !== '' || Custos\Http\Request::basePath('/monitor/index.php') !== '/monitor') {
    throw new RuntimeException('Invalid base path for Windows web sessions');
}
if (!$app->siteUpdate()->installerManaged) {
    exit(1);
}
// Check what Setup actually installed, including the files reused on an in-place upgrade.
$source = __DIR__ . '/../../server/';
$lock = json_decode(file_get_contents($source . 'composer.lock'), true, flags: JSON_THROW_ON_ERROR);
$versions = array_column($lock['packages'], 'version', 'name');
if (ltrim($versions['phpmailer/phpmailer'], 'v') !== PHPMailer\PHPMailer\PHPMailer::VERSION) {
    throw new RuntimeException('Installed PHPMailer does not match composer.lock');
}
foreach (['public/assets/vendor/chart.umd.min.js', 'public/assets/vendor/chart.js-LICENSE.md',
          'vendor/phpmailer/phpmailer/LICENSE', 'THIRD-PARTY-NOTICES.txt'] as $file) {
    if (!is_file($source . $file) || hash_file('sha256', $source . $file) !== hash_file('sha256', $site . '/' . $file)) {
        throw new RuntimeException('Installed component differs from the package: ' . $file);
    }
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
    PHP_VERSION_ID < 80514 || !PHP_ZTS ||
    !str_starts_with((string) $app->db()->value('SELECT VERSION()'), '11.8.10-MariaDB')) {
    exit(1);
}
