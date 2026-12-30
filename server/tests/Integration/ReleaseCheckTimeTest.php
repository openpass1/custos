<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\Domain\Releases;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\TestCase;

final class ReleaseCheckTimeTest extends TestCase
{
    public function testOnlyCompleteChecksAdvanceTheLastSuccessOfBothChannels(): void
    {
        $app = TestEnv::app($this);
        $failed = '/releases?';
        $app->setHttp(static function (string $url) use (&$failed): array {
            return str_contains($url, $failed) ? [503, '', ''] : [200, '[]', ''];
        });
        $releases = $app->releases();
        $now = 1800000000;
        $this->assertSame('', $releases->lastSuccessfulCheck());

        // An older installation only recorded its most recent stable attempt.
        $app->settings()->set('releases_checked_at', Time::db($now));
        $this->assertSame(Time::db($now), $releases->lastSuccessfulCheck());
        $this->assertFalse($releases->check($now + 60));
        $this->assertSame(Time::db($now), $releases->lastSuccessfulCheck());
        $releases->setChannel(Releases::PREVIEW);
        $this->assertSame('', $releases->lastSuccessfulCheck());

        $failed = '/none';
        $this->assertTrue($releases->check($now + 120));
        $this->assertSame(Time::db($now + 120), $releases->lastSuccessfulCheck());
        $failed = '/git/matching-refs/';
        $this->assertTrue($releases->check($now + 180), 'the list succeeded even though the tag lookup failed');
        $this->assertSame(Time::db($now + 180), $app->settings()->get('releases_checked_at'));
        $this->assertSame(Time::db($now + 120), $releases->lastSuccessfulCheck());
        $releases->setChannel(Releases::STABLE);
        $this->assertSame(Time::db($now + 120), $releases->lastSuccessfulCheck());
    }
}
