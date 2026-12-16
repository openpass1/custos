<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\InvalidInput;
use Custos\Domain\WorkspaceProtocol;
use PHPUnit\Framework\TestCase;

final class WorkspaceProtocolTest extends TestCase
{
    /** Keep the panel's installer pin in sync with the exact script embedded in the executor. */
    public function testOnlyCanonicalInstallBlocksWithTheSubmittedParametersAreReturned(): void
    {
        $id = bin2hex(random_bytes(16));
        $revision = hash('sha256', 'panel');
        $pin = hash('sha256', 'publisher');
        $source = '/srv/Проекты отдела';
        $script = str_replace("\r\n", "\n", file_get_contents(dirname(__DIR__, 3) . '/helper/v2/install.py'));
        $key = base64_encode("\0\0\0\x0bssh-ed25519\0\0\0\x20" . random_bytes(32));
        $connection = ['id' => $id, 'host' => 'files.test', 'port' => 22, 'root' => $source, 'confirmed' => false,
            'file_system' => '', 'mount' => '', 'host_key_sha256' => ''];
        foreach (['github', 'offline'] as $mode) {
            $payload = WorkspaceProtocol::request('prepare', ['revision' => $revision, 'host' => 'files.test', 'port' => '22',
                'root' => $source, 'signing_key_sha256' => strtoupper($pin), 'release' => '2.0.0', 'offline' => $mode === 'offline' ? '1' : '0',
                'reserve_mi_b' => '1024', 'timeout_seconds' => '1800'], null);
            $this->assertSame($pin, $payload['helper']['signing_key_sha256']);
            $header = "/usr/bin/sudo /usr/bin/env -i PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C /usr/bin/python3 -I -S - "
                . "$id $key " . base64_encode($source) . " $pin 2.0.0 $mode 1024 1800 <<'CUSTOS_SNAPSHOT_INSTALL_EOF'\n";
            $block = $header . $script . "\nCUSTOS_SNAPSHOT_INSTALL_EOF\n";
            $check = fn(string $text) => WorkspaceProtocol::result('workspace.helper', $payload, 'done', [
                'revision' => $revision, 'helper' => ['ok' => true, 'connection' => $connection, 'install_block' => $text]]);
            $this->assertSame($block, $check($block)['helper']['install_block']);
            foreach ([$block . 'extra', str_replace($pin, str_repeat('0', 64), $block),
                str_replace($script, $script . '# unknown body', $block), str_replace($key, str_repeat('x', 68), $block)] as $changed) {
                try {
                    $check($changed);
                    $this->fail('Unrecognised installer was accepted.');
                } catch (InvalidInput $e) {
                    $this->assertSame('invalid workspace reply', $e->getMessage());
                }
            }
        }
    }

    public function testLocalCapabilitiesAreOptionalAndDoNotDisclosePaths(): void
    {
        $caps = ['version' => 1, 'revision' => hash('sha256', 'grant'), 'browse' => true, 'check' => false, 'helper' => false];
        $this->assertSame($caps, WorkspaceProtocol::capabilities($caps + ['path' => '/PRIVATE']));
        foreach ([null, [], ['version' => 2] + $caps, ['browse' => 1] + $caps, ['revision' => ''] + $caps] as $input) {
            $this->assertNull(WorkspaceProtocol::capabilities($input));
        }
    }
}
