<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\InvalidInput;
use Custos\Domain\Workspace;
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
        $this->assertSame($caps + ['database' => true], WorkspaceProtocol::capabilities($caps + ['database' => true]));
        $this->assertNull(WorkspaceProtocol::capabilities($caps + ['database' => 1]));
        foreach ([null, [], ['version' => 2] + $caps, ['browse' => 1] + $caps, ['revision' => ''] + $caps] as $input) {
            $this->assertNull(WorkspaceProtocol::capabilities($input));
        }
    }

    public function testPartialDatabaseReferencesCannotBecomeOrdinaryTasks(): void
    {
        foreach (['workspace_database', 'workspace_database_id', 'WorkspaceDatabaseId',
            'WORKSPACE_INSTANCE_ID', 'WorkspaceInstanceID'] as $name) {
            $this->assertTrue(Workspace::protectedDefinition([$name => '']));
            $this->assertTrue(Workspace::protectedDefinition(['db_servers' => [(object) [$name => 'value']]]));
            $this->assertFalse(Workspace::databaseTask(['def' => [$name => 'value']]));
        }
        $this->assertFalse(Workspace::databaseTask(['def' => ['workspace_database' => true, 'workspace_helper' => true]]));
        $this->assertTrue(Workspace::protectedDefinition(['workspace_database' => true, 'WORKSPACE_DATABASE' => null]));
        $this->assertTrue(Workspace::protectedDefinition(['DB_SERVERS' => [['WorkspaceInstanceId' => 'id']], 'db_servers' => []]));
        $this->assertFalse(Workspace::protectedDefinition(['db_servers' => [['engine' => 'mysql', 'host' => 'existing']]]));
    }

    public function testManualDatabasePlanHasNoNextRunOrUnselectedDestinations(): void
    {
        $revision = hash('sha256', 'grant');
        $instance = ['id' => hash('sha256', 'mysql'), 'engine' => 'mysql', 'version' => '8.4.0', 'port' => 3306, 'ready' => true];
        $id = hash('sha256', 'database');
        $payload = ['revision' => $revision, 'database' => ['action' => 'plan', 'instance_id' => $instance['id'],
            'ids' => [$id], 'name' => 'Night', 'hour' => -1, 'format' => 'none', 'destinations' => ['/1', '/2', '/3', '/4']]];
        $result = ['revision' => $revision, 'database' => ['ok' => true, 'instance' => $instance,
            'databases' => [['id' => $id, 'name' => 'Пример 1С']], 'zone' => 'Etc/UTC', 'free_bytes' => [0, 0, 1024, 1024],
            'name' => 'Night', 'hour' => -1, 'format' => 'none', 'destinations' => ['/1', '/2', '/3', '/4'], 'confirmation' => str_repeat('a', 32)]];
        $this->assertSame($result, WorkspaceProtocol::result('workspace.database', $payload, 'done', $result));
        $result['database']['next_utc'] = '2027-01-01T22:00:00Z';
        $this->expectException(InvalidInput::class);
        WorkspaceProtocol::result('workspace.database', $payload, 'done', $result);
    }
}
