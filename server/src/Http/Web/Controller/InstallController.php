<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Agents;
use Custos\Domain\Install;
use Custos\Domain\RegistrationKey;
use Custos\Http\Response;
use Custos\Http\Web\Controller;

/** Connect a GUI client or bootstrap a headless Linux agent. */
final class InstallController extends Controller
{
    public function index(): Response
    {
        $settings = $this->app->settings();
        $key = $settings->get('registration_key');
        $url = $this->app->config->url();
        $install = $this->app->install();
        $package = $install->package();
        $saved = [];
        foreach ($this->app->installers()->saved() as $file) {
            $saved[$file['variant']] ??= $file;
        }
        return $this->render('install/index', [
            'section' => 'install',
            // Both come from the same key and address: without one of them there is neither (settings.connection.*).
            'commands' => $install->commands(),
            'connection' => $key === '' || $url === '' ? null
                : RegistrationKey::connection($url, RegistrationKey::code($key, $this->app->keys()->fingerprint())),
            'connectionProblem' => $key === '' ? 'settings.connection.no_key' : 'settings.connection.no_url',
            'package' => $package,
            'packageCurrent' => $package !== null && $this->app->packages()->current(Agents::LINUX) !== null,
            'workspaceInstall' => $package !== null && Install::supportsWorkspace($package),
            'archives' => $package === null ? [] : array_keys(Install::archiveSums($package)),
            'linux' => $this->query('tab') === 'linux',
            'saved' => $saved,
        ], $this->t('install.title'));
    }

    public function download(string $name): Response
    {
        $path = $this->app->installers()->path($name);
        $file = $path === null ? false : @fopen($path, 'rb');
        if ($file === false) {
            return $this->notFound();
        }
        // A download already in progress can finish if an administrator removes the installer.
        return Response::stream(static function ($out) use ($file): void {
            try {
                stream_copy_to_stream($file, $out);
            } finally {
                fclose($file);
            }
        }, 'application/octet-stream', $name, (int) fstat($file)['size']);
    }
}
