<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\Installers;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\TestCase;

final class InstallersTest extends TestCase
{
    public function testListingAndDownloadsUseTheSameLiteralDirectory(): void
    {
        $store = new Installers(TestEnv::dir() . '/Monitor [test]/installers');
        $name = 'CUSTOS-Setup-1.7.3.exe';
        $source = TestEnv::dir() . '/fixture.exe';
        file_put_contents($source, 'MZ installer');
        $this->assertSame([], $store->saved());
        $store->save($name, $source);
        $this->assertNotNull($store->path($name));
        $this->assertSame([$name], array_keys($store->saved()));
        $this->assertTrue($store->delete($name));
        $this->assertSame([], $store->saved());
    }
}
