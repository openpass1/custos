<?php
declare(strict_types=1);

use FireflyIII\Enums\AccountTypeEnum;
use FireflyIII\Factory\UserGroupFactory;
use FireflyIII\Helpers\Attachments\AttachmentHelperInterface;
use FireflyIII\Models\Account;
use FireflyIII\Models\AccountType;
use FireflyIII\Repositories\Attachment\AttachmentRepository;
use FireflyIII\Repositories\User\UserRepositoryInterface;
use Illuminate\Contracts\Console\Kernel;
use Illuminate\Support\Facades\Crypt;
use Illuminate\Support\Facades\Hash;

function labCheck(bool $ok, string $step): void
{
    if (!$ok) {
        throw new RuntimeException("Firefly III check failed: $step");
    }
}

umask(0077);
$root = '/work/site';
$seed = $argv[1] === 'seed';
$marker = hash('sha256', getenv('LAB_TOKEN'));
$password = 'Lab-A1!'.substr(hash('sha256', 'owner:'.$marker), 0, 24);
$email = 'owner@example.test';
$payload = "Firefly III lab\n$marker\n";

if ($seed) {
    $key = bin2hex(random_bytes(16));
    $env = <<<ENV
APP_ENV=production
APP_DEBUG=false
APP_KEY=$key
APP_URL=http://127.0.0.1
DB_CONNECTION=mysql
DB_HOST=127.0.0.1
DB_PORT=14306
DB_DATABASE=custoslab
DB_USERNAME=custoslab
DB_PASSWORD=Lab-Db-1-local
CACHE_DRIVER=array
SESSION_DRIVER=array
MAIL_MAILER=log

ENV;
    labCheck(!file_exists("$root/.env") && file_put_contents("$root/.env", $env) === strlen($env), 'write .env');
    foreach (['upload', 'logs', 'framework/views', 'framework/cache/data', 'framework/sessions', 'app', 'export'] as $name) {
        labCheck(mkdir("$root/storage/$name", 0700, true), 'storage');
    }
}

require 'vendor/autoload.php';
$app = require 'bootstrap/app.php';
$app->useEnvironmentPath($root);
$app->useStoragePath("$root/storage");
$kernel = $app->make(Kernel::class);
$kernel->bootstrap();
labCheck(config('database.default') === 'mysql'
    && config('database.connections.mysql.host') === '127.0.0.1'
    && config('database.connections.mysql.database') === 'custoslab'
    && (int)config('database.connections.mysql.port') === 14306
    && config('filesystems.disks.upload.root') === "$root/storage/upload", 'native .env and file storage');

if ($seed) {
    labCheck($kernel->call('migrate', ['--seed' => true, '--force' => true]) === 0, 'schema and seeders');
    $user = app(UserRepositoryInterface::class)->store(['email' => $email, 'role' => 'owner']);
    $user->password = Hash::make($password);
    $user->user_group_id = app(UserGroupFactory::class)->create(['title' => 'CUSTOS test', 'user' => $user])->id;
    $user->save();
}

labCheck(!auth()->validate(['email' => $email, 'password' => 'invalid'])
    && auth()->once(['email' => $email, 'password' => $password]), 'web guard authentication');
$owner = auth()->user();
labCheck($owner->userGroup->title === 'CUSTOS test'
    && $owner->groupMemberships()->where('user_group_id', $owner->user_group_id)->exists(), 'group membership');
$files = app(AttachmentRepository::class);
$files->setUser($owner);
if ($seed) {
    $account = $owner->accounts()->create([
        'user_group_id' => $owner->user_group_id,
        'account_type_id' => AccountType::query()->where('type', AccountTypeEnum::ASSET->value)->sole()->id,
        'name' => 'Lab '.$marker, 'active' => true, 'virtual_balance' => '0',
    ]);
    $file = $files->store([
        'attachable_type' => Account::class, 'attachable_id' => $account->id,
        'filename' => 'proof.txt', 'title' => 'Receipt',
        // Exercise the recovered APP_KEY independently of file encryption settings.
        'notes' => Crypt::encryptString($marker),
    ]);
    labCheck(app(AttachmentHelperInterface::class)->saveAttachmentFromApi($file, $payload), 'upload');
}

$account = $owner->accounts()->where('name', 'Lab '.$marker)->sole();
labCheck($account->accountType->type === AccountTypeEnum::ASSET->value
    && $account->userGroup->is($owner->userGroup), 'account owner and type');
$file = $account->attachments()->sole();
labCheck($file->uploaded && $file->filename === 'proof.txt' && $file->user->is($owner)
    && $file->attachable->is($account) && $files->exists($file)
    && hash('sha256', $files->getContent($file)) === hash('sha256', $payload), 'attachment and SHA-256');
labCheck(Crypt::decryptString($files->getNoteText($file)) === $marker, 'original APP_KEY and encrypted note');
echo "PASS Firefly III $argv[1] login, group, account, attachment SHA-256 and encrypted note\n";
