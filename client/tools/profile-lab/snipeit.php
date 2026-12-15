<?php
// Snipe-IT 8.3.4. Use the application's own migration, validated models and storage disks.
use App\Models\AssetModel;
use App\Models\Category;
use App\Models\Manufacturer;
use App\Models\Setting;
use App\Models\User;
use Illuminate\Contracts\Console\Kernel;
use Illuminate\Support\Facades\Storage;

function check($ok, string $step): void
{
    if (!$ok) throw new RuntimeException("Snipe-IT check failed: $step");
}

$root = '/work/site';
$seed = $argv[1] === 'seed';
$marker = hash('sha256', getenv('LAB_TOKEN'));
$password = 'Lab-A1!' . substr(hash('sha256', 'admin:' . $marker), 0, 24);
$document = "Warranty record\n$marker\n";
$png = base64_decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=', true);
umask(0077);
if ($seed) {
    check(!file_exists("$root/.env"), 'empty fixture');
    $key = base64_encode(random_bytes(32));
    $env = <<<ENV
APP_ENV=production
APP_KEY=base64:$key
APP_URL=http://127.0.0.1
APP_TIMEZONE=UTC
APP_LOCALE=en-US
DB_CONNECTION=mysql
DB_HOST=127.0.0.1
DB_PORT=14306
DB_DATABASE=custoslab
DB_USERNAME=custoslab
DB_PASSWORD=Lab-Db-1-local
PRIVATE_FILESYSTEM_DISK=local
PUBLIC_FILESYSTEM_DISK=local_public
CACHE_DRIVER=array
SESSION_DRIVER=array
MAIL_MAILER=log

ENV;
    check(file_put_contents("$root/.env", $env) === strlen($env), 'configuration');
    foreach (['public/uploads/models', 'storage/private_uploads/models', 'storage/logs', 'storage/framework/views'] as $dir) {
        check(mkdir("$root/$dir", 0700, true), $dir);
    }
}

// Bypass the image's symlink-based deployment layout using Laravel's native data paths.
require 'vendor/autoload.php';
$app = require 'bootstrap/app.php';
$app->useEnvironmentPath($root);
$app->useStoragePath("$root/storage");
$app->usePublicPath("$root/public");
$kernel = $app->make(Kernel::class);
$kernel->bootstrap();
check(config('database.default') === 'mysql' && config('database.connections.mysql.database') === 'custoslab'
    && (int) config('database.connections.mysql.port') === 14306, 'native .env');
if ($seed) {
    check($kernel->call('migrate', ['--force' => true]) === 0, 'schema migration');
    check($kernel->call('snipeit:create-admin', [
        '--first_name' => 'Lab', '--last_name' => 'Administrator', '--email' => 'admin@example.com',
        '--username' => 'custoslab', '--password' => $password,
    ]) === 0, 'create administrator');
    $settings = new Setting();
    $settings->site_name = 'CUSTOS test';
    $settings->brand = 1;
    $settings->locale = 'en-US';
    $settings->default_currency = 'USD';
    $settings->pwd_secure_min = 10;
    check($settings->save(), 'settings');
}
$admin = User::query()->where('username', 'custoslab')->sole();
check(Setting::setupCompleted() && password_verify($password, $admin->password), 'administrator account');
auth()->setUser($admin);

if ($seed) {
    $category = new Category(['name' => 'Workstations', 'category_type' => 'asset']);
    $maker = new Manufacturer(['name' => 'Lab Hardware']);
    check($category->save() && $maker->save(), 'catalogue');
    $model = new AssetModel([
        'name' => 'Design station', 'model_number' => $marker, 'image' => 'workstation.png',
        'category_id' => $category->id, 'manufacturer_id' => $maker->id,
    ]);
    check($model->save(), 'equipment model');
    check(Storage::disk('public')->put(app('models_upload_path') . $model->image, $png), 'public image');
    check(Storage::disk('local')->put('private_uploads/models/warranty.txt', $document), 'private document');
    check($model->logUpload('warranty.txt', 'Warranty')->exists, 'upload history');
}

$model = AssetModel::query()->where('model_number', $marker)->sole();
check($model->name === 'Design station' && $model->manufacturer->name === 'Lab Hardware'
    && $model->category->name === 'Workstations', 'model relations');
$upload = $model->uploads()->sole();
check($upload->filename === 'warranty.txt' && (int) $upload->created_by === (int) $admin->id
    && hash('sha256', Storage::disk('local')->get($upload->uploads_file_path())) === hash('sha256', $document),
    'private document SHA-256');
check(str_ends_with($model->getImageUrl(), '/uploads/models/workstation.png')
    && hash('sha256', Storage::disk('public')->get(app('models_upload_path') . $model->image)) === hash('sha256', $png),
    'model image SHA-256');
echo "PASS Snipe-IT administrator, model, manufacturer, category, upload history and file SHA-256\n";
