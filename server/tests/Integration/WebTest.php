<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\Http\Web\Controller\AgentsController;
use Custos\Http\Web\Controller\InstallController;
use Custos\Http\Web\Controller\TasksController;
use Custos\Http\Web\View;
use Custos\Http\Request;
use Custos\Domain\Maintenance;
use Custos\Domain\Settings;
use Custos\Domain\Tasks;
use Custos\Infra\Db;
use Custos\Infra\Crypto;
use Custos\Tests\TestEnv;
use Custos\Tools\AgentClient;
use PHPUnit\Framework\Attributes\Depends;
use PHPUnit\Framework\TestCase;

/**
 * End to end over real HTTP: bin/install.php on an empty database, the site under "php -S", and
 * tools/fake-agent.php as a separate process. The tests run in order and share one installation.
 */
final class WebTest extends TestCase
{
    private const PASSWORD = 'correct-horse-1';

    /** @var resource|null */
    private static $server = null;
    /** @var resource|null */
    private static $telegram = null;
    private static string $base = '';
    private static string $config = '';
    private static string $cookies = '';

    public static function tearDownAfterClass(): void
    {
        if (self::$server !== null) {
            proc_terminate(self::$server);
            proc_close(self::$server);
            self::$server = null;
        }
        if (self::$telegram !== null) {
            proc_terminate(self::$telegram);
            proc_close(self::$telegram);
            self::$telegram = null;
        }
    }

    public function testInstallAndStart(): void
    {
        TestEnv::emptyDatabase($this);
        self::$config = TestEnv::configFile();
        // Fake Telegram and GitHub APIs: Telegram answers "ok" and writes down what it was sent; GitHub lists one 7-Zip
        // release whose installer it serves. They go into the configuration now: the site under "php -S" keeps the
        // configuration file in the opcode cache.
        $dir = TestEnv::dir() . '/telegram';
        @mkdir($dir);
        $port = self::freePort();
        $installer = "MZ fake 7-Zip 24.10 installer\n" . random_bytes(2048);
        file_put_contents("$dir/7z2410-x64.exe", $installer);
        file_put_contents("$dir/releases.json", json_encode([
            ['tag_name' => '24.10', 'published_at' => '2026-11-01T10:00:00Z', 'assets' => [[
                'name' => '7z2410-x64.exe', 'browser_download_url' => "http://127.0.0.1:$port/7z2410-x64.exe",
                'digest' => 'sha256:' . hash('sha256', $installer),
            ]]],
            ['tag_name' => '24.09', 'assets' => []],
        ]));
        // Stable and preview releases for the site and several editions. Linux and Windows have real packages.
        [$code, $output] = self::php(['tools/make-update-package.php', '--version=1.2.3', "--out=$dir/custos-1.2.3.zip"]);
        $this->assertSame(0, $code, $output);
        [$code, $output] = self::php(['tools/make-update-package.php', '--version=1.2.3', '--edition=linux', "--out=$dir/custos-linux-1.2.3.zip"]);
        $this->assertSame(0, $code, $output);
        [$code, $output] = self::php(['tools/make-update-package.php', '--version=1.2.5', '--edition=linux', "--out=$dir/custos-linux-1.2.5.zip"]);
        $this->assertSame(0, $code, $output);
        foreach (['custos-server-9.8.0.zip', 'custos-server-9.9.0.zip', 'custos-server-9.10.0.zip', 'custos-macos-1.2.5.zip', 'custos-legacy-1.0.3.zip', 'custos-9.9.9.zip'] as $file) {
            file_put_contents("$dir/$file", 'not downloaded by these tests');
        }
        file_put_contents("$dir/CUSTOS-Setup-1.2.3.exe", 'MZ desktop installer');
        file_put_contents("$dir/custos-desktop_1.2.3_arm64.deb", "!<arch>\narm installer");
        file_put_contents("$dir/custos-desktop_1.2.3_amd64.deb", "!<arch>\nlinux installer");
        $sha = fn(string $file) => hash_file('sha256', "$dir/$file");
        $sums = '';
        foreach (['custos-1.2.3.zip', 'custos-linux-1.2.3.zip', 'custos-server-9.9.0.zip'] as $file) {
            $sums .= $sha($file) . "  $file\n";
        }
        file_put_contents("$dir/SHA256SUMS.txt", $sums);
        $asset = fn(string $name, bool $digest = true) => ['name' => $name, 'browser_download_url' => "http://127.0.0.1:$port/$name", 'size' => filesize("$dir/$name")]
            + ($digest ? ['digest' => 'sha256:' . $sha($name)] : []);
        // The list lags behind both published Monitor tags. The normal Check and Install buttons must still work.
        file_put_contents("$dir/server-v9.9.0.json", json_encode([
            'tag_name' => 'server-v9.9.0', 'html_url' => 'https://github.example/releases/server-v9.9.0', 'published_at' => '2026-11-14T10:00:00Z',
            'body' => 'CUSTOS Panel 9.9.0 — PHPMailer ' . \PHPMailer\PHPMailer\PHPMailer::VERSION . ', Chart.js 0.1.2, PHP 19.8.7 (Windows).',
            'assets' => [$asset('custos-server-9.9.0.zip'), $asset('SHA256SUMS.txt', false)],
        ]));
        file_put_contents("$dir/server-v9.10.0.json", json_encode([
            'tag_name' => 'server-v9.10.0', 'prerelease' => true, 'assets' => [$asset('custos-server-9.10.0.zip')],
        ]));
        file_put_contents("$dir/custos-releases.json", json_encode([
            ['tag_name' => 'client-v9.9.9', 'draft' => true, 'prerelease' => true, 'assets' => [$asset('custos-9.9.9.zip')]],
            ['tag_name' => 'client-v1.2.5', 'prerelease' => true, 'assets' => [$asset('custos-linux-1.2.5.zip'), $asset('custos-macos-1.2.5.zip')]],
            ['tag_name' => 'client-legacy-v1.0.3', 'prerelease' => true, 'assets' => [$asset('custos-legacy-1.0.3.zip')]],
            ['tag_name' => 'server-v9.8.0', 'assets' => [$asset('custos-server-9.8.0.zip')]],
            ['tag_name' => 'client-v1.2.3', 'html_url' => 'https://github.example/releases/client-v1.2.3', 'published_at' => '2026-11-14T09:00:00Z',
             'assets' => [$asset('custos-1.2.3.zip'), $asset('custos-linux-1.2.3.zip'), $asset('CUSTOS-Setup-1.2.3.exe'),
                          $asset('custos-desktop_1.2.3_amd64.deb'), $asset('custos-desktop_1.2.3_arm64.deb'), $asset('SHA256SUMS.txt', false)]],
        ]));
        file_put_contents("$dir/router.php", <<<'PHP'
            <?php
            $path = parse_url($_SERVER['REQUEST_URI'], PHP_URL_PATH);
            if ($path === '/repos/ip7z/7zip/releases' || $path === '/7z2410-x64.exe') {
                header('Content-Type: ' . ($path === '/7z2410-x64.exe' ? 'application/octet-stream' : 'application/json'));
                readfile(__DIR__ . ($path === '/7z2410-x64.exe' ? $path : '/releases.json'));
                return;
            }
            if ($path === '/repos/openpass1/custos/git/matching-refs/tags/server-v') {
                header('Content-Type: application/json');
                echo '[{"ref":"refs/tags/server-v9.9.0"},{"ref":"refs/tags/server-v9.10.0"}]';
                return;
            }
            if (preg_match('#^/repos/openpass1/custos/releases/tags/(server-v9\.(?:9|10)\.0)$#D', $path, $m)) {
                header('Content-Type: application/json');
                readfile(__DIR__ . '/' . $m[1] . '.json');
                return;
            }
            if ($path === '/repos/openpass1/custos/releases') {
                if (is_file(__DIR__ . '/releases-unavailable')) {
                    http_response_code(503);
                    return;
                }
                header('Content-Type: application/json');
                readfile(__DIR__ . '/custos-releases.json');
                return;
            }
            if (preg_match('#^/(custos-(?:(?:server|linux)-)?[0-9.]+\.zip|CUSTOS-Setup-1\.2\.3\.exe|custos-desktop_1\.2\.3_(?:amd64|arm64)\.deb|SHA256SUMS\.txt)$#', $path, $m)) {
                header('Content-Type: application/octet-stream');
                readfile(__DIR__ . '/' . $m[1]);
                return;
            }
            file_put_contents(__DIR__ . '/sent.log', json_encode($_POST) . "\n", FILE_APPEND);
            header('Content-Type: application/json');
            echo '{"ok":true,"result":{}}';
            PHP);
        self::$telegram = proc_open([PHP_BINARY, '-S', "127.0.0.1:$port", "$dir/router.php"],
            [0 => ['pipe', 'r'], 1 => ['file', '/dev/null', 'w'], 2 => ['file', '/dev/null', 'w']], $pipes, $dir);
        file_put_contents(self::$config, '<?php return ' . var_export(TestEnv::config()
            + ['telegram_api_url' => "http://127.0.0.1:$port", 'github_api_url' => "http://127.0.0.1:$port"], true) . ';');
        // With stdin closed the installer must warn before asking for the first login, then stop.
        [$code, $output] = self::php(['bin/install.php', '--language=en'], ['CUSTOS_ADMIN_PASSWORD' => '']);
        $this->assertNotSame(0, $code);
        $this->assertMatchesRegularExpression('~HTTP.*password and session ID.*TLS.*Login of the first administrator~s', $output);
        [$code, $output] = self::php(['bin/install.php', '--admin-login=admin'], ['CUSTOS_ADMIN_PASSWORD' => self::PASSWORD]);
        $this->assertSame(0, $code, $output);
        $this->assertMatchesRegularExpression('~HTTP.*пароль и идентификатор сеанса.*TLS~', $output);
        // The site address from the config, "#" and the registration code (A.3).
        $this->assertMatchesRegularExpression('~Connection string:\s+http://custos\.test#([A-Z2-7]{5}-){4}[A-Z2-7]{5}#[0-9A-F-]{19}\n~', $output);

        $key = TestEnv::dir() . '/keys/server.key';
        $pub = file_get_contents(TestEnv::dir() . '/keys/server.pub');
        rename($key, $key . '.bak');
        try {
            [$code, $output] = self::php(['bin/install.php']);
            $this->assertNotSame(0, $code);
            $this->assertStringContainsString('RECOVERY', $output);
            $this->assertFileDoesNotExist($key);
            $this->assertSame($pub, file_get_contents(TestEnv::dir() . '/keys/server.pub'));
            [$code, $output] = self::php(['bin/install.php', '--replace-lost-key']);
            $this->assertSame(0, $code);
            $this->assertFileExists($key);
            $this->assertNotSame($pub, file_get_contents(TestEnv::dir() . '/keys/server.pub'));
        } finally {
            @unlink($key);
            rename($key . '.bak', $key);
            file_put_contents(TestEnv::dir() . '/keys/server.pub', $pub);
        }
        [$code, $output] = self::php(['bin/install.php', '--language=ru']);
        $this->assertSame(0, $code, 'install.php can run again: ' . $output);
        $this->assertStringContainsString('Users already exist', $output);
        $this->assertStringContainsString('Default language: ru', $output);
        [$code, $output] = self::php(['bin/install.php', '--language=de']);
        $this->assertNotSame(0, $code, 'an unknown language is refused');

        [$code, $output] = self::php(['bin/migrate.php']);
        $this->assertSame(0, $code, $output);
        $this->assertStringContainsString('up to date', $output);

        [self::$server, self::$base] = self::startWebServer(self::$config);
        self::$cookies = TestEnv::dir() . '/cookies.txt';
        @unlink(self::$cookies);
        [$status, , $headers] = $this->http('GET', '/agents');
        $this->assertSame(303, $status, 'pages need a login');
        $this->assertStringEndsWith('/login', $headers['location']);
    }

    #[Depends('testInstallAndStart')]
    public function testLoginTransportWarning(): void
    {
        $configFile = TestEnv::dir() . '/config-login.php';
        $originalBase = self::$base;
        // Every request carries X-Forwarded-Proto. Only the configured proxy may report HTTPS.
        foreach ([
            ['http://192.0.2.10', ['127.0.0.1'], true],
            ['https://custos.test', [], true],
            ['https://custos.test', ['127.0.0.1'], false],
        ] as [$url, $proxies, $warn]) {
            $config = ['url' => $url, 'trusted_proxies' => $proxies] + (require self::$config);
            file_put_contents($configFile, '<?php return ' . var_export($config, true) . ';');
            [$server, self::$base] = self::startWebServer($configFile);
            try {
                [$status, $body] = $this->http('GET', '/login', send: ['X-Forwarded-Proto: https']);
                $this->assertSame(200, $status);
                $this->assertSame($warn, str_contains($body, 'id="login-http-warning"'));
            } finally {
                self::$base = $originalBase;
                proc_terminate($server);
                proc_close($server);
            }
        }
    }

    #[Depends('testInstallAndStart')]
    public function testLogin(): void
    {
        [$status, $body] = $this->http('GET', '/login');
        $this->assertSame(200, $status);
        $this->assertMatchesRegularExpression('~HTTP.*пароль и идентификатор сеанса.*TLS.*name="login".*name="password"~s', $body);
        [$status, $body] = $this->post('/login', ['login' => 'admin', 'password' => 'wrong']);
        $this->assertSame(200, $status);
        $this->assertStringContainsString('id="login-http-warning"', $body);
        $this->assertStringContainsString('Неверный логин или пароль', $body);
        $this->assertStringContainsString('Панель управления CUSTOS ' . \Custos\App::VERSION, $body);

        [$status] = $this->http('POST', '/login', ['login' => 'admin', 'password' => self::PASSWORD]);
        $this->assertSame(400, $status, 'a form without the CSRF token is refused');

        [$status, , $headers] = $this->post('/login', ['login' => 'admin', 'password' => self::PASSWORD]);
        $this->assertSame(303, $status);
        [$status, $body] = $this->http('GET', '/agents');
        $this->assertSame(200, $status);
        $this->assertStringContainsString('Машин пока нет', $body);
        $this->assertStringContainsString("frame-ancestors 'none'", $this->http('GET', '/agents')[2]['content-security-policy']);
    }

    #[Depends('testLogin')]
    public function testAgentRegistersAndIsApproved(): void
    {
        [$status, $settings] = $this->http('GET', '/settings');
        $this->assertSame(200, $status);
        // One line holds what a machine needs: the site address from the config, "#" and the registration code (A.3).
        // The page shows nothing else to copy. The fake agent takes the line in --connect; the test server listens
        // elsewhere than the configured address, so --url still gives the real one.
        $connection = $this->connectionString();
        $this->assertMatchesRegularExpression('~^http://custos\.test#([A-Z2-7]{5}-){4}[A-Z2-7]{5}#[0-9A-F-]{19}$~', $connection);
        $this->assertStringNotContainsString('registration-code', $settings);
        $this->assertSame(1, substr_count($settings, 'data-copy='), 'one copy button in the connection block');

        [$exit, $output] = $this->fakeAgent(['--connect=' . $connection, '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        $this->assertStringContainsString('status pending', $output);
        preg_match('/agent key ([0-9A-F-]{19})/', $output, $fingerprint);

        [, $agents] = $this->http('GET', '/agents');
        $this->assertStringContainsString('Ждут подтверждения', $agents);
        $this->assertStringContainsString('WEB-PC-01', $agents);
        $this->assertStringContainsString($fingerprint[1], $agents, 'the fingerprint can be compared with the agent window');
        preg_match('#/agents/([0-9a-f-]{36})/approve#', $agents, $id);

        [$status] = $this->http('POST', "/agents/{$id[1]}/approve", []);
        $this->assertSame(400, $status);
        [$status] = $this->post("/agents/{$id[1]}/approve", ['back' => 'list']);
        $this->assertSame(303, $status);
        // The notice that the machine waited for approval stays in the list but is no longer unread.
        [, $notices] = $this->http('GET', '/notices');
        $this->assertStringContainsString('ждёт подтверждения', $notices);
        $this->assertStringNotContainsString('class="unread"', $notices);

        [$exit, $output] = $this->fakeAgent(['--result=error', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        $this->assertStringContainsString('configuration sent', $output);

        [, $page] = $this->http('GET', "/agents/{$id[1]}");
        $this->assertStringContainsString('Accounting', $page);
        $this->assertStringContainsString('еженедельно: вс 01:00', $page);
        $this->assertStringContainsString('svc-backup', $page);

        [, $runs] = $this->http('GET', '/runs?status=error');
        $this->assertSame(1, preg_match_all('#href="/runs/([0-9a-f-]{36})"#', $runs, $runIds), $output);
        [$status, $run] = $this->http('GET', '/runs/' . $runIds[1][0]);
        $this->assertSame(200, $status);
        $this->assertStringContainsString('Открыть полный журнал', $run);
        [$status, $log] = $this->http('GET', '/runs/' . $runIds[1][0] . '/log');
        $this->assertSame(200, $status);
        $this->assertStringContainsString('ОШИБКА', $log);
        [$status, $gz, $headers] = $this->http('GET', '/runs/' . $runIds[1][0] . '/log/download');
        $this->assertSame(200, $status);
        $this->assertSame('application/gzip', $headers['content-type']);
        $this->assertStringContainsString('Готово: error', gzdecode($gz));
    }

    #[Depends('testAgentRegistersAndIsApproved')]
    public function testHistoryCleanupKeepsTheLastResultWithoutDeadReportLinks(): void
    {
        $db = $this->db();
        $agent = $db->value("SELECT id FROM agents WHERE status = 'approved' LIMIT 1");
        $task = Crypto::uuid4();
        $run = Crypto::uuid4();
        $at = '2001-02-03 04:05:00';
        $data = ['backup_type' => 'full', 'schedule' => ['type' => 'manual'], 'destinations' => []];
        $db->exec("INSERT INTO tasks (agent_id,id,revision,name,enabled,data,first_seen_at) VALUES (?,?,1,'Retention',1,?,?)",
            [$agent, $task, json_encode($data), $at]);
        try {
            $db->exec("INSERT INTO runs (id,agent_id,task_id,task_revision,started_at,finished_at,received_at,status)
                VALUES (?,?,?,1,?,?,?,'warning')", [$run, $agent, $task, $at, $at, $at]);
            (new Tasks($db))->refreshRunCache($agent, $task);
            // Slot evidence can outlive the run that covered it or closed a missed slot.
            $db->exec("INSERT INTO expected_slots (agent_id,task_id,slot_at,result,run_id,closed_at,closed_by,closed_run_id)
                VALUES (?,?,UTC_TIMESTAMP(),'ok',?,NULL,NULL,NULL),
                       (?,?,UTC_TIMESTAMP() - INTERVAL 1 HOUR,'missed',NULL,UTC_TIMESTAMP(),'run',?)",
                [$agent, $task, $run, $agent, $task, $run]);
            $signatures = [];
            foreach ([true, false] as $available) {
                if (!$available) {
                    $deleted = (new Maintenance($db, new Settings($db)))->cleanup(time());
                    $this->assertSame(1, $deleted['runs']);
                }
                foreach (['/' => null, '/tasks' => "$agent/$task", "/agents/$agent" => $task, "/agents/$agent/tasks/$task" => null] as $path => $key) {
                    if ($path === '/' && !$available) {
                        [$status, $json] = $this->http('GET', '/dashboard/live', null, ['X-Custos-Fleet: ' . $signatures['/'][0]]);
                        $page = json_decode($json, true)['parts']['attention'] ?? '';
                    } else {
                        [$status, $page] = $this->http('GET', $path, null, $available ? [] : ['X-Custos-Live: 1']);
                    }
                    $this->assertSame(200, $status, $path);
                    if ($key !== null) {
                        $this->assertSame(1, preg_match('~<tr [^>]*data-key="t' . $key . '"\s+data-sig="([^"]*)".*?</tr>~s', $page, $row), $path);
                        $page = $row[0];
                        $signatures[$path][] = $row[1];
                    } elseif ($path === '/') {
                        $this->assertSame(1, preg_match('/data-fleet-revision="([^"]+)"/', $page, $revision));
                        $signatures[$path][] = $revision[1];
                    }
                    $this->assertSame($available, str_contains($page, "href=\"/runs/$run\""), $path);
                    if ($path === "/agents/$agent/tasks/$task" && $available) {
                        $this->assertGreaterThanOrEqual(3, substr_count($page, "href=\"/runs/$run\""));
                    }
                    $this->assertStringContainsString('03.02.2001 04:05', $page, $path);
                    $this->assertStringContainsString('с предупреждениями', $page, $path);
                }
            }
            foreach ($signatures as $path => [$before, $after]) {
                $this->assertNotSame($before, $after, $path);
            }
        } finally {
            $db->exec('DELETE FROM runs WHERE id = ?', [$run]);
            $db->exec('DELETE FROM expected_slots WHERE agent_id = ? AND task_id = ?', [$agent, $task]);
            $db->exec('DELETE FROM tasks WHERE agent_id = ? AND id = ?', [$agent, $task]);
        }
    }

    #[Depends('testAgentRegistersAndIsApproved')]
    public function testTiedRunHistoryHasTheSameOrderOnEveryPageAndInCsv(): void
    {
        $db = $this->db();
        $run = $db->one("SELECT agent_id, task_id FROM runs WHERE status = 'error' LIMIT 1");
        $this->assertNotNull($run);
        $agent = $run['agent_id'];
        $task = $run['task_id'];
        $at = $db->value('SELECT MAX(started_at) + INTERVAL 1 SECOND FROM runs');
        // Make neither ascending nor descending UUID order match the expected severity order.
        $ids = [
            'success' => '10000000-0000-4000-8000-000000000001',
            'aborted' => 'f0000000-0000-4000-8000-000000000002',
            'warning' => '30000000-0000-4000-8000-000000000003',
            'error'   => '80000000-0000-4000-8000-000000000004',
        ];
        $expected = [$ids['error'], $ids['warning'], $ids['aborted'], $ids['success']];
        $expectedLinks = array_map(fn($id) => "/runs/$id", $expected);
        $filter = "?agent=$agent&task=$task";
        try {
            foreach ($ids as $status => $id) {
                $db->exec('INSERT INTO runs (id, agent_id, task_id, started_at, finished_at, received_at, status)
                           VALUES (?, ?, ?, ?, ?, ?, ?)', [$id, $agent, $task, $at, $at, $at, $status]);
            }
            foreach (["/agents/$agent" => 'runs', "/agents/$agent/tasks/$task" => 'runs', "/runs$filter" => 'list'] as $path => $part) {
                foreach ([[], ['X-Custos-Live: 1']] as $headers) {
                    [$status, $page] = $this->http('GET', $path, null, $headers);
                    $this->assertSame(200, $status, $path);
                    // Task summaries and problem cards can link to the same runs outside the history table.
                    $document = new \DOMDocument();
                    @$document->loadHTML('<?xml encoding="UTF-8">' . $page);
                    $links = (new \DOMXPath($document))->query("//*[@data-part='$part']//tbody/tr/td[1]/a/@href");
                    $hrefs = array_map(fn($link) => $link->value, iterator_to_array($links));
                    $this->assertSame($expectedLinks, array_slice($hrefs, 0, count($expected)), $path);
                }
            }
            [$status, $csv] = $this->http('GET', "/runs/export$filter");
            $this->assertSame(200, $status);
            // Column 18 is the run ID. Skip the header and the fake agent's earlier runs.
            $rows = array_slice(explode("\r\n", $csv), 1, count($expected));
            $this->assertSame($expected, array_map(fn($row) => str_getcsv($row, ';', '"', '')[17], $rows));
        } finally {
            $db->exec('DELETE FROM runs WHERE id IN (?, ?, ?, ?)', array_values($ids));
        }
    }

    #[Depends('testLogin')]
    public function testUsersSettingsAndAudit(): void
    {
        [$status] = $this->post('/users', ['login' => 'operator', 'password' => 'short']);
        $this->assertSame(303, $status);
        $this->assertStringContainsString('не короче 8', $this->http('GET', '/users')[1]);
        $this->post('/users', ['login' => 'operator', 'password' => 'long-enough-1']);
        $this->assertStringContainsString('Пользователь operator создан', $this->http('GET', '/users')[1]);

        [$status, $body] = $this->post('/settings', $this->settings(['ip_allow_agents' => '192.0.2.0/24 nonsense']));
        $this->assertSame(422, $status);
        $this->assertStringContainsString('nonsense', $body);
        [$status, $body] = $this->post('/settings', $this->settings(['ip_allow_site' => '198.51.100.0/24']));
        $this->assertSame(422, $status, 'saving a list without your own address would lock you out');
        $this->assertStringContainsString('127.0.0.1', $body);
        [$status] = $this->post('/settings', $this->settings(['server_name' => 'Backup monitor', 'ip_allow_site' => '127.0.0.0/8']));
        $this->assertSame(303, $status);
        $this->assertStringContainsString('<title>Настройки · Backup monitor</title>', $this->http('GET', '/settings')[1]);

        // Log out after inactivity (Settings → General): days, 7 by default, 0 = never.
        $this->assertMatchesRegularExpression('/name="logout_after_days" value="7"/', $this->http('GET', '/settings')[1]);
        [$status, $body] = $this->post('/settings', ['logout_after_days' => '-5']);
        $this->assertSame(422, $status);
        $this->assertStringContainsString('Нужно целое число от 0 до 365', $body);
        [$status] = $this->post('/settings', ['logout_after_days' => '1']);
        $this->assertSame(303, $status, 'the other fields of the page keep their values');
        $this->idle(12 * 3600);
        $this->assertSame(200, $this->http('GET', '/settings')[0], 'half a day is not enough');
        $this->idle(30 * 3600);
        [$status, , $headers] = $this->http('GET', '/settings');
        $this->assertSame(303, $status, 'more than a day without activity ends the login');
        $this->assertStringEndsWith('/login', $headers['location']);
        $this->assertStringContainsString('Сеанс завершён из-за бездействия', $this->http('GET', '/login')[1]);
        $this->post('/login', ['login' => 'admin', 'password' => self::PASSWORD]);
        $this->post('/settings', ['logout_after_days' => '0']);
        $this->idle(400 * 86400);
        $this->assertSame(200, $this->http('GET', '/settings')[0], '0: no logout for inactivity');
        $this->post('/settings', ['logout_after_days' => '7']);
        $this->assertSame('7', (string) Db::connect(TestEnv::db())->value("SELECT value FROM settings WHERE name = 'logout_after_days'"));

        $before = $this->connectionString();
        $this->post('/settings/registration-key', []);
        $this->assertNotSame($before, $this->connectionString());

        [, $audit] = $this->http('GET', '/audit');
        foreach (['неудачный вход', 'подтверждена машина', 'создан пользователь', 'изменены настройки', 'сгенерирован новый ключ регистрации'] as $entry) {
            $this->assertStringContainsString($entry, $audit);
        }
        $this->assertStringNotContainsString(str_replace('-', '', explode('#', $before)[0]), $audit, 'the registration key is never logged');
    }

    #[Depends('testLogin')]
    public function testLoginAttemptsAreLimited(): void
    {
        $jar = self::$cookies;
        self::$cookies = TestEnv::dir() . '/cookies-attacker.txt';
        try {
            for ($i = 0; $i < 5; $i++) {
                $this->assertSame(200, $this->post('/login', ['login' => 'operator', 'password' => 'guess' . $i])[0]);
            }
            [$status, $body] = $this->post('/login', ['login' => 'operator', 'password' => 'long-enough-1']);
            $this->assertSame(429, $status, 'the sixth attempt within 15 minutes is refused even with the right password');
            $this->assertStringContainsString('Слишком много', $body);
        } finally {
            self::$cookies = $jar;
        }
    }

    #[Depends('testAgentRegistersAndIsApproved')]
    public function testDashboardProblemsAndGroups(): void
    {
        [$status, $home] = $this->http('GET', '/');
        $this->assertSame(200, $status);
        $this->assertStringContainsString('Состояние машин', $home);
        $this->assertStringContainsString('data-list-filter="fleet-list"', $home);
        $this->assertStringContainsString('class="rail-contour"', $home);
        $this->assertSame(2, substr_count($home, 'class="monitor-version"'));
        $this->assertSame(1, substr_count($home, 'class="footer-donate"'));
        $this->assertStringContainsString('href="/settings/integrations/wall"', $home);
        $this->assertStringNotContainsString('/wall?token=', $home);
        $this->assertSame(303, $this->anonymous('GET', '/settings/integrations/wall')[0]);
        $this->assertStringStartsWith('/wall?token=', $this->http('GET', '/settings/integrations/wall')[2]['location']);
        $this->assertStringContainsString('Требует внимания', $home);
        $this->assertStringContainsString('Фоновые задачи (cron) ещё ни разу не запускались', $home);
        $this->assertMatchesRegularExpression('#href="/agents/([0-9a-f-]{36})/tasks/([0-9a-f-]{36})">\s*<strong>WEB-PC-01</strong> · Documents#', $home,
            'the failed run of "Documents" is an open problem');
        preg_match('#href="/agents/([0-9a-f-]{36})/tasks/([0-9a-f-]{36})">\s*<strong>WEB-PC-01</strong> · Documents#', $home, $m);
        [, $agentId, $taskId] = $m;

        // Each tile of the summary opens its own page: the machines, all tasks, the runs of the same 24 hours.
        $this->assertSame(1, preg_match('#<a class="tile" href="/agents">\s*<span class="tile-label">Машины#', $home));
        $this->assertSame(1, preg_match('#<a class="tile" href="/tasks">\s*<span class="tile-label">Задания#', $home));
        $this->assertSame(1, preg_match('#<a class="tile" href="/runs\?hours=24">\s*<span class="tile-label">Записано за сутки#', $home));

        [$status, $tasks] = $this->http('GET', '/tasks');
        $this->assertSame(200, $status);
        $this->assertStringContainsString('<h1>Задания</h1>', $tasks);
        $this->assertStringContainsString('aria-label="Машины и задания"', $tasks);
        $this->assertStringContainsString('href="/agents/' . $agentId . '/tasks/new"', $tasks);
        $this->assertStringContainsString('action="/agents/' . $agentId . '/tasks/' . $taskId . '/run"', $tasks);
        $this->assertStringContainsString('name="back" value="tasks"', $tasks);
        $this->assertMatchesRegularExpression('#class="note task-desc" title="[^"]+ · [^"]+">[^<]+</div>#', $tasks);
        $this->assertDoesNotMatchRegularExpression('#class="note task-desc" title="[^"]+">[^<]* · без сжатия#', $tasks);
        $this->assertMatchesRegularExpression('#aria-current="page">(?:(?!</a>).)*<span class="nav-label">Машины</span>#', $tasks,
            'the task list belongs to the machines in the menu');
        // What the menu needs to answer a click at once (app.js): the name of each section, both forms of its icon,
        // the script before the first frame, the fonts of the page in its head (the addresses app.css names).
        $this->assertMatchesRegularExpression('#<a href="/agents" data-nav="agents" class="nav-item active" aria-current="page">'
            . '<span class="nav-icon"><svg class="icon icon-fill"[^>]*><use href="[^"]*\#i-nav-agents-fill"/></svg>'
            . '<svg class="icon icon-line"[^>]*><use href="[^"]*\#i-nav-agents"/></svg>#', $tasks);
        $this->assertMatchesRegularExpression('#<script src="/assets/app\.js\?v=\d+" defer blocking="render"></script>#', $tasks);
        foreach (['latin-400', 'latin-500', 'cyrillic-400', 'cyrillic-500'] as $font) {
            $this->assertStringContainsString('<link rel="preload" href="/assets/fonts/roboto-' . $font . '-normal.woff2" as="font" type="font/woff2" crossorigin>', $tasks);
            $this->assertStringContainsString('url(fonts/roboto-' . $font . '-normal.woff2)', (string) file_get_contents(dirname(__DIR__, 2) . '/public/assets/app.css'));
        }
        $this->assertMatchesRegularExpression('#<tr data-flags="bad" data-search="documents web-pc-01[^"]*"#', $tasks, 'the failed task is in "errors and missed"');
        $this->assertMatchesRegularExpression('#data-filter="bad"[^>]*>\s*<i class="dot dot-bad"></i>Ошибки и пропуски <b>1</b>#', $tasks);
        $this->assertStringContainsString('href="/agents/' . $agentId . '/tasks/' . $taskId . '"', $tasks);
        $this->assertStringContainsString('href="/agents/' . $agentId . '"', $tasks);
        // The list goes as the tile: errors and missed runs first.
        preg_match_all('#<tr data-flags="([a-z]+)"#', $tasks, $groups);
        $order = array_flip(TasksController::LIST_GROUPS);
        $ranks = array_map(fn($g) => $order[$g], $groups[1]);
        $sorted = $ranks;
        sort($sorted);
        $this->assertSame($sorted, $ranks);
        [, $agents] = $this->http('GET', '/agents');
        $this->assertStringContainsString('href="/tasks"', $agents, 'the machine list links to all tasks');
        $this->assertMatchesRegularExpression('#data-search="web-pc-01 [^"]*documents#', $agents);

        [$status, $day] = $this->http('GET', '/runs?hours=24');
        $this->assertSame(200, $status);
        $this->assertStringContainsString('Запуски · за последние 24 ч', $day);
        $this->assertStringContainsString('<input type="hidden" name="hours" value="24">', $day, 'other filters keep the 24 hours');
        $this->assertMatchesRegularExpression('#Найдено: [1-9]\d* · записано #', $day);
        $this->assertSame(preg_match_all('#href="/runs/[0-9a-f-]{36}"#', $this->http('GET', '/runs')[1]),
            preg_match_all('#href="/runs/[0-9a-f-]{36}"#', $day), 'every run of the test is from the last 24 hours');
        $this->assertStringContainsString('Запусков пока нет.', $this->http('GET', '/runs?hours=24&to=2000-01-01')[1]);
        [, $wrong] = $this->http('GET', '/runs?hours=24x');
        $this->assertStringNotContainsString('за последние', $wrong, 'a wrong number of hours is no filter');

        [$status, $json, $headers] = $this->http('GET', '/dashboard/live');
        $this->assertSame(200, $status);
        $this->assertStringStartsWith('application/json', $headers['content-type']);
        $live = json_decode($json, true);
        $this->assertSame(['summary', 'attention', 'running', 'notices', 'versions'], array_keys($live['parts']));
        $this->assertSame(\Custos\App::VERSION, $live['version']);
        // A tab with the preceding script must still show causes, even before a reload.
        $this->assertStringContainsString('<tr id="reasons-' . $agentId . '">', $live['parts']['attention']);
        $this->assertStringContainsString('Documents', $live['parts']['attention']);
        $this->assertFalse($live['bellError']);
        $this->assertStringContainsString('class="heatmap"', $live['parts']['attention']);
        $this->assertMatchesRegularExpression('/data-flags="attention[^"]*"/', $live['parts']['attention']);
        $this->assertSame(1, preg_match('/data-fleet-revision="([a-f0-9]{64})"/', $live['parts']['attention'], $revision));
        $fresh = json_decode($this->http('GET', '/dashboard/live', null, ['X-Custos-Fleet: ' . $revision[1]])[1], true);
        $this->assertArrayHasKey('summary', $fresh['parts']);
        if (isset($fresh['parts']['attention'])) {
            // A poll can cross the five-minute history boundary.
            $this->assertStringNotContainsString($revision[1], $fresh['parts']['attention']);
        }
        $this->assertSame(0, $live['bell'], 'the notice of the registration was settled by the approval');

        // A page with live parts asks for itself again (app.js): the same page with its parts, but a message after an
        // action is left for the page the person opens next.
        [$status, $machine] = $this->http('GET', "/agents/$agentId");
        $this->assertSame(200, $status);
        $this->assertStringContainsString('<main class="sheet" data-live-page="' . AgentsController::REFRESH_S . '">', $machine);
        foreach (['head', 'facts', 'problems', 'now', 'tasks', 'storage', 'runs', 'commands'] as $part) {
            $this->assertStringContainsString('data-part="' . $part . '"', $machine);
        }
        $this->assertMatchesRegularExpression('#data-nav-count="problems">\d+</span>#', $machine, 'the open problem is counted in the menu');
        $this->post("/agents/$agentId/rename", ['display_name' => '']);
        [$status, $live] = $this->http('GET', "/agents/$agentId", null, ['X-Custos-Live: 1']);
        $this->assertSame(200, $status);
        $this->assertStringContainsString('data-part="tasks"', $live);
        $this->assertStringContainsString('Documents', $live);
        $this->assertStringNotContainsString('class="toasts"', $live, 'a refresh does not take the message of the rename');
        [, $machine] = $this->http('GET', "/agents/$agentId");
        $this->assertStringContainsString('class="toasts"', $machine, 'the message waits for the page the person opens');
        foreach (['/agents' => ['pending', 'chips', 'list'], "/agents/$agentId/tasks/$taskId" => ['head', 'state', 'problems', 'slots', 'runs', 'commands'],
                  '/tasks' => ['create-task', 'chips', 'list'], '/runs' => ['list'], '/problems' => ['open', 'closed'], '/notices' => ['head', 'list'],
                  '/updates' => ['site', 'components', 'machines', 'package-agent', 'package-linux', 'package-7zip', 'sevenzip-check', 'installer-client', 'installer-desktop', 'saved-files'],
                  "/agents/$agentId/settings" => ['state', 'form']] as $path => $parts) {
            [$status, $page] = $this->http('GET', $path, null, ['X-Custos-Live: 1']);
            $this->assertSame(200, $status, $path);
            $this->assertStringContainsString('<main class="sheet" data-live-page=', $page, $path);
            foreach ($parts as $part) {
                $this->assertStringContainsString('data-part="' . $part . '"', $page, "$path: $part");
            }
        }
        [, $groups] = $this->http('GET', '/groups');
        $this->assertStringNotContainsString('data-live-page', $groups, 'a page without live parts does not ask for itself');

        [$status, $task] = $this->http('GET', "/agents/$agentId/tasks/$taskId");
        $this->assertSame(200, $status);
        $this->assertStringContainsString('Documents', $task);
        $this->assertStringContainsString('Ожидаемые запуски', $task);
        [$status, $problems] = $this->http('GET', '/problems');
        $this->assertSame(200, $status);
        $this->assertStringContainsString('Documents', $problems);

        $this->assertStringContainsString('data-nav-count="problems" hidden>0', $problems);
        $db = Db::connect(TestEnv::db());
        $id = $db->value('SELECT id FROM problems WHERE closed_at IS NULL LIMIT 1');
        $db->exec('UPDATE problems SET occurrences=occurrences+1 WHERE id=?', [$id]);
        $this->assertStringContainsString('data-nav-count="problems">1', $this->http('GET', '/')[1]);
        $this->assertSame(400, $this->http('POST', "/problems/$id/delete", [])[0]);
        $this->assertSame(200, $this->http('GET', '/problems')[0]);

        $db->exec("INSERT INTO problems (agent_id,task_id,kind,opened_at,last_at,closed_at,closed_by)
            VALUES (?,?,'error',NOW(),NOW(),NOW(),'run')", [$agentId,$taskId]);
        $closedId = $db->value('SELECT LAST_INSERT_ID()');
        $this->assertSame(303, $this->post("/problems/$closedId/delete", [])[0]);
        $this->assertNull($db->value('SELECT id FROM problems WHERE id=?', [$closedId]));
        $this->assertSame(1, (int) $db->value("SELECT COUNT(*) FROM audit_log WHERE action='problem.delete'"));
        // The bell: one notice, then all of them.
        [, $notices] = $this->http('GET', '/notices');
        $this->assertStringContainsString('ждёт подтверждения', $notices);
        $this->post('/notices/read', []);
        $this->assertSame(0, json_decode($this->http('GET', '/dashboard/live')[1], true)['bell']);

        // Groups and the filter of the machines page.
        $this->post('/groups', ['name' => 'Office']);
        [, $groups] = $this->http('GET', '/groups');
        $this->assertStringContainsString('Office', $groups);
        preg_match('#/groups/(\d+)/rename#', $groups, $g);
        [$status] = $this->post("/agents/$agentId/group", ['group_id' => $g[1]]);
        $this->assertSame(303, $status);
        [, $agents] = $this->http('GET', '/agents?group=' . $g[1]);
        $this->assertStringContainsString('WEB-PC-01', $agents);
        $this->assertStringContainsString('class="pill pill-bad"', $agents);
        [, $agents] = $this->http('GET', '/agents?group=none');
        $this->assertStringNotContainsString('WEB-PC-01', $agents);

        // Logged out, the live part asks for a login instead of redirecting.
        $jar = self::$cookies;
        self::$cookies = TestEnv::dir() . '/cookies-anonymous.txt';
        try {
            [$status, $json] = $this->http('GET', '/dashboard/live');
            $this->assertSame(401, $status);
            $this->assertSame(['error' => 'login'], json_decode($json, true));
            [$status, $json] = $this->http('GET', "/agents/$agentId", null, ['X-Custos-Live: 1']);
            $this->assertSame(401, $status, 'a page refreshing itself is told to log in, not sent to the login page');
            $this->assertSame(['error' => 'login'], json_decode($json, true));
            [$status] = $this->http('GET', "/agents/$agentId");
            $this->assertContains($status, [302, 303], 'opened by a person, the page sends them to the login');
        } finally {
            self::$cookies = $jar;
        }
    }

    #[Depends('testAgentRegistersAndIsApproved')]
    public function testSavedTaskTestButtonTracksAcknowledgementProgressAndFilteredTotals(): void
    {
        $db = $this->db();
        $row = $db->one("SELECT t.agent_id, t.id, t.revision, a.task_tests, a.task_path_checks, a.allow_remote_edit, a.last_heartbeat_at
            FROM tasks t JOIN agents a ON a.id = t.agent_id WHERE a.status = 'approved' AND t.enabled = 1 AND t.deleted = 0 AND a.edition <> 'legacy' LIMIT 1");
        $agent = $row['agent_id'];
        $path = "/agents/$agent/tasks/{$row['id']}";
        $page = fn() => $this->http('GET', $path, null, ['X-Custos-Live: 1'])[1];
        $test = $path . '/test';
        $query = fn() => $db->one("SELECT * FROM commands WHERE agent_id = ? AND task_id = ? AND kind = 'task.test'", [$agent, $row['id']]);
        try {
            $db->exec("UPDATE agents SET task_tests = NULL, task_path_checks = '[]', allow_remote_edit = 1, last_heartbeat_at = UTC_TIMESTAMP() WHERE id = ?", [$agent]);
            $this->assertStringNotContainsString($test, $page());
            $db->exec("UPDATE agents SET task_tests = '[]' WHERE id = ?", [$agent]);
            $this->assertStringContainsString($test, $page());
            $post = ['task_revision' => (string) $row['revision']];
            $this->post($test, $post + ['path' => '/other']);
            $this->post($test, ['task_revision' => '0']);
            $this->assertNull($query());
            $this->assertSame(303, $this->post($test, $post)[0]);
            $command = $query();
            $this->assertNotNull($command);
            $this->assertStringContainsString('Ждём подтверждения клиента', $page());
            $db->exec("UPDATE commands SET status = 'done' WHERE id = ?", [$command['id']]);
            $result = ['task_id' => $row['id'], 'task_revision' => (int) $row['revision'], 'command_id' => $command['id'],
                'state' => 'complete', 'selected_files' => 42, 'selected_bytes' => 4096];
            $publish = fn(array $test) => $db->exec("UPDATE agents SET task_tests = ? WHERE id = ?", [json_encode([$test]), $agent]);
            $publish(['command_id' => 'other'] + $result);
            $this->assertStringNotContainsString('Отобрано файлов', $page());
            $publish(['state' => 'checking', 'selected_files' => null, 'selected_bytes' => null] + $result);
            $this->assertStringContainsString('Клиент проверяет задание', $page());
            $publish($result);
            $this->assertStringContainsString('Отобрано файлов после фильтров — 42', $page());
            $db->exec('UPDATE agents SET allow_remote_edit = 0 WHERE id = ?', [$agent]);
            $this->assertStringNotContainsString($test, $page());
        } finally {
            $db->exec("DELETE FROM commands WHERE agent_id = ? AND task_id = ? AND kind = 'task.test'", [$agent, $row['id']]);
            $db->exec('UPDATE agents SET task_tests = ?, task_path_checks = ?, allow_remote_edit = ?, last_heartbeat_at = ? WHERE id = ?',
                [$row['task_tests'], $row['task_path_checks'], $row['allow_remote_edit'], $row['last_heartbeat_at'], $agent]);
        }
    }

    #[Depends('testAgentRegistersAndIsApproved')]
    public function testPathChecksFollowTheTaskRevisionAndEditingRights(): void
    {
        $db = $this->db();
        $row = $db->one("SELECT t.agent_id, t.id, t.revision, t.data, a.task_path_checks, a.allow_remote_edit, a.last_heartbeat_at
            FROM tasks t JOIN agents a ON a.id = t.agent_id WHERE a.status = 'approved' AND t.enabled = 1 AND t.deleted = 0 LIMIT 1");
        $this->assertNotNull($row);
        $url = "/agents/{$row['agent_id']}/tasks/{$row['id']}";
        $page = function () use ($url): string {
            [$status, $html] = $this->http('GET', $url, null, ['X-Custos-Live: 1']);
            $this->assertSame(200, $status);
            return $html;
        };
        $report = ['task_id' => $row['id'], 'task_revision' => (int) $row['revision'], 'checked_at' => '2025-01-02T03:04:05Z',
            'issues' => 7, 'unresolved_issues' => 2, 'incomplete' => false, 'check_failed' => false];
        $publish = fn(array $reports) => $db->exec('UPDATE agents SET task_path_checks = ? WHERE id = ?', [json_encode($reports), $row['agent_id']]);
        try {
            $def = json_decode($row['data'], true);
            $def['sources'] = [['kind' => 'folder', 'path' => '/files']];
            $def['destinations'] = [['kind' => 'local', 'path' => '/backups']];
            $def['backup_type'] = 'full';
            $def['archive']['format'] = 'none';
            $def['layout']['shorten_incompatible_paths'] = true;
            $db->exec('UPDATE tasks SET data = ? WHERE agent_id = ? AND id = ?', [json_encode($def), $row['agent_id'], $row['id']]);
            $db->exec("UPDATE agents SET task_path_checks = NULL, allow_remote_edit = 1, last_heartbeat_at = '2025-01-02 05:00:00' WHERE id = ?", [$row['agent_id']]);
            $this->assertStringContainsString('Клиент пока не передавал', $page());
            $publish([$report]);
            $html = $page();
            $this->assertStringContainsString('Обнаружено конфликтов</dt><dd>7</dd>', $html);
            $this->assertStringContainsString('Будут сокращены</dt><dd>5</dd>', $html);
            $this->assertStringContainsString('Требуют изменений</dt><dd>2</dd>', $html);
            $this->assertStringContainsString('Машина не на связи', $html);
            $this->assertStringContainsString('/edit#task-destinations', $html);

            $db->exec('UPDATE agents SET allow_remote_edit = 0 WHERE id = ?', [$row['agent_id']]);
            $this->assertStringNotContainsString('/edit#task-destinations', $page());
            $this->assertStringContainsString('Посмотреть настройки', $page());
            [, $allTasks] = $this->http('GET', '/tasks');
            $this->assertStringNotContainsString('/agents/' . $row['agent_id'] . '/tasks/new', $allTasks);
            $this->assertStringNotContainsString('action="' . $url . '/delete"', $allTasks);
            $this->assertStringContainsString('href="' . $url . '/edit"', $allTasks, 'settings can still be inspected');
            [$code, , $headers] = $this->post("$url/disable", ['back' => 'tasks']);
            $this->assertSame(303, $code);
            $this->assertStringEndsWith('/tasks', $headers['location']);
            $this->assertStringContainsString('агент отклонит изменения', $this->http('GET', '/tasks')[1]);
            $report['unresolved_issues'] = 0;
            $publish([$report]);
            $this->assertStringContainsString('Все конфликты учтены сокращением', $page());
            $report['issues'] = 0;
            $publish([$report]);
            $this->assertStringContainsString('Конфликтов не найдено', $page());
            $report['incomplete'] = true;
            $publish([$report]);
            $this->assertStringContainsString('Проверка неполная', $page());
            $report['check_failed'] = true;
            $publish([$report]);
            $this->assertStringContainsString('Ошибка при проверке', $page());
            $report['task_revision']++;
            $publish([$report]);
            $html = $page();
            $this->assertStringContainsString('Ожидаем результат проверки версии', $html);
            $this->assertStringNotContainsString('Ошибка при проверке', $html);
        } finally {
            $db->exec('UPDATE tasks SET data = ? WHERE agent_id = ? AND id = ?', [$row['data'], $row['agent_id'], $row['id']]);
            $db->exec('UPDATE agents SET task_path_checks = ?, allow_remote_edit = ?, last_heartbeat_at = ? WHERE id = ?',
                [$row['task_path_checks'], $row['allow_remote_edit'], $row['last_heartbeat_at'], $row['agent_id']]);
        }
    }

    #[Depends('testDashboardProblemsAndGroups')]
    public function testNotificationsAndCron(): void
    {
        $dir = TestEnv::dir() . '/telegram';
        $form = ['telegram_token' => '', 'telegram_chat_ids' => '', 'telegram_proxy' => '', 'smtp_host' => '', 'smtp_port' => '587',
                 'smtp_encryption' => 'starttls', 'smtp_user' => '', 'smtp_password' => '', 'mail_from' => '', 'mail_to' => ''];
        [$status, $page] = $this->post('/settings/notifications', ['telegram_token' => 'not a token', 'mail_to' => 'nobody'] + $form);
        $this->assertSame(422, $status);
        $this->assertStringContainsString('@BotFather', $page);

        $token = '123456789:' . str_repeat('A', 35);
        [$status] = $this->post('/settings/notifications', ['telegram_token' => $token, 'telegram_chat_ids' => '-1001234567890, @custos_test', 'test' => 'telegram'] + $form);
        $this->assertSame(303, $status);
        [, $page] = $this->http('GET', '/settings/notifications');
        $this->assertStringContainsString('Тестовое сообщение отправлено: -1001234567890', $page);
        $this->assertStringContainsString('Тестовое сообщение отправлено: @custos_test', $page);
        $this->assertStringNotContainsString($token, $page, 'the token is never shown again');

        // Saving again with an empty token keeps it.
        $this->post('/settings/notifications', ['telegram_chat_ids' => '-1001234567890'] + $form);
        [, $audit] = $this->http('GET', '/audit');
        $this->assertStringNotContainsString($token, $audit, 'the token never goes into the audit log');

        [$code, $output] = self::php(['bin/cron.php', '--verbose']);
        $this->assertSame(0, $code, $output);
        $stats = json_decode(substr($output, strpos($output, '{')), true);
        $this->assertIsArray($stats, $output);
        $this->assertSame('ok', $stats['updates']['sevenzip_check'] ?? null, 'cron asked (the fake) GitHub for 7-Zip releases: ' . $output);
        $this->assertSame(['check' => 'ok', 'site' => '9.9.0', 'client' => '1.2.3'], $stats['releases'] ?? null, 'and for CUSTOS releases: ' . $output);
        $sent = array_map(fn($line) => json_decode($line, true), file("$dir/sent.log", FILE_IGNORE_NEW_LINES));
        $this->assertCount(3, $sent, 'two test messages and one message about the problem');
        $this->assertSame('-1001234567890', $sent[2]['chat_id']);
        $this->assertStringContainsString('Documents', $sent[2]['text']);
        $this->assertStringContainsString('http://custos.test/agents/', $sent[2]['text']);

        [, $home] = $this->http('GET', '/');
        $this->assertStringNotContainsString('cron', $home, 'cron has run');
        [, $notifications] = $this->http('GET', '/settings/notifications');
        $this->assertStringContainsString('проблем: 1', $notifications, 'the latest messages are listed');
    }

    /** Stage 3 through the pages: the task editor, versions, agent settings, a template, updates of CUSTOS and 7-Zip. */
    #[Depends('testNotificationsAndCron')]
    public function testManagementFromTheSite(): void
    {
        [, $agents] = $this->http('GET', '/agents');
        $this->assertSame(1, preg_match('#href="/agents/([0-9a-f-]{36})"#', $agents, $m));
        $agentUrl = '/agents/' . $m[1];
        [, $page] = $this->http('GET', $agentUrl);
        $this->assertSame(1, preg_match('#href="' . $agentUrl . '/tasks/([0-9a-f-]{36})"><strong>Documents</strong>#', $page, $m));
        $taskUrl = $agentUrl . '/tasks/' . $m[1];

        $revision = (int) $this->db()->value('SELECT revision FROM tasks WHERE agent_id = ? AND id = ?', [basename($agentUrl), basename($taskUrl)]);
        foreach ([$page, $this->http('GET', '/tasks')[1], $this->http('GET', $taskUrl)[1]] as $html) {
            foreach (['run', 'disable', 'delete'] as $action) {
                $this->assertContains(['base_revision', (string) $revision], self::formFields($html, "$taskUrl/$action"));
            }
        }
        foreach ([[], ['base_revision' => (string) ($revision - 1)], ['base_revision' => (string) $revision, 'task_revision' => '1']] as $invalid) {
            $this->assertSame(303, $this->post("$taskUrl/delete", $invalid)[0]);
            $this->assertStringContainsString('Команда не отправлена', $this->http('GET', $taskUrl)[1]);
        }
        $this->assertSame(0, (int) $this->db()->value("SELECT COUNT(*) FROM commands WHERE task_id = ? AND kind = 'task.delete'", [basename($taskUrl)]));

        // The editor: rename the task, the agent applies it, the versions page shows the difference.
        [$status, $editor] = $this->http('GET', "$taskUrl/edit");
        $this->assertSame(200, $status);
        $form = self::formFields($editor, "$taskUrl/edit");
        $this->assertContains(['archive[seven_zip_dictionary_bytes]', ''], $form);
        $this->assertContains(['archive[seven_zip_threads]', ''], $form);
        [$status, $page] = $this->http('POST', "$taskUrl/edit", self::encode(self::withValues($form, [
            'name' => 'Documents and photos', 'archive[format]' => '7z',
            'archive[seven_zip_dictionary_bytes]' => '33554432', 'archive[seven_zip_threads]' => '4',
        ])));
        $this->assertSame(303, $status, $page);
        [, $page] = $this->http('GET', $taskUrl);
        $this->assertStringContainsString('Изменение сохранено и ждёт доставки агенту.', $page);
        $this->assertStringContainsString('ещё не подтверждено агентом', $page);
        $this->assertStringContainsString('Ожидаем подтверждения новых настроек задания', $page);
        [$status, $page] = $this->http('POST', "$taskUrl/edit", self::encode(self::withValues($form, ['schedule[times]' => '25:00'])));
        $this->assertSame(422, $status, 'a wrong time is refused like the client refuses it');
        $this->assertStringContainsString('25:00', $page);

        // Agent settings and a command for the task go along with the next heartbeat.
        [$status, $settings] = $this->http('GET', "$agentUrl/settings");
        $this->assertSame(200, $status);
        $this->assertMatchesRegularExpression('/name="history_retention_days"[^>]*value="365"/', $settings);
        $this->assertStringNotContainsString('старше версии с отдельным сроком', $settings, 'this agent knows the setting');
        [$status, $refused] = $this->http('POST', "$agentUrl/settings", self::encode(self::withValues(self::formFields($settings, "$agentUrl/settings"), ['history_retention_days' => '0'])));
        $this->assertSame(422, $status, 'the history is kept 1 to 3650 days, as in the program');
        $this->assertStringContainsString('field-error', $refused);
        $fields = self::withValues(self::formFields($settings, "$agentUrl/settings"), ['log_retention_days' => '45', 'history_retention_days' => '400']);
        [$status, , $headers] = $this->http('POST', "$agentUrl/settings", self::encode($fields));
        $this->assertSame(303, $status);
        $this->assertStringContainsString('Настройки отправлены агенту.', $this->http('GET', parse_url($headers['location'], PHP_URL_PATH))[1]);
        $disable = self::formFields($this->http('GET', $taskUrl)[1], "$taskUrl/disable");
        [$status] = $this->http('POST', "$taskUrl/disable", self::encode($disable));
        $this->assertSame(303, $status);
        [, $page] = $this->http('GET', $agentUrl);
        $this->assertSame(3, preg_match_all('#/commands/[0-9a-f-]{36}/cancel"#', $page), 'the edit, the settings and the command wait and can be cancelled');

        [$exit, $output] = $this->fakeAgent(['--result=success', '--skip-schedule', '--sevenzip=23.01']);
        $this->assertSame(0, $exit, $output);
        [, $page] = $this->http('GET', $taskUrl);
        $this->assertStringContainsString('Documents and photos', $page);
        $this->assertStringNotContainsString('ещё не подтверждено агентом', $page);
        [$status, $versions] = $this->http('GET', "$taskUrl/versions");
        $this->assertSame(200, $status);
        $this->assertStringContainsString('с сайта', $versions);
        $this->assertMatchesRegularExpression('#<td class="mono">name</td>\s*<td class="mono old">&quot;Documents&quot;</td>\s*<td class="mono new">&quot;Documents and photos&quot;</td>#', $versions,
            'the difference with the version before');
        [, $settings] = $this->http('GET', "$agentUrl/settings");
        $this->assertMatchesRegularExpression('/name="log_retention_days"[^>]*value="45"/', $settings);
        $this->assertMatchesRegularExpression('/name="history_retention_days"[^>]*value="400"/', $settings);

        // A previous editor tab must not be silently rebased after a new revision arrives.
        $this->assertSame(303, $this->http('POST', "$taskUrl/edit", self::encode($form))[0]);
        $this->assertStringContainsString('Команда не отправлена', $this->http('GET', "$taskUrl/edit")[1]);
        $restore = "$taskUrl/versions/$revision/restore";
        $restoreFields = self::formFields($this->http('GET', "$taskUrl/versions?rev=$revision")[1], $restore);
        $restoring = array_column($restoreFields, 1, 0);
        $this->assertGreaterThan($revision, (int) $restoring['_base_revision']);
        $this->assertSame(303, $this->http('POST', $restore, self::encode(self::withValues($restoreFields, ['_base_revision' => $revision])))[0]);
        $this->assertStringContainsString('Команда не отправлена', $this->http('GET', "$taskUrl/versions")[1]);
        $this->assertSame(0, (int) $this->db()->value("SELECT COUNT(*) FROM commands WHERE task_id = ? AND kind = 'task.upsert' AND status = 'queued'",
            [basename($taskUrl)]));

        // A template from the task, applied to the machine: a second task appears there.
        [, $blank] = $this->http('GET', '/templates/new');
        $blankForm = self::formFields($blank, '/templates/new');
        $this->assertContains(['backup_type', 'full'], $blankForm);
        $this->assertContains(['sources[0][path]', ''], $blankForm);
        $this->assertContains(['destinations[0][path]', ''], $blankForm);
        [$status, $editor] = $this->http('GET', '/templates/new?agent=' . basename($agentUrl) . '&task=' . basename($taskUrl));
        $this->assertSame(200, $status);
        // The timer field of a daily task is hidden; with 0 (below its min) the browser refused to send the form.
        $this->assertMatchesRegularExpression('/name="schedule\[interval_minutes\]" value="60"/', $editor);
        $form = self::formFields($editor, '/templates/new');
        $this->assertContains(['archive[seven_zip_dictionary_bytes]', '33554432'], $form);
        $this->assertContains(['archive[seven_zip_threads]', '4'], $form);
        $fields = self::withValues($form, ['name' => 'Office documents', 'archive[seven_zip_threads]' => '2']);
        [$status, , $headers] = $this->http('POST', '/templates/new', self::encode($fields));
        $this->assertSame(303, $status);
        $templateUrl = parse_url($headers['location'], PHP_URL_PATH);
        [, $template] = $this->http('GET', $templateUrl);
        $this->assertStringContainsString('Шаблон «Office documents» создан.', $template);
        $fields = self::withValues(self::formFields($template, "$templateUrl/apply"), ['agent_ids[]' => basename($agentUrl)]);
        $this->assertStringNotContainsString('name="passwords[', $template);
        [$status, $preview] = $this->http('POST', "$templateUrl/apply", self::encode($fields));
        $this->assertSame(200, $status);
        $this->assertStringContainsString('data-template-action="create"', $preview);
        $this->assertStringContainsString('WEB-PC-01', $preview);
        $this->assertStringContainsString('svc-backup', $preview);
        $review = self::formFields($preview, "$templateUrl/apply");
        $this->assertContains('review_token', array_column($review, 0));
        [$status, $retry] = $this->http('POST', "$templateUrl/apply", self::encode($review));
        $this->assertSame(422, $status);
        $this->assertStringContainsString('Заполните все обязательные поля', $retry);
        $this->assertSame(0, (int) $this->db()->value('SELECT COUNT(*) FROM template_links'));
        $fields = array_map(fn($f) => str_starts_with($f[0], 'passwords[') ? [$f[0], 'share-password'] : $f,
            self::formFields($retry, "$templateUrl/apply"));
        $this->assertSame(303, $this->http('POST', "$templateUrl/apply", self::encode($fields))[0]);
        [, $template] = $this->http('GET', $templateUrl);
        $this->assertStringContainsString('Шаблон «Office documents» отправлен машинам: 1.', $template);

        // Updates: a CUSTOS package uploaded and made current, the 7-Zip installer from (the fake) GitHub.
        $package = TestEnv::dir() . '/custos-1.0.1.zip';
        [$code, $output] = self::php(['tools/make-update-package.php', '--version=1.0.1', '--out=' . $package]);
        $this->assertSame(0, $code, $output);
        [, $updates] = $this->http('GET', '/updates');
        preg_match('/name="_csrf" value="([0-9a-f]+)"/', $updates, $csrf);
        [$status] = $this->http('POST', '/updates/upload', ['_csrf' => $csrf[1], 'package' => new \CURLFile($package, 'application/zip', 'custos-1.0.1.zip')]);
        $this->assertSame(303, $status);
        $this->assertStringContainsString('Пакет 1.0.1 загружен.', $this->http('GET', '/updates')[1]);
        [$status] = $this->post('/updates/agent/1.0.1/current', []);
        $this->assertSame(303, $status);
        [$status] = $this->post('/updates/sevenzip/download', []);
        $this->assertSame(303, $status);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Установщик 7-Zip 24.10 сохранён на сервере.', $updates);
        $installer = TestEnv::dir() . '/7z2409-x64.exe';
        file_put_contents($installer, "MZ test installer");
        [$status] = $this->http('POST', '/updates/upload', [
            '_csrf' => $csrf[1], 'package' => new \CURLFile($installer, 'application/octet-stream'), 'version' => '24.09',
            'sha256' => hash_file('sha256', $installer),
        ]);
        $this->assertSame(303, $status);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Установщик 7-Zip 24.09 сохранён на сервере.', $updates);
        foreach (['agent', '7zip'] as $kind) {
            $fields = self::withValues(self::formFields($updates, '/updates/install'), ['agent_ids[]' => basename($agentUrl), 'kind' => $kind]);
            [$status] = $this->http('POST', '/updates/install', self::encode($fields));
            $this->assertSame(303, $status);
        }
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Обновление до 24.10 отправлено машинам: 1.', $updates);

        [$exit, $output] = $this->fakeAgent(['--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        $this->assertStringContainsString('CUSTOS 1.0.1 installed', $output);
        $this->assertStringContainsString('7-Zip 24.10 installed', $output);
        // Again on a machine that already runs 1.0.1: nothing is sent, and it is said why, not as an error.
        $fields = self::withValues(self::formFields($this->http('GET', '/updates')[1], '/updates/install'), ['agent_ids[]' => basename($agentUrl), 'kind' => 'agent']);
        $this->http('POST', '/updates/install', self::encode($fields));
        $this->assertStringContainsString('<div class="flash flash-info">Обновлять нечего: на выбранных машинах (1) уже 1.0.1 или новее.</div>',
            $this->http('GET', '/updates')[1]);
        [, $page] = $this->http('GET', $agentUrl);
        $this->assertStringContainsString('Office documents', $page, 'the task made from the template');
        $this->assertSame(1, preg_match('#href="(' . $agentUrl . '/tasks/[0-9a-f-]{36})"><strong>Office documents</strong>#', $page, $m));
        $appliedEdit = $m[1] . '/edit';
        $form = self::formFields($this->http('GET', $appliedEdit)[1], $appliedEdit);
        $this->assertContains(['archive[seven_zip_dictionary_bytes]', '33554432'], $form);
        $this->assertContains(['archive[seven_zip_threads]', '2'], $form);
        $this->assertStringContainsString('24.10', $page);
        $versions = json_decode($this->http('GET', '/dashboard/live')[1], true)['parts']['versions'];
        $this->assertStringContainsString('1.0.1', $versions);
    }

    #[Depends('testManagementFromTheSite')]
    public function testDatabaseSourcesAreReadableInTaskSummaryAndEditor(): void
    {
        $db = $this->db();
        $task = $db->one('SELECT id, agent_id, data FROM tasks WHERE deleted = 0 LIMIT 1');
        $url = "/agents/{$task['agent_id']}/tasks/{$task['id']}";
        $data = json_decode($task['data'], true);
        $data['db_servers'] = [
            ['engine' => 'sqlite', 'host' => 'ignored', 'database_path' => '/db/notes & mails.db', 'all_databases' => true],
            ['engine' => 'mssql', 'host' => 'server', 'port' => 1433, 'all_databases' => false, 'include' => ['Accounting']],
            ['engine' => 'firebird', 'host' => '::1', 'port' => 3050, 'database_path' => 'warehouse'],
            ['engine' => 'oracle', 'host' => 'db', 'port' => 1521, 'service_name' => 'PDB1', 'include' => ['SHOP', 'CRM'],
             'backup_directory' => '/private/exports', 'directory_object' => 'EXPORTS'],
            ['engine' => 'mongodb', 'host' => 'local', 'all_databases' => true, 'exclude' => ['test']],
            ['engine' => 'future_provider', 'host' => 'db://user:secret@example.com'],
        ];
        $update = fn(string $json) => $db->exec('UPDATE tasks SET data = ? WHERE agent_id = ? AND id = ?', [$json, $task['agent_id'], $task['id']]);
        $update(json_encode($data));
        try {
            foreach ([$url, "$url/edit"] as $path) {
                [$status, $page] = $this->http('GET', $path);
                $this->assertSame(200, $status);
                $this->assertStringContainsString('SQLite /db/notes &amp; mails.db, Microsoft SQL Server server:1433 (Accounting)', $page);
                $this->assertStringContainsString('Firebird [::1]:3050 (warehouse)', $page);
                $this->assertStringContainsString('Oracle Database db:1521/PDB1 (схемы SHOP, CRM)', $page);
                $this->assertStringContainsString('MongoDB local (все базы, кроме test)', $page);
                $this->assertStringContainsString('future_provider', $page);
                $this->assertStringNotContainsString('user:secret', $page);
                $this->assertStringNotContainsString('/private/exports', $page);
            }
        } finally {
            $update($task['data']);
        }
    }

    /**
     * CUSTOS releases on (the fake) GitHub: the notices, the program downloaded as an agent package, the site update
     * queued and cancelled, a bad site package refused. The site under test is the development copy, which never
     * updates itself (the updater refuses it); the update itself is tested by SiteUpdaterTest and tests/update/run.sh.
     */
    #[Depends('testManagementFromTheSite')]
    public function testReleasesFromTheSite(): void
    {
        [, $notices] = $this->http('GET', '/notices');
        $this->assertStringContainsString('Доступна версия панели 9.9.0 (установлена ' . \Custos\App::VERSION . ')', $notices);
        $this->assertStringContainsString('Вышла программа CUSTOS 1.2.3.', $notices);

        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Обновить панель до 9.9.0', $updates);
        $this->assertStringContainsString('https://github.example/releases/server-v9.9.0', $updates);
        $this->assertSame(1, preg_match('~<details[^>]*id="components"[^>]*>(.*?)</details>~s', $updates, $components));
        $banner = file_get_contents(dirname(__DIR__, 2) . '/public/assets/vendor/chart.umd.min.js', false, null, 0, 256);
        $this->assertSame(1, preg_match('/Chart\.js v([0-9.]+)/', $banner, $chart));
        foreach ([PHP_VERSION, \PHPMailer\PHPMailer\PHPMailer::VERSION, 'Chart.js', $chart[1],
            'Последняя успешная проверка', 'Стабильный', '9.9.0', 'В комплекте 9.9.0 без изменений',
            'В комплекте 9.9.0 более ранняя версия 0.1.2'] as $label) {
            $this->assertStringContainsString($label, $components[1]);
        }
        $this->assertStringNotContainsString('19.8.7', $components[1], 'the ZIP does not replace PHP');
        $this->assertStringNotContainsString('9.10.0', $updates, 'pre-releases are skipped');
        $this->assertStringContainsString('action="/updates/releases/client"', $updates);
        $this->assertStringContainsString('action="/updates/releases/linux"', $updates, 'the first Linux agent needs a package too');
        $this->assertStringNotContainsString('9.9.9', $updates, 'drafts are skipped');
        $this->assertStringContainsString('value="stable" selected', $updates);

        // An older ZIP is assigned and an older installer is still available on Connect.
        $exe = 'CUSTOS-Setup-1.2.3.exe';
        $old = 'CUSTOS-Setup-1.0.1.exe';
        $fixture = TestEnv::dir() . '/telegram/' . $exe;
        $this->assertSame(303, $this->post('/updates/upload', ['package' => new \CURLFile($fixture, 'application/octet-stream', $old)])[0]);
        $form = self::formFields($updates, '/updates/releases/client');
        $this->assertStringNotContainsString('include_installers', $updates);
        $this->assertStringNotContainsString('data-package="desktop"', $updates);
        $this->assertStringContainsString('data-server-download="agent:1.2.3"', $updates);
        $this->assertStringContainsString('data-server-download="installer:' . $exe . '"', $updates);
        $this->assertStringContainsString('Скачать ZIP 1.2.3', $updates);
        // An older page can still request the combined download. Break only the EXE.
        $form[] = ['include_installers', '1'];
        $good = file_get_contents($fixture);
        try {
            file_put_contents($fixture, 'truncated');
            $this->assertSame(303, $this->http('POST', '/updates/releases/client', self::encode($form))[0]);
        } finally {
            file_put_contents($fixture, $good);
        }
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('ZIP 1.2.3 сохранён', $updates);
        $this->assertStringContainsString("Контрольная сумма $exe не совпала", $updates);
        $this->assertStringNotContainsString('action="/updates/releases/client"', $updates, 'the Windows package is on the server now');
        $document = new \DOMDocument();
        @$document->loadHTML('<?xml encoding="UTF-8">' . $updates);
        $catalog = new \DOMXPath($document);
        $this->assertSame('1.0.1', $catalog->evaluate('string(//tr[@data-package="agent"]/td[3]/strong)'),
            'a downloaded package does not become current by itself');
        $this->assertSame('1.2.3, 1.0.1', $catalog->evaluate('string(//tr[@data-package="agent"]/td[2]/span[@class="catalog-versions"])'));
        $windows = '//tr[@data-package="agent"]';
        $this->assertSame('Назначить 1.2.3', $catalog->evaluate("normalize-space($windows/td[4])"));
        $installers = '//details[@id="new-machines"]//tr[@data-part="installer-client"]';
        $this->assertSame('Скачать EXE 1.2.3', $catalog->evaluate("normalize-space($installers/td[3]//button)"));
        $this->assertStringContainsString('EXE · 1.0.1', $catalog->evaluate("normalize-space($installers/td[2])"));
        $this->assertStringNotContainsString('EXE', $catalog->evaluate("normalize-space($windows)"));
        $this->assertStringContainsString("/install/files/$old", $this->http('GET', '/install')[1]);

        // Retry only the installer. Neither downloading nor removing it changes the assigned ZIP.
        $retry = '/updates/installers/client';
        $ajax = ['X-Custos-Download: 1'];
        $this->assertSame(400, $this->http('POST', $retry, [], $ajax)[0]);
        $fields = self::formFields($updates, $retry);
        [$status, $bad] = $this->http('POST', $retry, self::encode($fields) . '&release_selection=stale', $ajax);
        $this->assertSame(200, $status);
        $this->assertFalse(json_decode($bad, true)['ok']);
        [$status, $answer] = $this->http('POST', $retry, self::encode($fields), $ajax);
        $this->assertSame(200, $status);
        $this->assertTrue(json_decode($answer, true)['ok']);
        $this->assertStringContainsString($exe, json_decode($answer, true)['message']);
        [, $fresh] = $this->http('GET', '/updates', null, ['X-Custos-Live: 1']);
        $this->assertStringContainsString('data-saved-file="installer:' . $exe . '"', $fresh);
        $this->assertStringNotContainsString('action="/updates/installers/client"', $fresh);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringNotContainsString('class="toasts"', $updates, 'an asynchronous result is not replayed after F5');
        $this->assertStringNotContainsString('action="/updates/installers/client"', $updates);
        $this->assertStringNotContainsString('action="/updates/releases/client"', $updates);
        $this->assertStringContainsString('EXE · 1.2.3, 1.0.1', $updates);
        $this->assertStringContainsString("/install/files/$exe", $this->http('GET', '/install')[1]);
        $this->assertSame($good, $this->http('GET', "/install/files/$exe")[1]);
        $this->assertSame(303, $this->post('/updates/installers/delete', ['file' => $exe])[0]);
        $this->assertStringContainsString('action="/updates/installers/client"', $this->http('GET', '/updates')[1]);
        $this->assertStringContainsString("/install/files/$old", $this->http('GET', '/install')[1]);
        $this->assertSame(303, $this->post('/updates/installers/delete', ['file' => $old])[0]);
        $this->assertSame('1.0.1', $this->db()->value("SELECT version FROM agent_updates WHERE kind = 'agent' AND is_current = 1"));

        $this->assertSame(303, $this->post('/updates/installers/delete', ['file' => 'unknown', 'return_to_saved' => '1'])[0]);
        $linux = '/updates/releases/linux';
        [$status, $answer] = $this->http('POST', $linux, self::encode(self::formFields($updates, $linux)), $ajax);
        $this->assertSame(200, $status);
        $this->assertTrue(json_decode($answer, true)['ok']);
        $this->assertStringContainsString('1.2.3', json_decode($answer, true)['message']);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('class="toasts"', $updates, 'another form keeps its flash message');
        $this->assertStringContainsString('data-saved-file="linux:1.2.3"', $updates);
        $this->assertStringNotContainsString('action="/updates/releases/linux"', $updates, 'the Linux package is on the server now');
        $this->assertStringContainsString('Будет установлена версия 1.2.3, самая новая на сайте', $this->http('GET', '/install?tab=linux')[1]);
        $this->assertSame(303, $this->post('/updates/linux/1.2.3/delete', [])[0]);

        $offline = TestEnv::dir() . '/telegram/releases-unavailable';
        touch($offline);
        try {
            $this->assertSame(303, $this->post('/updates/releases/check', [])[0]);
            [, $failed] = $this->http('GET', '/updates');
            $this->assertStringContainsString('Не удалось проверить выпуски CUSTOS.', $failed);
            $this->assertStringContainsString('GitHub временно не может обработать запрос.', $failed);
            $this->assertStringContainsString('Следующая автоматическая проверка не раньше', $failed);
            $this->assertStringContainsString('Обновить панель до 9.9.0', $failed);
            $this->assertStringContainsString('Сведения о выпуске могут устареть', $failed);
            $settings = new Settings($this->db());
            $settings->set('releases_check_error', 'Could not resolve host: api.github.com');
            $settings->set('releases_check', '0');
            [, $dns] = $this->http('GET', '/updates');
            $this->assertStringContainsString('Проверьте DNS и доступ к GitHub на сервере.', $dns);
            $this->assertStringNotContainsString('Could not resolve host', $dns);
            $this->assertStringNotContainsString('Следующая автоматическая проверка', $dns);
        } finally {
            unlink($offline);
            (new Settings($this->db()))->set('releases_check', '1');
        }
        [$status] = $this->post('/updates/releases/check', []);
        $this->assertSame(303, $status);
        [, $recovered] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Вышла версия панели 9.9.0.', $recovered);
        $this->assertStringNotContainsString('Следующая автоматическая проверка', $recovered);

        // Queued, shown, and taken back before any cron pass could run it.
        [$status] = $this->post('/updates/site/install', ['release_selection' => 'stable:9.9.0:stable']);
        $this->assertSame(303, $status);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Обновление до 9.9.0 начнётся в течение минуты.', $updates);
        $this->assertStringContainsString('Обновление до 9.9.0 ждёт запуска', $updates);
        $this->assertStringNotContainsString('Обновить панель до 9.9.0', $updates, 'one update at a time');
        [$status] = $this->post('/updates/site/cancel', []);
        $this->assertSame(303, $status);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Обновление до 9.9.0 отменено', $updates);
        $this->assertStringContainsString('Обновить панель до 9.9.0', $updates);
        [, $audit] = $this->http('GET', '/audit');
        $this->assertStringContainsString('запрошено обновление сайта', $audit);
        $this->assertStringContainsString('отменено обновление сайта', $audit);

        // A file that is not a site package is refused at once, and nothing is queued.
        preg_match('/name="_csrf" value="([0-9a-f]+)"/', $updates, $csrf);
        $wrong = TestEnv::dir() . '/custos-1.0.1.zip';
        [$status] = $this->http('POST', '/updates/site/upload', ['_csrf' => $csrf[1], 'package' => new \CURLFile($wrong, 'application/zip', 'custos-server-9.9.9.zip')]);
        $this->assertSame(303, $status);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Это не пакет сайта CUSTOS: manifest.json is outside the folder server/', $updates);
        $this->assertStringNotContainsString('ждёт запуска', $updates);

        // While an update replaces the files, pages and the agent API answer 503 before any class is loaded.
        $dir = TestEnv::config()['var_dir'] . '/update';
        file_put_contents("$dir/maintenance.json", '{"version":"9.9.0"}');
        touch("$dir/opcache-reset");
        try {
            [$status, $page, $headers] = $this->http('GET', '/agents');
            $this->assertSame(503, $status);
            $this->assertStringContainsString('Панель обновляется до версии 9.9.0', $page);
            $this->assertSame('1', $headers['x-custos-maintenance'] ?? null);
            $this->assertSame('30', $headers['retry-after'] ?? null);
            [$status, $json] = $this->http('POST', '/api/v1/heartbeat', '{}');
            $this->assertSame(503, $status, 'agents try again later (A.11)');
            $this->assertSame('maintenance', json_decode($json, true)['error'] ?? null);
            $this->assertFileDoesNotExist("$dir/opcache-reset", 'the first request after an update clears the code cache');
        } finally {
            @unlink("$dir/maintenance.json");
        }
        $this->assertSame(200, $this->http('GET', '/updates')[0]);
    }

    #[Depends('testReleasesFromTheSite')]
    public function testComponentDetailsAreOwnerOnlyAcrossRefreshes(): void
    {
        [, $live] = $this->http('GET', '/updates', null, ['X-Custos-Live: 1']);
        // Only the content inside the fold is replaced. The open attribute belongs to the outer details element.
        $this->assertMatchesRegularExpression(
            '~<details[^>]*id="components"[^>]*>\s*<summary>.*?</summary>\s*<div[^>]*data-part="components"[^>]*>.*?В комплекте 9\.9\.0~s',
            $live
        );
        $credentials = ['login' => 'package-reader', 'password' => self::PASSWORD];
        $this->assertSame(303, $this->post('/users', $credentials)[0]);
        $jar = self::$cookies;
        self::$cookies = TestEnv::dir() . '/cookies-package-reader.txt';
        try {
            $this->assertSame(303, $this->post('/login', $credentials)[0]);
            foreach ([[], ['X-Custos-Live: 1']] as $headers) {
                [$status, $page] = $this->http('GET', '/updates', null, $headers);
                $this->assertSame(200, $status);
                $this->assertStringContainsString('data-part="site"', $page);
                $this->assertStringNotContainsString('id="components"', $page);
                $this->assertStringNotContainsString('data-part="components"', $page);
                $this->assertStringNotContainsString('В комплекте 9.9.0', $page);
            }
        } finally {
            self::$cookies = $jar;
        }
    }

    #[Depends('testReleasesFromTheSite')]
    public function testWindowsMonitorDownloadsTheMatchingInstaller(): void
    {
        $settings = new Settings($this->db());
        $original = $settings->get('release_server');
        $release = json_decode($original, true, flags: JSON_THROW_ON_ERROR);
        $this->assertSame('9.9.0', $release['version']);
        $name = 'CUSTOS-Monitor-Setup-9.9.0-x64.exe';
        $url = "https://downloads.example.test/$name?token=fixture&source=github";
        $release['installers'] = [
            'CUSTOS-Monitor-Setup-9.8.0-x64.exe' => 'https://downloads.example.test/wrong-version.exe',
            'CUSTOS-Monitor-Setup-9.9.0-arm64.exe' => 'https://downloads.example.test/wrong-architecture.exe',
            $name => $url,
        ];

        $managedConfig = TestEnv::dir() . '/config-windows.php';
        $config = ['installer_managed' => true] + (require self::$config);
        file_put_contents($managedConfig, '<?php return ' . var_export($config, true) . ';');
        $originalBase = self::$base;
        [$server, self::$base] = self::startWebServer($managedConfig);
        try {
            $settings->set('release_server', json_encode($release, JSON_THROW_ON_ERROR));
            [$status, $page] = $this->http('GET', '/updates');
            $this->assertSame(200, $status);
            $this->assertStringContainsString('Установщик Windows перезапустит службы панели.', $page);
            $this->assertStringContainsString('В комплекте 9.9.0 более ранняя версия 0.1.2', $page);
            $this->assertStringContainsString('В комплекте 9.9.0 — 19.8.7', $page);
            $document = new \DOMDocument();
            @$document->loadHTML('<?xml encoding="UTF-8">' . $page);
            $links = (new \DOMXPath($document))->query('//a[@class="button-link primary" and normalize-space(.)="Скачать установщик 9.9.0"]');
            $this->assertCount(1, $links);
            $this->assertSame($url, $links->item(0)->getAttribute('href'));
            $this->assertStringNotContainsString('action="/updates/site/install"', $page);

            unset($release['installers'][$name]);
            $settings->set('release_server', json_encode($release, JSON_THROW_ON_ERROR));
            [$status, $page] = $this->http('GET', '/updates');
            $this->assertSame(200, $status);
            $this->assertStringNotContainsString('Скачать установщик 9.9.0', $page);
            $this->assertStringNotContainsString('В комплекте 9.9.0', $page, 'no matching Setup');
            $this->assertStringNotContainsString('https://downloads.example.test/', $page);

            $version = \Custos\App::VERSION;
            $release['version'] = $version;
            $release['installers'] = ["CUSTOS-Monitor-Setup-$version-x64.exe" => 'https://downloads.example.test/current.exe'];
            $settings->set('release_server', json_encode($release, JSON_THROW_ON_ERROR));
            [$status, $page] = $this->http('GET', '/updates');
            $this->assertSame(200, $status);
            $this->assertStringNotContainsString("Скачать установщик $version", $page);
            $this->assertStringNotContainsString("В комплекте $version", $page, 'no newer release');
            $this->assertStringNotContainsString('https://downloads.example.test/current.exe', $page);
        } finally {
            self::$base = $originalBase;
            $settings->set('release_server', $original);
            proc_terminate($server);
            proc_close($server);
        }
    }

    #[Depends('testReleasesFromTheSite')]
    public function testPreviewReleaseChannel(): void
    {
        $this->assertSame(303, $this->post('/updates/releases/channel', ['releases_channel' => 'preview'])[0]);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('value="preview" selected', $updates);
        $this->assertStringContainsString('preview:9.10.0:preview', $updates);
        [, $live] = $this->http('GET', '/updates', null, ['X-Custos-Live: 1']);
        $this->assertMatchesRegularExpression('~data-part="components"[^>]*>.*?<strong>9\.10\.0</strong>.*?</details>~s', $live);
        $this->assertStringNotContainsString('В комплекте 9.9.0', $live, 'no stable inventory for the preview without one');
        $this->assertStringContainsString('preview:1.2.5:preview', $updates);
        $this->assertStringContainsString('action="/updates/releases/macos"', $updates);
        $this->assertStringContainsString('action="/updates/releases/legacy"', $updates);
        $this->assertStringNotContainsString('9.9.9', $updates, 'drafts stay excluded in Preview');

        $changed = 'Канал или доступный выпуск изменился.';
        $this->assertSame(303, $this->post('/updates/releases/linux', ['release_selection' => 'stable:1.2.3:stable'])[0]);
        $this->assertStringContainsString($changed, $this->http('GET', '/updates')[1]);
        $this->assertSame(303, $this->post('/updates/site/install', [])[0]);
        $this->assertStringContainsString($changed, $this->http('GET', '/updates')[1]);

        // Cron emits a preview notice, then a later pass disallows the queued preview after the channel changes.
        [$code, $output] = self::php(['bin/cron.php', '--verbose']);
        $this->assertSame(0, $code, $output);
        $this->assertStringContainsString('"site": "9.10.0"', $output);
        $this->assertSame(303, $this->post('/updates/releases/linux', ['release_selection' => 'preview:1.2.5:preview'])[0]);
        $this->assertStringContainsString('Программа 1.2.5 для Linux скачана', $this->http('GET', '/updates')[1]);
        $this->assertSame(303, $this->post('/updates/site/install', ['release_selection' => 'preview:9.10.0:preview'])[0]);
        $this->assertStringContainsString('Обновление до 9.10.0 ждёт запуска', $this->http('GET', '/updates')[1]);
        $this->assertSame(303, $this->post('/updates/releases/channel', ['releases_channel' => 'stable'])[0]);
        [$code, $output] = self::php(['bin/cron.php', '--verbose']);
        $this->assertSame(0, $code, $output);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Выбран стабильный канал выпусков GitHub.', $updates);
        $this->assertStringContainsString('Обновить панель до 9.9.0', $updates);
        $this->assertStringContainsString('action="/updates/releases/linux"', $updates, 'a stored but unassigned preview does not hide the stable ZIP');
        $this->assertStringNotContainsString('action="/updates/linux/1.2.5/current"', explode('id="saved-files"', $updates)[0]);
        $this->assertSame(303, $this->post('/updates/linux/1.2.5/current', [])[0]);
        $this->assertStringNotContainsString('action="/updates/releases/linux"', $this->http('GET', '/updates')[1], 'do not offer a downgrade');
        $this->assertStringNotContainsString('action="/updates/releases/macos"', $updates);
        $this->assertStringNotContainsString('action="/updates/releases/legacy"', $updates);
        $this->assertSame(303, $this->post('/updates/releases/linux', ['release_selection' => 'preview:1.2.5:preview'])[0]);
        $this->assertStringContainsString($changed, $this->http('GET', '/updates')[1]);

        $notices = $this->db()->all("SELECT params, read_at FROM notices WHERE kind = 'site.update' ORDER BY id");
        $this->assertSame(['9.9.0', '9.10.0'], array_map(fn(array $row) => json_decode($row['params'], true)['version'], $notices));
        $this->assertNull($notices[0]['read_at'], 'a stable notice stays unread');
        $this->assertNotNull($notices[1]['read_at'], 'a preview notice is settled');
        $this->assertSame(303, $this->post('/updates/linux/1.2.5/delete', [])[0]);
    }

    /** Stage 4 through the pages: icons, heat map, charts, storages, CSV, profile (English, dark), Zabbix and the wall. */
    #[Depends('testReleasesFromTheSite')]
    public function testAnalyticsProfileAndIntegrations(): void
    {
        foreach (['/favicon.svg' => '<svg', '/favicon.ico' => "\x00\x00\x01\x00", '/apple-touch-icon.png' => "\x89PNG"] as $path => $start) {
            [$status, $body] = $this->http('GET', $path);
            $this->assertSame(200, $status, $path);
            $this->assertStringStartsWith($start, $body, $path);
        }

        [$exit, $output] = $this->fakeAgent(['--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        $db = Db::connect(TestEnv::db());
        // The fake agent runs its first task on every pass: that task has the most runs.
        $task = $db->one('SELECT t.agent_id, t.id, t.name FROM tasks t JOIN runs r ON r.agent_id = t.agent_id AND r.task_id = t.id
                          WHERE t.deleted = 0 GROUP BY t.agent_id, t.id, t.name ORDER BY COUNT(*) DESC LIMIT 1');
        $taskUrl = "/agents/{$task['agent_id']}/tasks/{$task['id']}";

        [$status, $home] = $this->http('GET', '/');
        $this->assertSame(200, $status);
        $this->assertMatchesRegularExpression('~<link rel="icon" href="/favicon\.svg\?v=[0-9a-f]{12}"~', $home);
        $this->assertStringContainsString('class="heatmap"', $home);
        $this->assertStringContainsString('Результаты за 30 дней', $home);
        $this->assertStringContainsString('href="/runs?agent=' . $task['agent_id'] . '&amp;from=' . gmdate('Y-m-d') . '&amp;to=' . gmdate('Y-m-d') . '"', $home,
            'a cell of today leads to the runs of that day');

        $this->assertSame(303, $this->anonymous('GET', '/analytics')[0]);
        foreach (['calendar', 'planner', 'duration', 'protection', 'settings'] as $mode) {
            [$status, $report] = $this->http('GET', '/analytics?view=' . $mode);
            $this->assertSame(200, $status, $mode);
            $this->assertStringContainsString('Оптимизация', $report);
            $this->assertSame(in_array($mode, ['calendar', 'planner', 'duration'], true),
                str_contains($report, '<select name="group" data-autosubmit>'));
            $this->assertStringNotContainsString('name="alias"', $report, 'one host needs no manual grouping');
            $this->assertSame($mode === 'settings', str_contains($report, 'История изменений расписаний'));
        }
        $this->assertSame(400, $this->http('POST', '/analytics/settings', ['change' => 'window', 'from' => '23:00', 'to' => '06:00'])[0]);
        $this->assertSame(422, $this->post('/analytics/settings', ['change' => 'window', 'from' => '23:00', 'to' => '25:00'])[0]);
        $this->assertSame(303, $this->post('/analytics/settings', ['change' => 'window', 'from' => '23:00', 'to' => '06:45'])[0]);
        $this->assertStringContainsString('value="06:45"', $this->http('GET', '/analytics?view=calendar')[1]);
        $original = $db->value('SELECT data FROM tasks WHERE agent_id=? AND id=?', [$task['agent_id'], $task['id']]);
        $data = json_decode($original, true);
        $data['destinations'][] = ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//nas-alias/share'];
        $db->exec('UPDATE tasks SET data=? WHERE agent_id=? AND id=?', [json_encode($data), $task['agent_id'], $task['id']]);
        [, $report] = $this->http('GET', '/analytics?view=settings');
        $this->assertSame(1, preg_match('/name="key" value="([a-f0-9]{64})"/', $report, $location));
        $this->assertSame(303, $this->post('/analytics/settings', ['change' => 'alias', 'key' => $location[1], 'alias' => 'NAS <1>'])[0]);
        $this->assertStringContainsString('NAS &lt;1&gt;', $this->http('GET', '/analytics')[1]);
        $this->post('/analytics/settings', ['change' => 'alias', 'key' => $location[1], 'alias' => '']);

        $db->exec('UPDATE tasks SET data=? WHERE agent_id=? AND id=?', [$original, $task['agent_id'], $task['id']]);
        [, $page] = $this->http('GET', $taskUrl);
        $this->assertStringContainsString('src="/assets/vendor/chart.umd.min.js', $page);
        $this->assertSame(1, preg_match('#<script type="application/json" id="task-chart-data">(.*?)</script>#s', $page, $m));
        $chart = json_decode($m[1], true);
        $this->assertGreaterThanOrEqual(2, count($chart['runs']));
        $this->assertSame(count($chart['runs']), count($chart['source']));
        $this->assertStringStartsWith('/runs/', $chart['runs'][0]);

        [, $agent] = $this->http('GET', '/agents/' . $task['agent_id']);
        $this->assertStringContainsString('Хранилища', $agent, 'the fake agent sends an inventory after each run');
        $this->assertStringContainsString('class="storage', $agent);
        // The tile "Least free space" opens the machine page at that destination.
        $this->assertSame(1, preg_match('#<a class="tile" href="/agents/([0-9a-f-]{36})\#(storage-[0-9a-f-]{36}-[0-9a-f-]{36})">#', $home, $tile));
        $this->assertStringContainsString('id="' . $tile[2] . '"', $this->http('GET', '/agents/' . $tile[1])[1]);

        [$status, $csv, $headers] = $this->http('GET', '/runs/export?agent=' . $task['agent_id']);
        $this->assertSame(200, $status);
        $this->assertStringStartsWith('text/csv', $headers['content-type']);
        $this->assertStringContainsString('attachment', $headers['content-disposition']);
        $this->assertStringStartsWith("\u{FEFF}Машина;Задание;", $csv);
        $lines = explode("\r\n", trim($csv));
        $this->assertGreaterThanOrEqual(3, count($lines));
        $this->assertStringContainsString(';' . $task['name'] . ';', implode("\n", $lines));

        // A run with database dumps (client stage 2b) shows them.
        $runId = $db->value("SELECT id FROM runs WHERE agent_id = ? AND task_id = ? ORDER BY started_at DESC LIMIT 1", [$task['agent_id'], $task['id']]);
        $db->exec('UPDATE runs SET db_dumps = ? WHERE id = ?', [json_encode([
            ['engine' => 'mariadb', 'name' => 'shop', 'bytes' => 2048, 'ok' => true, 'error' => null],
            ['engine' => 'postgresql', 'name' => 'crm', 'bytes' => null, 'ok' => false, 'error' => 'connection refused'],
            ['engine' => 'mssql', 'name' => 'accounting', 'ok' => true],
            ['engine' => 'oracle', 'name' => 'SHOP', 'ok' => true],
            ['engine' => 'sqlite', 'name' => 'notes.db', 'ok' => true],
            ['engine' => 'firebird', 'name' => 'warehouse', 'ok' => true],
            ['engine' => 'mongodb', 'name' => 'posts', 'ok' => false, 'error' => 'connection refused'],
            ['engine' => 'future_provider', 'name' => 'app', 'ok' => true],
        ]), $runId]);
        [, $run] = $this->http('GET', "/runs/$runId");
        $this->assertStringContainsString('Резервные копии баз данных', $run);
        foreach (['MariaDB', 'PostgreSQL', 'Microsoft SQL Server', 'Oracle Database', 'SQLite', 'Firebird', 'MongoDB', 'future_provider'] as $label) {
            $this->assertStringContainsString("<td>$label</td>", $run);
        }
        $this->assertStringContainsString('connection refused', $run);

        // A historical run belongs to the task revision it used, even if the destination ID was kept.
        $definition = $db->one('SELECT revision,data FROM tasks WHERE agent_id=? AND id=?', [$task['agent_id'], $task['id']]);
        $db->exec("UPDATE tasks SET revision=revision+1, data=JSON_SET(data,'$.destinations[0].path','/moved-to-new-drive')
                   WHERE agent_id=? AND id=?", [$task['agent_id'], $task['id']]);
        [, $history] = $this->http('GET', "/runs/$runId");
        $this->assertStringNotContainsString('/moved-to-new-drive', $history);
        $oldPath = json_decode($definition['data'], true)['destinations'][0]['path'];
        $this->assertStringContainsString($oldPath, $history);
        $db->exec('UPDATE tasks SET revision=?, data=? WHERE agent_id=? AND id=?',
            [$definition['revision'], $definition['data'], $task['agent_id'], $task['id']]);

        // The user menu (no profile page any more): English and the dark theme for this user only, back to the same page.
        [$status, , $headers] = $this->http('GET', '/profile');
        $this->assertSame(303, $status);
        [, $home] = $this->http('GET', '/');
        $this->assertStringContainsString('class="dropdown user-menu"', $home);
        $this->assertStringContainsString('Как на сайте (Русский)', $home);
        $this->assertStringContainsString('id="password-dialog"', $home);
        [$status, , $headers] = $this->post('/profile', ['language' => 'en', 'theme' => 'dark', 'back' => '/runs?status=error']);
        $this->assertSame(303, $status);
        $this->assertStringEndsWith('/runs?status=error', $headers['location']);
        [, $home, $headers] = $this->http('GET', '/');
        $this->assertStringContainsString('<html lang="en" data-theme="dark"', $home);
        $this->assertSame('en', $headers['content-language']);
        $this->assertStringContainsString('CUSTOS Control Panel', $home);
        $this->assertStringContainsString('Results for 30 days', $home);
        $settings = new Settings($this->db());
        $settings->set('sevenzip_check_error', 'cURL 6: Could not resolve host: api.github.com');
        try {
            [, $diagnostic] = $this->http('GET', '/updates', null, ['X-Custos-Live: 1']);
            $this->assertStringContainsString('Check DNS and access to GitHub on that server.', $diagnostic);
            $this->assertStringContainsString('The next automatic check will run no earlier than', $diagnostic);
            $this->assertStringNotContainsString('Could not resolve host', $diagnostic);
        } finally {
            $settings->set('sevenzip_check_error', '');
        }
        [, $fresh] = $this->http('GET', '/updates', null, ['X-Custos-Live: 1']);
        $this->assertStringContainsString('data-part="sevenzip-check"', $fresh);
        $this->assertStringNotContainsString('Check DNS and access to GitHub', $fresh);
        $this->assertStringNotContainsString('The next automatic check will run no earlier than', $fresh);
        $this->assertMatchesRegularExpression('/name="theme" value="dark" aria-pressed="true"/', $home);
        // The colour scheme: a form sends only it, the theme and language stay; an unknown one is the base scheme.
        $this->assertMatchesRegularExpression('/name="color" value="neutral" aria-pressed="true"/', $home);
        $this->post('/profile', ['color' => 'sepia', 'back' => '/']);
        [, $home] = $this->http('GET', '/');
        $this->assertStringContainsString('<html lang="en" data-theme="dark" data-color="sepia">', $home);
        $this->assertMatchesRegularExpression('/name="color" value="sepia" aria-pressed="true"/', $home);
        $this->post('/profile', ['theme' => 'light']);
        $this->assertStringContainsString('<html lang="en" data-theme="light" data-color="sepia">', $this->http('GET', '/')[1]);
        $this->post('/profile', ['color' => 'pink']);
        $this->assertStringContainsString('<html lang="en" data-theme="light">', $this->http('GET', '/')[1]);
        // Another host is never a way back.
        [, , $headers] = $this->post('/profile', ['language' => 'en', 'theme' => 'dark', 'back' => '//evil.example/']);
        $this->assertStringNotContainsString('evil', $headers['location']);
        $this->post('/profile/password', ['current' => 'wrong', 'password' => 'another-password-1', 'repeat' => 'another-password-1', 'back' => '/agents']);
        $this->assertStringContainsString('The current password is wrong.', $this->http('GET', '/agents')[1]);
        $this->post('/profile/password', ['current' => self::PASSWORD, 'password' => 'another-password-1', 'repeat' => 'other']);
        $this->assertStringContainsString('The new password and its repeat do not match.', $this->http('GET', '/')[1]);
        $this->post('/profile', ['language' => '', 'theme' => 'auto']);
        [, $home] = $this->http('GET', '/');
        $this->assertStringContainsString('<html lang="ru">', $home);

        // Zabbix and the wall screen.
        [$status, $integrations] = $this->http('GET', '/settings/integrations');
        $this->assertSame(200, $status);
        $this->assertSame(1, preg_match('/id="zabbix-token"[^>]*value="([0-9a-f]{48})"/', $integrations, $zabbix));
        $this->assertSame(1, preg_match('#id="wall-url"[^>]*value="http://custos\.test/wall\?token=([0-9a-f]{48})"#', $integrations, $wall));
        [$status, $yaml, $headers] = $this->http('GET', '/settings/integrations/zabbix-template');
        $this->assertSame(200, $status);
        $this->assertStringContainsString("template: 'CUSTOS by HTTP'", $yaml);
        $this->assertStringContainsString('custos_template.yaml', $headers['content-disposition']);

        $jar = self::$cookies;
        self::$cookies = TestEnv::dir() . '/cookies-wall.txt';
        try {
            [$status, $json] = $this->http('GET', '/api/zabbix/status?token=' . $zabbix[1]);
            $this->assertSame(200, $status, $json);
            $this->assertSame(1, json_decode($json, true)['summary']['agents']);
            [$status, $json] = $this->http('GET', '/api/zabbix/discovery/tasks?token=' . $zabbix[1]);
            $this->assertStringContainsString('"{#TASK}":"' . $task['name'] . '"', $json);
            [$status, $json] = $this->http('GET', '/api/health');
            $this->assertSame('ok', json_decode($json, true)['db']);
            [$status, $wallPage] = $this->http('GET', '/wall?token=' . $wall[1]);
            $this->assertSame(200, $status);
            $this->assertStringContainsString('<small> / 1</small>', $wallPage, 'one machine on the wall');
            $this->assertStringContainsString('src="/assets/app.js', $wallPage);
        } finally {
            self::$cookies = $jar;
        }

        [$status] = $this->post('/settings/integrations/wall-token', []);
        $this->assertSame(303, $status);
        [, $integrations] = $this->http('GET', '/settings/integrations');
        preg_match('#/wall\?token=([0-9a-f]{48})#', $integrations, $newWall);
        $this->assertNotSame($wall[1], $newWall[1]);
        self::$cookies = TestEnv::dir() . '/cookies-wall.txt';
        try {
            $this->assertSame(403, $this->http('GET', '/wall?token=' . $wall[1])[0], 'the old link stops working');
            $this->assertSame(200, $this->http('GET', '/wall?token=' . $newWall[1])[0]);
        } finally {
            self::$cookies = $jar;
        }
        [, $audit] = $this->http('GET', '/audit');
        $this->assertStringContainsString('сгенерирован новый токен', $audit);
        $this->assertStringNotContainsString($newWall[1], $audit, 'tokens never go into the audit log');
    }

    #[Depends('testInstallAndStart')]
    public function testCron(): void
    {
        [$code, $output] = self::php(['bin/cron.php']);
        $this->assertSame(0, $code, $output);
        [, $settings] = $this->http('GET', '/settings');
        $this->assertStringContainsString('connection-string', $settings);
    }

    /**
     * A machine with the edition for Windows 7 and 8.1 (A.3, A.4, A.10): marked as such, no cloud drives in its task
     * editor, no 7-Zip from the site, and only the update packages of its edition. Last, as it adds a machine.
     */
    #[Depends('testManagementFromTheSite')]
    public function testMachineWithTheEditionForWindows7(): void
    {
        [$exit, $output] = $this->fakeAgent(['--name=WIN7-PC', '--legacy', '--connect=' . $this->connectionString(), '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        [, $agents] = $this->http('GET', '/agents');
        $this->assertSame(1, preg_match('#/agents/([0-9a-f-]{36})/approve#', $agents, $id));
        $agentUrl = "/agents/{$id[1]}";
        $this->post("$agentUrl/approve", ['back' => 'list']);
        [$exit, $output] = $this->fakeAgent(['--name=WIN7-PC', '--legacy', '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);

        [, $page] = $this->http('GET', $agentUrl);
        $this->assertStringContainsString('CUSTOS 1.0.0 (Legacy)', $page);
        $this->assertStringContainsString('>Legacy</span>', $page);
        $this->assertStringNotContainsString('Доступен 7-Zip', $page, 'the site keeps 7-Zip 24.10, but not for this machine');
        [$status, $editor] = $this->http('GET', "$agentUrl/tasks/new");
        $this->assertSame(200, $status);
        $this->assertStringNotContainsString('value="gdrive"', $editor, 'no cloud drives offered');
        $this->assertStringContainsString('value="sftp"', $editor);
        $copy = \Custos\Domain\TaskForm::defaults();
        $copy['db_servers'] = [['engine' => 'sqlite', 'database_path' => 'C:\\Data\\notes.db']];
        [$status] = $this->post("$agentUrl/tasks/new", ['_base' => TasksController::encodeBase($copy)]);
        $this->assertSame(303, $status);
        $this->assertStringContainsString('CUSTOS Legacy поддерживает только MySQL, MariaDB и PostgreSQL.', $this->http('GET', $agentUrl)[1]);
        [, $standard] = $this->http('GET', '/agents');
        $this->assertSame(1, preg_match('#href="(/agents/[0-9a-f-]{36})"[^>]*>WEB-PC-01<#', $standard, $other), $standard);
        $this->assertStringContainsString('value="gdrive"', $this->http('GET', "$other[1]/tasks/new")[1], 'the standard machine has them');

        // A legacy package goes to its own section and only to this machine; 7-Zip is not sent to it.
        $package = TestEnv::dir() . '/custos-legacy-1.0.1.zip';
        [$code, $output] = self::php(['tools/make-update-package.php', '--version=1.0.1', '--edition=legacy', '--out=' . $package]);
        $this->assertSame(0, $code, $output);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('data-package="legacy"', $updates);
        preg_match('/name="_csrf" value="([0-9a-f]+)"/', $updates, $csrf);
        [$status] = $this->http('POST', '/updates/upload', ['_csrf' => $csrf[1], 'package' => new \CURLFile($package, 'application/zip', 'custos-legacy-1.0.1.zip')]);
        $this->assertSame(303, $status);
        $this->assertStringContainsString('Пакет CUSTOS Legacy 1.0.1 загружен.', $this->http('GET', '/updates')[1]);
        [$status] = $this->post('/updates/legacy/1.0.1/current', []);
        $this->assertSame(303, $status);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('name="kind" value="custos">Обновить CUSTOS</button>', $updates);
        $fields = self::withValues(self::formFields($updates, '/updates/install'), ['agent_ids[]' => $id[1], 'kind' => '7zip']);
        $this->http('POST', '/updates/install', self::encode($fields));
        $this->assertStringContainsString('Ни одной выбранной машине нельзя отправить 7-Zip', $this->http('GET', '/updates')[1]);
        $fields = self::withValues(self::formFields($this->http('GET', '/updates')[1], '/updates/install'), ['agent_ids[]' => $id[1], 'kind' => 'legacy']);
        $this->http('POST', '/updates/install', self::encode($fields));
        $this->assertStringContainsString('Обновление до 1.0.1 отправлено машинам: 1.', $this->http('GET', '/updates')[1]);
        [$exit, $output] = $this->fakeAgent(['--name=WIN7-PC', '--legacy', '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        $this->assertStringContainsString('CUSTOS 1.0.1 installed', $output);
    }

    /**
     * A Mac (CUSTOS for macOS, A.3, A.4, A.10): marked macOS, an APFS snapshot and Mac paths in its task editor, no
     * 7-Zip from the site, and only the update packages of its edition. After the machine for Windows 7.
     */
    #[Depends('testMachineWithTheEditionForWindows7')]
    public function testMachineWithCustosForMac(): void
    {
        [$exit, $output] = $this->fakeAgent(['--name=MAC-MINI', '--mac', '--connect=' . $this->connectionString(), '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        [, $agents] = $this->http('GET', '/agents');
        $this->assertSame(1, preg_match('#/agents/([0-9a-f-]{36})/approve#', $agents, $id));
        $agentUrl = "/agents/{$id[1]}";
        $this->post("$agentUrl/approve", ['back' => 'list']);
        [$exit, $output] = $this->fakeAgent(['--name=MAC-MINI', '--mac', '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);

        [, $page] = $this->http('GET', $agentUrl);
        $this->assertStringContainsString('CUSTOS 1.0.0 для macOS', $page);
        $this->assertStringContainsString('снимок APFS вместо VSS', $page);
        $this->assertStringNotContainsString('Доступен 7-Zip', $page, 'the site keeps 7-Zip 24.10, but not for a Mac');
        [$status, $editor] = $this->http('GET', "$agentUrl/tasks/new");
        $this->assertSame(200, $status);
        $this->assertStringContainsString('снимок APFS для открытых файлов', $editor);
        $this->assertStringContainsString('/Users/Shared/Data', $editor);
        $this->assertStringContainsString('value="gdrive"', $editor, 'a Mac has cloud drives');

        $package = TestEnv::dir() . '/custos-macos-1.0.1.zip';
        [$code, $output] = self::php(['tools/make-update-package.php', '--version=1.0.1', '--edition=macos', '--out=' . $package]);
        $this->assertSame(0, $code, $output);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('data-package="macos"', $updates);
        $this->assertStringContainsString('встроен в программу', $updates);
        preg_match('/name="_csrf" value="([0-9a-f]+)"/', $updates, $csrf);
        [$status] = $this->http('POST', '/updates/upload', ['_csrf' => $csrf[1], 'package' => new \CURLFile($package, 'application/zip', 'custos-macos-1.0.1.zip')]);
        $this->assertSame(303, $status);
        $this->assertStringContainsString('Пакет 1.0.1 для macOS загружен.', $this->http('GET', '/updates')[1]);
        [$status] = $this->post('/updates/macos/1.0.1/current', []);
        $this->assertSame(303, $status);
        [, $updates] = $this->http('GET', '/updates');
        $this->assertStringContainsString('name="kind" value="custos">Обновить CUSTOS</button>', $updates);
        $fields = self::withValues(self::formFields($updates, '/updates/install'), ['agent_ids[]' => $id[1], 'kind' => '7zip']);
        $this->http('POST', '/updates/install', self::encode($fields));
        $this->assertStringContainsString('Ни одной выбранной машине нельзя отправить 7-Zip', $this->http('GET', '/updates')[1]);
        $fields = self::withValues(self::formFields($this->http('GET', '/updates')[1], '/updates/install'), ['agent_ids[]' => $id[1], 'kind' => 'macos']);
        $this->http('POST', '/updates/install', self::encode($fields));
        $this->assertStringContainsString('Обновление до 1.0.1 отправлено машинам: 1.', $this->http('GET', '/updates')[1]);
        [$exit, $output] = $this->fakeAgent(['--name=MAC-MINI', '--mac', '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        $this->assertStringContainsString('CUSTOS 1.0.1 installed', $output);
        $this->assertStringContainsString('macOS', $this->http('GET', '/')[1], 'the dashboard marks the Mac version');
    }

    /**
     * A Linux server: the page Install gives a command made from the registration key; the script it fetches from the
     * site downloads the archive of the current package for Linux, checks it and runs its install.sh with the
     * connection string. Then the fake agent of a Linux server reports a volume group without room for snapshots.
     */
    #[Depends('testMachineWithCustosForMac')]
    public function testServerWithCustosForLinux(): void
    {
        [$status, $install] = $this->http('GET', '/install');
        $this->assertSame(200, $status);
        $this->assertStringContainsString('data-nav="install" class="nav-item active"', $install);
        $this->assertStringContainsString('value="' . htmlspecialchars($this->connectionString()) . '"', $install);
        $this->assertStringContainsString('Linux Desktop', $install);
        $this->assertStringNotContainsString('id="install-curl"', $install);
        $this->assertStringContainsString('href="/install"', $this->http('GET', '/agents')[1], 'Machines: Add a machine');
        $headless = $this->http('GET', '/install?tab=linux')[1];
        $this->assertStringContainsString('На сайте ещё нет CUSTOS для Linux', $headless);
        $this->assertStringNotContainsString('id="install-curl"', $headless, 'a missing package has a recovery action instead of a dead command');
        $settings = new Settings($this->db());
        $token = \Custos\Domain\Install::token($settings->get('registration_key'));
        $scriptUrl = "http://custos.test/install/linux/$token";
        $path = "/install/linux/$token";

        // No login, no session: the script says there is nothing to install yet.
        $curl = fn(string $url, string $method = 'GET') => $this->anonymous($method, $url);
        [$status, $script, $headers] = $curl($path);
        $this->assertSame(200, $status);
        $this->assertStringContainsString('no CUSTOS for Linux yet', $script);
        $this->assertStringStartsWith('#!/bin/bash', $script);
        $this->assertSame('no-store', $headers['cache-control']);
        $this->assertSame(404, $curl('/install/linux/' . str_repeat('0', 32))[0], 'a wrong token is no address');
        $this->assertSame(404, $curl("$path/x64")[0], 'no package, no archive');
        $this->assertSame(405, $curl($path, 'POST')[0]);

        // The package for Linux, not current yet: the newest one is installed.
        $package = TestEnv::dir() . '/custos-linux-1.0.1.zip';
        [$code, $output] = self::php(['tools/make-update-package.php', '--version=1.0.1', '--edition=linux', '--out=' . $package]);
        $this->assertSame(0, $code, $output);
        [, $updates] = $this->http('GET', '/updates');
        preg_match('/name="_csrf" value="([0-9a-f]+)"/', $updates, $csrf);
        [$status] = $this->http('POST', '/updates/upload', ['_csrf' => $csrf[1], 'package' => new \CURLFile($package, 'application/zip', 'custos-linux-1.0.1.zip')]);
        $this->assertSame(303, $status);
        $this->assertStringContainsString('Пакет 1.0.1 для Linux загружен.', $this->http('GET', '/updates')[1]);
        $headless = $this->http('GET', '/install?tab=linux')[1];
        $this->assertStringContainsString("curl -fsSL &#039;$scriptUrl&#039; | sudo bash", $headless);
        $this->assertStringContainsString("wget -qO- &#039;$scriptUrl&#039; | sudo bash", $headless);
        $this->assertStringContainsString('Будет установлена версия 1.0.1, самая новая на сайте', $this->http('GET', '/install?tab=linux')[1]);

        [$status, $script] = $curl($path);
        $this->assertSame(200, $status);
        $zip = \Custos\Infra\ZipReader::open($package);
        $archive = (string) $zip->read('custos-linux-x64.tar.gz');
        $this->assertStringContainsString("local token='$token'", $script);
        $this->assertStringContainsString("local version='1.0.1'", $script);
        $this->assertStringContainsString("local sha_x64='" . hash('sha256', $archive) . "'", $script);
        $this->assertStringContainsString("local line='" . $this->connectionString() . "'", $script);
        [$status, $body, $headers] = $curl("$path/x64");
        $this->assertSame(200, $status);
        $this->assertSame($archive, $body, 'the archive of the package, as it is');
        $this->assertSame('application/gzip', $headers['content-type']);
        $this->assertSame((string) strlen($archive), $headers['content-length']);
        $this->assertSame((string) $zip->read('custos-linux-arm64.tar.gz'), $curl("$path/arm64")[1]);
        $this->assertSame($archive, $curl("$path/custos-linux-x64.tar.gz")[1], 'the original URL still works when routed to PHP');

        // The script itself, run by bash: as root (a fake id), downloading from the site under test (curl is told
        // the address of custos.test), the archive's install.sh writes the arguments it got.
        $bin = TestEnv::dir() . '/install-bin';
        @mkdir($bin);
        file_put_contents("$bin/id", "#!/bin/sh\n[ \"\$1\" = -u ] && echo 0 || exec /usr/bin/id \"\$@\"\n");
        file_put_contents("$bin/curl", "#!/bin/bash\nargs=()\nfor a in \"\$@\"; do\n"
            . "  [[ \$a != http://*.tar.gz ]] || exit 22\n"  // A static-file rule in nginx keeps these URLs out of PHP.
            . "  args+=(\"\${a/http*:\\/\\/custos.test/\$TEST_SITE}\")\ndone\n"
            . "\"\$REAL_CURL\" --noproxy '*' \"\${args[@]}\" || exit \$?\n"
            . "[ -z \"\${DAMAGE:-}\" ] || for a in \"\$@\"; do [ \"\$prev\" = -o ] && printf x >> \"\$a\"; prev=\$a; done\n");
        chmod("$bin/id", 0755);
        chmod("$bin/curl", 0755);
        file_put_contents("$bin/script.sh", $script);
        $log = TestEnv::dir() . '/install-args.txt';
        $run = function (array $env, array $args = []) use ($bin, $log): array {
            @unlink($log);
            $process = proc_open(['bash', "$bin/script.sh", ...$args], [0 => ['pipe', 'r'], 1 => ['pipe', 'w'], 2 => ['redirect', 1]], $pipes, $bin, $env + [
                'PATH' => "$bin:" . getenv('PATH'), 'REAL_CURL' => trim((string) shell_exec('command -v curl')), 'TEST_SITE' => self::$base,
                'CUSTOS_FAKE_INSTALL_LOG' => $log, 'LANG' => 'C', 'HOME' => $bin,
            ]);
            fclose($pipes[0]);
            $output = (string) stream_get_contents($pipes[1]);
            fclose($pipes[1]);
            return [proc_close($process), $output];
        };
        [$exit, $output] = $run([]);
        $this->assertSame(0, $exit, $output);
        $this->assertMatchesRegularExpression('/Downloading CUSTOS 1\.0\.1 for Linux \((x64|arm64)\) from http:\/\/custos\.test/', $output);
        $this->assertMatchesRegularExpression('/fake CUSTOS 1\.0\.1 \((x64|arm64)\) installed/', $output);
        $this->assertStringContainsString('A new machine waits for approval on the site: http://custos.test/agents', $output);
        $args = file($log, FILE_IGNORE_NEW_LINES);
        $this->assertCount(3, $args, $output);
        $this->assertSame('--archive', $args[0]);
        $this->assertStringEndsWith('/custos.tar.gz', $args[1]);
        $this->assertFileDoesNotExist($args[1], 'the download is removed afterwards');
        $this->assertSame($this->connectionString(), $args[2]);
        [$exit, $output] = $run(['DAMAGE' => '1']);
        $this->assertSame(1, $exit, $output);
        $this->assertStringContainsString('the downloaded program is damaged', $output);
        $this->assertFileDoesNotExist($log, 'a damaged program is never run');

        // Upgrade the panel first. Even on HTTPS the old ZIP must keep working without workspace flags.
        $https = new \Custos\App(\Custos\Infra\Config::fromArray(['url' => 'https://custos.test'] + TestEnv::config(), dirname(__DIR__, 2)));
        $request = new Request('GET', '/install?tab=linux', https: true, query: ['tab' => 'linux']);
        $controller = new InstallController($https, $request, null, new View($https, $request, null));
        $old = $controller->index()->content();
        $this->assertStringContainsString('id="install-curl"', $old);
        $this->assertStringContainsString('id="install-wget"', $old);
        $this->assertStringContainsString($https->lang()->get('workspace.install_update'), $old);
        $this->assertStringNotContainsString('id="install-workspace"', $old);
        $this->assertStringNotContainsString('--workspace-', $old);
        file_put_contents("$bin/script.sh", $https->install()->script());
        [$exit, $output] = $run([], ['--workspace-off']);
        $this->assertSame(1, $exit);
        $this->assertStringContainsString('the selected Linux package', $output);
        $this->assertFileDoesNotExist($log, 'a stale command cannot accidentally install without revoking access');

        $next = TestEnv::dir() . '/custos-linux-1.0.2.zip';
        [$code, $output] = self::php(['tools/make-update-package.php', '--version=1.0.2', '--edition=linux', '--workspace-install=1', '--out=' . $next]);
        $this->assertSame(0, $code, $output);
        $https->packages()->addAgent($next, 'admin');
        $supported = $controller->index()->content();
        $this->assertStringContainsString('id="install-workspace"', $supported);
        $this->assertStringContainsString('--workspace-root', $supported);
        $this->assertStringNotContainsString('id="install-workspace"', $this->http('GET', '/install?tab=linux')[1], 'still hidden over HTTP');
        file_put_contents("$bin/script.sh", $https->install()->script());
        foreach ([['--workspace-root', "/srv/it's here", '--workspace-helper', '--workspace-database', '--workspace-cloud'], ['--workspace-off']] as $flags) {
            [$exit, $output] = $run([], $flags);
            $this->assertSame(0, $exit, $output);
            $this->assertSame($flags, array_slice(file($log, FILE_IGNORE_NEW_LINES), 3));
        }

        // Current: the page says so. The Linux server registers, is approved and sends its snapshots.
        $this->assertSame(303, $this->post('/updates/linux/1.0.1/current', [])[0]);
        $this->assertStringNotContainsString('id="install-workspace"', $controller->index()->content(), 'current beats the newer stored ZIP');
        $this->assertTrue($https->packages()->delete('linux', '1.0.2'));
        $this->assertStringContainsString('Будет установлена версия 1.0.1, текущая для Linux', $this->http('GET', '/install?tab=linux')[1]);
        [$exit, $output] = $this->fakeAgent(['--name=WEB-SRV', '--linux', '--connect=' . $this->connectionString(), '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        [, $agents] = $this->http('GET', '/agents');
        $this->assertSame(1, preg_match('#/agents/([0-9a-f-]{36})/approve#', $agents, $id));
        $agentUrl = "/agents/{$id[1]}";
        $this->post("$agentUrl/approve", ['back' => 'list']);
        [$exit, $output] = $this->fakeAgent(['--name=WEB-SRV', '--linux', '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);

        [, $page] = $this->http('GET', $agentUrl);
        $this->assertStringContainsString('для Linux', $page);
        $this->assertStringContainsString('Обновите Linux-агент, чтобы использовать облачные диски.', $page);
        $this->assertStringContainsString('Снимки дисков', $page);
        $this->assertStringContainsString('В группе томов ubuntu-vg нет свободного места', $page);
        $this->assertStringContainsString('value="pvcreate /dev/sdX &amp;&amp; vgextend ubuntu-vg /dev/sdX"', $page);
        $this->assertStringNotContainsString('Доступен 7-Zip', $page);
        $open = fn() => (int) $this->db()->value("SELECT COUNT(*) FROM problems WHERE agent_id = ? AND kind = 'snapshot' AND closed_at IS NULL", [$id[1]]);
        $this->db()->exec("UPDATE agents SET snapshots=JSON_ARRAY_APPEND(snapshots, '$',
            JSON_OBJECT('method','btrfs','state','unsupported','mount','/data','detail','Nested <subvolume> skipped'),
            '$',JSON_OBJECT('method','zfs','state','unsupported','mount','/pool','detail','Unexpected ZFS mount')) WHERE id=?", [$id[1]]);
        [, $volumes] = $this->http('GET', $agentUrl);
        $this->assertStringContainsString('Nested &lt;subvolume&gt; skipped', $volumes);
        $this->assertStringContainsString('Unexpected ZFS mount', $volumes);
        $this->assertSame(4, $open(), 'one problem for each task on the volume');
        $this->assertStringContainsString('Снимок тома / не делается: в группе томов ubuntu-vg нет свободного места', $this->http('GET', '/problems')[1]);

        [, $editor] = $this->http('GET', "$agentUrl/tasks/new");
        $this->assertStringContainsString('снимок тома (LVM, btrfs, ZFS) для открытых файлов', $editor);
        $this->assertStringContainsString('сохранять владельцев и права', $editor);
        $this->assertStringContainsString('/var/www', $editor);
        $this->assertStringNotContainsString('value="gdrive"', $editor, 'no cloud drives until the Linux agent reports support');
        $this->db()->exec("UPDATE agents SET cloud_destinations = 1 WHERE id = ?", [$id[1]]);
        [, $cloudPage] = $this->http('GET', $agentUrl);
        $this->assertStringContainsString('sudo custos cloud login', $cloudPage);
        $this->assertStringNotContainsString('Обновите Linux-агент, чтобы использовать облачные диски.', $cloudPage);
        $cloudEditor = $this->http('GET', "$agentUrl/tasks/new")[1];
        foreach (['gdrive', 'yadisk', 'dropbox'] as $provider) {
            $this->assertStringContainsString('value="' . $provider . '"', $cloudEditor);
        }
        $this->assertStringContainsString('sudo custos cloud login', $cloudEditor);
        [, $settings] = $this->http('GET', "$agentUrl/settings");
        $this->assertStringNotContainsString('Значок в трее', $settings, 'a server has no tray');

        // A disk added to the group: the agent says the volume is fine, and the problems close.
        [$exit, $output] = $this->fakeAgent(['--name=WEB-SRV', '--linux', '--snapshot=ok', '--result=success', '--skip-schedule']);
        $this->assertSame(0, $exit, $output);
        $this->assertStringNotContainsString('value="gdrive"', $this->http('GET', "$agentUrl/tasks/new")[1], 'older Linux heartbeat clears support');
        $this->assertSame(0, $open());
        $this->assertSame(4, (int) $this->db()->value("SELECT COUNT(*) FROM problems WHERE agent_id = ? AND kind = 'snapshot' AND closed_by = 'snapshot_ok'", [$id[1]]));

        // A new registration key: the old command stops working, the page shows a new one.
        $this->assertSame(303, $this->post('/settings/registration-key', [])[0]);
        $this->assertSame(404, $curl($path)[0]);
        $this->assertSame(1, preg_match('#/install/linux/([0-9a-f]{32})#', $this->http('GET', '/install?tab=linux')[1], $m));
        $this->assertNotSame($token, $m[1]);
        $this->assertSame(200, $curl("/install/linux/{$m[1]}")[0]);
    }

    // ---- helpers ----

    private function settings(array $overrides): array
    {
        return $overrides + ['server_name' => 'CUSTOS', 'heartbeat_interval_s' => '60', 'offline_after_min' => '60', 'ip_allow_site' => '', 'ip_allow_agents' => ''];
    }

    /** Makes the login of this cookie jar look idle for so many seconds (moves last_activity in its session file). */
    private function idle(int $seconds): void
    {
        preg_match('/\tCUSTOSSID\t(\S+)/', (string) file_get_contents(self::$cookies), $m);
        $file = TestEnv::dir() . '/var/sessions/sess_' . ($m[1] ?? 'none');
        $data = (string) file_get_contents($file);
        $this->assertMatchesRegularExpression('/last_activity\|i:\d+;/', $data);
        file_put_contents($file, preg_replace('/last_activity\|i:\d+;/', 'last_activity|i:' . (time() - $seconds) . ';', $data));
    }

    #[Depends('testServerWithCustosForLinux')]
    public function testRestoreBackupFilesFromAnApprovedLinuxTask(): void
    {
        $client = new AgentClient(self::$base, TestEnv::agentKey(9));
        $code = explode('#', $this->connectionString(), 2)[1];
        $registrationInfo = [
            'hostname' => 'RESTORE-LINUX', 'machine_guid' => Crypto::uuid4(), 'os' => 'Linux', 'agent_version' => '1.4.0',
            'edition' => 'linux', 'remote_restore' => true, 'time_zone' => 'UTC',
        ];
        $registration = $client->register($code, $registrationInfo);
        $this->assertTrue($registration['ok'], $registration['reason']);
        $agent = $client->agentId;
        $task = Crypto::uuid4();
        $otherTask = Crypto::uuid4();
        $destination = Crypto::uuid4();
        $otherDestination = Crypto::uuid4();
        $run = Crypto::uuid4();
        $taskUrl = "/agents/$agent/tasks/$task";
        $url = "$taskUrl/backup-restore";
        $this->assertSame(404, $this->http('GET', $url)[0]);
        $this->assertSame(303, $this->post("/agents/$agent/approve", [])[0]);

        $beat = ['agent_version' => '1.4.0', 'edition' => 'linux', 'time_zone' => 'UTC', 'state' => 'idle', 'queue' => [],
            'config_revision' => 1];
        $heartbeat = fn(bool $capable = true) => $client->call('POST', 'agent/heartbeat', $beat + ($capable ? ['remote_restore' => true] : []));
        $result = function (array $command, array $restore) use ($client): void {
            $reply = $client->call('POST', 'agent/commands/' . $command['id'] . '/result', ['status' => 'done', 'restore' => $restore]);
            $this->assertSame(200, $reply->status, $reply->body);
        };
        $this->assertSame(200, $heartbeat(false)->status, 'an older agent omits remote_restore');
        $definition = ['name' => 'Restore fixture', 'enabled' => true, 'revision' => 1, 'updated_at' => '2026-11-21T08:00:00Z',
            'updated_by' => 'local:test', 'backup_type' => 'full', 'schedule' => ['type' => 'daily', 'times' => ['07:00']],
            'destinations' => [['id' => $destination, 'kind' => 'local', 'path' => '/private/backup'],
                ['id' => $otherDestination, 'kind' => 'local', 'path' => '/private/second']]];
        $config = $client->call('POST', 'agent/config', ['config_revision' => 1, 'changed' => [], 'settings' => [], 'credentials' => [],
            'tasks' => [['id' => $task] + $definition, ['id' => $otherTask] + $definition], 'deleted_task_ids' => [], 'overwritten' => []]);
        $this->assertSame(200, $config->status, $config->body);
        $this->assertSame(404, $this->http('GET', $url)[0]);
        $this->assertStringNotContainsString($url, $this->http('GET', $taskUrl)[1]);
        $this->assertStringNotContainsString($url, $this->http('GET', '/tasks')[1]);
        $this->assertSame(200, $heartbeat()->status);
        $this->assertStringContainsString($url, $this->http('GET', $taskUrl)[1]);
        $this->assertStringContainsString($url, $this->http('GET', '/tasks')[1]);
        $this->assertStringContainsString("href=\"/agents/$agent/tasks/$otherTask\"", $this->http('GET', $taskUrl)[1]);
        $this->assertSame(303, $this->anonymous('GET', $url)[0]);
        $this->assertSame(400, $this->http('POST', "$url/list", [])[0]);
        $this->assertSame(303, $this->post("$url/list", [])[0]);
        $list = $heartbeat()->data()['commands'][0];
        $this->assertSame(['restore.list', ['task_id' => $task]], [$list['kind'], $list['payload']]);

        $set = ['set_run_id' => $run, 'destination_id' => $destination, 'name' => 'Backup <fixture>',
            'started_at' => '2026-11-21T08:00:00Z', 'backup_type' => 'full', 'storage' => 'zip', 'parts' => 1, 'bytes' => 4096];
        $result($list, ['sets' => [['incomplete' => true] + $set, ['destination_id' => $otherDestination] + $set],
            'partial' => false, 'truncated' => false]);
        [, $page] = $this->http('GET', $url);
        $this->assertStringContainsString('В списке есть неполные копии', $page);
        $this->assertStringContainsString('value="' . "$run:$destination" . '">' . 'Неполная копия', $page);
        $this->assertStringNotContainsString('value="' . "$run:$otherDestination" . '">' . 'Неполная копия', $page);
        $this->assertStringContainsString('Backup &lt;fixture&gt;', $page);
        $this->assertStringNotContainsString('/private/', $page);
        $this->post("$url/start", ['list_id' => $list['id'], 'set' => "$run:" . Crypto::uuid4()]);
        $this->post("/agents/$agent/tasks/$otherTask/backup-restore/start", ['list_id' => $list['id'], 'set' => "$run:$destination"]);
        $this->assertSame([], $heartbeat()->data()['commands']);

        $this->assertSame(303, $this->post("$url/start", ['list_id' => $list['id'], 'set' => "$run:$otherDestination",
            'target_folder' => '/ignored', 'password' => 'ignored'])[0]);
        $this->post("$url/start", ['list_id' => $list['id'], 'set' => "$run:$destination"]);
        $starts = $heartbeat()->data()['commands'];
        $this->assertCount(1, $starts, 'a pending start prevents another start for the same task');
        $start = $starts[0];
        $this->assertSame(['restore.start', ['task_id' => $task, 'set_run_id' => $run, 'destination_id' => $otherDestination]], [$start['kind'], $start['payload']]);
        [, $delivered] = $this->http('GET', $url);
        $this->assertStringNotContainsString('action="' . $url . '/status"', $delivered);
        $this->assertStringNotContainsString('action="' . $url . '/stop"', $delivered);
        $this->post("$url/status", ['job_id' => $start['id']]);
        $this->post("$url/stop", ['job_id' => $start['id']]);
        $this->assertSame([], $heartbeat()->data()['commands'], 'do not query a restore until the agent acknowledges startup');
        $job = ['job_id' => $start['id'], 'state' => 'running'];
        $result($start, ['job' => $job]);
        $this->assertStringContainsString('restores/' . $job['job_id'], $this->http('GET', $url)[1]);
        $this->post("$url/stop", ['job_id' => Crypto::uuid4()]);
        $this->assertSame([], $heartbeat()->data()['commands']);

        $this->assertSame(303, $this->post("$url/status", ['job_id' => $job['job_id']])[0]);
        $status = $heartbeat()->data()['commands'][0];
        $this->assertSame(['restore.status', ['task_id' => $task, 'job_id' => $job['job_id']]], [$status['kind'], $status['payload']]);
        $result($status, ['job' => $job + ['files_done' => 2, 'files_total' => 3]]);
        $this->assertSame(303, $this->post("$url/stop", ['job_id' => $job['job_id']])[0]);
        $stop = $heartbeat()->data()['commands'][0];
        $this->assertSame('restore.stop', $stop['kind']);
        $this->assertSame($job['job_id'], $stop['payload']['job_id']);
        $result($stop, ['job' => ['state' => 'aborted', 'files_restored' => 2, 'files_skipped' => 0, 'files_failed' => 0, 'warnings' => 0] + $job]);
        [, $finished] = $this->http('GET', $url);
        $this->assertStringContainsString('restores/' . $job['job_id'], $finished);
        $this->assertStringNotContainsString('action="' . $url . '/stop"', $finished);
        $this->assertStringContainsString('action="' . $url . '/start"', $finished);

        $this->post("$url/start", ['list_id' => $list['id'], 'set' => "$run:$destination"]);
        $nextStart = $heartbeat()->data()['commands'][0];
        $nextJob = ['job_id' => $nextStart['id'], 'state' => 'running'];
        $result($nextStart, ['job' => $nextJob]);
        $this->post("$url/status", ['job_id' => $nextStart['id']]);
        $nextStatus = $heartbeat()->data()['commands'][0];
        $result($nextStatus, ['job' => ['state' => 'warning', 'incomplete' => true, 'files_restored' => 3, 'files_skipped' => 0, 'files_failed' => 0, 'warnings' => 1] + $nextJob]);
        [, $completed] = $this->http('GET', $url);
        $this->assertStringContainsString('Исходная копия неполная', $completed);
        $this->assertStringContainsString('restores/' . $nextJob['job_id'], $completed);
        $this->assertStringNotContainsString('restores/' . $job['job_id'], $completed);
        $this->assertStringContainsString('Восстановлено 3', $completed);

        $this->post("$url/list", []);
        $this->post("$taskUrl/run", ['base_revision' => '1']);
        $replacement = new AgentClient(self::$base, TestEnv::agentKey(10));
        $this->assertTrue($replacement->register($code, $registrationInfo)['ok']);
        $this->assertSame(303, $this->post('/agents/' . $replacement->agentId . '/replace', [])[0]);
        $replacementUrl = '/agents/' . $replacement->agentId . "/tasks/$task/backup-restore";
        [$status, $afterReplace] = $this->http('GET', $replacementUrl);
        $this->assertSame(200, $status);
        $this->assertStringNotContainsString('Backup &lt;fixture&gt;', $afterReplace);
        $this->assertStringNotContainsString('restores/', $afterReplace);
        $this->post("$replacementUrl/start", ['list_id' => $list['id'], 'set' => "$run:$destination"]);
        $first = $replacement->call('POST', 'agent/heartbeat', $beat + ['remote_restore' => true])->data();
        $this->assertTrue($first['want_config']);
        $this->assertSame([], $first['commands'], 'controls wait for the new registration to confirm its task revision');
        $this->assertSame(200, $replacement->call('POST', 'agent/config', ['config_revision' => 1,
            'tasks' => [['id' => $task] + $definition], 'settings' => [], 'credentials' => [],
            'changed' => [], 'deleted_task_ids' => [], 'overwritten' => []])->status);
        $newCommands = $replacement->call('POST', 'agent/heartbeat', $beat + ['remote_restore' => true])->data()['commands'];
        $this->assertSame(['task.run'], array_column($newCommands, 'kind'));
        $this->assertSame(['task_id' => $task, 'base_revision' => 1], $newCommands[0]['payload']);
        $oldList = $this->db()->one('SELECT result_data, restore_obsolete FROM commands WHERE id = ?', [$list['id']]);
        $this->assertSame(1, (int) $oldList['restore_obsolete']);
        $this->assertNotNull($oldList['result_data']);
    }

    #[Depends('testRestoreBackupFilesFromAnApprovedLinuxTask')]
    public function testSingleCustosActionUsesTheCurrentPackageForEachTarget(): void
    {
        $db = $this->db();
        $connectionCode = explode('#', $this->connectionString(), 2)[1];
        $register = function (int $key, string $name, string $edition, string $version) use ($connectionCode): string {
            $client = new AgentClient(self::$base, TestEnv::agentKey($key));
            $reply = $client->register($connectionCode, [
                'hostname' => $name, 'machine_guid' => Crypto::uuid4(), 'agent_version' => $version,
                'os' => match ($edition) {
                    'linux' => 'Linux: Ubuntu Desktop 24.04.3 LTS (x64)',
                    'macos' => 'macOS 26.1 (25B78)',
                    default => 'Windows 11 Pro 24H2 (26100.2033)',
                },
                'edition' => $edition, 'linux_client' => $edition === 'linux' ? 'cli' : null, 'time_zone' => 'UTC',
            ]);
            $this->assertTrue($reply['ok'], $reply['reason']);
            return $client->agentId;
        };
        $expectedCommands = $names = $ids = [];
        foreach (['agent' => '1.2.3', 'legacy' => '1.0.1', 'macos' => '1.0.1', 'linux' => '1.0.1'] as $kind => $version) {
            $this->assertSame(303, $this->post("/updates/$kind/$version/current", [])[0]);
            $name = 'ROLLOUT-' . strtoupper($kind);
            $id = $register(11 + count($names), $name, $kind === 'agent' ? '' : $kind, '1.0.0');
            $this->assertSame(303, $this->post("/agents/$id/approve", [])[0]);
            $names[$kind] = $name;
            $ids[$kind] = $id;
            $expectedCommands[$id] = $db->one('SELECT version, sha256, signature FROM agent_updates WHERE kind = ? AND is_current = 1', [$kind]);
        }
        $newer = $register(15, 'ROLLOUT-NEWER', 'linux', '2.0.0');
        $pending = $register(16, 'ROLLOUT-PENDING', 'macos', '1.0.0');
        $disabled = $register(17, 'ROLLOUT-DISABLED', 'legacy', '1.0.0');
        $this->assertSame(303, $this->post("/agents/$newer/approve", [])[0]);
        $db->exec("UPDATE agents SET status = 'disabled' WHERE id = ?", [$disabled]);

        $fixtures = [...array_values($ids), $newer, $pending, $disabled];
        $placeholders = implode(', ', array_fill(0, count($fixtures), '?'));
        $queued = fn() => array_map(fn($json) => json_decode($json, true), array_column($db->all(
            "SELECT agent_id, payload FROM commands WHERE kind = 'update.install' AND status = 'queued' AND agent_id IN ($placeholders) ORDER BY agent_id", $fixtures
        ), 'payload', 'agent_id'));
        $clear = fn() => $db->exec("DELETE FROM commands WHERE kind = 'update.install' AND agent_id IN ($placeholders)", $fixtures);
        $submit = fn(array $target) => $this->post('/updates/install', ['kind' => 'custos'] + $target);
        $auditStart = $db->value('SELECT MAX(id) FROM audit_log');
        $this->assertSame(400, $this->http('POST', '/updates/install', ['kind' => 'custos', 'target' => 'outdated'])[0]);
        $this->assertSame([], $queued());

        $this->assertSame(303, $submit(['target' => 'selected', 'agent_ids' => $fixtures])[0]);
        ksort($expectedCommands);
        $this->assertSame($expectedCommands, $queued(), 'the chosen machines receive the signed current package of their own edition');
        [, $page] = $this->http('GET', '/updates');
        $this->assertStringContainsString('Обновление CUSTOS поставлено в очередь для машин: 4.', $page);
        $this->assertStringContainsString('Уже установлена такая же версия или новее: 1.', $page);
        $audit = $db->all("SELECT object_id, details FROM audit_log WHERE id > ? AND action = 'update.install' ORDER BY id", [$auditStart]);
        $this->assertSame(['1.2.3', '1.0.1', '1.0.1', '1.0.1'], array_column($audit, 'object_id'));
        $details = array_map(fn($row) => json_decode($row['details'], true), $audit);
        $this->assertSame(['standard', 'Legacy', 'macOS', 'Linux'], array_column($details, 'edition'));
        $this->assertSame(array_values($names), array_column($details, 'machines'));
        $clear();

        $db->exec("INSERT INTO agent_groups (name, created_at) VALUES ('Rollout group', UTC_TIMESTAMP())");
        $group = $db->lastInsertId();
        $db->exec('UPDATE agents SET group_id = ? WHERE id IN (?, ?, ?)', [$group, $ids['agent'], $ids['linux'], $pending]);
        $db->exec("UPDATE agent_updates SET is_current = 0 WHERE kind = 'linux'");
        $this->assertSame(303, $submit(['target' => 'group', 'group_id' => (string) $group, 'agent_ids' => $fixtures])[0]);
        $this->assertSame([$ids['agent']], array_keys($queued()), 'group selection ignores submitted checkboxes and skips an edition with no current package');
        $this->assertStringContainsString('Нет подходящего пакета для раздачи. Пропущено машин · 1.', $this->http('GET', '/updates')[1]);
        $clear();

        $this->assertSame(303, $this->post('/updates/linux/1.0.1/current', [])[0]);
        $db->exec("UPDATE agents SET agent_version = '' WHERE id = ?", [$ids['agent']]);
        $this->assertSame(303, $submit(['target' => 'outdated', 'agent_ids' => [$ids['agent']]])[0]);
        unset($expectedCommands[$ids['agent']]);
        $this->assertSame($expectedCommands, $queued(), 'outdated uses the current version per edition and requires a known installed version');
    }

    #[Depends('testSingleCustosActionUsesTheCurrentPackageForEachTarget')]
    public function testMachineListSeparatesClientTypeFromVersionAndHostOs(): void
    {
        [, $page] = $this->http('GET', '/agents');
        $document = new \DOMDocument();
        @$document->loadHTML('<?xml encoding="UTF-8">' . $page);
        $xpath = new \DOMXPath($document);
        $table = '//*[@id="agent-list"]//table';
        $this->assertSame('ОС', $xpath->evaluate("normalize-space($table/thead/tr/th[4])"));
        $this->assertSame('Тип клиента', $xpath->evaluate("normalize-space($table/thead/tr/th[5])"));
        $this->assertSame('Версия', $xpath->evaluate("normalize-space($table/thead/tr/th[6])"));
        $this->assertSame('7', $xpath->evaluate("string($table/tbody/tr[@class='group-row']/th/@colspan)"));
        $systems = ['AGENT' => 'Windows 11', 'LEGACY' => 'Windows 11', 'MACOS' => 'macOS 26.1', 'LINUX' => 'Ubuntu Desktop 24.04'];
        foreach (['AGENT' => 'Windows', 'LEGACY' => 'Legacy', 'MACOS' => 'macOS', 'LINUX' => 'Linux CLI'] as $name => $type) {
            $row = "$table/tbody/tr[td[1]/a='ROLLOUT-$name']";
            $os = "$row/td[4][@data-label='ОС']/details";
            $this->assertSame($systems[$name], $xpath->evaluate("normalize-space($os/summary)"));
            $this->assertSame($xpath->evaluate("string($os/summary/@title)"), $xpath->evaluate("normalize-space($os/div)"));
            if ($name === 'LINUX') {
                $this->assertSame('Linux: Ubuntu Desktop 24.04.3 LTS (x64)', $xpath->evaluate("string($os/summary/@title)"));
            }
            $this->assertSame($type, $xpath->evaluate("normalize-space($row/td[5][@data-label='Тип клиента'])"));
            $this->assertSame($name === 'AGENT' ? '—' : '1.0.0', $xpath->evaluate("normalize-space($row/td[6][@data-label='Версия'])"));
        }
        $pending = "//tr[td[1]/a='ROLLOUT-PENDING']";
        $this->assertSame('macOS', $xpath->evaluate("normalize-space($pending/td[@data-label='Тип клиента'])"));
        $this->assertSame('1.0.0', $xpath->evaluate("normalize-space($pending/td[@data-label='Версия'])"));

        [, $updates] = $this->http('GET', '/updates');
        @$document->loadHTML('<?xml encoding="UTF-8">' . $updates);
        $xpath = new \DOMXPath($document);
        $this->assertSame('Legacy', $xpath->evaluate('normalize-space(//tr[@data-package="legacy"]/th)'));
        $this->assertSame('Legacy', $xpath->evaluate('normalize-space(//tr[td[2]/a="ROLLOUT-LEGACY"]/td[3])'));
    }

    /** The connection string of the settings page: the site address, "#" and the registration code. */
    private function connectionString(): string
    {
        preg_match('/id="connection-string"[^>]*value="([^"]+)"/', $this->http('GET', '/settings')[1], $m);
        return html_entity_decode($m[1] ?? '');
    }

    private function fakeAgent(array $args): array
    {
        return self::php(['tools/fake-agent.php', '--url=' . self::$base, '--once', '--name=WEB-PC', '--state=' . TestEnv::dir() . '/fake-agents', ...$args]);
    }

    #[Depends('testSingleCustosActionUsesTheCurrentPackageForEachTarget')]
    public function testLocalDesktopInstallers(): void
    {
        $this->post('/updates/releases/channel', ['releases_channel' => 'stable']);
        $this->post('/updates/releases/check', []);
        $selection = ['release_selection' => 'stable:1.2.3:stable'];
        $exe = 'CUSTOS-Setup-1.2.3.exe';
        $deb = 'custos-desktop_1.2.3_amd64.deb';
        $this->assertSame(404, $this->http('GET', "/install/files/$exe")[0]);
        $this->assertStringContainsString('/updates?installers=1#new-machines', $this->http('GET', '/install')[1]);
        [, , $headers] = $this->post('/updates/installers/client', ['release_selection' => 'stale']);
        $this->assertSame('/updates?installers=1#new-machines', $headers['location'] ?? null);
        $this->assertStringContainsString('id="new-machines" open', $this->http('GET', '/updates?installers=1')[1]);
        $this->assertSame(404, $this->http('GET', "/install/files/$exe")[0]);
        $this->post('/updates/releases/client', $selection + ['include_installers' => '1']);
        $arm = 'custos-desktop_1.2.3_arm64.deb';
        $armFixture = TestEnv::dir() . '/telegram/' . $arm;
        $good = file_get_contents($armFixture);
        file_put_contents($armFixture, 'truncated');
        $this->post('/updates/installers/desktop', $selection);
        $this->assertSame(404, $this->http('GET', "/install/files/$arm")[0]);
        $this->assertSame(200, $this->http('GET', "/install/files/$deb")[0], 'the first verified download is still available');
        file_put_contents($armFixture, $good);
        $this->post('/updates/installers/desktop', $selection);
        $this->assertSame($good, $this->http('GET', "/install/files/$arm")[1]);
        $this->assertSame('MZ desktop installer', $this->http('GET', "/install/files/$exe")[1]);
        $this->assertSame("!<arch>\nlinux installer", $this->http('GET', "/install/files/$deb")[1]);
        $this->assertStringContainsString("/install/files/$deb", $this->http('GET', '/install')[1]);
        $this->assertSame(303, $this->anonymous('GET', "/install/files/$deb")[0]);
        $this->post('/updates/installers/desktop', $selection);
        [$status, , $headers] = $this->post('/updates/installers/delete', ['file' => $deb]);
        $this->assertSame(303, $status);
        $this->assertSame('/updates?saved=1#saved-files', $headers['location'] ?? null);
        $this->assertSame(404, $this->http('GET', "/install/files/$deb")[0]);
        $fixture = TestEnv::dir() . '/telegram/' . $deb;
        $bytes = file_get_contents($fixture);
        file_put_contents($fixture, 'corrupt');
        $this->post('/updates/installers/desktop', $selection);
        $this->assertSame(404, $this->http('GET', "/install/files/$deb")[0], 'failed checksum publishes nothing');
        file_put_contents($fixture, $bytes);
        $this->post('/updates/installers/desktop', $selection);
        $this->assertSame($bytes, $this->http('GET', "/install/files/$deb")[1]);
    }

    #[Depends('testLocalDesktopInstallers')]
    public function testSavedFilesCleanupReturnsToOpenList(): void
    {
        $installer = 'CUSTOS-Setup-1.2.3.exe';
        $otherInstaller = 'custos-desktop_1.2.3_amd64.deb';
        $route = '/updates/saved/delete';
        $selection = ['files' => ['agent:1.0.1', '7zip:24.09', "installer:$installer", 'agent:1.2.3', '7zip:24.10']];
        [, $before] = $this->http('GET', '/updates');
        $this->assertStringContainsString('id="saved-files">', $before);
        $this->assertStringContainsString('name="files[]" value="agent:1.0.1"', $before);
        $this->assertStringNotContainsString('name="files[]" value="agent:1.2.3"', $before);
        $this->assertStringNotContainsString('name="files[]" value="7zip:24.10"', $before);

        $this->assertSame(400, $this->http('POST', $route, $selection)[0]);
        $this->assertSame(200, $this->http('GET', "/install/files/$installer")[0]);
        [$status, , $headers] = $this->post($route, $selection);
        $this->assertSame(303, $status);
        $this->assertSame('/updates?saved=1#saved-files', $headers['location'] ?? null);

        [, $after] = $this->http('GET', '/updates?saved=1');
        $this->assertStringContainsString('id="saved-files" open>', $after);
        $this->assertStringContainsString('Удалено файлов · 3', $after);
        $this->assertStringContainsString('Пропущено файлов · 2', $after);
        $this->assertStringNotContainsString('data-saved-file="agent:1.0.1"', $after);
        $this->assertStringNotContainsString('data-saved-file="7zip:24.09"', $after);
        $this->assertStringContainsString('data-saved-file="agent:1.2.3"', $after);
        $this->assertStringContainsString('data-saved-file="7zip:24.10"', $after);
        $this->assertFileDoesNotExist(TestEnv::dir() . '/var/packages/agent/custos-1.0.1.zip');
        $this->assertSame(404, $this->http('GET', "/install/files/$installer")[0]);
        $this->assertSame(200, $this->http('GET', "/install/files/$otherInstaller")[0]);
    }

    #[Depends('testLogin')]
    public function testScheduleHistoryRestoresBulkChangesWithRevisionGuards(): void
    {
        $db = Db::connect(TestEnv::db());
        $draft = [];
        foreach (['north','south'] as $name) {
            $agent = Crypto::uuid4();
            $id = Crypto::uuid4();
            $db->exec("INSERT INTO agents (id,status,hostname,time_zone,machine_guid,public_key,key_sha256,key_fingerprint,first_seen_at,schedule_edit,allow_remote_edit)
                VALUES (?,'approved',?,'UTC',?,'key',?,'fp',NOW(),1,1)", [$agent,$name,$agent,hash('sha256', $agent)]);
            $data = ['backup_type' => 'full', 'schedule' => ['type' => 'daily', 'times' => ['01:00']], 'destinations' => [
                ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => "//$name/docs"],
            ]];
            $db->exec("INSERT INTO tasks (agent_id,id,revision,name,enabled,data,first_seen_at) VALUES (?,?,1,?,1,?,NOW())",
                [$agent,$id,$name,json_encode($data)]);
            $db->exec("INSERT INTO runs (id,agent_id,task_id,task_revision,backup_type,started_at,finished_at,duration_s,status,received_at)
                VALUES (?,?,?,1,'full',UTC_TIMESTAMP()-INTERVAL 1 MINUTE,UTC_TIMESTAMP(),60,'success',UTC_TIMESTAMP())", [Crypto::uuid4(),$agent,$id]);
            $draft[$agent . '/' . $id] = ['revision' => 1, 'times' => ['03:00']];
        }
        [$status, $response] = $this->post('/analytics/plan/apply', ['group' => 'all', 'from' => '00:00', 'to' => '00:00',
            'draft' => json_encode($draft), 'targets' => '[]']);
        $this->assertSame(200, $status, $response);
        $batch = json_decode($response, true)['batch'];
        $this->assertSame(['bulk'], $db->column('SELECT scope_id FROM schedule_change_history'));
        [, $page] = $this->http('GET', '/analytics?view=settings');
        $this->assertStringContainsString($batch, $page);
        $this->assertSame(1, preg_match('/name="revision" value="([a-f0-9]{64})"/', $page, $match));
        $fields = ['scope' => 'bulk', 'batch' => $batch, 'revision' => $match[1]];
        $db->exec('UPDATE tasks SET revision=2 WHERE agent_id=? AND id=?', [$agent,$id]);
        $this->assertSame(303, $this->post('/analytics/plan/restore', $fields)[0]);
        $this->assertSame(2, (int) $db->value("SELECT COUNT(*) FROM commands WHERE kind='task.schedule' AND status='queued'"));
        [, $page] = $this->http('GET', '/analytics?view=settings');
        $this->assertSame(1, preg_match('/name="revision" value="([a-f0-9]{64})"/', $page, $match));
        $fields['revision'] = $match[1];
        $this->assertSame(303, $this->post('/analytics/plan/restore', $fields)[0]);
        $this->assertSame(2, (int) $db->value("SELECT COUNT(*) FROM commands WHERE kind='task.schedule' AND status='cancelled'"));
    }

    #[Depends('testLogin')]
    public function testWallDisplaySettings(): void
    {
        $form = '/settings/integrations';
        $action = $form . '/wall-display';
        [, $page] = $this->http('GET', $form);
        $this->assertStringContainsString('option value="overview_fleet" selected', $page);
        $this->assertStringContainsString('name="wall_interval_seconds" value="10"', $page);
        $this->assertSame(1, preg_match('/id="wall-url"[^>]+value="([^"]+)"/', $page, $originalUrl));

        $overview = ['wall_display_mode' => 'overview', 'wall_interval_seconds' => '5'];
        $this->assertSame(400, $this->http('POST', $action, $overview)[0], 'CSRF is required');
        $this->assertSame(303, $this->post($action, $overview + ['ip_allow_integrations' => '192.0.2.0/24', 'wall_token' => 'unused'])[0]);
        [, $page] = $this->http('GET', $form);
        $this->assertStringContainsString('option value="overview" selected', $page);
        $this->assertStringContainsString('name="wall_interval_seconds" value="5"', $page);
        $this->assertStringContainsString($originalUrl[1], $page);
        $this->assertStringNotContainsString('192.0.2.0/24', $page);

        foreach (['4', '301', '10.5'] as $invalid) {
            [$status, $error] = $this->post($action, ['wall_display_mode' => 'overview_fleet', 'wall_interval_seconds' => $invalid]);
            $this->assertSame(422, $status);
            $this->assertStringContainsString('id="wall-interval-error"', $error);
        }
        [$status, $error] = $this->post($action, ['wall_display_mode' => 'other', 'wall_interval_seconds' => '300']);
        $this->assertSame(422, $status);
        $this->assertStringContainsString('id="wall-mode-error"', $error);
        [, $page] = $this->http('GET', $form);
        $this->assertStringContainsString('option value="overview" selected', $page);
        $this->assertStringContainsString('name="wall_interval_seconds" value="5"', $page);

        $this->assertSame(303, $this->post($action, ['wall_display_mode' => 'overview_fleet', 'wall_interval_seconds' => '300'])[0]);
        [, $page] = $this->http('GET', $form);
        $this->assertStringContainsString('option value="overview_fleet" selected', $page);
        $this->assertStringContainsString('name="wall_interval_seconds" value="300"', $page);
        $this->assertSame(422, $this->post($action, $overview + ['wall_shared' => 'bad'])[0]);
        $this->assertSame(303, $this->post($action, $overview + ['wall_shared' => '1'])[0]);
        $this->assertSame(303, $this->post($action, $overview)[0], 'an older form must preserve privacy');
        [, $page] = $this->http('GET', $form);
        $this->assertMatchesRegularExpression('/name="wall_shared"[^>]*>.*?value="1" selected/s', $page);
        $this->assertSame(303, $this->post($action, $overview + ['wall_shared' => '0'])[0]);
        $this->assertSame(422, $this->post('/settings', ['stale_policy' => 'invalid'])[0]);
        foreach (['age', 'schedule'] as $policy) {
            $this->assertSame(303, $this->post('/settings', ['stale_policy' => $policy])[0]);
            $this->assertStringContainsString('value="' . $policy . '" selected', $this->http('GET', '/settings')[1]);
        }
    }

    #[Depends('testLogin')]
    public function testProtectedApplicationIsReadOnlyAndRechecksOnlyThePlanOnScreen(): void
    {
        $client = new AgentClient(self::$base, TestEnv::agentKey(30));
        $code = explode('#', $this->connectionString(), 2)[1];
        $info = ['edition' => 'linux', 'application_version' => 1, 'agent_version' => '2.0.0', 'time_zone' => 'UTC'];
        $this->assertTrue($client->register($code, $info + ['hostname' => 'APP-LINUX', 'machine_guid' => Crypto::uuid4(), 'os' => 'Linux'])['ok']);
        $agent = $client->agentId;
        $task = Crypto::uuid4();
        $dest = Crypto::uuid4();
        $plan = str_repeat('D4', 32);
        $url = "/agents/$agent/tasks/$task";
        $this->assertSame(303, $this->post("/agents/$agent/approve", [])[0]);
        $definition = ['id' => $task, 'name' => 'Mail fixture', 'enabled' => true, 'revision' => 2, 'backup_type' => 'full',
            'schedule' => ['type' => 'daily', 'times' => ['07:00']], 'destinations' => [],
            'application' => ['version' => 1, 'kind' => 'dovecot', 'plan_id' => $plan]];
        $config = $client->call('POST', 'agent/config', ['config_revision' => 2, 'settings' => ['allow_remote_edit' => true], 'tasks' => [$definition]]);
        $this->assertSame(200, $config->status, $config->body);
        $report = ['task_id' => $task, 'task_revision' => 2, 'plan_id' => $plan, 'remote' => true,
            'readiness' => 'blocked', 'reason' => 'plan_changed', 'checked_at' => '2026-10-12T10:00:00Z',
            'destinations' => [['destination_id' => $dest, 'state' => 'incomplete', 'checked_at' => '2026-10-11T09:00:00Z',
                'verified_at' => '2026-10-10T08:00:00Z', 'run_id' => Crypto::uuid4(), 'verified_run_id' => Crypto::uuid4()]]];
        $beat = fn(array $change = []) => $client->call('POST', 'agent/heartbeat', $info + [
            'config_revision' => 2, 'state' => 'idle', 'remote_restore' => true, 'application_checks' => [$change + $report]]);
        $this->assertSame(200, $beat()->status);
        foreach ([$url, "/agents/$agent", '/tasks'] as $path) {
            [$status, $page] = $this->http('GET', $path);
            $this->assertSame(200, $status);
            $this->assertStringContainsString('Dovecot', $page);
            foreach (['edit', 'delete', 'disable', 'run', 'backup-restore'] as $action) {
                $this->assertStringNotContainsString("$url/$action", $page);
            }
        }
        [, $page] = $this->http('GET', $url);
        foreach (["$url/analyze", $dest, $plan, 'Копирование заблокировано', '12.10.2026', '11.10.2026', '10.10.2026'] as $field) {
            $this->assertStringContainsString($field, $page);
        }
        $this->checkApplicationRunLinks($agent, $task, $report['destinations'][0]);
        foreach (["$url/edit", "/agents/$agent/tasks/new?from=$task", "/templates/new?agent=$agent&task=$task"] as $path) {
            $this->assertSame(303, $this->http('GET', $path)[0]);
        }
        $this->assertSame(404, $this->http('GET', "$url/backup-restore")[0]);
        foreach (['delete', 'disable', 'enable', 'edit', 'versions/2/restore'] as $action) {
            $this->assertSame(303, $this->post("$url/$action", [])[0]);
        }
        $fields = ['task_revision' => '2', 'plan_id' => $plan];
        $this->assertSame(400, $this->http('POST', "$url/analyze", $fields)[0]);
        $this->post("$url/run", $fields);
        foreach ([['task_revision' => '1'], ['plan_id' => str_repeat('F', 64)], ['path' => '/private/root']] as $invalid) {
            $this->post("$url/analyze", $invalid + $fields);
        }
        $this->assertSame([], $beat()->data()['commands']);
        $this->assertSame(303, $this->post("$url/analyze", $fields)[0]);
        $this->post("$url/analyze", $fields);
        $commands = $beat()->data()['commands'];
        $this->assertCount(1, $commands);
        $this->assertSame('application.analyze', $commands[0]['kind']);
        $this->assertSame(['task_id' => $task, 'task_revision' => 2, 'plan_id' => $plan], $commands[0]['payload']);
        $this->assertSame(200, $beat(['remote' => false])->status);
        $this->assertStringNotContainsString("$url/analyze", $this->http('GET', $url)[1]);
        $ready = ['readiness' => 'ready', 'reason' => null];
        $this->assertSame(200, $beat($ready)->status);
        $this->assertStringContainsString("$url/run", $this->http('GET', $url)[1]);
        $this->assertStringContainsString("$url/run", $this->http('GET', '/tasks')[1]);
        [$code, , $headers] = $this->post("$url/run", $fields + ['back' => 'tasks']);
        $this->assertSame(303, $code);
        $this->assertStringEndsWith('/tasks', $headers['location']);
        $run = $beat($ready)->data()['commands'][0];
        $this->assertSame('task.run', $run['kind']);
        $this->assertSame($commands[0]['payload'], $run['payload']);

        // Even a client that mistakenly includes private fields must not publish the application's logs.
        $runId = Crypto::uuid4();
        $start = ['run_id' => $runId, 'task_id' => $task, 'task_revision' => 2, 'backup_type' => 'full', 'trigger' => 'remote',
            'started_at' => '2026-10-12T10:00:00Z'];
        $this->assertSame(200, $client->call('POST', 'agent/runs/start', $start)->status);
        $this->assertSame(200, $client->call('POST', 'agent/runs/progress', [
            'run_id' => $runId, 'phase' => 'copy', 'current_file' => '/private/filename',
        ])->status);
        $this->assertNull($this->db()->value('SELECT current_file FROM run_progress WHERE run_id = ?', [$runId]));
        $log = ['log_gz_b64' => base64_encode(gzencode('/private/log'))];
        $finish = $client->call('POST', 'agent/runs/finish', $start + $log + [
            'status' => 'error', 'finished_at' => '2026-10-12T10:00:10Z', 'files_processed' => 77, 'errors' => 1,
            'error_message' => '/private/error', 'log_tail' => '/private/tail', 'databases' => [['name' => '/private/database']],
            'destinations' => [['destination_id' => $dest, 'status' => 'error', 'set_name' => '/private/set', 'error' => '/private/error']],
            'verify' => ['performed' => true, 'ok' => false, 'scope' => 'stored', 'sets_checked' => 2, 'failed_sets' => ['/private/set']],
            'retention' => ['deleted_sets' => 0, 'extra' => '/private/retention'],
        ]);
        $this->assertSame(200, $finish->status, $finish->body);
        $stored = $this->db()->one('SELECT r.*, d.error, d.set_name FROM runs r JOIN run_destinations d ON d.run_id = r.id WHERE r.id = ?', [$runId]);
        $this->assertSame(77, (int) $stored['files_processed']);
        $this->assertSame('stored', json_decode($stored['verify'], true)['scope']);
        $this->assertStringNotContainsString('/private/', json_encode($stored, JSON_UNESCAPED_SLASHES));
        $this->assertSame(400, $client->call('POST', "agent/runs/$runId/log", $log)->status);
        $this->assertNull($this->db()->value('SELECT run_id FROM run_logs WHERE run_id = ?', [$runId]));
        $this->assertStringNotContainsString("/runs/$runId/fetch-log", $this->http('GET', "/runs/$runId")[1]);
        $this->assertSame(303, $this->post("/runs/$runId/fetch-log", [])[0]);
        $this->assertSame(0, (int) $this->db()->value("SELECT COUNT(*) FROM commands WHERE kind='log.fetch' AND agent_id=?", [$agent]));
    }

    private function checkApplicationRunLinks(string $agent, string $task, array $destination): void
    {
        $url = "/agents/$agent/tasks/$task";
        $latest = $destination['run_id'];
        $verified = $destination['verified_run_id'];
        $db = $this->db();
        $insert = "INSERT INTO runs (id,agent_id,task_id,task_revision,started_at,finished_at,status,received_at)
            VALUES (?,?,?,2,?,?,?,UTC_TIMESTAMP())";
        $db->exec($insert, [$latest, $agent, $task, '2026-10-11 08:15:00', '2026-10-11 08:16:00', 'error']);
        $db->exec($insert, [$verified, $agent, $task, '2026-10-07 07:15:00', '2026-10-07 07:16:00', 'success']);
        // The verified copy predates both the latest unsuccessful attempt and the 20 visible history rows.
        for ($i = 0; $i < 20; $i++) {
            $db->exec($insert, [Crypto::uuid4(), $agent, $task, '2026-10-08 07:15:00', '2026-10-08 07:16:00', 'error']);
        }
        [, $page] = $this->http('GET', $url);
        $this->assertStringContainsString("href=\"/runs/$latest\">Отчёт о запуске 11.10.2026 08:15", $page);
        $this->assertStringContainsString("href=\"/runs/$verified\">Отчёт о запуске 07.10.2026 07:15", $page);
        $this->assertStringContainsString('10.10.2026 08:00', $page);
        $this->assertStringContainsString("$url#restore-local", $this->http('GET', "/runs/$verified")[1]);

        $other = new AgentClient(self::$base, TestEnv::agentKey(33));
        $this->assertTrue($other->register(explode('#', $this->connectionString(), 2)[1],
            ['hostname' => 'OTHER-LINUX', 'machine_guid' => Crypto::uuid4(), 'edition' => 'linux', 'os' => 'Linux',
                'agent_version' => '2.0.0', 'time_zone' => 'UTC'])['ok']);
        $db->exec('UPDATE runs SET agent_id = ? WHERE id = ?', [$other->agentId, $latest]);
        $db->exec('UPDATE runs SET task_id = ? WHERE id = ?', [Crypto::uuid4(), $verified]);
        [, $page] = $this->http('GET', $url);
        $this->assertStringNotContainsString("/runs/$latest", $page);
        $this->assertStringNotContainsString("/runs/$verified", $page);
        $db->exec('UPDATE runs SET task_id = ?, task_revision = 1 WHERE id = ?', [$task, $verified]);
        $db->exec('DELETE FROM runs WHERE id = ?', [$latest]);
        [, $page] = $this->http('GET', $url);
        $this->assertStringNotContainsString('Отчёт о запуске', $page);
        $this->assertStringContainsString('11.10.2026 09:00', $page);
        $this->assertStringContainsString('10.10.2026 08:00', $page);
    }

    #[Depends('testLogin')]
    public function testInterruptedApplicationShowsAttemptAndVerifiedCopiesEvenWithoutAFinishReport(): void
    {
        $client = new AgentClient(self::$base, TestEnv::agentKey(34));
        $info = ['edition' => 'linux', 'application_version' => 1, 'agent_version' => '2.0.1', 'time_zone' => 'UTC'];
        $this->assertTrue($client->register(explode('#', $this->connectionString(), 2)[1],
            $info + ['hostname' => 'APP-RECOVERY', 'machine_guid' => Crypto::uuid4(), 'os' => 'Linux'])['ok']);
        $agent = $client->agentId;
        $this->assertSame(303, $this->post("/agents/$agent/approve", [])[0]);
        $task = Crypto::uuid4();
        $url = "/agents/$agent/tasks/$task";
        $plan = str_repeat('D4', 32);
        $destinations = [Crypto::uuid4(), Crypto::uuid4()];
        $config = $client->call('POST', 'agent/config', ['config_revision' => 1, 'settings' => ['allow_remote_edit' => true],
            'tasks' => [['id' => $task, 'name' => 'Website', 'enabled' => true, 'revision' => 1, 'backup_type' => 'full',
                'schedule' => ['type' => 'manual'], 'destinations' => array_map(fn($id) => ['id' => $id], $destinations),
                'application' => ['version' => 1, 'kind' => 'wordpress', 'plan_id' => $plan]]]]);
        $this->assertSame(200, $config->status, $config->body);
        $beat = fn(array $attempt, array $sets) => $client->call('POST', 'agent/heartbeat', $info + [
            'config_revision' => 1, 'state' => 'idle', 'application_checks' => [[
                'task_id' => $task, 'task_revision' => 1, 'plan_id' => $plan, 'remote' => false, 'readiness' => 'ready',
                'last_attempt' => $attempt, 'destinations' => $sets]]]);
        $run = Crypto::uuid4();
        $attempt = ['run_id' => $run, 'started_at' => '2026-10-12T10:30:00Z', 'status' => 'aborted', 'message' => 'PRIVATE_MARKER'];
        $unknown = array_map(fn($id) => ['destination_id' => $id, 'state' => 'unknown'], $destinations);
        $read = function (string $path) use ($url, $agent, $task): string {
            [$status, $page] = $this->http('GET', $path);
            $this->assertSame(200, $status);
            if ($path === $url) {
                return $page;
            }
            $key = $path === '/tasks' ? "$agent/$task" : $task;
            $this->assertSame(1, preg_match('~<tr [^>]*data-key="t' . $key . '".*?</tr>~s', $page, $matches));
            return $matches[0];
        };
        $paths = [$url, "/agents/$agent", '/tasks'];
        // A 2.0.0 agent may report a check without an attempt or a complete verified copy.
        $legacy = ['task_id' => $task, 'task_revision' => 1, 'plan_id' => $plan, 'remote' => false, 'readiness' => 'ready',
            'destinations' => [['destination_id' => $destinations[0], 'state' => 'incomplete', 'checked_at' => '2026-10-10T08:30:00Z'],
                $unknown[1]]];
        $this->assertSame(200, $client->call('POST', 'agent/heartbeat', ['agent_version' => '2.0.0'] + $info + [
            'config_revision' => 1, 'state' => 'idle', 'application_checks' => [$legacy]])->status);
        $page = $read($url);
        $this->assertStringContainsString('10.10.2026 08:30', $page);
        foreach (['Последняя попытка копирования', 'Копирование прервано', 'Копия этой попытки', 'Копия другого запуска'] as $label) {
            $this->assertStringNotContainsString($label, $page);
        }

        $this->assertSame(200, $beat($attempt, $unknown)->status);
        foreach ($paths as $path) {
            $page = $read($path);
            foreach (["$url#application", '12.10.2026 10:30', 'прервано', 'с предупреждениями'] as $field) {
                $this->assertStringContainsString($field, $page);
            }
            foreach (['ещё не выполнялось', 'в норме', "/runs/$run", "$url/run", "$url/analyze", 'PRIVATE_MARKER'] as $field) {
                $this->assertStringNotContainsString($field, $page);
            }
        }
        [, $page] = $this->http('GET', $url);
        $this->assertStringContainsString("ID запуска <code>$run</code>", $page);
        $this->assertStringContainsString('Копирование прервано', $page);
        $this->assertSame(2, substr_count($page, 'Нет данных о проверенной копии'));

        // A recheck of an older backup after the interruption must still be attributed to the old run.
        $previous = Crypto::uuid4();
        $verified = fn(string $id, string $which) => ['destination_id' => $id, 'state' => 'verified',
            'run_id' => $which, 'verified_run_id' => $which, 'checked_at' => '2026-10-13T04:05:00Z', 'verified_at' => '2026-10-13T04:05:00Z'];
        $start = ['task_id' => $task, 'task_revision' => 1, 'backup_type' => 'full', 'trigger' => 'manual'];
        $old = $start + ['run_id' => $previous, 'started_at' => '2026-10-11T09:00:00Z'];
        // A successful heartbeat can arrive before the first finish report.
        $this->assertSame(200, $beat(['run_id' => $previous, 'started_at' => $old['started_at'], 'status' => 'success'],
            [$verified($destinations[0], $previous), $verified($destinations[1], $previous)])->status);
        foreach ($paths as $path) {
            $page = $read($path);
            $this->assertStringContainsString('Нет итогового отчёта', $page);
            $this->assertStringNotContainsString('ещё не выполнялось', $page);
            $this->assertStringNotContainsString('в норме', $page);
        }
        $this->assertSame(200, $client->call('POST', 'agent/runs/start', $old)->status);
        $this->assertSame(200, $client->call('POST', 'agent/runs/finish', $old + ['finished_at' => '2026-10-11T09:05:00Z', 'status' => 'success'])->status);
        $this->assertSame(200, $client->call('POST', 'agent/runs/start', $start + $attempt)->status);
        $this->assertStringContainsString('Нет итогового отчёта', $this->http('GET', "/runs/$run")[1]);
        $this->assertStringContainsString("/runs/$run", $this->http('GET', "/runs?agent=$agent&status=no_finish")[1]);
        $this->assertStringNotContainsString("/runs/$run", $this->http('GET', "/runs?agent=$agent&status=running")[1]);
        $reportLink = "href=\"/runs/$run\">Отчёт о запуске 12.10.2026 10:30";
        $this->assertSame(200, $beat(['status' => 'error'] + $attempt, $unknown)->status);
        [, $page] = $this->http('GET', $url);
        $this->assertStringNotContainsString($reportLink, $page);
        $this->assertStringNotContainsString('в норме', $page);
        $this->assertStringNotContainsString('Копирование прервано', $page);
        // Neither the ID nor the timestamp alone establishes which copy was verified.
        $partial = array_map(fn($id) => $verified($id, $run), $destinations);
        unset($partial[0]['verified_at'], $partial[1]['verified_run_id']);
        $this->assertSame(200, $beat($attempt, $partial)->status);
        $page = $read($url);
        $this->assertSame(2, substr_count($page, 'Нет данных о проверенной копии'));
        $this->assertStringNotContainsString('Копия этой попытки', $page);
        $this->assertStringNotContainsString('Копия другого запуска', $page);

        // Each destination has its own older verified copy. Only the first has a report on this server.
        $copies = [
            ['destination_id' => $destinations[0], 'state' => 'incomplete', 'run_id' => $run, 'checked_at' => '2026-10-12T10:31:00Z',
                'verified_run_id' => $previous, 'verified_at' => '2026-10-11T09:05:00Z'],
            ['destination_id' => $destinations[1], 'state' => 'incomplete', 'run_id' => $run, 'checked_at' => '2026-10-12T10:32:00Z',
                'verified_run_id' => Crypto::uuid4(), 'verified_at' => '2026-10-10T08:14:00Z'],
        ];
        $this->assertSame(200, $beat($attempt, $copies)->status);
        $this->checkInterruptedCopies($url, $run, $copies);
        // Both accounts are site administrators. The second is not the workspace owner and has no delegated access.
        $credentials = ['login' => 'copy-reader', 'password' => self::PASSWORD];
        $this->assertSame(303, $this->post('/users', $credentials)[0]);
        $jar = self::$cookies;
        self::$cookies = TestEnv::dir() . '/cookies-copy-reader.txt';
        try {
            $this->assertSame(303, $this->post('/login', $credentials)[0]);
            $this->checkInterruptedCopies($url, $run, $copies);
        } finally {
            self::$cookies = $jar;
        }

        foreach ([[$previous, $previous], [$run, $previous], [$run, $run]] as $i => [$first, $second]) {
            $this->assertSame(200, $beat($attempt, [$verified($destinations[0], $first), $verified($destinations[1], $second)])->status);
            [, $page] = $this->http('GET', $url);
            $this->assertStringContainsString('Копирование прервано', $page);
            $this->assertStringNotContainsString($reportLink, $page);
            $this->assertStringContainsString('13.10.2026 04:05', $page);
            $this->assertSame($i, substr_count($page, 'Копия этой попытки'));
            $this->assertSame(2 - $i, substr_count($page, 'Копия другого запуска'));
            $this->assertSame(2 * (2 - $i), substr_count($page, "<code>$previous</code>"));
            $this->assertStringNotContainsString('в норме', $page);
        }
        $this->assertSame(200, $client->call('POST', 'agent/runs/finish', $start + $attempt + ['finished_at' => '2026-10-12T10:31:00Z'])->status);
        $this->assertStringContainsString($reportLink, $this->http('GET', $url)[1]);
        foreach (["/agents/$agent", '/tasks'] as $path) {
            $page = $read($path);
            $this->assertStringContainsString("href=\"/runs/$run\">12.10.2026 10:30", $page);
            $this->assertStringContainsString('последний успех 11.10.2026 09:00', $page);
        }
        // After retention, the heartbeat still matches a finish report the server received.
        $this->db()->exec('DELETE FROM runs WHERE id IN (?, ?)', [$previous, $run]);
        foreach ($paths as $path) {
            $page = $read($path);
            $this->assertStringNotContainsString("href=\"/runs/$run\"", $page);
            $this->assertStringNotContainsString('Нет итогового отчёта', $page);
            $this->assertStringContainsString('12.10.2026 10:30', $page);
            $this->assertStringContainsString('прервано', $page);
        }
        $retry = Crypto::uuid4();
        $this->assertSame(200, $beat(['run_id' => $retry, 'started_at' => '2026-10-13T04:00:00Z', 'status' => 'success'],
            [$verified($destinations[0], $retry), $verified($destinations[1], $retry)])->status);
        [, $page] = $this->http('GET', $url);
        $this->assertStringNotContainsString('Копирование прервано', $page);
        $this->assertStringContainsString("ID запуска <code>$retry</code>", $page);
        $missing = array_map(fn($id) => ['state' => 'missing'] + $verified($id, $retry), $destinations);
        $this->assertSame(200, $beat(['run_id' => $retry, 'started_at' => '2026-10-13T04:00:00Z', 'status' => 'success'], $missing)->status);
        [, $page] = $this->http('GET', $url);
        $this->assertSame(2, substr_count($page, 'Подтверждена ранее'));
        $this->assertStringNotContainsString('Копия этой попытки', $page);
        $this->assertStringContainsString('повторно проверьте наборы', $page);
        $this->assertStringContainsString("ID запуска <code>$retry</code>", $page);
    }

    private function checkInterruptedCopies(string $url, string $run, array $copies): void
    {
        [$status, $page] = $this->http('GET', $url);
        $this->assertSame(200, $status);
        foreach (["$url/run", "$url/analyze", 'PRIVATE_MARKER'] as $field) {
            $this->assertStringNotContainsString($field, $page);
        }
        $document = new \DOMDocument();
        @$document->loadHTML('<?xml encoding="UTF-8">' . $page);
        $xpath = new \DOMXPath($document);
        $section = '//*[@id="application"]';
        $this->assertStringContainsString('прервано 12.10.2026 10:30', $xpath->evaluate("normalize-space($section)"));
        $this->assertSame($run, $xpath->evaluate("string($section/div/code)"));
        $this->assertSame(0, $xpath->query("$section//a[@href='/runs/$run']")->length);
        foreach ($copies as $i => $copy) {
            $row = "$section//tbody/tr[td[1]//code='{$copy['destination_id']}']";
            $this->assertSame(1, $xpath->query($row)->length);
            $this->assertSame($run, $xpath->evaluate("string($row/td[2]//code)"));
            $this->assertStringContainsString(gmdate('d.m.Y H:i', strtotime($copy['checked_at'])), $xpath->evaluate("normalize-space($row/td[2])"));
            $verified = "$row/td[3]";
            $this->assertSame('Копия другого запуска', $xpath->evaluate("normalize-space($verified//strong)"));
            $this->assertSame($copy['verified_run_id'], $xpath->evaluate("string($verified//code)"));
            $this->assertStringContainsString(gmdate('d.m.Y H:i', strtotime($copy['verified_at'])), $xpath->evaluate("normalize-space($verified)"));
            $this->assertSame($i === 0 ? "/runs/{$copy['verified_run_id']}" : '', $xpath->evaluate("string($verified//a/@href)"));
        }
    }

    #[Depends('testLogin')]
    public function testCarbonioExplainsTheLimitsOfVerificationAndHasNoControlsEvenWhileRunning(): void
    {
        $client = new AgentClient(self::$base, TestEnv::agentKey(31));
        $info = ['edition' => 'linux', 'application_version' => 1, 'agent_version' => '2.0.0', 'time_zone' => 'UTC'];
        $this->assertTrue($client->register(explode('#', $this->connectionString(), 2)[1],
            $info + ['hostname' => 'MAIL-LAB', 'machine_guid' => Crypto::uuid4(), 'os' => 'Linux'])['ok']);
        $agent = $client->agentId;
        $task = Crypto::uuid4();
        $dest = Crypto::uuid4();
        $plan = str_repeat('C4', 32);
        $url = "/agents/$agent/tasks/$task";
        $this->assertSame(303, $this->post("/agents/$agent/approve", [])[0]);
        $config = $client->call('POST', 'agent/config', ['config_revision' => 1, 'settings' => ['allow_remote_edit' => true],
            'tasks' => [['id' => $task, 'name' => 'Mail pilot', 'enabled' => true, 'revision' => 1, 'backup_type' => 'full',
                'application' => ['version' => 1, 'kind' => 'carbonio', 'plan_id' => $plan]]]]);
        $this->assertSame(200, $config->status, $config->body);
        $run = ['run_id' => Crypto::uuid4(), 'task_id' => $task];
        foreach (['idle', 'running', 'paused'] as $state) {
            $beat = $client->call('POST', 'agent/heartbeat', $info + [
                'config_revision' => 1, 'state' => $state, 'running' => $state === 'idle' ? null : $run,
                'application_checks' => [['task_id' => $task, 'task_revision' => 1, 'plan_id' => $plan, 'remote' => true,
                    'readiness' => 'ready', 'destinations' => [['destination_id' => $dest, 'state' => 'verified']]]],
            ]);
            $this->assertSame(200, $beat->status, $beat->body);
            foreach ([$url, "/agents/$agent", '/tasks'] as $path) {
                [$status, $page] = $this->http('GET', $path);
                $this->assertSame(200, $status);
                $this->assertStringContainsString('Carbonio CE', $page);
                foreach (['edit', 'delete', 'run', 'analyze', 'pause', 'resume', 'stop', 'backup-restore'] as $action) {
                    $this->assertStringNotContainsString("$url/$action", $page);
                }
                if ($path === $url) {
                    $this->assertStringContainsString($dest, $page);
                    $this->assertStringContainsString('изолированном стенде', $page);
                    $this->assertStringNotContainsString('Для удалённой проверки включите', $page);
                }
            }
        }
    }

    #[Depends('testLogin')]
    public function testProfileCaptureAndHistoryAreVisibleWithoutCommandsOrPrivateData(): void
    {
        $client = new AgentClient(self::$base, TestEnv::agentKey(32));
        $info = ['edition' => 'linux', 'application_version' => 1, 'agent_version' => '2.0.0', 'time_zone' => 'UTC'];
        $this->assertTrue($client->register(explode('#', $this->connectionString(), 2)[1],
            $info + ['hostname' => 'PROFILE-LAB', 'machine_guid' => Crypto::uuid4(), 'os' => 'Linux'])['ok']);
        $agent = $client->agentId;
        $this->assertSame(303, $this->post("/agents/$agent/approve", [])[0]);
        $plan = str_repeat('56', 32);
        $logical = ['id' => Crypto::uuid4(), 'name' => 'Office', 'enabled' => true, 'revision' => 2, 'backup_type' => 'full',
            'application' => ['kind' => 'office-example', 'version' => 2, 'plan_id' => $plan,
                'capture' => 'logical', 'credential_id' => 'PRIVATE_MARKER'],
            'destinations' => [['id' => Crypto::uuid4(), 'path' => '/PRIVATE_MARKER']]];
        $physical = ['id' => Crypto::uuid4(), 'name' => 'Storage', 'application' => [
            'kind' => 'storage-2', 'version' => 2, 'plan_id' => $plan, 'capture' => 'lvm']] + $logical;
        $config = $client->call('POST', 'agent/config', ['config_revision' => 2, 'settings' => ['allow_remote_edit' => true],
            'tasks' => [$logical, $physical], 'overwritten' => [['revision' => 1] + $logical]]);
        $this->assertSame(200, $config->status, $config->body);
        $report = ['task_revision' => 2, 'plan_id' => $plan, 'remote' => true, 'readiness' => 'ready',
            'destinations' => [['destination_id' => Crypto::uuid4(), 'state' => 'verified', 'path' => '/PRIVATE_MARKER']]];
        $beat = fn() => $client->call('POST', 'agent/heartbeat', $info + [
            'config_revision' => 2, 'state' => 'idle', 'application_checks' => [
                ['task_id' => $logical['id']] + $report,
                ['task_id' => $physical['id'], 'readiness' => 'blocked', 'reason' => 'storage'] + $report,
            ]]);
        $this->assertSame(200, $beat()->status);
        $url = "/agents/$agent/tasks/" . $logical['id'];
        $physicalUrl = "/agents/$agent/tasks/" . $physical['id'];
        foreach ([$url, $physicalUrl, "/agents/$agent", '/tasks', "$url/versions?rev=1"] as $path) {
            [$status, $page] = $this->http('GET', $path);
            $this->assertSame(200, $status);
            $this->assertStringNotContainsString('PRIVATE_MARKER', $page);
            $this->assertStringNotContainsString('Для удалённой проверки включите', $page);
            $this->assertStringNotContainsString("$url/versions/1/restore", $page);
            if ($path !== $physicalUrl) {
                $this->assertStringContainsString('office-example · Логическая копия', $page);
            }
            if ($path === $physicalUrl) {
                $this->assertStringContainsString('storage-2 · Снимок LVM', $page);
                $this->assertStringContainsString('Проверьте доступность хранилища', $page);
            }
            if ($path === $url || $path === $physicalUrl) {
                $this->assertStringContainsString('только для просмотра', $page);
                $this->assertStringContainsString($report['destinations'][0]['destination_id'], $page);
            }
            foreach (['edit', 'delete', 'run', 'analyze', 'pause', 'resume', 'stop', 'backup-restore'] as $action) {
                $this->assertStringNotContainsString("$url/$action", $page);
                $this->assertStringNotContainsString("$physicalUrl/$action", $page);
            }
        }
        foreach (['versions/1/restore', 'run', 'analyze', 'stop'] as $action) {
            $this->assertSame(303, $this->post("$url/$action", ['task_revision' => '2', 'plan_id' => $plan])[0]);
        }
        $this->assertSame([], $beat()->data()['commands']);
    }

    #[Depends('testLogin')]
    public function testBellCapsOnlyTheDisplayedCount(): void
    {
        $this->post('/notices/read', []);
        $notices = new \Custos\Domain\Notices($this->db());
        for ($i = 0; $i < 110; $i++) {
            $notices->add('site.updated', null, null, ['from' => '1.0', 'to' => '1.1']);
        }
        $this->assertMatchesRegularExpression('/data-bell="110" data-error="0"[^>]*>99\+<\/span>/', $this->http('GET', '/')[1]);
        $notices->add('site.update_failed', null, null, ['to' => '1.2']);
        $live = json_decode($this->http('GET', '/dashboard/live')[1], true);
        $this->assertSame(111, $live['bell']);
        $this->assertTrue($live['bellError']);
        $this->post('/notices/read', []);
        $this->assertStringContainsString('data-bell="0" data-error="0" aria-hidden="true" hidden', $this->http('GET', '/')[1]);
    }

    /** POST with the CSRF token of the current session. */
    private function post(string $path, array $fields): array
    {
        [, $page] = $this->http('GET', str_starts_with($path, '/login') ? '/login' : '/settings');
        preg_match('/name="_csrf" value="([0-9a-f]+)"/', $page, $m);
        return $this->http('POST', $path, ['_csrf' => $m[1] ?? ''] + $fields);
    }

    /**
     * The fields a browser sends with the form that has this action: nothing from <template> rows or disabled fields,
     * only checked boxes, the selected option of each list.
     *
     * @return list<array{0: string, 1: string}>
     */
    private static function formFields(string $html, string $action): array
    {
        $doc = new \DOMDocument();
        @$doc->loadHTML('<?xml encoding="UTF-8">' . $html);
        $xpath = new \DOMXPath($doc);
        $form = $xpath->query('//form[@action="' . $action . '"]')->item(0) ?? throw new \RuntimeException("No form for $action");
        $fields = [];
        foreach ($xpath->query('.//input | .//select | .//textarea', $form) as $field) {
            $name = $field->getAttribute('name');
            if ($name === '' || $field->hasAttribute('disabled') || $xpath->query('ancestor::template | ancestor::fieldset[@disabled]', $field)->length > 0) {
                continue;
            }
            $type = strtolower($field->getAttribute('type') ?: 'text');
            if ($field->nodeName === 'select') {
                $option = $xpath->query('.//option[@selected]', $field)->item(0) ?? $xpath->query('.//option', $field)->item(0);
                if ($option !== null) {
                    $fields[] = [$name, $option->hasAttribute('value') ? $option->getAttribute('value') : $option->textContent];
                }
            } elseif ($field->nodeName === 'textarea') {
                $fields[] = [$name, $field->textContent];
            } elseif (in_array($type, ['checkbox', 'radio'], true)) {
                if ($field->hasAttribute('checked')) {
                    $fields[] = [$name, $field->hasAttribute('value') ? $field->getAttribute('value') : 'on'];
                }
            } elseif (!in_array($type, ['submit', 'button', 'reset', 'file'], true)) {
                $fields[] = [$name, $field->getAttribute('value')];
            }
        }
        return $fields;
    }

    /** Sets fields as a user would: a field that is there gets the value, any other is added (a checked box). */
    private static function withValues(array $fields, array $values): array
    {
        foreach ($values as $name => $value) {
            $found = false;
            foreach ($fields as $i => $field) {
                if ($field[0] === $name && !str_ends_with($name, '[]')) {
                    $fields[$i][1] = (string) $value;
                    $found = true;
                }
            }
            if (!$found) {
                $fields[] = [$name, (string) $value];
            }
        }
        return $fields;
    }

    private static function encode(array $fields): string
    {
        return implode('&', array_map(fn($field) => rawurlencode($field[0]) . '=' . rawurlencode($field[1]), $fields));
    }

    /**
     * $fields: form fields (urlencoded), a ready body, or fields with a \CURLFile (multipart).
     *
     * @return array{0: int, 1: string, 2: array<string, string>}
     */
    /** @param list<string> $send extra request headers ("Name: value") */
    private function http(string $method, string $path, array|string|null $fields = null, array $send = []): array
    {
        $headers = [];
        $curl = curl_init(self::$base . $path);
        curl_setopt_array($curl, [
            CURLOPT_CUSTOMREQUEST => $method,
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_HTTPHEADER => $send,
            CURLOPT_COOKIEJAR => self::$cookies,
            CURLOPT_COOKIEFILE => self::$cookies,
            CURLOPT_PROXY => '',
            CURLOPT_HEADERFUNCTION => function ($curl, string $line) use (&$headers): int {
                if (str_contains($line, ':')) {
                    [$name, $value] = explode(':', $line, 2);
                    $headers[strtolower(trim($name))] = trim($value);
                }
                return strlen($line);
            },
        ] + match (true) {
            $fields === null => [],
            is_string($fields) => [CURLOPT_POSTFIELDS => $fields],
            array_filter($fields, fn($v) => $v instanceof \CURLFile) !== [] => [CURLOPT_POSTFIELDS => $fields],
            default => [CURLOPT_POSTFIELDS => http_build_query($fields)],
        });
        $body = (string) curl_exec($curl);
        return [(int) curl_getinfo($curl, CURLINFO_RESPONSE_CODE), $body, $headers];
    }

    /** A request without the cookies of the signed-in user, as a server being installed makes it. */
    private function anonymous(string $method, string $path): array
    {
        $headers = [];
        $curl = curl_init(self::$base . $path);
        curl_setopt_array($curl, [
            CURLOPT_CUSTOMREQUEST => $method,
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_PROXY => '',
            CURLOPT_HEADERFUNCTION => function ($curl, string $line) use (&$headers): int {
                if (str_contains($line, ':')) {
                    [$name, $value] = explode(':', $line, 2);
                    $headers[strtolower(trim($name))] = trim($value);
                }
                return strlen($line);
            },
        ]);
        $body = (string) curl_exec($curl);
        return [(int) curl_getinfo($curl, CURLINFO_RESPONSE_CODE), $body, $headers];
    }

    private function db(): Db
    {
        return Db::connect(TestEnv::db());
    }

    /** @return array{resource, string} Web server process and listening URL. */
    private static function startWebServer(string $config): array
    {
        $port = self::freePort();
        $root = dirname(__DIR__, 2);
        $server = proc_open(
            [PHP_BINARY, '-S', "127.0.0.1:$port", '-t', "$root/public", "$root/public/index.php"],
            [0 => ['pipe', 'r'], 1 => ['file', '/dev/null', 'w'], 2 => ['file', '/dev/null', 'w']],
            $pipes,
            $root,
            ['CUSTOS_CONFIG' => $config, 'no_proxy' => '127.0.0.1', 'NO_PROXY' => '127.0.0.1'] + getenv()
        );
        self::assertIsResource($server);
        fclose($pipes[0]);
        for ($i = 0; $i < 50 && @fsockopen('127.0.0.1', $port) === false; $i++) {
            usleep(100000);
        }
        return [$server, "http://127.0.0.1:$port"];
    }

    private static function freePort(): int
    {
        $socket = stream_socket_server('tcp://127.0.0.1:0');
        $port = (int) substr(strrchr(stream_socket_get_name($socket, false), ':'), 1);
        fclose($socket);
        return $port;
    }

    /** @return array{0: int, 1: string} exit code and output */
    private static function php(array $args, array $env = []): array
    {
        $process = proc_open(
            [PHP_BINARY, ...$args],
            [0 => ['pipe', 'r'], 1 => ['pipe', 'w'], 2 => ['redirect', 1]],
            $pipes,
            dirname(__DIR__, 2),
            ['CUSTOS_CONFIG' => self::$config, 'no_proxy' => '127.0.0.1', 'NO_PROXY' => '127.0.0.1'] + $env + getenv()
        );
        fclose($pipes[0]);
        $output = stream_get_contents($pipes[1]);
        fclose($pipes[1]);
        return [proc_close($process), (string) $output];
    }
}
