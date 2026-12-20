<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\Install;
use PHPUnit\Framework\TestCase;

/** The parts of the install command for Linux that need no site: the token, the quoting, the archives of a package. */
final class InstallTest extends TestCase
{
    public function testTokenComesFromTheKeyAndHidesIt(): void
    {
        $key = 'K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ';
        $token = Install::token($key);
        $this->assertMatchesRegularExpression('/^[0-9a-f]{32}$/', $token);
        $this->assertSame($token, Install::token('k7qhm2xarv4ntb6ewz3plc5dq'), 'the key as it may be typed');
        $this->assertNotSame($token, Install::token('K7QHM-2XARV-4NTB6-EWZ3P-LC5DA'), 'a new key, a new address');
        $this->assertStringNotContainsStringIgnoringCase('K7QHM', $token);
    }

    public function testQuoteKeepsAnyTextOneWordForBash(): void
    {
        $this->assertSame("'http://site.example/x'", Install::quote('http://site.example/x'));
        foreach (["it's", 'a "b" $c `d` \\e', "two\nlines", '#K#F', ''] as $text) {
            $out = shell_exec('printf %s ' . Install::quote($text));
            $this->assertSame($text, (string) $out, $text);
        }
    }

    public function testArchiveSumsComeFromTheManifest(): void
    {
        $sha = str_repeat('ab', 32);
        $manifest = json_encode(['version' => '1.0.0', 'edition' => 'linux', 'files' => [
            ['path' => 'custos-linux-x64.tar.gz', 'sha256' => strtoupper($sha)],
            ['path' => 'custos-linux-arm64.tar.gz', 'sha256' => 'not a sum'],
            ['path' => 'readme.txt', 'sha256' => $sha],
            'custos-linux-arm64.tar.gz',
        ]]);
        $this->assertSame(['x64' => $sha], Install::archiveSums(['manifest' => $manifest]));
        $this->assertSame([], Install::archiveSums(['manifest' => '{}']));
        $this->assertSame([], Install::archiveSums([]));
        $this->assertSame('custos-linux-arm64.tar.gz', Install::archiveName('arm64'));
    }

    public function testWorkspaceRequiresAnExplicitMarkerForBothInstallers(): void
    {
        $manifest = [
            'version' => '0.7.1', 'edition' => 'linux', 'min_protocol' => 1, 'workspace_install' => 1,
            'files' => array_map(fn($arch) => ['path' => Install::archiveName($arch), 'sha256' => hash('sha256', $arch)], Install::ARCHES),
        ];
        $supports = static fn(array $data, string $version = '0.7.1') => Install::supportsWorkspace([
            'version' => $version, 'manifest' => json_encode($data),
        ]);
        $this->assertTrue($supports($manifest), 'a lab build may support the options');
        foreach (['1', true, null, 0, 2, []] as $marker) {
            $this->assertFalse($supports(['workspace_install' => $marker] + $manifest));
        }
        $this->assertFalse($supports(['edition' => 'macos'] + $manifest));
        $this->assertFalse($supports(['min_protocol' => 2] + $manifest));
        $this->assertFalse($supports(['files' => [$manifest['files'][0]]] + $manifest));
        $this->assertFalse($supports($manifest, '1.7.4'));
        unset($manifest['workspace_install']);
        $this->assertFalse($supports(['version' => '9.9.9'] + $manifest, '9.9.9'), 'no version implies support');
    }
}
