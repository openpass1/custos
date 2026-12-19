<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\InvalidInput;
use Custos\Domain\WorkspaceProtocol;
use PHPUnit\Framework\TestCase;

final class HelperApplicationTest extends TestCase
{
    public function testTheBrowserCanOnlySelectAnExistingPermission(): void
    {
        $revision = hash('sha256', 'agent');
        $id = bin2hex(random_bytes(16));
        $form = ['revision' => $revision, 'connection_id' => $id];
        $payload = WorkspaceProtocol::request('inspect', $form, null);
        $this->assertSame(['revision' => $revision, 'helper' => ['action' => 'inspect', 'connection_id' => $id]], $payload);
        foreach (['root', 'destination', 'command', 'task_id', 'scope', 'database'] as $field) {
            try {
                WorkspaceProtocol::request('inspect', $form + [$field => 'unexpected'], null);
                $this->fail('An extra request property was accepted.');
            } catch (\DomainException $error) {
                $this->assertSame('workspace.invalid', $error->getMessage());
            }
        }
    }

    public function testOnlyPinnedPositionsAndClosedStatesAreAccepted(): void
    {
        $revision = hash('sha256', 'agent');
        $id = bin2hex(random_bytes(16));
        $payload = WorkspaceProtocol::request('inspect', ['revision' => $revision, 'connection_id' => $id], null);
        $connection = ['id' => $id, 'host' => 'site.test', 'port' => 22, 'root' => '/site', 'confirmed' => true,
            'file_system' => 'ext4', 'mount' => '/', 'host_key_sha256' => 'SHA256:' . str_repeat('A', 43),
            'scope' => ['roots' => ['/site', '/mail'], 'excludes' => ['/mail/cache'], 'engine' => 'mariadb',
                'port' => 3306, 'databases' => ['office']]];
        $matched = ['state' => 'matched', 'database_index' => 0, 'default_uploads' => true];
        $excluded = ['state' => 'excluded', 'database_index' => -1, 'default_uploads' => false];
        $check = fn(array $rows, array $change = []) => WorkspaceProtocol::result('workspace.helper', $payload, 'done', [
            'revision' => $revision, 'helper' => ['ok' => true, 'connection' => $change + $connection, 'applications' => $rows]]);
        $rows = [$matched, $excluded];
        $this->assertSame($rows, $check($rows)['helper']['applications']);
        foreach ([
            [[$matched]], [[$matched, $matched]], [[$excluded, $excluded]],
            [[$matched + ['destination' => '/other'], $excluded]],
            [[['state' => 'injected'] + $matched, $excluded]],
            [[['database_index' => 1] + $matched, $excluded]],
            [[$matched, ['database_index' => 0] + $excluded]],
            [[$matched, ['default_uploads' => true] + $excluded]],
            [$rows, ['confirmed' => false]], [$rows, ['id' => bin2hex(random_bytes(16))]],
            [$rows, ['scope' => ['engine' => 'postgresql'] + $connection['scope']]],
        ] as $arguments) {
            try {
                $check(...$arguments);
                $this->fail('An unbound or malformed result was accepted.');
            } catch (InvalidInput $error) {
                $this->assertSame('invalid workspace reply', $error->getMessage());
            }
        }
    }
}
