<?php
declare(strict_types=1);

use App\DataMapper\InvoiceItem;
use App\Factory\ClientContactFactory;
use App\Factory\ClientFactory;
use App\Factory\InvoiceFactory;
use App\Factory\InvoiceInvitationFactory;
use App\Jobs\Util\UploadFile;
use App\Models\Invoice;
use Illuminate\Contracts\Console\Kernel;
use Illuminate\Http\UploadedFile;
use Illuminate\Support\Facades\Crypt;
use Illuminate\Support\Facades\Storage;

function labCheck(bool $ok, string $step): void
{
    if (!$ok) {
        throw new RuntimeException("Invoice Ninja check failed: $step");
    }
}

umask(0077);
$seed = $argv[1] === 'seed';
$root = '/work/site';
$marker = hash('sha256', getenv('LAB_TOKEN'));
$email = 'owner@example.test';
$password = 'Lab-A1!'.substr(hash('sha256', 'owner:'.$marker), 0, 24);
$number = 'LAB-'.substr($marker, 0, 12);
$proof = "Delivery receipt for $number\n$marker\n";

if ($seed) {
    $key = base64_encode(random_bytes(32));
    $browser = is_executable('/usr/bin/chromium') ? '/usr/bin/chromium' : '/usr/bin/google-chrome-stable';
    $env = <<<ENV
APP_ENV=production
APP_DEBUG=false
APP_KEY=base64:$key
APP_URL=http://127.0.0.1
NINJA_ENVIRONMENT=selfhost
MULTI_DB_ENABLED=false
DB_CONNECTION=mysql
DB_HOST=127.0.0.1
DB_PORT=14306
DB_DATABASE=custoslab
DB_USERNAME=custoslab
DB_PASSWORD=Lab-Db-1-local
FILESYSTEM_DISK=local
PROTECTED_DOWNLOAD_DISK=local
DOCUMENT_DISK=local
CACHE_DRIVER=array
SESSION_DRIVER=array
MAIL_MAILER=log
QUEUE_CONNECTION=sync
PDF_GENERATOR=snappdf
SNAPPDF_CHROMIUM_PATH=$browser

ENV;
    labCheck(!file_exists("$root/.env") && file_put_contents("$root/.env", $env) === strlen($env), 'write .env');
    foreach (['app', 'logs', 'framework/views', 'framework/cache/data', 'framework/sessions'] as $name) {
        labCheck(mkdir("$root/storage/$name", 0700, true), 'storage');
    }
}

// Use the Debian distribution's unmodified packaged public assets. Its normal entrypoint
// moves these into public/ and starts workers, which must stay off during the transfer.
require 'vendor/autoload.php';
$app = require 'bootstrap/app.php';
$app->usePublicPath('/tmp/public');
$app->useEnvironmentPath($root);
$app->useStoragePath("$root/storage");
$kernel = $app->make(Kernel::class);
$kernel->bootstrap();
labCheck(config('database.default') === 'mysql'
    && config('database.connections.mysql.host') === '127.0.0.1'
    && config('database.connections.mysql.database') === 'custoslab'
    && (int)config('database.connections.mysql.port') === 14306
    && config('ninja.environment') === 'selfhost' && config('ninja.db.multi_db_enabled') === false
    && config('filesystems.default') === 'local' && config('filesystems.protected_download_disk') === 'local'
    && config('ninja.disks.document') === 'local' && config('filesystems.disks.local.root') === "$root/storage/app"
    && config('ninja.pdf_generator') === 'snappdf', 'native .env and local storage');

if ($seed) {
    labCheck($kernel->call('migrate', ['--force' => true, '--seed' => true]) === 0, 'schema and designs');
    // URL streams are disabled, including the optional version check in this command.
    labCheck($kernel->call('ninja:create-account', ['--email' => $email, '--password' => $password]) === 0, 'account');
}
labCheck(auth()->once(['email' => $email, 'password' => $password]), 'owner login');
$owner = auth()->user();
$company = $owner->companies()->get()->sole();
labCheck((bool)$company->pivot->is_owner, 'company owner');
$owner->setCompany($company);

if ($seed) {
    $client = ClientFactory::create($company->id, $owner->id);
    $client->name = 'Studio '.$number;
    $client->save();
    $contact = ClientContactFactory::create($company->id, $owner->id);
    $contact->client_id = $client->id;
    $contact->first_name = 'Alex';
    $contact->email = 'studio@example.test';
    $contact->is_primary = true;
    $contact->send_email = false;
    $contact->save();
    $item = new InvoiceItem();
    $item->product_key = 'PRINT';
    $item->notes = 'Three studio prints';
    $item->quantity = 3;
    $item->cost = 12.50;
    $invoice = InvoiceFactory::create($company->id, $owner->id);
    $invoice->number = $number;
    $invoice->client_id = $client->id;
    $invoice->line_items = [$item];
    $invoice->calc()->getInvoice();
    $invite = InvoiceInvitationFactory::create($company->id, $owner->id);
    $invite->client_contact_id = $contact->id;
    $invite->invoice_id = $invoice->id;
    $invite->save();

    // Render once. Verify the original PDF on the new server without regenerating it.
    $pdf = $invoice->fresh()->service()->getInvoicePdf($contact);
    labCheck(str_starts_with($pdf, '%PDF-') && strlen($pdf) > 12288, 'local invoice PDF');
    labCheck(Storage::put($client->invoice_filepath($invite).$invoice->getFileName(), $pdf), 'store invoice PDF');
    $invoice->private_notes = Crypt::encryptString(hash('sha256', $pdf));
    $invoice->saveQuietly();

    labCheck(file_put_contents('/tmp/proof.txt', $proof) === strlen($proof), 'receipt');
    $upload = new UploadedFile('/tmp/proof.txt', 'proof.txt', 'text/plain', null, true);
    (new UploadFile($upload, UploadFile::DOCUMENT, $owner, $company, $invoice, null, false))->handle();
}

$invoice = $company->invoices()->where('number', $number)->sole();
$invite = $invoice->invitations()->sole();
labCheck($invoice->user->is($owner) && $invoice->client->name === 'Studio '.$number
    && $invite->contact->client->is($invoice->client) && $invite->contact->email === 'studio@example.test'
    && $invite->sent_date === null && (int)$invoice->status_id === Invoice::STATUS_DRAFT, 'client and unsent invoice');
labCheck($invoice->line_items[0]->product_key === 'PRINT'
    && (float)$invoice->amount === 37.5 && (float)$invoice->calc()->getTotal() === 37.5, 'items and total');
$pdf = Storage::get($invoice->client->invoice_filepath($invite).$invoice->getFileName());
labCheck(is_string($pdf) && str_starts_with($pdf, '%PDF-')
    && Crypt::decryptString($invoice->private_notes) === hash('sha256', $pdf), 'APP_KEY and PDF SHA-256');
$document = $invoice->documents()->sole();
labCheck($document->documentable->is($invoice) && $document->disk === 'local' && !$document->is_public
    && $document->name === 'proof.txt' && $document->fileExists()
    && hash('sha256', $document->getFile()) === hash('sha256', $proof), 'private receipt SHA-256');
echo "PASS Invoice Ninja $argv[1] owner, client, draft total, original PDF and private receipt SHA-256\n";
