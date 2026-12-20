<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\Domain\GitHubCheck;
use Custos\Domain\Settings;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\TestCase;

final class GitHubCheckTest extends TestCase
{
    public function testCronBacksOffAcrossRequestsThenResumesDailyWithoutLosingTheLastRelease(): void
    {
        $app = TestEnv::app($this);
        $settings = $app->settings();
        $settings->set('releases_check', '1');
        $failure = null;
        $calls = 0;
        $app->setHttp(static function (string $url) use (&$failure, &$calls): array {
            if (str_contains($url, 'matching-refs')) {
                return [200, '[]', ''];
            }
            $calls++;
            return $failure ?? [200, json_encode([[
                'tag_name' => 'client-v1.7.5',
                'assets' => [['name' => 'custos-1.7.5.zip', 'browser_download_url' => 'https://example.test/agent.zip']],
            ]]), ''];
        });
        $releases = $app->releases();
        $now = 1800000000;
        $this->assertSame('ok', $releases->pass($now)['check']);
        $this->assertSame('1.7.5', $releases->latest('client')['version']);
        $this->assertArrayNotHasKey('check', $releases->pass($now + 86399));
        $now += 86400;
        foreach ([
            [[0, '', 'Could not resolve host: api.github.com', CURLE_COULDNT_RESOLVE_HOST], 300, 'dns'],
            [[0, '', 'localized diagnostic', CURLE_OPERATION_TIMEDOUT], 1800, 'timeout'],
            [[503, '', ''], 7200, 'unavailable'],
            [[0, '', 'localized diagnostic', CURLE_RECV_ERROR], 86400, 'connection'],
        ] as [$failure, $delay, $problem]) {
            $before = $calls;
            $this->assertSame('failed', $releases->pass($now)['check']);
            $reloaded = new Settings($app->db());
            $this->assertSame($problem, GitHubCheck::problem($reloaded->get('releases_check_error')));
            $this->assertSame(Time::db($now), $reloaded->get('releases_checked_at'));
            $this->assertSame($now + $delay, GitHubCheck::Custos->nextAt($reloaded));
            $this->assertArrayNotHasKey('check', $releases->pass($now + $delay - 1));
            $this->assertSame($before + 1, $calls);
            $this->assertSame('1.7.5', $releases->latest('client')['version']);
            $now += $delay;
        }
        $failure = [0, '[', 'localized diagnostic', CURLE_PARTIAL_FILE];
        $this->assertSame('failed', $releases->pass($now)['check']);
        $this->assertSame($now + 300, GitHubCheck::Custos->nextAt($settings));
        $settings->set('releases_check', '0');
        $this->assertArrayNotHasKey('check', $releases->pass($now + 301));
        $failure = null;
        $this->assertTrue($releases->check($now + 302), 'manual checks work even when daily checks are off');
        $this->assertSame('', $settings->get('releases_check_error'));
        $settings->set('releases_check', '1');
        $this->assertSame($now + 302 + 86400, GitHubCheck::Custos->nextAt($settings));
        $this->assertArrayNotHasKey('check', $releases->pass($now + 600));
    }

    public function testPartialMonitorLookupAndSevenZipRetryIndependently(): void
    {
        $app = TestEnv::app($this);
        $settings = $app->settings();
        $settings->set('sevenzip_check', '1');
        $settings->set('releases_check', '1');
        $offline = true;
        $app->setHttp(static function (string $url) use (&$offline): array {
            if (str_contains($url, 'ip7z/7zip')) {
                return $offline ? [0, '', 'Could not resolve host: api.github.com'] : [200, '[{"tag_name":"24.10"}]', ''];
            }
            if (str_contains($url, 'matching-refs')) {
                return $offline ? [502, '', ''] : [200, '[{"ref":"refs/tags/server-v1.5.6"}]', ''];
            }
            return str_contains($url, 'releases/tags/') ? [504, '', ''] : [200, '[]', ''];
        });
        $now = 1800000000;
        $watch = $app->updateWatch();
        $releases = $app->releases();
        $this->assertSame('failed', $releases->pass($now)['check']);
        $this->assertSame('Git refs: HTTP 502', $settings->get('releases_check_error'));
        $this->assertSame('failed', $watch->pass($now)['sevenzip_check']);
        $this->assertArrayNotHasKey('sevenzip_check', $watch->pass($now + 299));
        $offline = false;
        $this->assertSame('ok', $watch->pass($now + 300)['sevenzip_check']);
        $this->assertSame('24.10', $watch->latestSevenZip()['version']);
        $this->assertSame('failed', $releases->pass($now + 300)['check']);
        $this->assertSame('server-v1.5.6: HTTP 504', $settings->get('releases_check_error'));
        $this->assertSame($now + 300 + 1800, GitHubCheck::Custos->nextAt($settings));
        $this->assertSame($now + 300 + 86400, GitHubCheck::SevenZip->nextAt($settings));
        $offline = true;
        $this->assertNull($watch->check($now + 301));
        $this->assertSame('24.10', $watch->latestSevenZip()['version']);
        $this->assertSame($now + 601, GitHubCheck::SevenZip->nextAt($settings));
        $settings->set('sevenzip_check', '0');
        $this->assertArrayNotHasKey('sevenzip_check', $watch->pass($now + 601));
    }

    public function testPermanentErrorsAndRateLimitsDoNotTriggerFastPolling(): void
    {
        $app = TestEnv::app($this);
        $settings = $app->settings();
        $settings->set('releases_check', '1');
        $now = 1800000000;
        foreach ([[403, '', ''], [404, '', ''], [429, '', ''], [200, 'unexpected', ''],
            [0, '', 'TLS failure', 60], [0, '', 'too large', CURLE_WRITE_ERROR]] as $failure) {
            $app->setHttp(static fn() => $failure);
            $this->assertFalse($app->releases()->check($now));
            $this->assertSame($now + 86400, GitHubCheck::Custos->nextAt($settings));
            $this->assertFalse(GitHubCheck::Custos->due($settings, $now + 86399));
        }
    }
}
