<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\RegistrationKey;
use Custos\Domain\TaskForm;
use Custos\Http\Request;
use Custos\Infra\Crypto;
use Custos\Infra\DbSnapshot;
use Custos\Infra\Migrator;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use Custos\Tools\AgentClient;
use PHPUnit\Framework\Attributes\PreserveGlobalState;
use PHPUnit\Framework\Attributes\RunInSeparateProcess;
use PHPUnit\Framework\TestCase;

/** Rehearse a cold restore, using only the disposable integration database and in-process requests. */
final class PanelRecoveryTest extends TestCase
{
    #[RunInSeparateProcess]
    #[PreserveGlobalState(false)]
    public function testFreshLoginAndAgentReportsAfterLosingTheOriginalInstallation(): void
    {
        umask(0077);
        $source = TestEnv::app($this);
        $config = TestEnv::configFile();
        $keys = $source->config->keysDir();
        $url = $source->config->url();
        $fingerprint = $source->keys()->fingerprint();
        $owner = $source->users()->create('owner', 'recovery-test-only');
        $client = new AgentClient($url, TestEnv::agentKey(1), transport: TestEnv::transport($source));
        $code = RegistrationKey::code($source->settings()->get('registration_key'), $fingerprint);
        $result = $client->register($code, [
            'hostname' => 'LAB-01', 'machine_guid' => Crypto::uuid4(), 'edition' => 'linux',
            'os' => 'Ubuntu 24.04', 'agent_version' => '2.0.0', 'time_zone' => 'UTC',
        ]);
        self::assertTrue($result['ok'], $result['reason']);
        $agentId = $client->agentId;
        $pinned = $client->serverPublicKey;
        $source->agents()->approve($agentId);
        $task = ['revision' => 3, 'name' => 'Ночная копия', 'updated_at' => Time::isoNow(), 'updated_by' => 'local:owner']
            + TaskForm::defaults(['edition' => 'linux']);
        $response = $client->call('POST', 'agent/config', [
            'config_revision' => 5, 'settings' => [], 'credentials' => [], 'tasks' => [$task],
            'deleted_task_ids' => [], 'changed' => [], 'overwritten' => [],
        ]);
        self::assertTrue($response->ok(), $response->describe());
        $failed = Crypto::uuid4();
        $log = "Ошибка записи\n";
        $response = $client->call('POST', 'agent/runs/finish', [
            'run_id' => $failed, 'task_id' => $task['id'], 'status' => 'error',
            'finished_at' => Time::iso(Time::db(time() - 60)), 'log_gz_b64' => base64_encode(gzencode($log)),
        ]);
        self::assertTrue($response->ok(), $response->describe());
        $tasks = $source->tasks()->forAgent($agentId);
        self::assertSame($failed, $tasks[0]['last_run_id']);

        // All writers are idle. Unlike an update rollback we need every table, plus the config and key pair.
        $backup = TestEnv::dir() . '/backup';
        mkdir($backup, 0700);
        $snapshot = new DbSnapshot($source->db()->pdo);
        $tables = $snapshot->tables();
        $file = "$backup/database.sql.gz";
        self::assertSame($tables, $snapshot->dump($tables, $file));
        self::assertSame(1, preg_match('/INSERT INTO `problems` \(([^)]+)\)/', gzdecode(file_get_contents($file)), $insert));
        self::assertStringNotContainsString('`open_flag`', $insert[1]);
        $files = [$config, "$keys/server.key", "$keys/server.pub"];
        foreach ($files as $path) {
            self::assertTrue(copy($path, "$backup/" . basename($path)));
        }

        // Destroy the original, including the cached server key. The agent keeps its own identity and pin.
        unset($source, $client, $snapshot);
        foreach ($files as $path) {
            unlink($path);
        }
        $empty = TestEnv::emptyDatabase($this);
        $restore = new DbSnapshot($empty->pdo);
        self::assertSame([], $restore->tables());
        $restore->restore($file, $tables);
        self::assertEqualsCanonicalizing($tables, $restore->tables());
        self::assertTrue(copy("$backup/config.php", $config));
        self::assertTrue(copy("$backup/server.pub", "$keys/server.pub"));
        putenv("CUSTOS_CONFIG=$config");
        // A public key alone is insufficient even when the database and login page are available.
        try {
            App::boot(dirname(__DIR__, 2))->keys()->fingerprint();
            self::fail('A restore without the private key must not pass the fingerprint check.');
        } catch (\RuntimeException $e) {
            self::assertStringContainsString('is missing', $e->getMessage());
        }
        self::assertTrue(copy("$backup/server.key", "$keys/server.key"));
        $app = App::boot(dirname(__DIR__, 2));
        self::assertSame($url, $app->config->url());
        self::assertSame($fingerprint, $app->keys()->fingerprint());
        self::assertSame($pinned, file_get_contents("$keys/server.pub"));
        self::assertSame([], (new Migrator($app->db(), $app->root() . '/migrations'))->pending());
        self::assertSame('approved', $app->agents()->find($agentId)['status']);
        self::assertSame($tasks, $app->tasks()->forAgent($agentId));
        self::assertSame($log, gzdecode($app->db()->value('SELECT log_gz FROM run_logs WHERE run_id = ?', [$failed])));
        self::assertSame(1, $app->db()->value('SELECT open_flag FROM problems WHERE first_run_id = ?', [$failed]));

        $this->checkLogin($app, $owner, $agentId, $task);
        $returning = new AgentClient($url, TestEnv::agentKey(1), $agentId, $pinned, TestEnv::transport($app));
        $response = $returning->call('POST', 'agent/heartbeat', [
            'agent_version' => '2.0.0', 'edition' => 'linux', 'config_revision' => 5,
            'time_zone' => 'UTC', 'state' => 'idle', 'running' => null, 'queue' => [],
        ]);
        self::assertTrue($response->ok(), $response->describe());
        self::assertSame('approved', $response->data()['status']);
        self::assertFalse($response->data()['want_config']);
        $success = Crypto::uuid4();
        $response = $returning->call('POST', 'agent/runs/finish', [
            'run_id' => $success, 'task_id' => $task['id'], 'status' => 'success', 'finished_at' => Time::isoNow(),
        ]);
        self::assertTrue($response->ok(), $response->describe());
        self::assertSame($success, $app->tasks()->find($agentId, $task['id'])['last_run_id']);
        self::assertSame($success, $app->db()->value('SELECT closed_run_id FROM problems WHERE first_run_id = ?', [$failed]));
    }

    public function testOlderSnapshotWithExplicitGeneratedValuesKeepsTheOriginalDataAndConstraints(): void
    {
        $db = TestEnv::emptyDatabase($this);
        $db->exec('CREATE TABLE problems (
            id INT NOT NULL PRIMARY KEY, closed_at DATETIME NULL,
            open_flag TINYINT AS (IF(closed_at IS NULL, 1, NULL)) STORED, message TEXT
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4');
        $message = "Test (1, 2), it's a test\nстрока 2";
        $sql = 'INSERT INTO `problems` (`id`, `closed_at`, `open_flag`, `message`) VALUES '
            . '(1, NULL, 1, ' . $db->pdo->quote($message) . "), (2, '2026-01-03 02:00:00', NULL, NULL)";
        $record = static fn(string $statement) => strlen($statement) . "\n$statement\n";
        $legacy = $record('DROP TABLE IF EXISTS `problems`')
            . $record($db->pdo->query('SHOW CREATE TABLE problems')->fetchColumn(1)) . $record($sql);
        $file = TestEnv::dir() . '/legacy.sql.gz';
        file_put_contents($file, gzencode($legacy));
        $snapshot = new DbSnapshot($db->pdo);
        $snapshot->prepareRestore($file, ['problems'], ['problems'])();
        self::assertSame([1, null], $db->column('SELECT open_flag FROM problems ORDER BY id'));
        self::assertSame($message, $db->value('SELECT message FROM problems WHERE id = 1'));

        // Replaying the same INSERT must still fail on duplicate primary keys.
        file_put_contents($file, gzencode($legacy . $record($sql)));
        try {
            $snapshot->restore($file, ['problems']);
            self::fail('A duplicate key was silently ignored.');
        } catch (\PDOException $e) {
            self::assertSame(1062, $e->errorInfo[1]);
        }
        self::assertSame(1, (int) $db->value('SELECT @@FOREIGN_KEY_CHECKS'));
    }

    public function testDamagedCopiesCannotDropTablesOrReplaceRows(): void
    {
        $db = TestEnv::emptyDatabase($this);
        $db->exec('CREATE TABLE state (id INT PRIMARY KEY, payload BLOB)');
        $payload = random_bytes(16384); // More than one input chunk, even after compression.
        $db->exec('INSERT INTO state VALUES (1, ?)', [$payload]);
        $file = TestEnv::dir() . '/checked.sql.gz';
        $snapshot = new DbSnapshot($db->pdo);
        $meta = $snapshot->backup(['state'], $file);
        $gzip = file_get_contents($file);
        self::assertSame(hash('sha256', $gzip), $meta['sha256']);
        $plain = gzdecode($gzip);
        self::assertSame(1, preg_match('/\n[0-9]+\nINSERT INTO /', $plain, $start, PREG_OFFSET_CAPTURE));
        $prefix = substr($plain, 0, $start[0][1] + 1);
        $db->exec('CREATE TABLE extra (id INT PRIMARY KEY)');
        $db->exec('INSERT INTO state VALUES (2, NULL)');

        foreach ([
            'truncated gzip' => substr($gzip, 0, -1),
            'bad CRC' => substr_replace($gzip, $gzip[-8] ^ "\x01", -8, 1),
            'trailing bytes' => $gzip . "\x00",
            'second stream' => $gzip . gzencode(''),
            'cut on record boundary' => gzencode($prefix),
            'cut in record' => gzencode($prefix . "123\nINSERT INTO"),
            'bad separator' => gzencode($prefix . "4\nTEST!"),
            'bad length' => gzencode($prefix . "x\nTEST\n"),
            'plain SQL' => $plain,
            'missing' => null,
        ] as $case => $bytes) {
            if ($bytes === null) {
                unlink($file);
            } else {
                file_put_contents($file, $bytes);
            }
            try {
                $snapshot->restore($file, ['state']);
                self::fail("Accepted $case");
            } catch (\RuntimeException $e) {
                self::assertStringContainsString('database copy', $e->getMessage(), $case);
            }
            self::assertContains('extra', $snapshot->tables(), $case);
            self::assertSame([1, 2], $db->column('SELECT id FROM state ORDER BY id'), $case);
        }
        file_put_contents($file, $gzip);
        $snapshot->restore($file, ['state']);
        self::assertSame(['state'], $snapshot->tables());
        self::assertSame($payload, $db->value('SELECT payload FROM state'));
    }

    private function checkLogin(App $app, int $owner, string $agentId, array $task): void
    {
        self::assertSame(200, $app->handle(new Request('GET', '/login'))->status);
        $login = fn(string $password) => $app->handle(new Request('POST', '/login', post: [
            '_csrf' => $_SESSION['csrf'], 'login' => 'owner', 'password' => $password,
        ]));
        self::assertSame(200, $login('wrong-password')->status);
        self::assertArrayNotHasKey('user_id', $_SESSION);
        self::assertSame(303, $login('recovery-test-only')->status);
        self::assertSame($owner, $_SESSION['user_id']);
        $page = $app->handle(new Request('GET', "/agents/$agentId/tasks/" . $task['id']));
        self::assertSame(200, $page->status);
        self::assertStringContainsString($task['name'], $page->body);
        session_destroy();
    }
}
