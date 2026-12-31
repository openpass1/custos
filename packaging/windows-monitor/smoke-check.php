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
if ($argv[2] === 'version') {
    echo App::VERSION;
    exit;
}
$app = App::boot($site);
if ($argv[2] === 'experimental-schema') {
    $last = $app->db()->value('SELECT MAX(version) FROM schema_migrations');
    if (!in_array($last, ['028_inventory_completeness.sql', '029_task_report_summary.sql'], true)
        || $app->db()->one("SHOW COLUMNS FROM storage_sets WHERE Field = 'report_failed'")) {
        throw new RuntimeException('Expected an experimental 2.0.2 installation before migration 030');
    }
    echo "Confirmed experimental 2.0.2 with last migration $last\n";
    exit;
}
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
if ($argv[2] === 'recovery-state') {
    // Include the real Windows registration when present. Heartbeats and cron change other fields.
    $agents = $app->db()->all('SELECT id, hostname, machine_guid, status, public_key, key_sha256, first_seen_at FROM agents ORDER BY id');
    $tasks = $app->db()->all("SELECT t.agent_id, t.id, t.name, t.enabled, t.deleted, t.revision, t.data,
        r.id AS run_id, r.started_at, r.finished_at, r.status, r.duration_s
        FROM agents a JOIN tasks t ON t.agent_id = a.id JOIN runs r ON r.agent_id = a.id AND r.task_id = t.id
        WHERE a.hostname = 'Analytics test agent' AND t.name = 'Night backup' AND r.status = 'success'");
    if (count($tasks) !== 1) {
        throw new RuntimeException('Missing or duplicated test machine, task or backup history');
    }
    $sets = $app->db()->all("SELECT agent_id, task_id, destination_id, name, set_type, set_time, bytes, verify_ok
        FROM storage_sets WHERE name = 'setup-test.zip'");
    if (count($sets) !== 1) {
        throw new RuntimeException('Missing or duplicated test inventory');
    }
    echo hash('sha256', json_encode([$agents, $tasks, $sets], JSON_THROW_ON_ERROR));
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
    $db->exec("INSERT INTO storage_sets (agent_id,task_id,destination_id,name,set_type,set_time,bytes,verify_ok,updated_at)
        VALUES (?,?,?,'setup-test.zip','full',?,8589934593,1,?)",
        [$agent, $task, $data['destinations'][0]['id'], Time::db($now - 360), Time::db($now)]);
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
$migrations = array_map('basename', glob($source . 'migrations/*.sql'));
sort($migrations, SORT_STRING);
if ($app->db()->column('SELECT version FROM schema_migrations ORDER BY version') !== $migrations) {
    throw new RuntimeException('Installed migrations do not match the candidate');
}
$column = $app->db()->one("SHOW COLUMNS FROM storage_sets WHERE Field = 'report_failed'");
$index = $app->db()->column("SELECT COLUMN_NAME FROM information_schema.STATISTICS
    WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'storage_sets' AND INDEX_NAME = 'ix_storage_sets_report_failed'
    ORDER BY SEQ_IN_INDEX");
if (($column['Type'] ?? null) !== 'tinyint(1)' || $column['Null'] !== 'YES'
    || $index !== ['report_failed', 'agent_id', 'task_id', 'destination_id', 'set_time']) {
    throw new RuntimeException('Storage failure column or index is missing or incorrect');
}
if ($app->db()->value("SELECT 1 FROM storage_sets WHERE name = 'setup-test.zip' AND report_failed IS NOT NULL")) {
    throw new RuntimeException('Setup invented a storage failure for the existing inventory');
}
$lock = json_decode(file_get_contents($source . 'composer.lock'), true, flags: JSON_THROW_ON_ERROR);
$versions = array_column($lock['packages'], 'version', 'name');
if (ltrim($versions['phpmailer/phpmailer'], 'v') !== PHPMailer\PHPMailer\PHPMailer::VERSION) {
    throw new RuntimeException('Installed PHPMailer does not match composer.lock');
}
if (!is_file($source . '../LICENSE') || hash_file('sha256', $source . '../LICENSE') !== hash_file('sha256', $site . '/LICENSE')) {
    throw new RuntimeException('Installed GPL license differs from the repository');
}
$fonts = glob($source . 'public/assets/fonts/*.woff2');
if (!$fonts) {
    throw new RuntimeException('Bundled fonts are missing');
}
$files = ['src/App.php', 'src/Domain/InventoryFailures.php', 'migrations/030_storage_report_failure.sql',
    'public/assets/vendor/chart.umd.min.js', 'public/assets/vendor/chart.js-LICENSE.md',
    'public/assets/vendor/kurkle-color-LICENSE.txt',
    'vendor/composer/LICENSE', 'vendor/phpmailer/phpmailer/LICENSE', 'public/assets/icons.svg', 'public/assets/icons-LICENSE.txt',
    'public/assets/fonts/Roboto-OFL.txt', 'public/assets/fonts/RobotoMono-OFL.txt', 'THIRD-PARTY-NOTICES.txt'];
foreach ($fonts as $font) {
    $files[] = 'public/assets/fonts/' . basename($font);
}
foreach ($files as $file) {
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
