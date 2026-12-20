<?php
// BookStack 25.11.3. Exercise its application services with a fresh process in each phase.
use BookStack\Entities\Models\Page;
use BookStack\Entities\Repos\BookRepo;
use BookStack\Entities\Repos\PageRepo;
use BookStack\Uploads\AttachmentService;
use BookStack\Uploads\FileStorage;
use BookStack\Uploads\Image;
use BookStack\Uploads\ImageService;
use BookStack\Users\Models\User;
use Illuminate\Contracts\Console\Kernel;
use Symfony\Component\HttpFoundation\File\UploadedFile;

function check($ok, string $step): void
{
    if (!$ok) throw new RuntimeException("BookStack check failed: $step");
}

function checkLocalCopy(string $path, string $directory, string $expected): void
{
    $resolved = realpath($path);
    check($resolved !== false && str_starts_with($resolved, "$directory/") && is_file($resolved)
        && hash_file('sha256', $resolved) === hash('sha256', $expected), 'local upload under ' . $directory);
}

$root = '/work/site';
$seed = $argv[1] === 'seed';
$marker = hash('sha256', getenv('LAB_TOKEN'));
$attachment = "BookStack evidence\n$marker\n";
$png = base64_decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=', true);
umask(0077);
if ($seed) {
    check(!file_exists("$root/.env"), 'empty fixture');
    $key = base64_encode(random_bytes(32));
    $env = <<<ENV
APP_ENV=production
APP_KEY=base64:$key
APP_URL=http://127.0.0.1
DB_CONNECTION=mysql
DB_HOST=127.0.0.1
DB_PORT=14306
DB_DATABASE=custoslab
DB_USERNAME=custoslab
DB_PASSWORD=Lab-Db-1-local
STORAGE_TYPE=local
CACHE_DRIVER=array
SESSION_DRIVER=array

ENV;
    check(file_put_contents("$root/.env", $env) === strlen($env), 'configuration');
    foreach (['public/uploads', 'storage/uploads/files', 'storage/logs', 'storage/framework/views'] as $dir) {
        check(mkdir("$root/$dir", 0700, true), $dir);
    }
}

// Use Laravel's own .env loader and storage roots. The vendor tree and code stay in the image.
require 'vendor/autoload.php';
$app = require 'bootstrap/app.php';
$app->useEnvironmentPath($root);
$app->useStoragePath("$root/storage");
$app->usePublicPath("$root/public");
$kernel = $app->make(Kernel::class);
$kernel->bootstrap();
check(!$app->configurationIsCached() && !file_exists($app->getCachedConfigPath()), 'uncached configuration');
// BookStack maps local attachments to a secure disk, while gallery images use the public disk.
check(config('filesystems.images') === 'local' && config('filesystems.disks.local.driver') === 'local'
    && config('filesystems.disks.local.root') === "$root/public", 'local images');
check(config('filesystems.attachments') === 'local'
    && config('filesystems.disks.local_secure_attachments.driver') === 'local'
    && rtrim(config('filesystems.disks.local_secure_attachments.root'), '/') === "$root/storage/uploads/files",
    'local private attachments');
check(config('database.default') === 'mysql' && config('database.connections.mysql.database') === 'custoslab'
    && (int) config('database.connections.mysql.port') === 14306, 'native .env');
if ($seed) {
    check($kernel->call('migrate', ['--force' => true]) === 0, 'schema migration');
}
$admin = User::query()->where('email', 'admin@admin.com')->sole();
auth()->setUser($admin);
$files = app(AttachmentService::class);
$images = app(ImageService::class);
if ($seed) {
    $book = app(BookRepo::class)->create(['name' => 'Operations']);
    $pages = app(PageRepo::class);
    $page = $pages->publishDraft($pages->getNewDraftPage($book), [
        'name' => 'Maintenance', 'html' => "<p>Original $marker</p>",
    ]);
    $pages->update($page, ['name' => 'Maintenance', 'html' => "<p>Reviewed $marker</p>"]);
    file_put_contents('/tmp/evidence.txt', $attachment);
    $files->saveNewUpload(new UploadedFile('/tmp/evidence.txt', 'evidence.txt', 'text/plain', null, true), $page->id);
    $images->saveNew('diagram.png', $png, 'gallery', $page->id);
}

// Read back through BookStack, including its access filter and both storage disks.
$page = Page::query()->visible()->where('name', 'Maintenance')->sole();
check(!$page->draft && $page->book->name === 'Operations' && str_contains($page->html, "Reviewed $marker"), 'page');
check($page->revisions()->count() === 2 && str_contains($page->revisions()->get()->last()->html, "Original $marker"), 'history');
$file = $page->attachments()->sole();
checkLocalCopy(app(FileStorage::class)->getSystemPath($file->path), "$root/storage/uploads/files", $attachment);
$stream = $files->streamAttachmentFromStorage($file);
check($file->name === 'evidence.txt' && is_resource($stream)
    && hash('sha256', stream_get_contents($stream)) === hash('sha256', $attachment), 'attachment SHA-256');
fclose($stream);
$image = Image::query()->where('uploaded_to', $page->id)->where('name', 'diagram.png')->sole();
checkLocalCopy(public_path(ltrim($image->path, '/')), "$root/public/uploads/images", $png);
check(hash('sha256', $images->getImageData($image)) === hash('sha256', $png), 'image SHA-256');
echo "PASS BookStack uncached local disks, book, page, two revisions, private attachment and image SHA-256\n";
