<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\InvalidInput;
use Custos\Domain\Workspace;
use Custos\Domain\WorkspaceHelperScope;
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

    private static function prepareForm(): array
    {
        return ['revision' => hash('sha256', 'panel'), 'host' => 'files.test', 'port' => '22', 'root' => '/srv/projects',
            'signing_key_sha256' => hash('sha256', 'publisher'), 'release' => '2.0.0', 'reserve_mi_b' => '1024', 'timeout_seconds' => '1800'];
    }

    public function testSingleRootAndExtendedHelperHaveUnambiguousCanonicalBytes(): void
    {
        $form = self::prepareForm();
        $legacy = WorkspaceProtocol::request('prepare', $form, null);
        $this->assertArrayNotHasKey('scope', $legacy['helper']);
        $this->assertSame($legacy, WorkspaceProtocol::request('prepare', array_replace($form, [
            'root' => "/srv/projects\r\n", 'excludes' => '', 'database_engine' => '', 'database_port' => '', 'databases' => '',
        ]), null));
        $args = WorkspaceProtocol::request('prepare', ['root' => "/srv/projects\r\n/srv/Рабочие файлы\r\n",
            'excludes' => "/srv/projects/*.tmp\r\n/srv/Рабочие файлы/Кэш\r\n", 'database_engine' => 'postgresql',
            'database_port' => '5433', 'databases' => "1С Склад\r\n1С Бухгалтерия.2\r\n"] + $form, null)['helper'];
        $this->assertSame('/srv/projects', $args['root']);
        $this->assertSame([], array_intersect(WorkspaceHelperScope::FORM_FIELDS, array_keys($args)));
        $this->assertSame("CUSTOS-SCOPE-2\n2\n/srv/projects\n/srv/Рабочие файлы\n2\n/srv/projects/*.tmp\n/srv/Рабочие файлы/Кэш"
            . "\npostgresql\n5433\n1С Склад\n1С Бухгалтерия.2", base64_decode(WorkspaceHelperScope::encode($args['scope'], $args['root']), true));
        $files = WorkspaceProtocol::request('prepare', ['excludes' => '/srv/projects/cache'] + $form, null)['helper'];
        $this->assertSame("CUSTOS-SCOPE-2\n1\n/srv/projects\n1\n/srv/projects/cache\n\n0",
            base64_decode(WorkspaceHelperScope::encode($files['scope'], $files['root']), true));
        foreach (['mariadb', 'mysql'] as $engine) {
            $args = WorkspaceProtocol::request('prepare', ['database_engine' => $engine,
                'database_port' => '3306', 'databases' => 'Документы 1С'] + $form, null)['helper'];
            $this->assertSame("CUSTOS-SCOPE-2\n1\n/srv/projects\n0\n$engine\n3306\nДокументы 1С",
                base64_decode(WorkspaceHelperScope::encode($args['scope'], $args['root']), true));
        }
    }

    public function testSqliteUsesOnlySelectedPathsAndOneSnapshotWithoutAPort(): void
    {
        $form = ['database_engine' => 'sqlite', 'root' => "/srv/Почта\r\n/srv/files",
            'databases' => "/srv/Почта/ф/Основная БД.db\r\n/srv/files/Основная БД.db\r\n",
            'excludes' => "/srv/Почта/?\n/srv/Почта/*.db\n/srv/files/cache\n/srv/files/Основная БД.db-wal"] + self::prepareForm();
        $expected = "CUSTOS-SCOPE-2\n2\n/srv/Почта\n/srv/files\n4\n{$form['excludes']}\nsqlite\n0"
            . "\n/srv/Почта/ф/Основная БД.db\n/srv/files/Основная БД.db";
        foreach ([[], ['database_port' => ''], ['database_port' => '0']] as $port) {
            $args = WorkspaceProtocol::request('prepare', $form + $port, null)['helper'];
            $this->assertSame('sqlite', $args['scope']['engine']);
            $this->assertSame(0, $args['scope']['port']);
            $this->assertSame($expected, base64_decode(WorkspaceHelperScope::encode($args['scope'], $args['root']), true));
            $this->assertArrayNotHasKey('destination', $args);
        }
        $files = array_map(fn($i) => "/srv/files/$i", range(1, 64));
        $scope = ['databases' => $files] + $args['scope'];
        $this->assertTrue(WorkspaceHelperScope::valid(['scope' => $scope, 'root' => $args['root']]));
        foreach ([['port' => '0'], ['port' => null], ['port' => 5432], ['databases' => [...$files, '/srv/files/65']],
            ['databases' => ['x']], ['destination' => '/fake'], ['databases' => ['/outside/db']]] as $change) {
            $this->assertFalse(WorkspaceHelperScope::valid(['scope' => $change + $scope, 'root' => $args['root']]));
        }
    }

    public function testPrivateSqliteWorkIsNeverASourceEvenForSingleRootHelper(): void
    {
        $work = '/var/tmp/custos-helper-sqlite-v1';
        foreach ([$work, "$work/job", "$work/job/file.db", strtoupper($work), '/var/tmp/Custos-helper-SQLite-v1/file.db'] as $path) {
            $this->assertFalse(WorkspaceHelperScope::valid(['root' => $path]));
            foreach ([['root' => $path], ['root' => "/srv/dir\n$path"],
                ['root' => '/var/tmp', 'database_engine' => 'sqlite', 'databases' => $path]] as $input) {
                try {
                    WorkspaceProtocol::request('prepare', $input + self::prepareForm(), null);
                    $this->fail('A private working path was accepted as a source.');
                } catch (\DomainException $e) {
                    $this->assertSame('workspace.scope_reserved', $e->getMessage());
                }
            }
        }
        $args = WorkspaceProtocol::request('prepare', ['root' => '/var/tmp', 'excludes' => $work,
            'database_engine' => 'sqlite', 'databases' => $work . '0/job.db'] + self::prepareForm(), null)['helper'];
        $this->assertTrue(WorkspaceHelperScope::valid($args));
    }

    public function testSqliteRefusesSidecarsAndFilesHiddenByExclusionsOrTheirAncestors(): void
    {
        $form = ['database_engine' => 'sqlite', 'databases' => '/srv/projects/Данные/main.db'] + self::prepareForm();
        $root = $form['root'];
        $file = $form['databases'];
        $cases = [['database_port' => '3306'], ['database_port' => '00']];
        foreach (['', $root, '/srv/projects2/db', '/srv/data/db', 'main.db', 'file:///srv/projects/db',
            "$root/one/../two", "$root//db", "$root/*.db", "$root/[test]", "$root/d?", "$root/ foo/bar",
            "$root/db\x00", "$root/db\\file", "$file\n$file", "$file\nPostgreSQL", "$file/data\n$file",
            "$file-wal", "$file-ShM", "$file-JOURNAL", "$file\n$file-wal/data", "$file-shm/nested\n$file",
            "$file\n$file-journal/another/file"] as $path) {
            $cases[] = ['databases' => $path];
        }
        foreach ($cases as $change) {
            try {
                WorkspaceProtocol::request('prepare', $change + $form, null);
                $this->fail('Invalid SQLite input was accepted: ' . json_encode($change, JSON_UNESCAPED_UNICODE));
            } catch (\DomainException $e) {
                $this->assertSame('workspace.scope_sqlite_invalid', $e->getMessage());
            }
        }
        foreach ([$file, "$root/Данные", "$root/*", "$root/Д*е", "$root/*/main.*", "$root/*/m?in.db",
            "$root/*/m*db", "$root/Данные/main.db*", "$root/????????????"] as $exclusion) {
            try {
                WorkspaceProtocol::request('prepare', ['excludes' => "$root/log\n$exclusion"] + $form, null);
                $this->fail('Excluded database was accepted: ' . $exclusion);
            } catch (\DomainException $e) {
                $this->assertSame('workspace.scope_sqlite_excluded', $e->getMessage());
                $this->assertSame(2, $e->getCode());
            }
        }
    }

    public function testCannotDropOrRewriteAnExtendedScopeOrUseItToInjectAnInstaller(): void
    {
        $roots = array_map(fn($i) => '/srv/' . $i . str_repeat('/' . str_repeat('я', 89), 4), range(1, 10));
        $payload = WorkspaceProtocol::request('prepare', ['root' => implode("\n", $roots), 'excludes' => $roots[1] . '/cache',
            'database_engine' => 'postgresql', 'database_port' => '5432', 'databases' => "1С Склад\n1С Документы"] + self::prepareForm(), null);
        $args = $payload['helper'];
        $encoded = WorkspaceHelperScope::encode($args['scope'], $args['root']);
        $script = str_replace("\r\n", "\n", file_get_contents(dirname(__DIR__, 3) . '/helper/v2/install.py'));
        $key = base64_encode("\0\0\0\x0bssh-ed25519\0\0\0\x20" . random_bytes(32));
        $id = bin2hex(random_bytes(16));
        $block = '/usr/bin/sudo /usr/bin/env -i PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C /usr/bin/python3 -I -S - '
            . "$id $key $encoded {$args['signing_key_sha256']} 2.0.0 github 1024 1800 <<'CUSTOS_SNAPSHOT_INSTALL_EOF'\n"
            . "$script\nCUSTOS_SNAPSHOT_INSTALL_EOF\n";
        $this->assertGreaterThan(24576, strlen($block));
        $this->assertLessThanOrEqual(32768, strlen($block));
        $base = ['id' => $id, 'host' => 'files.test', 'port' => 22, 'root' => $roots[0], 'confirmed' => false];
        $connection = $base + ['scope' => array_reverse($args['scope'], true)];
        $check = fn(array $server, string $text) => WorkspaceProtocol::result('workspace.helper', $payload, 'done', [
            'revision' => $payload['revision'], 'helper' => ['ok' => true, 'connection' => $server, 'install_block' => $text]]);
        $this->assertSame($block, $check($connection, $block)['helper']['install_block']);
        $changes = [[$base, $block], [$base + ['scope' => null], $block],
            [$connection, str_replace($encoded, base64_encode($args['root']), $block)],
            [$connection, str_replace($script, $script . '# unknown body', $block)]];
        foreach ([['excludes' => []], ['databases' => ['Другие']], ['roots' => [$roots[0]]],
            ['port' => 5433], ['destination' => '/tmp'], ['credentials' => []]] as $change) {
            $changes[] = [$base + ['scope' => $change + $args['scope']], $block];
        }
        foreach ($changes as [$server, $text]) {
            try {
                $check($server, $text);
                $this->fail('A different source selection was accepted.');
            } catch (InvalidInput $e) {
                $this->assertSame('invalid workspace reply', $e->getMessage());
            }
        }
    }

    public function testInvalidSourceSelectionIsRejectedAsAWhole(): void
    {
        $pg = ['database_engine' => 'postgresql', 'database_port' => '5432', 'databases' => 'Документы'];
        $long = '/srv/' . str_repeat('я', 128);
        $tooBig = implode("\n", array_map(fn($i) => '/srv/' . $i . str_repeat('/' . str_repeat('я', 120), 4), range(1, 9)));
        foreach ([
            ['root' => "/srv\n/srv/projects"], ['root' => "/srv/projects\n/srv"], ['root' => "/srv\n/srv"],
            ['root' => "/srv\n\n/var"], ['root' => "/srv/*"], ['root' => '/srv/../data'], ['root' => $long], ['root' => $tooBig],
            ['root' => "/srv\n/var/ data"], ['root' => '/'], ['root' => implode("\n", array_map(fn($i) => "/s$i", range(0, 16)))],
            ['excludes' => '/srv/projects'], ['excludes' => '/srv/projects2/cache'], ['excludes' => '/srv/projects/../../a'],
            ['excludes' => '/srv/projects/**/tmp'], ['excludes' => '/srv/projects/[a]'], ['excludes' => 'tmp'],
            ['excludes' => "/srv/projects/cache\n/srv/projects/cache"], ['excludes' => '/srv/projects\\cache'],
            ['database_engine' => 'oracle'], ['database_engine' => 'mysql'], ['database_engine' => ''], ['database_port' => '+5432'],
            ['database_port' => '65536'], ['databases' => 'POSTGRES'], ['databases' => 'template1'], ['databases' => ''],
            ['databases' => "one\none"], ['databases' => '--help'], ['databases' => 'host=test'], ['databases' => 'x; echo script'],
            ['databases' => 'xx/yy'], ['databases' => "a\n b"], ['databases' => str_repeat('я', 32)],
            ['database_engine' => 'mariadb', 'database_port' => '3306', 'databases' => 'mysql'],
            ['database_engine' => 'mysql', 'database_port' => '3306', 'databases' => 'one.two'],
            ['scope' => 'raw'], ['destination' => '/srv'], ['password' => 'secret'], ['databases' => ['bad shape']],
        ] as $change) {
            try {
                WorkspaceProtocol::request('prepare', $change + $pg + self::prepareForm(), null);
                $this->fail('Invalid selection was accepted: ' . json_encode($change, JSON_UNESCAPED_UNICODE));
            } catch (\DomainException $e) {
                $this->assertStringStartsWith('workspace.', $e->getMessage());
            }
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
