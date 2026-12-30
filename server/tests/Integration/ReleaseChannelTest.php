<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\Domain\Releases;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\TestCase;

final class ReleaseChannelTest extends TestCase
{
    public function testFindsPublishedMonitorTagMissingFromList(): void
    {
        $app = TestEnv::app($this);
        $release = static fn(string $version, bool $preview = false) => [
            'tag_name' => "server-v$version", 'prerelease' => $preview, 'draft' => false,
            'assets' => [['name' => "custos-server-$version.zip", 'browser_download_url' => "https://example.test/$version.zip"]],
        ];
        $list = [$release('1.5.1'), ['tag_name' => 'client-v9.0.0', 'assets' => [
            ['name' => 'custos-9.0.0.zip', 'browser_download_url' => 'https://example.test/client.zip'],
        ]]];
        $refs = array_map(fn($v) => ['ref' => "refs/tags/server-v$v"], ['1.5.1', '1.5.2', '1.5.10', '1.5.11', '1.5.12']);
        $responses = [
            '/releases?per_page=50' => [200, $list],
            '/git/matching-refs/tags/server-v' => [200, $refs],
            '/releases/tags/server-v1.5.12' => [404, []],
            '/releases/tags/server-v1.5.11' => [200, ['tag_name' => 'server-v1.5.11', 'assets' => []]],
            '/releases/tags/server-v1.5.10' => [200, $release('1.5.10', true)],
            '/releases/tags/server-v1.5.2' => [200, $release('1.5.2')],
        ];
        $app->setHttp(function (string $url) use (&$responses): array {
            $endpoint = substr($url, strlen('https://api.github.com/repos/openpass1/custos'));
            $this->assertArrayHasKey($endpoint, $responses);
            [$status, $data] = $responses[$endpoint];
            return [$status, json_encode($data), ''];
        });
        $releases = $app->releases();
        $this->assertTrue($releases->check(time()));
        $this->assertSame('1.5.2', $releases->latest('server')['version']);
        $this->assertSame('9.0.0', $releases->latest('client')['version']);
        $releases->setChannel(Releases::PREVIEW);
        $this->assertSame('1.5.10', $releases->latest('server')['version']);
        $releases->setChannel(Releases::STABLE);

        // A later failure must not downgrade the last confirmed release to the stale list entry.
        $responses['/releases/tags/server-v1.5.2'] = [503, []];
        $releases->check(time());
        $this->assertSame('1.5.2', $releases->latest('server')['version']);
        $this->assertStringContainsString('503', $app->settings()->get('releases_check_error'));

        // The list still labels it as a preview after the release was promoted on GitHub.
        $responses['/releases?per_page=50'][1][] = $release('1.5.10', true);
        $responses['/releases/tags/server-v1.5.10'] = [200, $release('1.5.10')];
        $this->assertTrue($releases->check(time()));
        $this->assertSame('1.5.10', $releases->latest('server')['version']);
        $this->assertFalse($releases->latest('server')['prerelease']);
    }

    public function testChannelCachesAndNoticesAcrossChecksAndSwitches(): void
    {
        $app = TestEnv::app($this);
        $asset = static fn(string $name): array => ['name' => $name, 'browser_download_url' => "https://example.test/$name"];
        $stable = ['tag_name' => 'server-v9.9.0', 'assets' => [$asset('custos-server-9.9.0.zip')]];
        $preview = ['tag_name' => 'server-v9.10.0', 'prerelease' => true, 'assets' => [$asset('custos-server-9.10.0.zip')]];
        $stable['body'] = 'CUSTOS Panel 9.9.0 — PHPMailer 7.5.2, Chart.js 4.6.4, PHP 8.5.14 (Windows).';
        $preview['body'] = 'CUSTOS Panel 9.10.0 — PHPMailer 7.5.3, Chart.js 4.6.4, PHP 8.5.15 (Windows).';
        $lowerLinuxPreview = ['tag_name' => 'client-v1.3.0', 'prerelease' => true, 'assets' => [$asset('custos-linux-1.3.0.zip')]];
        $higherLinuxStable = ['tag_name' => 'client-v1.4.0', 'assets' => [$asset('custos-linux-1.4.0.zip')]];
        $response = [200, json_encode([$stable, $preview, $lowerLinuxPreview, $higherLinuxStable]), ''];
        $app->setHttp(static function (string $url) use (&$response): array {
            return str_ends_with($url, '/git/matching-refs/tags/server-v') ? [200, '[]', ''] : $response;
        });
        $releases = $app->releases();
        $now = time();

        // A pre-existing stable cache row has no prerelease field, and an unknown setting falls back to Stable.
        $app->settings()->set('release_server', '{"version":"9.9.0"}');
        $app->settings()->set('releases_channel', 'unknown');
        $this->assertSame(Releases::STABLE, $releases->channel());
        $this->assertSame('9.9.0', $releases->latest('server')['version']);
        $this->assertArrayNotHasKey('components', $releases->latest('server'));
        $this->assertTrue($releases->check($now));
        $this->assertSame('7.5.2', $releases->latest('server')['components']['PHPMailer']);
        $this->assertSame(['site' => '9.9.0'], $releases->pass($now));

        $releases->setChannel(Releases::PREVIEW);
        $this->assertTrue($releases->latest('server')['prerelease']);
        $this->assertSame('1.4.0', $releases->latest('linux')['version']);
        $this->assertSame(['site' => '9.10.0'], $releases->pass($now));
        $response = [503, '', 'offline'];
        $this->assertFalse($releases->check($now));
        $this->assertSame('9.10.0', $releases->latest('server')['version']);
        $this->assertSame('7.5.3', $releases->latest('server')['components']['PHPMailer']);
        $releases->setChannel(Releases::STABLE);
        $this->assertSame('9.9.0', $releases->latest('server')['version']);
        $this->assertSame([], $releases->pass($now));
        $this->assertSame(1, $app->notices()->unreadCount());

        $releases->setChannel(Releases::PREVIEW);
        $this->assertSame([], $releases->pass($now), 'toggling does not repeat a notice');
        $response = [200, json_encode([$stable]), ''];
        $this->assertTrue($releases->check($now));
        $this->assertSame('9.9.0', $releases->latest('server')['version'], 'a withdrawn preview no longer shadows stable');
        $this->assertSame('7.5.2', $releases->latest('server')['components']['PHPMailer']);

        $preview['prerelease'] = false;
        $response = [200, json_encode([$stable, $preview]), ''];
        $this->assertTrue($releases->check($now));
        $releases->setChannel(Releases::STABLE);
        $this->assertSame('9.10.0', $releases->latest('server')['version']);
        $this->assertFalse($releases->latest('server')['prerelease'], 'promotion changes the identity of the same tag');
    }
}
