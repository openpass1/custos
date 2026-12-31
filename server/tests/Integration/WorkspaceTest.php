<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\Commands;
use Custos\Domain\RegistrationKey;
use Custos\Domain\TaskForm;
use Custos\Domain\WorkspaceHelperScope;
use Custos\Domain\WorkspaceProtocol;
use Custos\Http\Request;
use Custos\Http\Response;
use Custos\Infra\Config;
use Custos\Infra\Crypto;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use Custos\Tools\AgentClient;
use PHPUnit\Framework\Attributes\DataProvider;
use PHPUnit\Framework\Attributes\RunTestsInSeparateProcesses;
use PHPUnit\Framework\TestCase;

/** Real web handlers and session, approved agent and signed responses. HTTPS is supplied by the test transport. */
#[RunTestsInSeparateProcesses]
final class WorkspaceTest extends TestCase
{
    private App $app;
    private AgentClient $client;
    private string $base;
    private string $revision;
    private int $operator;
    private const PASSWORD = 'test-panel-password';

    protected function setUp(): void
    {
        TestEnv::app($this);
        $url = 'https://custos.test';
        $app = $this->app = new App(Config::fromArray(['url' => $url] + TestEnv::config(), dirname(__DIR__, 2)));
        $app->users()->create('owner', self::PASSWORD);
        $this->operator = $app->users()->create('operator', self::PASSWORD);
        $client = $this->client = new AgentClient($url, TestEnv::agentKey(1), null, null, TestEnv::transport($app));
        $code = RegistrationKey::code($app->settings()->get('registration_key'), $app->keys()->fingerprint());
        $registered = $client->register($code, ['hostname' => 'EXEC-01', 'machine_guid' => Crypto::uuid4(), 'edition' => 'linux',
            'os' => 'Ubuntu 24.04', 'agent_version' => '2.0.0', 'time_zone' => 'UTC']);
        $this->assertTrue($registered['ok'], $registered['reason']);
        $app->agents()->approve($client->agentId);
        $this->base = '/agents/' . $client->agentId . '/workspace';
        $this->revision = hash('sha256', 'local grant');
        $this->heartbeat();
        $this->config(1, []);
        $this->login('owner');
    }

    protected function tearDown(): void
    {
        if (session_status() === PHP_SESSION_ACTIVE) {
            session_destroy();
        }
    }

    private function config(int $revision, array $tasks): void
    {
        $result = $this->client->call('POST', 'agent/config', [
            'config_revision' => $revision, 'settings' => ['allow_remote_edit' => true], 'credentials' => [],
            'tasks' => $tasks, 'deleted_task_ids' => [], 'changed' => [], 'overwritten' => [],
        ]);
        $this->assertTrue($result->ok(), $result->describe());
    }

    private function heartbeat(array $override = []): array
    {
        $res = $this->client->call('POST', 'agent/heartbeat', $override + [
            'agent_version' => '2.0.0', 'edition' => 'linux', 'config_revision' => 1, 'state' => 'idle',
            'time_zone' => 'UTC', 'running' => null, 'queue' => [],
            'workspace' => ['version' => 1, 'revision' => $this->revision, 'browse' => true, 'check' => true, 'helper' => true],
        ]);
        $this->assertTrue($res->ok(), $res->describe());
        return $res->data()['commands'];
    }

    private function get(string $path, array $query = [], bool $https = true): Response
    {
        $response = $this->app->handle(new Request('GET', $path, https: $https, query: $query));
        $this->assertNotSame(500, $response->status, $response->body);
        return $response;
    }

    private function post(string $path, array $data = [], bool $https = true): Response
    {
        $data += ['_csrf' => $_SESSION['csrf']];
        $response = $this->app->handle(new Request('POST', $path, https: $https, post: $data));
        $this->assertNotSame(500, $response->status, $response->body);
        return $response;
    }

    private function login(string $name): void
    {
        if (isset($_SESSION['user_id'])) {
            $this->post('/logout');
        }
        $this->get('/login');
        $this->assertSame(303, $this->post('/login', ['login' => $name, 'password' => self::PASSWORD])->status);
    }

    private function send(string $action, array $data = []): string
    {
        $response = $this->post($this->base . '/' . $action,
            $data + ['revision' => $this->revision, 'request_id' => Crypto::uuid4(), 'current' => self::PASSWORD]);
        $this->assertSame(303, $response->status, $response->body);
        $this->assertStringStartsWith($this->base . '?operation=', $response->headers['Location'], json_encode($_SESSION['flash'] ?? []));
        return explode('=', $response->headers['Location'])[1];
    }

    private function reply(string $id, array $data, int $expected = 200, string $status = 'done'): void
    {
        $res = $this->client->call('POST', "agent/commands/$id/result", [
            'status' => $status, 'workspace' => $data + ['revision' => $this->revision], 'message' => 'NEVER-LOG',
        ]);
        $this->assertSame($expected, $res->status, $res->describe());
    }

    private function grant(array $rights): void
    {
        $res = $this->post($this->base . '/grant', ['user_id' => (string) $this->operator, 'revision' => $this->revision,
            'current' => self::PASSWORD] + array_fill_keys($rights, '1'));
        $this->assertSame(303, $res->status, $res->body);
    }

    public function testDashboardPeriodIsScopedToTheInstallationAndAccountAcrossSignIns(): void
    {
        $scope = function (string $mount): string {
            $response = $this->app->handle(new Request('GET', $mount . '/', basePath: $mount, https: true));
            $this->assertSame(200, $response->status);
            $this->assertSame(1, preg_match('/data-fleet-history="([a-f0-9]{24})"/', $response->body, $matches));
            return $matches[1];
        };
        $owner = $scope('');
        $this->assertNotSame($owner, $scope('/other'));
        $this->login('operator');
        $this->assertNotSame($owner, $scope(''));
        $this->login('owner');
        $this->assertSame($owner, $scope(''));
    }

    public function testCloudSignInUsesOnlyAgentKeyAndConsumesTheParent(): void
    {
        $base = $this->base;
        $caps = ['cloud_destinations' => true, 'workspace' => [
            'version' => 1, 'revision' => $this->revision, 'browse' => true, 'check' => true, 'helper' => false, 'cloud' => true,
        ]];
        $this->assertSame(403, $this->post("$base/cloudlist")->status);
        $this->heartbeat(['cloud_destinations' => false] + $caps);
        $this->assertSame(403, $this->post("$base/cloudlist")->status);
        $this->heartbeat($caps);
        $this->assertStringContainsString('workspace/cloudlist', $this->get($base)->body);
        $this->assertSame(403, $this->post("$base/cloudlist", [], false)->status);
        $this->assertSame(403, $this->post("$base/cloudfinish", ['current' => 'bad'])->status);
        $list = $this->send('cloudlist');
        $this->assertSame('workspace.cloud', $this->heartbeat($caps)[0]['kind']);
        $account = Crypto::uuid4();
        $accountList = ['ok' => true, 'config_revision' => 7, 'providers' => ['gdrive' => true, 'yadisk' => true, 'dropbox' => true],
            'accounts' => [['id' => $account, 'provider' => 'gdrive', 'used' => true, 'renewable' => false]]];
        $this->reply($list, ['cloud' => $accountList + ['refresh_token' => 'LEAK']], 400);
        $this->reply($list, ['cloud' => $accountList]);
        $page = $this->get($base, ['operation' => $list])->body;
        $this->assertStringContainsString('sudo custos cloud login gdrive', $page);
        $this->assertStringContainsString('workspace/cloudcheck', $page);
        $this->assertStringNotContainsString('workspace/cloudremove', $page);
        $this->assertStringContainsString('workspace/cloudbegin', $page);
        $this->assertStringContainsString('workspace#cloud', $this->get('/agents/' . $this->client->agentId . '/tasks/new')->body);
        $begin = $this->send('cloudbegin', ['parent' => $list, 'account' => '', 'provider' => 'dropbox']);
        $command = $this->heartbeat($caps)[0]['payload']['cloud'];
        $this->assertSame('dropbox', $command['provider']);
        $this->assertSame(7, $command['config_revision']);
        $key = openssl_pkey_get_details(TestEnv::agentKey(1))['key'];
        $spki = implode('', array_slice(explode("\n", trim($key)), 1, -1));
        $login = ['client_id' => 'fixture', 'state' => str_repeat('a', 32), 'challenge' => str_repeat('b', 43), 'public_key' => $spki];
        $this->reply($begin, ['cloud' => ['ok' => true, 'login' => $login + ['url' => 'https://other.invalid']]], 400);
        $this->reply($begin, ['cloud' => ['ok' => true, 'login' => $login]]);
        $result = $this->get($base, ['operation' => $begin]);
        $this->assertSame('no-store', $result->headers['Cache-Control']);
        $this->assertStringContainsString('https://www.dropbox.com/oauth2/authorize?', $result->body);
        $this->assertStringContainsString('code_challenge_method=S256', $result->body);
        $this->assertStringContainsString('workspace-cloud.js', $result->body);
        $this->assertStringNotContainsString('name="code"', $result->body);
        $this->assertStringContainsString('data-cloud-key="' . $spki . '"', $result->body);
        $form = ['parent' => $begin, 'envelope' => base64_encode(random_bytes(384)), 'request_id' => Crypto::uuid4()];
        $finish = $this->send('cloudfinish', $form);
        $this->assertSame($finish, $this->send('cloudfinish', $form));
        $this->assertStringNotContainsString('data-cloud-key', $this->get($base, ['operation' => $begin])->body);
        $this->assertStringNotContainsString($form['envelope'], $this->get($base, ['operation' => $finish])->body);
        $command = $this->heartbeat($caps)[0]['payload']['cloud'];
        $this->assertSame($begin, $command['begin_id']);
        $this->assertSame($form['envelope'], $command['envelope']);
        $this->reply($finish, ['cloud' => ['ok' => true, 'id' => Crypto::uuid4()]]);
        $this->assertStringNotContainsString($form['envelope'], $this->app->commands()->find($finish)['payload']);
        $again = $this->post("$base/cloudfinish", ['current' => self::PASSWORD, 'revision' => $this->revision,
            'request_id' => Crypto::uuid4()] + $form);
        $this->assertStringContainsString($begin, $again->headers['Location']);
        $this->assertSame([], $this->heartbeat($caps));
        $this->grant(['browse', 'check']);
        $this->login('operator');
        $this->assertStringNotContainsString('workspace/cloudlist', $this->get($base)->body);
        $this->assertSame(404, $this->get($base, ['operation' => $list])->status);
        $this->assertSame(403, $this->post("$base/cloudlist")->status);
        $this->login('owner');
        $this->send('cloudcheck', ['parent' => $list, 'account' => $account, 'provider' => 'gdrive']);
        $this->assertSame([], $this->heartbeat());
        $this->assertSame(404, $this->get($base, ['operation' => $list])->status);
    }

    public function testMachineExplainsTheWorkspaceWithoutGrantingOrDisclosingAccess(): void
    {
        $machine = '/agents/' . $this->client->agentId;
        $lang = $this->app->lang();
        $this->assertStringContainsString(e($lang->get('workspace.intro')), $this->get($this->base)->body);
        $http = $this->get($machine, https: false)->body;
        foreach (['id="workspace-lock"', '<summary>', '#i-lock', e($lang->get('workspace.lock.https')), 'config.php'] as $text) {
            $this->assertStringContainsString($text, $http);
        }
        $this->assertStringNotContainsString($this->base, $http);
        $denied = $this->get($this->base, https: false);
        $this->assertSame(403, $denied->status);
        $this->assertSame('no-store', $denied->header('Cache-Control'));
        $this->assertStringContainsString('href="' . $machine . '"', $denied->body);
        $this->assertStringNotContainsString('workspace/list', $denied->body);

        $this->login('operator');
        foreach ([true, false] as $https) {
            $page = $this->get($machine, https: $https)->body;
            $this->assertStringNotContainsString($this->base, $page);
            $this->assertStringNotContainsString('id="workspace-lock"', $page);
            $denied = $this->get($this->base, https: $https);
            $this->assertSame(403, $denied->status);
            foreach ([$machine, 'EXEC-01', 'config.php', $this->revision] as $text) {
                $this->assertStringNotContainsString($text, $denied->body);
            }
        }
        $this->login('owner');
        $this->grant(['browse']);
        $this->login('operator');
        $this->assertStringContainsString($this->base, $this->get($machine)->body);
        $this->assertStringNotContainsString($this->base, $this->get($machine, https: false)->body);
        $this->assertStringContainsString(e($lang->get('workspace.intro_limited')), $this->get($this->base)->body);
        $this->assertStringNotContainsString('workspace/check', $this->get($this->base)->body);

        $this->login('owner');
        foreach ([
            ['workspace' => null, 'agent_version' => '1.7.4', 'linux_client' => 'cli'],
            ['workspace' => null, 'linux_client' => 'desktop'],
            ['workspace' => null, 'workspace_revoked' => true],
        ] as $i => $report) {
            $this->heartbeat($report);
            $page = $this->get($machine)->body;
            $this->assertStringContainsString(e($lang->get('workspace.lock.' . ['upgrade', 'pending', 'revoked'][$i])), $page);
            $this->assertStringContainsString('--workspace-root', $page);
            $this->assertSame($i === 2, str_contains($page, $this->base), 'Preserve the release page after explicit revocation.');
        }
        $this->heartbeat(['agent_version' => '1.7.4']);
        $this->assertStringContainsString($this->base, $this->get($machine)->body, 'Capabilities take precedence over a version string.');
        $this->heartbeat(['edition' => 'standard', 'workspace' => null]);
        $page = $this->get($machine)->body;
        $this->assertStringNotContainsString('id="workspace-lock"', $page);
        $this->assertStringNotContainsString($this->base, $page);
        $this->assertSame(403, $this->get($this->base)->status);
    }

    public function testMachineDistinguishesRootAndWriteFailuresForTheOperator(): void
    {
        foreach (['unsafe_path' => 'root', 'not_writable' => 'write', 'not_allowed' => 'permission'] as $code => $hint) {
            $id = $this->send('check', ['path' => '/srv/backup']);
            $this->heartbeat();
            $this->reply($id, ['code' => $code], status: 'failed');
            $page = $this->get($this->base, ['operation' => $id])->body;
            $this->assertStringContainsString(e($this->app->lang()->get('workspace.retry.' . $hint)), $page);
        }
    }

    public function testMachineCopiesKeepAttemptsWritesAndChecksSeparate(): void
    {
        $agent = $this->client->agentId;
        $task = Crypto::uuid4();
        $local = Crypto::uuid4();
        $nas = Crypto::uuid4();
        $targets = [['id' => $local, 'kind' => 'local', 'path' => '/hidden/files'],
            ['id' => $nas, 'kind' => 'unc', 'path' => '//hidden/nas']];
        $definition = ['id' => $task, 'name' => 'Files <test>', 'enabled' => true, 'revision' => 1,
            'backup_type' => 'full', 'destinations' => $targets];
        $this->config(2, [$definition]);
        $copy = function (string $destination) use ($agent, $task): string {
            $page = $this->get("/agents/$agent")->body;
            $this->assertSame(1, preg_match('~id="target-' . $task . '-' . $destination . '".*?</tr>~s', $page, $match));
            return $match[0];
        };
        $runs = [];
        foreach (['01', '02', '03', '04'] as $day) {
            $id = $runs[$day] = Crypto::uuid4();
            $start = ['run_id' => $id, 'task_id' => $task, 'task_revision' => 1,
                'backup_type' => 'full', 'trigger' => 'manual', 'started_at' => "2026-03-{$day}T08:00:00Z"];
            $this->assertTrue($this->client->call('POST', 'agent/runs/start', $start)->ok());
            $reports = [['destination_id' => $local, 'status' => 'success', 'set_name' => "set-$day", 'bytes' => 12]];
            if ($day !== '04') {
                $reports[] = ['destination_id' => $nas, 'status' => $day === '01' ? 'success' : 'error', 'bytes' => 42];
            }
            $this->assertTrue($this->client->call('POST', 'agent/runs/finish', $start + [
                'status' => $day === '04' || $day === '01' ? 'success' : 'error',
                'finished_at' => "2026-03-{$day}T08:15:00Z", 'destinations' => $reports,
            ])->ok());
        }
        $this->assertTrue($this->client->call('POST', 'agent/inventory', ['destinations' => [[
            'task_id' => $task, 'task_revision' => 1, 'destination_id' => $local, 'kind' => 'local', 'path' => '/hidden/files',
            'sets' => [
                ['name' => 'set-04', 'time' => '2026-03-04T08:00:00Z', 'verified_at' => '2026-03-04T10:00:00Z',
                    'verify_ok' => true, 'incomplete' => true],
                ['name' => 'set-03', 'time' => '2026-03-03T08:00:00Z', 'verified_at' => '2026-03-03T10:00:00Z',
                    'verify_ok' => true, 'incomplete' => false],
            ],
        ]]])->ok());
        $row = $copy($nas);
        foreach (['/runs/' . $runs['01'], '01.03.2026 08:15', t('machine.copies.errors', ['n' => 2]), t('run.no_destination')] as $value) {
            $this->assertStringContainsString($value, $row);
        }
        $this->assertStringNotContainsString('/runs/' . $runs['04'], $row);
        $row = $copy($local);
        foreach (['/runs/' . $runs['04'], '/runs/' . $runs['03'], t('run.verify.partial'), '03.03.2026 10:00', '04.03.2026 10:00'] as $value) {
            $this->assertStringContainsString($value, $row);
        }
        $this->assertStringNotContainsString('04.03.2026 08:15', $row);

        // A.8 before the completeness field. A successful byte check cannot certify the set.
        foreach ([true, false] as $ok) {
            $this->assertTrue($this->client->call('POST', 'agent/inventory', ['destinations' => [[
                'task_id' => $task, 'destination_id' => $nas, 'kind' => 'unc', 'path' => '//hidden/nas',
                'sets' => [['name' => 'old', 'time' => '2026-03-01T08:00:00Z',
                    'verify_ok' => $ok, 'verified_at' => '2026-03-01T09:00:00Z']],
            ]]])->ok());
            $row = $copy($nas);
            $this->assertStringContainsString(t($ok ? 'storage.set.bytes_only' : 'application.state.mismatch'), $row);
            $this->assertStringNotContainsString('badge-ok', $row);
        }

        $empty = ['run_id' => Crypto::uuid4(), 'started_at' => '2026-03-04T18:00:00Z'] + $start;
        $this->assertTrue($this->client->call('POST', 'agent/runs/start', $empty)->ok());
        $this->assertTrue($this->client->call('POST', 'agent/runs/finish', $empty + [
            'status' => 'success', 'finished_at' => '2026-03-04T18:15:00Z', 'destinations' => [
                ['destination_id' => $local, 'status' => 'success', 'bytes' => 0],
                ['destination_id' => $nas, 'status' => 'success'],
            ],
        ])->ok());
        $this->assertStringContainsString(t('machine.copies.no_set'), $copy($local));
        $row = $copy($nas);
        $this->assertStringContainsString(t('machine.copies.unknown'), $row);
        $this->assertStringNotContainsString(t('machine.copies.no_set'), $row);
        $this->assertStringNotContainsString('badge-ok', $row);
        $this->assertStringContainsString('/runs/' . $runs['01'], $row);

        $this->assertTrue($this->client->call('POST', 'agent/runs/start', [
            'run_id' => Crypto::uuid4(), 'started_at' => '2026-03-05T08:00:00Z',
        ] + $start)->ok());
        $this->assertStringContainsString(t('status.no_finish'), $copy($nas));
        $this->login('operator');
        $this->assertStringNotContainsString('/hidden/', $copy($local));
        $targets[0]['path'] = '/different';
        $this->config(3, [['revision' => 2, 'destinations' => $targets] + $definition]);
        $row = $copy($local);
        $this->assertStringNotContainsString('03.03.2026 10:00', $row);
        $this->assertStringNotContainsString('/runs/' . $runs['03'], $row);
    }

    public function testMachineDatabasePositionDoesNotImplyAWrite(): void
    {
        $this->databaseHeartbeat();
        $task = Crypto::uuid4();
        $this->config(2, [['id' => $task, 'name' => 'Database', 'enabled' => true, 'revision' => 1, 'workspace_database' => true]]);
        $start = ['run_id' => Crypto::uuid4(), 'task_id' => $task, 'task_revision' => 1,
            'backup_type' => 'full', 'trigger' => 'remote', 'started_at' => '2026-03-01T10:00:00Z'];
        $this->assertTrue($this->client->call('POST', 'agent/runs/start', $start)->ok());
        $destinations = [
            ['destination_id' => Crypto::uuid4(), 'status' => 'success', 'set_name' => '#3'],
            ['destination_id' => Crypto::uuid4(), 'status' => 'success', 'set_name' => '#2', 'bytes' => 0],
            ['destination_id' => Crypto::uuid4(), 'status' => 'success', 'set_name' => '#4', 'bytes' => 25],
        ];
        $this->assertTrue($this->client->call('POST', 'agent/runs/finish', $start + [
            'status' => 'success', 'finished_at' => '2026-03-01T10:03:00Z', 'destinations' => $destinations,
        ])->ok());
        $page = $this->get('/agents/' . $this->client->agentId)->body;
        foreach ($destinations as $d) {
            $number = $d['set_name'];
            $this->assertStringNotContainsString($d['destination_id'], $page);
            $this->assertSame(1, preg_match('~' . t('machine.copies.target', ['n' => $number]) . '.*?</tr>~s', $page, $match));
            $this->assertSame($number === '#4', str_contains($match[0], '01.03.2026 10:03'));
            $this->assertSame($number === '#2', str_contains($match[0], t('machine.copies.no_set')));
        }
    }

    public function testMachineApplicationRecheckNeverTurnsAnOldReceiptIntoCurrentAvailability(): void
    {
        $agent = $this->client->agentId;
        $task = Crypto::uuid4();
        $dest = Crypto::uuid4();
        $run = Crypto::uuid4();
        $plan = str_repeat('A', 64);
        $this->config(2, [['id' => $task, 'name' => 'App', 'enabled' => true, 'revision' => 1, 'backup_type' => 'full',
            'destinations' => [['id' => $dest]], 'application' => ['version' => 1, 'kind' => 'wordpress', 'plan_id' => $plan]]]);
        $this->heartbeat(['config_revision' => 2, 'application_version' => 1, 'remote_restore' => true, 'application_checks' => [[
            'task_id' => $task, 'task_revision' => 1, 'plan_id' => $plan, 'remote' => true, 'readiness' => 'ready',
            'last_attempt' => ['run_id' => Crypto::uuid4(), 'status' => 'aborted', 'started_at' => '2026-03-05T11:00:00Z'],
            'destinations' => [['destination_id' => $dest, 'state' => 'missing', 'checked_at' => '2026-03-06T12:15:00Z',
                'run_id' => $run, 'verified_run_id' => $run, 'verified_at' => '2026-03-04T12:00:00Z']],
        ]]]);
        $page = $this->get("/agents/$agent")->body;
        $this->assertSame(1, preg_match('~id="copies-' . $task . '".*?</tbody>~s', $page, $match));
        foreach ([t('application.state.missing'), t('machine.copies.review'), t('machine.copies.history'), t('application.no_report'),
            '04.03.2026 12:00', '06.03.2026 12:15', '#restore-local'] as $value) {
            $this->assertStringContainsString($value, $match[0]);
        }
        foreach (["/runs/$run", '/backup-restore', 'badge-ok'] as $value) {
            $this->assertStringNotContainsString($value, $match[0]);
        }
    }

    public function testRealRoutesExplicitConsentNoReplayOrUnprivilegedAccess(): void
    {
        $this->assertStringContainsString($this->base, $this->get('/agents/' . $this->client->agentId)->body);
        $this->assertStringContainsString('workspace/list', $this->get($this->base)->body);
        $this->assertSame(403, $this->get($this->base, https: false)->status);
        $this->assertSame(403, $this->post($this->base . '/check', ['path' => '/srv'], false)->status);
        $this->assertSame(400, $this->post($this->base . '/list', ['_csrf' => 'invalid'])->status);
        $this->assertSame(403, $this->post($this->base . '/grant', ['current' => 'bad'])->status);
        $this->login('operator');
        $this->assertSame(403, $this->get($this->base)->status);
        foreach (['grant', ...WorkspaceProtocol::ACTIONS] as $action) {
            $this->assertSame(403, $this->post($this->base . '/' . $action, ['revision' => $this->revision])->status, $action);
        }
        $this->assertSame(403, $this->post('/users/1/password', ['password' => 'new-password'])->status);
        $this->assertSame(403, $this->post('/users/1/disable')->status);
        $this->login('owner');
        $this->grant(['browse']);
        $this->login('operator');
        $this->assertSame(403, $this->post($this->base . '/grant')->status);
        $this->assertSame(403, $this->post($this->base . '/check')->status);

        $form = ['path' => '/srv', 'request_id' => Crypto::uuid4()];
        $id = $this->send('list', $form);
        $this->assertSame($id, $this->send('list', $form));
        $this->assertSame([], $this->app->commands()->forAgent($this->client->agentId));
        $this->assertFalse($this->app->commands()->cancel($this->client->agentId, $id));
        $this->reply($id, ['entries' => [], 'truncated' => false], 400);
        $first = $this->heartbeat();
        $this->assertCount(1, $first);
        $this->assertSame($first, $this->heartbeat(), 'A dropped heartbeat must not allocate another operation.');
        $this->assertSame($id, $first[0]['id']);
        $this->assertSame(['revision' => $this->revision, 'path' => '/srv'], $first[0]['payload']);
        $this->reply($id, ['entries' => [['name' => 'x', 'path' => '/elsewhere/x']], 'truncated' => false], 400);
        $this->reply($id, ['entries' => [['name' => '<demo>', 'path' => '/srv/<demo>']], 'truncated' => true]);
        $this->reply($id, ['entries' => [], 'truncated' => false]);
        $this->assertSame([], $this->heartbeat());
        $this->assertSame($id, $this->send('list', $form));
        $page = $this->get($this->base, ['operation' => $id])->body;
        $this->assertStringContainsString('/srv/&lt;demo&gt;', $page);
        $this->assertStringNotContainsString('NEVER-LOG', $page);
        $this->assertNull($this->app->commands()->find($id)['result_message']);
        $this->assertStringNotContainsString('/srv', json_encode($this->app->db()->column('SELECT details FROM audit_log')));
        $waiting = $this->send('list', ['path' => '']);
        $this->login('owner');
        $this->assertSame(404, $this->get($this->base, ['operation' => $id])->status);
        $this->grant([]);
        $this->assertSame([], $this->heartbeat());
        $this->assertSame('cancelled', $this->app->commands()->find($waiting)['status']);
        $this->assertNull($this->app->commands()->find($id)['result_data']);
    }

    public function testCheckIsIndependentOfListingsAndRevocationIsRechecked(): void
    {
        $agentId = $this->client->agentId;
        $commands = $this->app->commands();
        $form = ['revision' => $this->revision, 'request_id' => Crypto::uuid4(), 'path' => '/srv/backup'];
        foreach ([['path' => '/'], ['path' => '/srv/../etc'], ['path' => 'https://test'], ['destination' => '/srv'],
            ['path' => '//mnt'], ['path' => "/srv/\n"], ['script' => 'invalid'], ['revision' => str_repeat('0', 64)]] as $extra) {
            $this->post($this->base . '/check', $extra + $form);
        }
        $this->assertSame([], $this->heartbeat());
        $id = $this->send('check', $form);
        $this->post($this->base . '/check', ['path' => '/srv/else'] + $form);
        $this->assertCount(1, $this->heartbeat());
        $data = ['path' => '/srv/backup', 'volume' => hash('sha256', 'volume'), 'free_bytes' => 131072];
        $this->reply($id, ['path' => '/different'] + $data, 400);
        $this->reply($id, ['secret' => 'never'] + $data, 400);
        $this->reply($id, $data);
        $page = $this->get($this->base, ['operation' => $id])->body;
        $this->assertStringContainsString($data['volume'], $page);
        $this->assertStringContainsString('/srv/backup', $page);
        $this->assertSame(0, $this->app->db()->value('SELECT COUNT(*) FROM tasks'));

        $waiting = $this->send('check', ['path' => '/srv/backup']);
        $this->heartbeat();
        $this->app->db()->exec('UPDATE commands SET expires_at = ? WHERE id = ?', [Time::db(time() - 1), $waiting]);
        $this->reply($waiting, $data, 400);
        $commands->expire(time());
        $this->assertSame('expired', $commands->find($waiting)['status']);
        $this->assertSame([], $this->heartbeat());
        $this->grant(['check']);
        $this->login('operator');
        $this->assertStringNotContainsString('workspace/list', $this->get($this->base)->body);
        $id = $this->send('check', ['path' => '/srv/backup']);
        $this->assertCount(1, $this->heartbeat());
        $this->revision = hash('sha256', 'new permission');
        $this->assertSame([], $this->heartbeat());
        $this->assertSame('cancelled', $commands->find($id)['status']);
        $this->reply($id, $data, 400);
        $this->assertSame(403, $this->get($this->base)->status);
        $this->login('owner');
        $this->grant(['check']);
        $this->post("/users/{$this->operator}/password", ['password' => self::PASSWORD]);
        $this->assertNull($this->app->db()->value('SELECT user_id FROM workspace_access'));
        $this->assertSame([], $this->heartbeat(['workspace' => null]));
        $this->assertStringNotContainsString('workspace/check', $this->get($this->base)->body);
        $this->assertSame(403, $this->post($this->base . '/check', $form)->status);
        $this->assertSame([], $this->heartbeat(['edition' => '']));
        $this->assertSame(403, $this->get($this->base)->status);
        $this->expectException(\DomainException::class);
        $commands->create($agentId, 'workspace.check', $form, 300);
    }

    public function testSftpGrantAndFirstPinAreOwnerOnly(): void
    {
        $agent = $this->client->agentId;
        $task = ['id' => Crypto::uuid4(), 'revision' => 3, 'name' => 'Archive <site>', 'enabled' => false,
            'destinations' => [['id' => Crypto::uuid4(), 'kind' => 'sftp', 'host' => 'store.example.test', 'port' => 2222,
                'path' => '/archive/Сервер', 'credential_id' => Crypto::uuid4()]]];
        $this->config(2, [$task]);
        $id = $task['id'];
        $page = "/agents/$agent/tasks/$id";
        $this->assertStringNotContainsString('workspace/sftplist', $this->get($page)->body);
        $this->assertSame(403, $this->post($this->base . '/sftplist')->status);
        $cap = ['workspace' => ['version' => 1, 'revision' => $this->revision, 'browse' => true, 'check' => true,
            'helper' => true, 'sftp' => true]];
        $this->heartbeat($cap);
        $ordinary = $this->get($page)->body;
        $this->assertStringContainsString('workspace/sftplist', $ordinary);
        $this->assertStringContainsString("$page/run", $ordinary);
        $this->assertStringContainsString("$page/edit", $ordinary);
        $this->assertStringNotContainsString("#helper-$id", $ordinary);
        $this->assertStringNotContainsString('workspace/sftplist', $this->get($page, [], false)->body);
        $this->grant(['helper', 'check']);
        $this->login('operator');
        $this->assertSame(403, $this->post($this->base . '/sftplist')->status);
        $this->assertStringNotContainsString('workspace/sftplist', $this->get($this->base)->body);
        $this->login('owner');
        $list = $this->send('sftplist');
        $wire = $this->heartbeat($cap)[0];
        $this->assertSame('workspace.sftp', $wire['kind']);
        $this->assertSame('list', $wire['payload']['sftp']['action']);
        $actor = $wire['payload']['sftp']['operator_id'];
        $target = ['task_id' => $id, 'task_revision' => 3, 'destination_id' => $task['destinations'][0]['id']];
        $this->reply($list, ['sftp' => ['ok' => true, 'targets' => [$target + ['password' => 'discard']]]], 400);
        $this->reply($list, ['sftp' => ['ok' => true, 'targets' => [$target]]]);
        $html = $this->get($this->base, ['operation' => $list])->body;
        $this->assertStringContainsString('store.example.test', $html);
        $this->assertStringContainsString('Archive &lt;site&gt;', $html);
        $this->assertStringContainsString('workspace/sftpcheck', $html);
        $this->assertStringNotContainsString($actor, $html);
        $form = ['task_revision' => '3'] + $target;
        $check = $this->base . '/sftpcheck';
        $this->assertSame(403, $this->post($check, $form)->status);
        foreach ([['host' => 'changed.test'], ['fingerprint' => 'untrusted'], ['password' => 'discard'],
            ['task_revision' => '4'], ['destination_id' => Crypto::uuid4()]] as $extra) {
            $this->post($check, $extra + $form + ['current' => self::PASSWORD, 'revision' => $this->revision, 'request_id' => Crypto::uuid4()]);
        }
        $this->assertSame([], $this->heartbeat($cap));
        $probe = $this->send('sftpcheck', $form);
        $wire = $this->heartbeat($cap);
        $this->assertSame($wire, $this->heartbeat($cap));
        $this->assertEquals(['action' => 'check', 'operator_id' => $actor] + $target, $wire[0]['payload']['sftp']);
        $pin = 'SHA256:' . rtrim(base64_encode(random_bytes(32)), '=');
        $new = ['ok' => true, 'state' => 'new', 'fingerprint' => $pin];
        $this->reply($probe, ['sftp' => $new + ['error' => 'discard']], 400);
        $this->reply($probe, ['sftp' => $new]);
        $html = $this->get($this->base, ['operation' => $probe])->body;
        $this->assertStringContainsString($pin, $html);
        $this->assertStringContainsString('workspace/sftpconfirm', $html);
        $this->assertStringNotContainsString('value="' . $pin . '"', $html);
        $confirm = $this->base . '/sftpconfirm';
        $args = ['parent' => $probe, 'fingerprint' => $pin, 'current' => self::PASSWORD, 'revision' => $this->revision];
        $this->assertSame(403, $this->post($confirm, ['current' => 'bad'] + $args)->status);
        $this->post($confirm, ['fingerprint' => 'SHA256:' . str_repeat('A', 43), 'request_id' => Crypto::uuid4()] + $args);
        $this->assertSame([], $this->heartbeat($cap));
        $save = $this->send('sftpconfirm', $args);
        $approval = $this->heartbeat($cap)[0]['payload']['sftp'];
        $this->assertEquals(['action' => 'confirm', 'probe_id' => $probe, 'operator_id' => $actor, 'fingerprint' => $pin] + $target, $approval);
        $task['revision']++;
        $task['destinations'][0]['server_fingerprint'] = $pin;
        $this->config(3, [$task]);
        $replay = $this->heartbeat($cap)[0];
        $this->assertSame($save, $replay['id']);
        $this->assertSame($approval, $replay['payload']['sftp']);
        $this->reply($save, ['sftp' => ['state' => 'confirmed', 'free_bytes' => -5] + $new], 400);
        $this->reply($save, ['sftp' => ['state' => 'confirmed', 'free_bytes' => 4096] + $new]);
        $this->assertStringContainsString($pin, $this->get($this->base, ['operation' => $save])->body);
        $this->post($confirm, ['request_id' => Crypto::uuid4()] + $args);
        $this->assertSame([], $this->heartbeat($cap));
        $this->assertStringNotContainsString('workspace/sftpconfirm', $this->get($this->base, ['operation' => $probe])->body);
        $this->assertNull($this->app->commands()->find($save)['result_message']);
        $this->assertStringNotContainsString($pin, json_encode($this->app->db()->column('SELECT details FROM audit_log')));
        $waiting = $this->send('sftpcheck', ['task_revision' => '4'] + $form);
        $this->assertSame([], $this->heartbeat());
        $this->assertSame('cancelled', $this->app->commands()->find($waiting)['status']);
        $this->assertSame(404, $this->get($this->base, ['operation' => $save])->status);
    }

    public function testHelperConfirmationIsSingleUseScopedAndNeverAcceptsABrowserTask(): void
    {
        $grant = bin2hex(random_bytes(16));
        $connection = ['id' => $grant, 'host' => 'db.test', 'root' => '/srv/data', 'port' => 22, 'confirmed' => true,
            'host_key_sha256' => 'SHA256:' . str_repeat('a', 43), 'mount' => '/', 'file_system' => 'ext4', 'checked_utc' => '2026-02-14T12:06:54Z'];
        $this->grant(['helper', 'check']);
        $list = $this->send('connections');
        $helper = $this->heartbeat()[0]['payload']['helper'];
        $this->assertSame('list', $helper['action']);
        $this->assertMatchesRegularExpression('/^[a-f0-9]{64}$/', $helper['operator_id']);
        $this->reply($list, ['helper' => ['ok' => true, 'connections' => [$connection + ['credential_id' => 'NO']]]], 400);
        $this->reply($list, ['helper' => ['ok' => true, 'connections' => [$connection]]]);
        $this->assertStringContainsString('db.test', $this->get($this->base, ['operation' => $list])->body);
        $options = ['connection_id' => $grant, 'name' => 'Почта', 'destination' => '/srv/backup', 'hour' => '-1'];
        $form = ['revision' => $this->revision, 'request_id' => Crypto::uuid4()];
        $this->post($this->base . '/plan', $form + $options + ['task' => '{}']);
        $this->post($this->base . '/plan', $form + $options + ['operator_id' => 'forged']);
        $this->assertSame([], $this->heartbeat());
        $plan = $this->send('plan', $options);
        $planCommand = $this->heartbeat()[0];
        $this->assertSame($helper['operator_id'], $planCommand['payload']['helper']['operator_id']);
        $token = bin2hex(random_bytes(16));
        $data = ['ok' => true, 'confirmation' => $token, 'connection' => $connection, 'name' => 'Почта', 'destination' => '/srv/backup', 'hour' => -1];
        $this->reply($plan, ['helper' => ['destination' => '/other'] + $data], 400);
        $this->reply($plan, ['helper' => $data]);
        $page = $this->get($this->base, ['operation' => $plan])->body;
        $this->assertStringContainsString('/workspace/save', $page);
        $this->assertStringNotContainsString($token, $page);
        $this->assertStringNotContainsString($helper['operator_id'], $page);
        $this->login('operator');
        $this->assertSame(404, $this->get($this->base, ['operation' => $plan])->status);
        $this->post($this->base . '/save', $form + ['parent' => $plan, 'current' => self::PASSWORD]);
        $this->assertSame([], $this->heartbeat());
        $this->login('owner');
        $this->assertSame(403, $this->post($this->base . '/save', $form + ['parent' => $plan])->status);
        $save = $this->send('save', $form + ['parent' => $plan]);
        $this->assertSame($save, $this->send('save', $form + ['parent' => $plan]));
        $this->assertSame($token, $this->heartbeat()[0]['payload']['helper']['confirmation']);
        $taskId = Crypto::uuid4();
        $this->reply($save, ['helper' => ['ok' => true, 'task_id' => $taskId]]);
        $this->post($this->base . '/save', ['revision' => $this->revision, 'request_id' => Crypto::uuid4(), 'parent' => $plan, 'current' => self::PASSWORD]);
        $this->assertSame([], $this->heartbeat());
        $this->assertStringNotContainsString($token, json_encode($this->app->db()->all('SELECT * FROM commands')));
        $this->assertStringNotContainsString($token, json_encode($this->app->db()->all('SELECT * FROM audit_log')));

        $this->config(2, [['id' => $taskId, 'name' => 'Почта', 'enabled' => true, 'revision' => 1,
            'workspace_helper' => true, 'sources' => [['snapshot_grant_id' => $grant]],
            'schedule' => ['type' => 'daily', 'times' => ['06:00'], 'unknown' => 'never'],
            'destinations' => [['path' => '/private']]]]);
        $agent = $this->client->agentId;
        $task = $this->app->tasks()->find($agent, $taskId);
        $this->assertStringNotContainsString('private', $task['data']);
        $this->assertStringNotContainsString('never', $task['data']);
        $this->assertStringNotContainsString($grant, $task['data']);
        $this->assertStringContainsString('06:00', $task['data']);
        $this->assertSame('application.local', TaskForm::editError(json_decode($task['data'], true), 'linux'));
        $this->assertStringContainsString('#helper-' . $taskId, $this->get("/agents/$agent/tasks/$taskId")->body);
        foreach (['run', 'stop', 'delete', 'enable', 'disable'] as $action) {
            $this->assertSame(403, $this->post("/agents/$agent/tasks/$taskId/$action")->status);
        }
        $this->login('operator');
        $this->assertSame(403, $this->post($this->base . '/run', ['task_id' => $taskId, 'current' => self::PASSWORD] + $form)->status);
        $this->login('owner');
        $run = $this->send('run', ['task_id' => $taskId]);
        $this->assertSame($taskId, $this->heartbeat()[0]['payload']['helper']['task_id']);
        $this->reply($run, ['helper' => ['ok' => true]]);
        $this->assertStringContainsString('/tasks/' . $taskId, $this->get($this->base, ['operation' => $run])->body);
        $this->assertSame([], $this->heartbeat());
    }

    public function testProtectedCopiesHaveLocalRestoreInstructionsOnlyEvenOnARestoreCapableAgent(): void
    {
        $helper = Crypto::uuid4();
        $files = Crypto::uuid4();
        $application = Crypto::uuid4();
        $profile = Crypto::uuid4();
        $agent = $this->client->agentId;
        $base = "/agents/$agent/tasks";
        $caps = ['remote_restore' => true, 'application_version' => 1, 'application_checks' => []];
        $this->heartbeat(['linux_client' => 'desktop'] + $caps);
        $common = ['enabled' => true, 'revision' => 1, 'destinations' => [['id' => Crypto::uuid4(), 'path' => '/private/backup']]];
        $this->config(2, [
            ['id' => $helper, 'name' => 'SSH <copy>', 'workspace_helper' => true] + $common,
            ['id' => $files, 'name' => 'Documents', 'backup_type' => 'full'] + $common,
            ['id' => $application, 'name' => 'Site', 'application' => [
                'version' => 1, 'kind' => 'wordpress', 'plan_id' => str_repeat('D', 64),
            ]] + $common,
            ['id' => $profile, 'name' => 'Office', 'application' => [
                'version' => 2, 'kind' => 'office', 'capture' => 'logical', 'plan_id' => str_repeat('A', 64),
            ]] + $common,
        ]);
        $page = $this->get("$base/$files")->body;
        $this->assertStringContainsString("$base/$files/backup-restore", $page);
        $this->assertStringNotContainsString('id="restore-local"', $page);
        $this->assertStringContainsString("$base/$helper#restore-local", $this->get($this->base)->body);
        foreach ([$helper, $application] as $id) {
            $page = $this->get("$base/$id")->body;
            $this->assertStringContainsString('id="restore-local"', $page);
            $this->assertStringContainsString('Копии задания', $page);
            $this->assertStringContainsString('В другую папку', $page);
            $this->assertStringNotContainsString('/private/backup', $page);
            $this->assertStringNotContainsString('/backup-restore', $page);
            if ($id === $helper) {
                $this->assertStringContainsString('«SSH &lt;copy&gt;»', $page);
                $this->assertStringContainsString('README.txt', $page);
            } else {
                $this->assertStringContainsString('запуск приложения', $page);
                $this->assertStringNotContainsString('README.txt', $page);
            }
            $this->assertSame(404, $this->get("$base/$id/backup-restore")->status);
            $this->assertSame(404, $this->post("$base/$id/backup-restore/list")->status);
        }
        $this->assertSame([], $this->heartbeat(['linux_client' => 'cli'] + $caps));
        $this->assertSame(303, $this->post('/profile', ['language' => 'en', 'theme' => 'auto'])->status);
        foreach (['owner' => 'In a Linux terminal', 'operator' => 'В терминале Linux'] as $role => $title) {
            if ($role === 'operator') {
                $this->login($role);
            }
            foreach ([$helper, $application, $profile] as $id) {
                $headless = $this->get("$base/$id")->body;
                $this->assertMatchesRegularExpression("~<details open>\\s*<summary>$title</summary>~", $headless);
                $this->assertStringContainsString('sudo custos restore list --from /mnt/backup', $headless);
                $this->assertStringContainsString('sudo custos restore start --from /mnt/backup --set RUN_ID --to /srv/restored', $headless);
                $this->assertStringContainsString('sudo custos restore status', $headless);
                $this->assertSame($id !== $helper, str_contains($headless,
                    'sudo custos restore start --from /mnt/backup --set RUN_ID --to /srv/restored --manifest-sha256 HEX'));
                $this->assertSame($id !== $helper, str_contains($headless, $role === 'owner'
                    ? 'Standard recovery without a receipt' : 'Обычное восстановление без квитанции'));
                $this->assertStringContainsString("--task $id", $headless);
                $this->assertStringContainsString('--destination', $headless);
                $this->assertStringContainsString($role === 'owner' ? 'Backups in the folder' : 'Копии в папке', $headless);
                foreach (['Backups of the task', 'Копии задания', '/private/', '--original', '--password', '/backup-restore', 'strict.json'] as $hidden) {
                    $this->assertStringNotContainsString($hidden, $headless);
                }
                $this->assertSame($role === 'owner' ? 404 : 403, $this->post("$base/$id/backup-restore/start")->status);
            }
        }
        $this->assertSame([], $this->heartbeat(['edition' => 'legacy', 'workspace' => null]));
        $this->config(3, [['id' => $files, 'name' => 'Legacy SSH', 'backup_type' => 'full', 'revision' => 2,
            'sources' => [['kind' => 'ssh', 'host' => 'files.test']]] + $common]);
        $legacy = $this->get("$base/$files")->body;
        $this->assertStringContainsString('Legacy SSH', $legacy);
        $this->assertStringNotContainsString('sudo custos restore', $legacy);
        $this->assertStringNotContainsString('id="restore-local"', $legacy);
    }

    public function testPhysicalApplicationCopiesHaveTheirOwnLocalRecoverySteps(): void
    {
        $base = '/agents/' . $this->client->agentId . '/tasks';
        $this->heartbeat(['linux_client' => 'cli', 'remote_restore' => true, 'application_version' => 1]);
        $common = ['enabled' => true, 'revision' => 1, 'backup_type' => 'full'];
        $carbonio = Crypto::uuid4();
        $profile = Crypto::uuid4();
        $this->config(2, [
            ['id' => $carbonio, 'name' => 'Mail', 'application' => [
                'version' => 1, 'kind' => 'carbonio', 'plan_id' => str_repeat('C', 64),
            ]] + $common,
            ['id' => $profile, 'name' => 'Storage', 'application' => [
                'version' => 2, 'kind' => 'storage', 'capture' => 'lvm', 'plan_id' => str_repeat('B', 64),
            ]] + $common,
        ]);
        foreach (['ru', 'en'] as $language) {
            if ($language === 'en') {
                $this->assertSame(303, $this->post('/profile', ['language' => 'en', 'theme' => 'auto'])->status);
            }
            foreach ([$carbonio, $profile] as $id) {
                $page = $this->get("$base/$id")->body;
                foreach (['id="restore-local"', 'strict.json', 'capture.tar.gz', 'archive_sha256'] as $expected) {
                    $this->assertStringContainsString($expected, $page);
                }
                foreach (['sudo custos restore', 'Копии задания', 'Backups in the folder', '/backup-restore'] as $hidden) {
                    $this->assertStringNotContainsString($hidden, $page);
                }
                $this->assertSame(404, $this->post("$base/$id/backup-restore/list")->status);
            }
        }
        $this->assertSame([], $this->heartbeat());
    }

    public function testHelperPartialPublicationKeepsLastSuccessUntilRetry(): void
    {
        $task = Crypto::uuid4();
        $this->config(2, [['id' => $task, 'name' => 'Helper 2', 'enabled' => true, 'revision' => 1,
            'workspace_helper' => true, 'backup_type' => 'full', 'schedule' => ['type' => 'manual']]]);
        $db = $this->app->db();
        $at = time() - 300;
        $lastSuccess = null;
        // RunReports.FinishHelper counts distinct set names. One verified set can mean one or both destinations.
        $full = 'One of the backup destinations has insufficient space. Check its free space before the next run.';
        foreach ([
            ['error', 1, 'run.verify.partial', $full],
            ['success', 1, 'run.verify.ok', null],
            ['error', 0, 'run.verify.none', 'SSH transfer ended without confirmation. Snapshot cleanup is unknown.'],
            ['error', 1, 'run.verify.partial', $full],
            ['success', 1, 'run.verify.ok', null],
        ] as [$status, $checked, $label, $reason]) {
            $id = Crypto::uuid4();
            $run = ['run_id' => $id, 'task_id' => $task];
            $start = $this->client->call('POST', 'agent/runs/start', $run + [
                'task_revision' => 1, 'backup_type' => 'full', 'trigger' => 'manual', 'started_at' => gmdate('c', $at),
            ]);
            $this->assertTrue($start->ok(), $start->describe());
            $finish = $this->client->call('POST', 'agent/runs/finish', $run + [
                'status' => $status, 'finished_at' => gmdate('c', $at + 10), 'destinations' => [],
                'errors' => $status === 'error' ? 1 : 0, 'error_message' => $reason,
                'verify' => ['performed' => $checked > 0, 'ok' => $checked ? true : null, 'scope' => $checked ? 'new' : null,
                    'sets_checked' => $checked, 'failed_sets' => []],
                'retention' => ['deleted_sets' => 0],
            ]);
            $this->assertTrue($finish->ok(), $finish->describe());
            $at += 60;
            if ($status === 'success') {
                $lastSuccess = $id;
            }
            $cache = $this->app->tasks()->find($this->client->agentId, $task);
            $this->assertSame($id, $cache['last_result_run_id']);
            $this->assertSame($status, $cache['last_result']);
            $this->assertSame($lastSuccess, $cache['last_success_run_id']);
            $row = $db->one('SELECT status, error_message, log_tail FROM runs WHERE id = ?', [$id]);
            $this->assertSame($status, $row['status']);
            $this->assertNull($row['error_message']);
            $this->assertNull($row['log_tail']);
            $this->assertSame(0, (int) $db->value('SELECT COUNT(*) FROM run_logs WHERE run_id = ?', [$id]));
            $this->assertSame(0, (int) $db->value('SELECT COUNT(*) FROM run_destinations WHERE run_id = ?', [$id]));
            $page = $this->get("/runs/$id")->body;
            $this->assertStringContainsString(badge($status), $page);
            $this->assertStringContainsString(t($label), $page);
            if ($status === 'error') {
                $this->assertStringNotContainsString(badge('success', t('run.verify.ok')), $page);
                $this->assertStringNotContainsString($reason, $page);
            }
        }
    }

    public function testRunReportsLeadOnlyToCurrentLocalInstructionsForBothRoles(): void
    {
        $base = '/agents/' . $this->client->agentId . '/tasks';
        $helper = Crypto::uuid4();
        $application = Crypto::uuid4();
        $files = Crypto::uuid4();
        $unknown = Crypto::uuid4();
        $common = ['enabled' => true, 'revision' => 1, 'backup_type' => 'full',
            'destinations' => [['id' => Crypto::uuid4(), 'path' => '/private/backup']]];
        $plan = str_repeat('D', 64);
        $app = ['id' => $application, 'name' => 'Site', 'application' => ['version' => 1, 'kind' => 'wordpress', 'plan_id' => $plan]] + $common;
        $this->config(2, [
            $app,
            ['id' => $helper, 'name' => 'SSH', 'workspace_helper' => true] + $common,
            ['id' => $files, 'name' => 'Files'] + $common,
            ['id' => $unknown, 'name' => 'Partial import', 'workspace_helper' => false] + $common,
        ]);
        $runs = [];
        foreach ([$helper, $application, $files, $unknown] as $task) {
            $runs[$task] = Crypto::uuid4();
            $start = ['run_id' => $runs[$task], 'task_id' => $task, 'task_revision' => 1,
                'backup_type' => 'full', 'trigger' => 'manual', 'started_at' => gmdate('c')];
            $this->assertTrue($this->client->call('POST', 'agent/runs/start', $start)->ok());
            $this->assertTrue($this->client->call('POST', 'agent/runs/finish', $start + [
                'status' => 'success', 'finished_at' => gmdate('c'), 'log_tail' => '/private/log',
                'destinations' => [['destination_id' => $common['destinations'][0]['id'], 'set_name' => '/private/set', 'status' => 'success']],
            ])->ok());
        }
        $this->assertSame([], $this->heartbeat(['config_revision' => 2, 'application_version' => 1, 'remote_restore' => true, 'application_checks' => [[
            'task_id' => $application, 'task_revision' => 1, 'plan_id' => $plan, 'remote' => true, 'readiness' => 'ready',
            'destinations' => [['destination_id' => $common['destinations'][0]['id'], 'state' => 'verified',
                'run_id' => $runs[$application], 'verified_run_id' => $runs[$application]]],
        ]]]));
        $this->assertStringContainsString("$base/$application/analyze", $this->get("$base/$application")->body);
        $this->assertStringContainsString('/private/log', $this->get("/runs/$runs[$files]")->body);
        $this->assertStringNotContainsString("#helper-$unknown", $this->get("$base/$unknown")->body);
        foreach (['owner', 'operator'] as $role) {
            if ($role === 'operator') {
                $this->login($role);
                $this->assertStringNotContainsString("$base/$application/analyze", $this->get("$base/$application")->body);
                $this->assertSame(403, $this->post("$base/$application/analyze")->status);
                $this->assertStringNotContainsString('/private/log', $this->get("/runs/$runs[$files]")->body);
            }
            foreach ([$helper, $application] as $task) {
                $page = $this->get("$base/$task")->body;
                $this->assertStringContainsString('id="restore-local"', $page);
                $this->assertStringContainsString("/runs/$runs[$task]", $page);
                if ($task === $application) {
                    $this->assertStringContainsString('Резервное копирование приложения', $page);
                    $this->assertStringContainsString('Можно создавать копию', $page);
                    $this->assertStringContainsString("href=\"/runs/$runs[$task]\">Отчёт о запуске", $page);
                }
                $report = $this->get("/runs/$runs[$task]")->body;
                $this->assertStringContainsString("$base/$task#restore-local", $report);
                $this->assertStringContainsString($common['destinations'][0]['id'], $report);
                $this->assertStringContainsString($role === 'owner' ? 'Полный журнал защищённого задания' : 'У вас нет права', $report);
                foreach (['/private/', '/backup-restore', '/fetch-log'] as $hidden) {
                    $this->assertStringNotContainsString($hidden, $report);
                }
                $this->assertSame(404, $this->get("/runs/$runs[$task]/log")->status);
            }
            foreach ([$files, $unknown] as $task) {
                $this->assertStringNotContainsString('#restore-local', $this->get("/runs/$runs[$task]")->body);
            }
        }
        $this->assertSame([], $this->heartbeat());
        // The helper has been deleted and the application edited since the runs.
        $this->config(3, [['revision' => 2] + $app]);
        foreach ([$helper, $application] as $task) {
            $this->assertStringNotContainsString('#restore-local', $this->get("/runs/$runs[$task]")->body);
        }
    }

    public static function remoteSelections(): array
    {
        return [
            'PostgreSQL' => ['postgresql', '5432', ['1С Склад', '1С Бухгалтерия']],
            'SQLite' => ['sqlite', '', ['/srv/Проекты отдела/Рабочие данные.sqlite', '/srv/media/catalog.db']],
        ];
    }

    #[DataProvider('remoteSelections')]
    public function testRemoteHelperScopeIsClosedAndVisibleBeforeInstallAndBeforeSaving(string $engine, string $port, array $names): void
    {
        $form = ['host' => 'files.test', 'port' => '22', 'root' => "/srv/Проекты отдела\r\n/srv/media",
            'excludes' => "/srv/media/cache\r\n/srv/Проекты отдела/*.tmp", 'database_engine' => $engine,
            'database_port' => $port, 'databases' => implode("\r\n", $names), 'release' => '2.0.0',
            'signing_key_sha256' => hash('sha256', 'publisher'), 'reserve_mi_b' => '1024', 'timeout_seconds' => '1800'];
        if ($engine === 'sqlite') {
            unset($form['database_port']);
        }
        $request = ['revision' => $this->revision, 'request_id' => Crypto::uuid4(), 'current' => self::PASSWORD] + $form;
        $this->grant(['check']);
        $this->login('operator');
        $this->assertSame(403, $this->get($this->base, ['helper' => 'prepare'])->status);
        $this->assertSame(403, $this->post($this->base . '/prepare', $request)->status);
        $this->login('owner');
        $this->grant(['helper', 'check']);
        $this->login('operator');
        $page = $this->get($this->base, ['helper' => 'prepare']);
        $this->assertSame('no-store', $page->headers['Cache-Control']);
        $this->assertStringContainsString('name="database_engine"', $page->body);
        $this->assertStringNotContainsString('name="destination"', $page->body);
        $this->assertStringContainsString('value="sqlite"', $page->body);
        if ($engine === 'sqlite') {
            $failed = $this->post($this->base . '/prepare', ['excludes' => "/srv/media/cache\r\n/srv/media/*.db"] + $request);
            $this->assertSame(422, $failed->status);
            $this->assertStringContainsString($this->app->lang()->get('workspace.scope_sqlite_excluded', ['line' => 2]), $failed->body);
            $this->assertStringContainsString('value="sqlite" selected', $failed->body);
            $this->assertStringContainsString($names[1], $failed->body);
        }
        $this->assertSame(403, $this->post($this->base . '/prepare', ['current' => 'wrong'] + $request)->status);
        foreach ([['destination' => '/forged'], ['scope' => '{}'], ['excludes' => '/srv/media2/cache'],
            ['database_engine' => ''], ['databases' => 'password=raw']] as $change) {
            $failed = $this->post($this->base . '/prepare', $change + $request);
            $this->assertSame(422, $failed->status);
            $this->assertStringContainsString('/srv/Проекты отдела', $failed->body);
            $this->assertStringNotContainsString(self::PASSWORD, $failed->body);
        }
        $this->assertSame([], $this->heartbeat());
        $prepare = $this->send('prepare', $request);
        $command = $this->heartbeat()[0];
        $this->assertSame('workspace.helper', $command['kind']);
        $wire = $command['payload']['helper'];
        $this->assertSame(['roots' => ['/srv/Проекты отдела', '/srv/media'],
            'excludes' => ['/srv/media/cache', '/srv/Проекты отдела/*.tmp'], 'engine' => $engine,
            'port' => (int) $port, 'databases' => $names], $wire['scope']);
        $this->assertArrayNotHasKey('destination', $wire);
        $this->assertArrayNotHasKey('database', $command['payload']);
        $this->assertSame($wire['root'], $wire['scope']['roots'][0]);
        $grant = bin2hex(random_bytes(16));
        $key = base64_encode("\0\0\0\x0bssh-ed25519\0\0\0\x20" . random_bytes(32));
        $source = WorkspaceHelperScope::encode($wire['scope'], $wire['root']);
        $script = str_replace("\r\n", "\n", file_get_contents(dirname(__DIR__, 3) . '/helper/v2/install.py'));
        $block = '/usr/bin/sudo /usr/bin/env -i PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C /usr/bin/python3 -I -S - '
            . "$grant $key $source {$form['signing_key_sha256']} 2.0.0 github 1024 1800 <<'CUSTOS_SNAPSHOT_INSTALL_EOF'\n"
            . "$script\nCUSTOS_SNAPSHOT_INSTALL_EOF\n";
        $connection = ['host' => 'files.test', 'port' => 22, 'root' => $wire['root'], 'scope' => $wire['scope'],
            'id' => $grant, 'confirmed' => false];
        $changed = $connection;
        $changed['scope']['databases'] = array_reverse($names);
        $this->reply($prepare, ['helper' => ['ok' => true, 'connection' => $changed, 'install_block' => $block]], 400);
        $this->reply($prepare, ['helper' => ['ok' => true, 'connection' => $connection, 'install_block' => $block]]);
        $page = $this->get($this->base, ['operation' => $prepare])->body;
        $this->assertStringContainsString($names[0], $page);
        $this->assertStringContainsString('/srv/media/cache', $page);
        $this->assertStringContainsString($source, $page);
        $confirmed = ['confirmed' => true, 'host_key_sha256' => 'SHA256:' . str_repeat('a', 43),
            'mount' => '/srv', 'file_system' => 'ext4'] + $connection;
        $list = $this->send('connections');
        $this->heartbeat();
        $this->reply($list, ['helper' => ['ok' => true, 'connections' => [['mount' => '/other'] + $confirmed]]], 400);
        $this->reply($list, ['helper' => ['ok' => true, 'connections' => [$confirmed]]]);
        $this->assertStringContainsString($names[0], $this->get($this->base, ['operation' => $list])->body);
        $options = ['connection_id' => $grant, 'name' => 'Ночной архив', 'destination' => '/srv/backup', 'hour' => '-1'];
        $this->post($this->base . '/plan', ['request_id' => Crypto::uuid4(), 'revision' => $this->revision, 'root' => '/new'] + $options);
        $this->assertSame([], $this->heartbeat());
        $plan = $this->send('plan', $options);
        $payload = $this->heartbeat()[0]['payload']['helper'];
        $this->assertArrayNotHasKey('scope', $payload);
        $this->assertSame('/srv/backup', $payload['destination']);
        $data = ['ok' => true, 'connection' => $confirmed, 'name' => $options['name'], 'destination' => '/srv/backup',
            'hour' => -1, 'confirmation' => bin2hex(random_bytes(16))];
        $this->reply($plan, ['helper' => ['destination' => '/elsewhere'] + $data], 400);
        $this->reply($plan, ['helper' => $data]);
        $page = $this->get($this->base, ['operation' => $plan])->body;
        foreach (['/srv/Проекты отдела', '/srv/media/cache', '/srv/Проекты отдела/*.tmp', ...$names,
            '/srv/backup', '/workspace/save'] as $visible) {
            $this->assertStringContainsString($visible, $page);
        }
        if ($engine === 'sqlite') {
            $this->assertStringContainsString($this->app->lang()->get('workspace.scope_sqlite_limit'), $page);
            $this->assertStringContainsString($this->app->lang()->get('workspace.scope_sqlite_timing'), $page);
            $this->assertStringContainsString('db/sqlite/', $page);
            $this->assertStringContainsString('WAL', $page);
            $this->assertStringNotContainsString($this->app->lang()->get('workspace.db_port', ['port' => 0]), $page);
            $this->assertStringNotContainsString($this->app->lang()->get('workspace.scope_timing'), $page);
        } else {
            $this->assertStringContainsString('PostgreSQL', $page);
            $this->assertStringContainsString('5432', $page);
        }
        $this->assertStringNotContainsString($data['confirmation'], $page);
        $this->assertStringNotContainsString($names[0], implode('', $this->app->db()->column('SELECT details FROM audit_log')));
        $this->login('owner');
        $this->assertSame(404, $this->get($this->base, ['operation' => $prepare])->status);
        $this->grant(['check']);
        $this->login('operator');
        $this->assertSame(404, $this->get($this->base, ['operation' => $plan])->status);
    }

    public function testManagedFleetRequiresSecureOwnerForIntegrationSettingsAndWallLink(): void
    {
        $base = '/settings/integrations';
        $home = $this->get('/')->body;
        $this->assertSame(2, substr_count($home, 'href="/settings/integrations/wall"'));
        $this->assertSame(200, $this->get($base)->status);
        $settings = $this->app->settings();
        $wall = $settings->get('wall_token');
        $zabbix = $settings->get('zabbix_token');
        $this->assertNotEmpty($wall);
        $this->assertNotEmpty($zabbix);
        $this->assertStringNotContainsString($wall, $home);
        $redirect = $this->get("$base/wall");
        $this->assertSame(303, $redirect->status);
        $this->assertSame('/wall?token=' . $wall, $redirect->header('Location'));

        $assertLocked = function (bool $https) use ($base, $wall, $zabbix): void {
            $home = $this->get('/', [], $https);
            $this->assertSame(200, $home->status);
            $this->assertStringNotContainsString("$base/wall", $home->body);
            $this->assertSame(2, substr_count($home->body, 'class="monitor-version"'));
            foreach ([$base, "$base/wall", "$base/zabbix-template"] as $path) {
                $response = $this->get($path, [], $https);
                $this->assertSame(403, $response->status, $path);
                $this->assertNull($response->header('Location'));
                $this->assertStringNotContainsString($wall, $response->body);
                $this->assertStringNotContainsString($zabbix, $response->body);
            }
            foreach ([$base, "$base/wall-display", "$base/wall-token", "$base/zabbix-token"] as $path) {
                $this->assertSame(403, $this->post($path, [], $https)->status, $path);
            }
        };
        $assertLocked(false);
        $this->grant(['browse', 'check', 'helper']);
        $this->login('operator');
        $assertLocked(true);
        $this->assertSame($wall, $settings->fresh('wall_token'));
        $this->assertSame($zabbix, $settings->fresh('zabbix_token'));

        // The separate display still uses its own token and allow-list, independently of the signed-in user.
        foreach (['/wall', '/wall/live'] as $path) {
            $this->assertSame(403, $this->get($path)->status);
            $this->assertSame(200, $this->get($path, ['token' => $wall])->status);
        }
        $settings->set('ip_allow_integrations', '192.0.2.0/24');
        $this->assertSame(403, $this->get('/wall', ['token' => $wall])->status);
        $this->assertSame(403, $this->get('/wall/live', ['token' => $wall])->status);
    }

    public function testOlderMutationPathsStayClosedUntilTwoPartyRelease(): void
    {
        $agent = $this->client->agentId;
        $commands = $this->app->commands();
        $owner = $this->app->users()->find(1);
        $operator = $this->app->users()->find($this->operator);
        $this->grant(['browse', 'check', 'helper']);
        $group = $this->app->groups()->create('restricted');
        $this->app->agents()->setGroup($agent, $group);
        foreach (['/analytics/plan/apply', '/analytics/plan/undo', '/templates/1/apply'] as $path) {
            $this->assertSame(403, $this->post($path, [], false)->status);
        }
        $this->login('operator');
        $this->assertSame(403, $this->post("/groups/$group/delete")->status);
        $this->assertSame(403, $this->post("/groups/$group/rename", ['name' => 'changed'])->status);
        foreach (['/settings', '/install', "/agents/$agent/settings"] as $path) {
            $this->assertSame(403, $this->get($path)->status);
        }
        foreach (['/settings', '/updates/upload', "/agents/$agent/disable", "/agents/$agent/tasks/new", "/agents/$agent/inventory",
            "/agents/$agent/settings", $this->base . '/release'] as $path) {
            $this->assertSame(403, $this->post($path)->status, $path);
        }
        $this->assertSame(403, $this->post($this->base . '/plan', ['revision' => $this->revision, 'request_id' => Crypto::uuid4(),
            'hour' => '6', 'destination' => '/srv/backup', 'connection_id' => bin2hex(random_bytes(16)), 'name' => 'daily'])->status);
        foreach (['task.upsert', 'settings.update', 'update.install', 'restore.start', 'inventory.refresh'] as $kind) {
            try {
                $commands->queue($agent, $kind, [], $operator);
                $this->fail('Queued ' . $kind);
            } catch (\DomainException $e) {
                $this->assertSame('workspace.denied', $e->getMessage());
            }
        }
        $this->assertSame([], $this->heartbeat());
        $commands->queue($agent, 'inventory.refresh', [], $owner);
        $wire = $this->heartbeat();
        $this->assertSame('inventory.refresh', $wire[0]['kind']);
        $this->assertSame($this->revision, $wire[0]['workspace_revision']);
        $pending = $commands->queue($agent, 'inventory.refresh', [], $owner);
        $this->revision = hash('sha256', 'rotated');
        $this->assertSame([], $this->heartbeat());
        $this->assertSame('cancelled', $commands->find($pending)['status']);
        $this->login('owner');
        $this->heartbeat(['workspace' => null]);
        $this->assertSame(403, $this->post($this->base . '/release', ['current' => self::PASSWORD])->status);
        $this->assertStringNotContainsString('workspace/release', $this->get($this->base)->body);
        $this->heartbeat(['workspace' => null, 'workspace_revoked' => true]);
        $this->assertStringContainsString('workspace/release', $this->get($this->base)->body);
        $this->assertSame(403, $this->post($this->base . '/release')->status);
        $this->app->db()->exec('UPDATE agents SET last_heartbeat_at = ? WHERE id = ?', [Time::db(time() - 180), $agent]);
        $this->assertSame(403, $this->post($this->base . '/release', ['current' => self::PASSWORD])->status);
        $this->heartbeat(['workspace' => null, 'workspace_revoked' => true]);
        $this->assertSame(303, $this->post($this->base . '/release', ['current' => self::PASSWORD])->status);
        $this->assertSame(0, $this->app->db()->value('SELECT COUNT(*) FROM workspace_access'));
        $this->login('operator');
        $this->assertStringContainsString('href="/settings/integrations/wall"', $this->get('/')->body);
        $this->assertSame(303, $this->get('/settings/integrations/wall')->status);
        $this->assertSame(303, $this->post("/agents/$agent/inventory")->status);
        $ordinary = $this->heartbeat(['workspace' => null]);
        $this->assertSame('inventory.refresh', $ordinary[0]['kind']);
        $this->assertArrayNotHasKey('workspace_revision', $ordinary[0]);
        $ordinaryId = $commands->queue($agent, 'inventory.refresh', [], $operator);
        $this->assertSame([], $this->heartbeat(), 'A command queued by a previous operator before opt-in must not execute.');
        $this->assertSame('cancelled', $commands->find($ordinaryId)['status']);
    }

    private function applicationHeartbeat(): array
    {
        return $this->heartbeat(['application_version' => 1, 'workspace' => [
            'version' => 1, 'revision' => $this->revision, 'browse' => true, 'check' => true,
            'helper' => true, 'database' => true, 'application' => true,
        ]]);
    }

    private function discoverApplications(): array
    {
        $template = ['id' => Crypto::uuid4(), 'revision' => 42, 'name' => 'Archive <local>'];
        $site = ['kind' => 'wordpress', 'root' => '/srv/site', 'external' => false, 'profile_revision' => 1, 'ready' => true];
        $task = ['id' => Crypto::uuid4(), 'name' => 'Old', 'revision' => 7, 'kind' => 'wordpress', 'root' => '/srv/site',
            'template_id' => $template['id']];
        $discover = $this->send('appdiscover');
        $wire = $this->applicationHeartbeat();
        $this->assertSame('workspace.application', $wire[0]['kind']);
        $this->assertSame($wire, $this->applicationHeartbeat());
        $operator = $wire[0]['payload']['application']['operator_id'];
        $this->assertMatchesRegularExpression('/^[a-f0-9]{64}$/', $operator);
        $this->assertSame(['action' => 'discover', 'operator_id' => $operator], $wire[0]['payload']['application']);
        $discovery = ['partial' => false, 'roots' => ['/srv'], 'templates' => [$template], 'sites' => [$site], 'tasks' => [$task]];
        $this->reply($discover, ['application' => ['ok' => true, 'discovery' => $discovery]]);
        $page = $this->get($this->base, ['operation' => $discover])->body;
        $this->assertStringNotContainsString($operator, $page);
        $this->assertStringContainsString('Archive &lt;local&gt;', $page);
        $this->assertStringContainsString('workspace/appplan', $page);
        $this->assertStringContainsString('name="replace_id"', $page);
        $plan = ['kind' => 'wordpress', 'root' => '/srv/site', 'name' => 'Daily', 'external' => false, 'profile_revision' => 1,
            'profile_sha256' => str_repeat('B', 64), 'manual' => false, 'enabled' => true, 'schedule' => 'scheduled',
            'sources' => ['/srv/site'], 'destinations' => ['/mnt/copies'], 'engine' => 'mysql', 'database' => 'wp<test>',
            'changes' => ['new'], 'confirmation' => hash('sha256', $discover)];
        return [$discover, $template, $task, $plan, $operator];
    }

    private function assertApplicationWarningBeforeConfirmation(string $page): void
    {
        $this->assertStringContainsString('workspace/appsave', $page);
        $warning = $this->app->lang()->get('workspace.app_logical_warning');
        $this->assertStringContainsString(e($warning), explode('workspace/appsave', $page, 2)[0]);
    }

    public function testApplicationWorkspaceAcceptsOnlyTheSelectedTemplateAndOneConfirmation(): void
    {
        $agent = $this->client->agentId;
        $this->assertSame(403, $this->post($this->base . '/appdiscover')->status);
        $this->applicationHeartbeat();
        foreach (["/agents/$agent", "/agents/$agent/tasks/new"] as $path) {
            $this->assertStringContainsString('workspace/appdiscover', $this->get($path)->body);
        }
        [$discover, $template, $task, $plan, $operator] = $this->discoverApplications();
        $form = ['parent' => $discover, 'template_id' => $template['id'], 'site' => '0', 'name' => $plan['name']];
        foreach ([['site' => '1'], ['site' => '00'], ['site' => '-1'], ['template_id' => Crypto::uuid4()],
            ['name' => ' '], ['name' => str_repeat('я', 81)], ['name' => "\n"], ['replace_id' => $task['id']],
            ['destinations' => '/mnt/override'], ['db_servers' => 'other'], ['operator_id' => $operator],
            ['kind' => 'wordpress'], ['template_revision' => '99'], ['root' => '/srv/another']] as $invalid) {
            $this->post($this->base . '/appplan', $invalid + $form + ['revision' => $this->revision, 'request_id' => Crypto::uuid4()]);
        }
        $this->assertSame([], $this->applicationHeartbeat());
        $id = $this->send('appplan', $form);
        $request = $this->applicationHeartbeat()[0]['payload']['application'];
        $this->assertSame(['action' => 'plan', 'kind' => 'wordpress', 'root' => '/srv/site', 'name' => $plan['name'],
            'template_id' => $template['id'], 'template_revision' => 42, 'operator_id' => $operator], $request);
        foreach ([['profile_revision' => 2], ['sources' => ['/srv-other']], ['database_password' => 'no']] as $invalid) {
            $this->reply($id, ['application' => ['ok' => true, 'plan' => $invalid + $plan]], 400);
        }
        $this->reply($id, ['application' => ['ok' => true, 'plan' => $plan]]);
        $this->reply($id, ['application' => ['ok' => true, 'plan' => ['confirmation' => hash('sha256', 'other')] + $plan]]);
        $page = $this->get($this->base, ['operation' => $id])->body;
        $this->assertApplicationWarningBeforeConfirmation($page);
        foreach (['/mnt/copies', 'wp&lt;test&gt;'] as $label) {
            $this->assertStringContainsString($label, $page);
        }
        $this->assertStringNotContainsString($plan['confirmation'], $page);
        $this->assertStringNotContainsString($operator, $page);
        $saveForm = ['parent' => $id, 'revision' => $this->revision, 'request_id' => Crypto::uuid4()];
        $this->assertSame(403, $this->post($this->base . '/appsave', $saveForm)->status);
        $this->post($this->base . '/appsave', ['confirmation' => $plan['confirmation'], 'current' => self::PASSWORD] + $saveForm);
        $this->assertSame([], $this->applicationHeartbeat());
        $save = $this->send('appsave', $saveForm);
        $this->assertSame($save, $this->send('appsave', $saveForm));
        $wire = $this->applicationHeartbeat();
        $this->assertSame($wire, $this->applicationHeartbeat());
        $this->assertSame(['action' => 'save', 'confirmation' => $plan['confirmation'], 'operator_id' => $operator],
            $wire[0]['payload']['application']);
        $this->assertStringNotContainsString($plan['confirmation'], $this->app->commands()->find($id)['result_data']);
        $this->assertStringNotContainsString('workspace/appsave', $this->get($this->base, ['operation' => $id])->body);
        $this->reply($save, ['application' => ['ok' => true, 'task_id' => $template['id']]], 400);
        $taskId = Crypto::uuid4();
        $this->reply($save, ['application' => ['ok' => true, 'task_id' => $taskId]]);
        $this->reply($save, ['application' => ['ok' => true, 'task_id' => Crypto::uuid4()]]);
        $this->assertSame($taskId, $this->app->commands()->find($save)['task_id']);
        $this->assertSame($save, $this->send('appsave', $saveForm));
        $this->post($this->base . '/appsave', ['current' => self::PASSWORD, 'request_id' => Crypto::uuid4()] + $saveForm);
        $this->assertSame([], $this->applicationHeartbeat());
        $this->assertStringNotContainsString($plan['confirmation'], $this->app->commands()->find($save)['payload']);
        $audit = json_encode($this->app->db()->column('SELECT details FROM audit_log'));
        foreach ([$plan['confirmation'], 'copies', 'wp<test>', $operator] as $private) {
            $this->assertStringNotContainsString($private, $audit);
        }
        $this->assertSame([], $this->app->commands()->forTask($agent, $taskId));
        $this->assertSame([], $this->app->commands()->forAgent($agent));
        $this->checkEarlyApplicationReports($taskId);
        $this->config(2, [['id' => $taskId, 'name' => 'Daily', 'enabled' => true, 'revision' => 1,
            'application' => ['version' => 1, 'kind' => 'wordpress', 'plan_id' => str_repeat('A', 64)], 'destinations' => []]]);
        $taskUrl = "/agents/$agent/tasks/$taskId";
        $page = $this->get($taskUrl)->body;
        $this->assertStringContainsString('workspace/appdiscover', $page);
        $this->assertStringContainsString('?operation=' . $id, $page);
        $this->grant(['application']);
        $this->login('operator');
        $this->assertSame(404, $this->get($this->base, ['operation' => $id])->status);
        $this->assertStringNotContainsString('?operation=' . $id, $this->get($taskUrl)->body);
        $this->assertSame(403, $this->post($taskUrl . '/run')->status);
    }

    /** A run of a newly saved task can reach the panel before the next agent/config. */
    private function checkEarlyApplicationReports(string $taskId): void
    {
        $db = $this->app->db();
        $run = Crypto::uuid4();
        $storage = Crypto::uuid4();
        $private = '/srv/NEVER-LOG';
        $start = ['run_id' => $run, 'task_id' => $taskId, 'task_revision' => 1, 'backup_type' => 'full',
            'trigger' => 'manual', 'started_at' => gmdate('c')];
        $this->assertTrue($this->client->call('POST', 'agent/runs/start', $start)->ok());
        $this->assertTrue($this->client->call('POST', 'agent/runs/progress',
            ['run_id' => $run, 'phase' => 'copy', 'current_file' => $private])->ok());
        $this->assertNull($db->value('SELECT current_file FROM run_progress WHERE run_id = ?', [$run]));
        $finish = ['run_id' => $run, 'task_id' => $taskId, 'finished_at' => gmdate('c'), 'status' => 'warning',
            'error_message' => $private, 'log_tail' => $private, 'log_gz_b64' => base64_encode(gzencode($private)),
            'databases' => [['engine' => 'mysql', 'name' => $private, 'ok' => true]],
            'destinations' => [['destination_id' => $storage, 'set_name' => $private, 'status' => 'error', 'error' => $private]]];
        $this->assertTrue($this->client->call('POST', 'agent/runs/finish', $finish)->ok());
        $this->assertSame(0, $db->value('SELECT COUNT(*) FROM run_logs WHERE run_id = ?', [$run]));
        $this->assertStringNotContainsString('#restore-local', $this->get("/runs/$run")->body);
        $this->assertStringNotContainsString('NEVER-LOG', json_encode($db->one('SELECT * FROM runs WHERE id = ?', [$run])));
        $this->assertStringNotContainsString('NEVER-LOG',
            json_encode($db->one('SELECT * FROM run_destinations WHERE run_id = ?', [$run])));
        $this->assertTrue($this->client->call('POST', 'agent/inventory', ['destinations' => [[
            'task_id' => $taskId, 'destination_id' => $storage, 'kind' => 'local', 'path' => $private, 'sets' => [],
        ]]])->ok());
        $this->assertSame(0, $db->value('SELECT COUNT(*) FROM storage_space WHERE task_id = ?', [$taskId]));
    }

    public function testApplicationWorkspaceRecheckPreservesIdentityAndRejectsChangedOrExpiredApproval(): void
    {
        $this->applicationHeartbeat();
        [$discover, $template, $task, $plan] = $this->discoverApplications();
        $form = ['parent' => $discover, 'replace_id' => $task['id'], 'name' => 'Daily'];
        $probe = $this->send('appplan', $form);
        $request = $this->applicationHeartbeat()[0]['payload']['application'];
        $this->assertSame($task['id'], $request['replace_id']);
        $this->assertSame(7, $request['replace_revision']);
        $this->assertSame($template['id'], $request['template_id']);
        $this->assertSame(42, $request['template_revision']);
        $plan = ['previous_sources' => ['/srv/old'], 'changes' => ['sources']] + $plan;
        $blocked = ['blocked' => 'unavailable', 'sources' => [], 'changes' => ['missing']] + $plan;
        unset($blocked['confirmation']);
        $this->reply($probe, ['application' => ['ok' => true, 'plan' => $blocked]]);
        $page = $this->get($this->base, ['operation' => $probe])->body;
        $this->assertStringContainsString('/srv/old', $page);
        $this->assertStringNotContainsString('workspace/appsave', $page);
        $this->assertStringNotContainsString(e($this->app->lang()->get('workspace.app_logical_warning')), $page);
        $this->post($this->base . '/appsave', ['parent' => $probe, 'revision' => $this->revision, 'request_id' => Crypto::uuid4(),
            'current' => self::PASSWORD]);
        $this->assertSame([], $this->applicationHeartbeat());
        $old = $this->send('appplan', $form);
        $this->applicationHeartbeat();
        $this->reply($old, ['application' => ['ok' => true, 'plan' => ['confirmation' => hash('sha256', 'old')] + $plan]]);
        $id = $this->send('appplan', $form);
        $this->applicationHeartbeat();
        $this->reply($id, ['application' => ['ok' => true, 'plan' => $plan]]);
        $this->assertApplicationWarningBeforeConfirmation($this->get($this->base, ['operation' => $id])->body);
        $this->assertStringNotContainsString('workspace/appsave', $this->get($this->base, ['operation' => $old])->body);
        $this->post($this->base . '/appsave', ['parent' => $old, 'revision' => $this->revision, 'request_id' => Crypto::uuid4(),
            'current' => self::PASSWORD]);
        $this->assertSame([], $this->applicationHeartbeat());
        $save = $this->send('appsave', ['parent' => $id]);
        $this->applicationHeartbeat();
        $this->reply($save, ['application' => ['ok' => true, 'task_id' => Crypto::uuid4()]], 400);
        $this->reply($save, ['application' => ['ok' => false, 'code' => 'changed']], 200, 'rejected');
        $this->assertSame(['code' => 'changed'], json_decode($this->app->commands()->find($save)['result_data'], true));
        $retry = $this->send('appplan', $form);
        $this->applicationHeartbeat();
        $this->reply($retry, ['application' => ['ok' => true, 'plan' => ['confirmation' => hash('sha256', 'retry')] + $plan]]);
        $retrySave = $this->send('appsave', ['parent' => $retry]);
        $this->applicationHeartbeat();
        $this->reply($retrySave, ['application' => ['ok' => true, 'task_id' => $task['id']]]);
        $this->assertSame($task['id'], $this->app->commands()->find($retrySave)['task_id']);
        $expiry = $this->send('appplan', $form);
        $this->applicationHeartbeat();
        $this->reply($expiry, ['application' => ['ok' => true, 'plan' => $plan]]);
        $this->app->db()->exec('UPDATE commands SET expires_at = ? WHERE id = ?', [Time::db(time() - 1), $expiry]);
        $this->post($this->base . '/appsave', ['parent' => $expiry, 'revision' => $this->revision,
            'request_id' => Crypto::uuid4(), 'current' => self::PASSWORD]);
        $this->assertSame([], $this->applicationHeartbeat());
        $this->app->commands()->expire(time());
        $this->assertStringNotContainsString($plan['confirmation'], $this->app->commands()->find($expiry)['result_data']);
    }

    public function testApplicationWorkspaceDelegationCannotReuseAnOlderLeaseOrOtherOperations(): void
    {
        $this->applicationHeartbeat();
        $this->grant(['browse', 'check', 'helper', 'run', 'database', 'run_database']);
        $this->login('operator');
        $this->assertSame(403, $this->post($this->base . '/appdiscover')->status);
        $this->login('owner');
        $this->grant(['application']);
        $this->login('operator');
        foreach (['connections', 'run', 'dbdiscover', 'list', 'check'] as $action) {
            $this->assertSame(403, $this->post($this->base . '/' . $action)->status);
        }
        [$discover, $template, , $plan] = $this->discoverApplications();
        $form = ['parent' => $discover, 'site' => '0', 'name' => 'Daily', 'template_id' => $template['id']];
        $id = $this->send('appplan', $form);
        $this->applicationHeartbeat();
        $this->login('owner');
        $this->assertSame(404, $this->get($this->base, ['operation' => $discover])->status);
        $this->grant([]);
        $this->reply($id, ['application' => ['ok' => true, 'plan' => $plan]], 400);
        $this->grant(['application']);
        $this->login('operator');
        $this->assertSame(404, $this->get($this->base, ['operation' => $discover])->status);
        $this->post($this->base . '/appplan', $form + ['request_id' => Crypto::uuid4(), 'revision' => $this->revision]);
        $this->assertSame([], $this->applicationHeartbeat());
        $pending = $this->send('appdiscover');
        $this->revision = hash('sha256', 'new roots');
        $this->assertSame([], $this->applicationHeartbeat());
        $this->assertSame('cancelled', $this->app->commands()->find($pending)['status']);
        $this->assertSame(403, $this->post($this->base . '/appdiscover')->status);
    }

    private function databaseHeartbeat(array $extra = []): array
    {
        return $this->heartbeat($extra + ['remote_restore' => true, 'workspace' => [
            'version' => 1, 'revision' => $this->revision, 'browse' => true, 'check' => true, 'helper' => false, 'database' => true,
        ]]);
    }

    /** @return array{string, array, array} */
    private function inspectDatabases(): array
    {
        $agent = $this->client->agentId;
        $instance = ['id' => hash('sha256', 'instance'), 'engine' => 'postgresql', 'version' => '16.12', 'port' => 5432, 'ready' => true];
        $cold = ['id' => hash('sha256', 'cold'), 'engine' => 'mariadb', 'port' => 3306, 'version' => '?',
            'ready' => false, 'code' => 'access_denied'];
        $databases = [
            ['id' => hash('sha256', 'one'), 'name' => '1С основные средства'],
            ['id' => hash('sha256', 'two'), 'name' => '1С Склад <доп>'],
            ['id' => hash('sha256', 'three'), 'name' => 'Не выбрана'],
        ];
        $this->assertStringContainsString('workspace/dbdiscover', $this->get("/agents/$agent")->body);
        $discover = $this->send('dbdiscover');
        $wire = $this->databaseHeartbeat();
        $this->assertSame('workspace.database', $wire[0]['kind']);
        $this->assertSame('discover', $wire[0]['payload']['database']['action']);
        $this->assertMatchesRegularExpression('/^[a-f0-9]{64}$/', $wire[0]['payload']['database']['operator_id']);
        $this->assertSame($wire, $this->databaseHeartbeat());
        $this->reply($discover, ['database' => ['ok' => true, 'instances' => [$instance + ['path' => '/hidden']]]], 400);
        $this->reply($discover, ['database' => ['ok' => true, 'instances' => [$instance, $cold]]]);
        $this->assertStringContainsString('PostgreSQL 16.12', $this->get($this->base, ['operation' => $discover])->body);
        $this->post($this->base . '/dbinspect', ['revision' => $this->revision, 'request_id' => Crypto::uuid4(),
            'parent' => $discover, 'instance_id' => $cold['id']]);
        $this->assertSame([], $this->databaseHeartbeat());
        $inspect = $this->send('dbinspect', ['parent' => $discover, 'instance_id' => $instance['id']]);
        $request = $this->databaseHeartbeat()[0]['payload']['database'];
        $this->assertSame($instance['id'], $request['instance_id']);
        $this->assertArrayNotHasKey('parent', $request);
        $this->reply($inspect, ['database' => ['ok' => true, 'instance' => $instance, 'databases' => $databases]]);
        $page = $this->get($this->base, ['operation' => $inspect])->body;
        $this->assertStringContainsString('1С Склад &lt;доп&gt;', $page);
        $this->assertStringNotContainsString($request['operator_id'], $page);
        return [$inspect, $instance, $databases];
    }

    public function testDatabaseWizardConfirmsOnlySelectedIdsAndIndependentDestinations(): void
    {
        $this->assertSame(403, $this->post($this->base . '/dbdiscover')->status);
        $this->databaseHeartbeat();
        $agent = $this->client->agentId;
        $this->assertStringContainsString('workspace/dbdiscover', $this->get("/agents/$agent/tasks/new")->body);
        [$inspection, $instance, $rows] = $this->inspectDatabases();
        $selected = [$rows[1], $rows[0]];
        $ids = array_column($selected, 'id');
        $form = ['parent' => $inspection, 'ids' => $ids];
        $trial = $this->send('dbtrial', $form);
        $wire = $this->databaseHeartbeat()[0]['payload']['database'];
        $this->assertSame($ids, $wire['ids']);
        $this->assertArrayNotHasKey('destinations', $wire);
        $this->reply($trial, ['database' => ['ok' => true, 'instance' => $instance, 'databases' => $rows]], 400);
        $this->reply($trial, ['database' => ['ok' => true, 'instance' => $instance, 'databases' => $selected]]);
        $this->assertStringContainsString('data-trial-result', $this->get($this->base, ['operation' => $trial])->body);

        $inputs = ['name' => 'Суточная копия', 'hour' => '2', 'format' => 'zip', 'destinations' => ['/srv/out', '/mnt/копии']];
        foreach ([['ids' => [$ids[0], $ids[0]]], ['ids' => [hash('sha256', 'missing')]], ['ids' => ['1С Склад']],
            ['instance_id' => $instance['id']], ['ids' => []], ['ids' => ['name' => $ids[0]]], ['ids' => [[$ids[0]]]],
            ['destinations' => ['/srv/out', '/srv/out/sub']], ['destinations' => ['/srv/out/../private']],
            ['destinations' => ['/1', '/2', '/3', '/4', '/5']], ['destinations' => []], ['destinations' => ['https://invalid']],
            ['destinations' => ['/srv/out', '/srv/out']], ['name' => str_repeat('Я', 65)], ['hour' => '24'], ['format' => 'tar'],
            ['task' => '{}'], ['db_servers' => '{}'], ['secret' => 'invalid'], ['operator_id' => hash('sha256', 'operator')]] as $invalid) {
            $this->post($this->base . '/dbplan', $invalid + $inputs + $form + ['revision' => $this->revision, 'request_id' => Crypto::uuid4()]);
        }
        $this->assertSame([], $this->databaseHeartbeat());
        $plan = $this->send('dbplan', $inputs + $form);
        $wire = $this->databaseHeartbeat()[0]['payload']['database'];
        $this->assertSame(2, $wire['hour']);
        $this->assertSame($inputs['destinations'], $wire['destinations']);
        $this->assertSame($ids, $wire['ids']);
        $secret = bin2hex(random_bytes(16));
        $response = ['ok' => true, 'instance' => $instance, 'databases' => $selected, 'hour' => 2,
            'confirmation' => $secret, 'free_bytes' => [999999, 888888], 'zone' => 'Europe/Moscow', 'next_utc' => '2027-01-02T23:00:00Z'] + $inputs;
        foreach ([['destinations' => array_reverse($inputs['destinations'])], ['hour' => 7], ['databases' => array_reverse($selected)],
            ['databases' => [['name' => 'changed'] + $selected[0], $selected[1]]], ['free_bytes' => [1]], ['unexpected' => 'extra']] as $invalid) {
            $this->reply($plan, ['database' => $invalid + $response], 400);
        }
        $this->reply($plan, ['database' => $response]);
        $page = $this->get($this->base, ['operation' => $plan])->body;
        $this->assertStringContainsString('workspace/dbsave', $page);
        $this->assertStringContainsString('/mnt/копии', $page);
        $this->assertStringNotContainsString('Не выбрана', $page);
        $this->assertStringNotContainsString($secret, $page);
        $this->assertStringContainsString('value="/mnt/копии"', $this->get($this->base, ['operation' => $inspection, 'edit' => $plan])->body);
        $saveForm = ['revision' => $this->revision, 'parent' => $plan, 'request_id' => Crypto::uuid4()];
        $this->assertSame(403, $this->post($this->base . '/dbsave', $saveForm)->status);
        $this->post($this->base . '/dbsave', $saveForm + ['current' => self::PASSWORD, 'destinations' => ['/srv/different']]);
        $this->assertSame([], $this->databaseHeartbeat());
        $save = $this->send('dbsave', $saveForm);
        $this->assertSame($save, $this->send('dbsave', $saveForm));
        $wire = $this->databaseHeartbeat()[0]['payload']['database'];
        $this->assertSame(['action', 'confirmation', 'operator_id'], array_keys($wire));
        $this->assertSame($secret, $wire['confirmation']);
        $taskId = Crypto::uuid4();
        $this->reply($save, ['database' => ['ok' => true, 'task_id' => $taskId]]);
        $this->post($this->base . '/dbsave', ['request_id' => Crypto::uuid4(), 'current' => self::PASSWORD] + $saveForm);
        $this->assertSame([], $this->databaseHeartbeat());
        $this->assertStringNotContainsString($secret, json_encode($this->app->db()->all('SELECT * FROM commands')));
        $this->assertStringNotContainsString('копии', json_encode($this->app->db()->all('SELECT * FROM audit_log'), JSON_UNESCAPED_UNICODE));
        $this->assertSame(0, $this->app->db()->value('SELECT COUNT(*) FROM tasks'), 'A save receipt is not a signed configuration snapshot.');
        $this->config(2, [['id' => $taskId, 'name' => 'Суточная копия', 'enabled' => true, 'revision' => 1, 'workspace_database' => true]]);
        $this->assertStringContainsString('?operation=' . $plan, $this->get("/agents/$agent/tasks/$taskId")->body);
        $this->assertSame([], $this->app->commands()->forTask($agent, $taskId));
        $this->grant(['database', 'check']);
        $this->login('operator');
        $this->assertStringNotContainsString($plan, $this->get("/agents/$agent/tasks/$taskId")->body);
    }

    public function testDatabaseAccessSeparatesGrantCheckRunAndOwnerControl(): void
    {
        $this->databaseHeartbeat();
        $this->grant(['database', 'check']);
        $this->login('operator');
        [$inspection, , $rows] = $this->inspectDatabases();
        $form = ['parent' => $inspection, 'ids' => [$rows[0]['id']], 'name' => 'Backup', 'format' => 'none',
            'hour' => '2', 'destinations' => ['/srv/out'], 'revision' => $this->revision, 'request_id' => Crypto::uuid4()];
        $this->assertSame(403, $this->post($this->base . '/dbplan', $form)->status);
        foreach (['dbtrial', 'dbrun', 'dbstop', 'dbdelete', 'connections'] as $action) {
            $this->assertSame(403, $this->post($this->base . '/' . $action)->status);
        }
        $plan = $this->send('dbplan', ['hour' => '-1'] + $form);
        $this->assertCount(1, $this->databaseHeartbeat());
        $this->reply($plan, ['database' => ['ok' => false, 'code' => 'volume_changed', 'error' => '/private']], 400, 'failed');
        $this->reply($plan, ['database' => ['ok' => false, 'code' => 'volume_changed']], 200, 'failed');
        $this->assertStringContainsString('data-workspace-error', $this->get($this->base, ['operation' => $plan])->body);
        $this->login('owner');
        $this->assertSame(404, $this->get($this->base, ['operation' => $inspection])->status);
        $this->grant(['database', 'run_database']);
        $this->login('operator');
        $this->assertSame(404, $this->get($this->base, ['operation' => $inspection])->status);
        $this->assertSame(403, $this->post($this->base . '/dbplan', $form)->status);
        $request = $this->send('dbdiscover');
        $this->assertSame([], $this->heartbeat());
        $this->assertSame('cancelled', $this->app->commands()->find($request)['status']);
        $this->assertSame(403, $this->get($this->base)->status);
    }

    private function restoreForExport(bool $database, array $outcome = []): array
    {
        $agent = $this->client->agentId;
        $task = Crypto::uuid4();
        $destination = Crypto::uuid4();
        $url = "/agents/$agent/tasks/$task/backup-restore";
        $beat = ['restore_export' => hash('sha256', 'approved directory'), 'config_revision' => 2];
        $this->databaseHeartbeat($beat);
        $this->config(2, [['id' => $task, 'name' => 'Restore test', 'enabled' => true, 'revision' => 1,
            'destinations' => [['id' => $destination, 'kind' => 'local', 'path' => '/private/backup']]]
            + ($database ? ['workspace_database' => true] : [])]);
        $job = $this->app->commands()->queue($agent, 'restore.start',
            ['task_id' => $task, 'set_run_id' => Crypto::uuid4(), 'destination_id' => $destination], $this->app->users()->find(1));
        $this->assertSame($job, $this->databaseHeartbeat($beat)[0]['id']);
        $form = ['job_id' => $job, 'approval' => $beat['restore_export'], 'current' => self::PASSWORD];
        $result = ['job_id' => $job, 'state' => 'running'];
        $this->assertTrue($this->client->call('POST', "agent/commands/$job/result", ['status' => 'done', 'restore' => ['job' => $result]])->ok());
        $this->post("$url/export", $form);
        $this->assertSame([], $this->databaseHeartbeat($beat));
        $this->post("$url/status", ['job_id' => $job]);
        $status = $this->databaseHeartbeat($beat)[0]['id'];
        $result = $outcome + ['state' => 'success', 'files_restored' => 1, 'files_failed' => 0, 'files_skipped' => 0,
            'warnings' => 0, 'export_task_revision' => 1] + $result;
        $this->assertTrue($this->client->call('POST', "agent/commands/$status/result", ['status' => 'done', 'restore' => ['job' => $result]])->ok());
        $this->assertSame(!$outcome, str_contains($this->get($url)->body, "$url/export"));
        return [$url, $beat, $form, $task];
    }

    public function testRestoreExportRequiresOwnerAndOneTimeCommitForThisCompletedJob(): void
    {
        [$url, $beat, $form, $task] = $this->restoreForExport(true);
        $this->assertSame(403, $this->post("$url/export", $form, false)->status);
        $this->assertSame(403, $this->post("$url/export", ['current' => 'wrong'] + $form)->status);
        $this->assertSame(403, $this->post("$url/export", ['target' => '/private/'] + $form)->status);
        $this->post("$url/export", ['job_id' => Crypto::uuid4()] + $form);
        $this->post("$url/export", ['approval' => hash('sha256', 'old')] + $form);
        $this->login('operator');
        $this->assertSame(403, $this->post("$url/export", $form)->status);
        $this->login('owner');
        $this->assertSame([], $this->databaseHeartbeat($beat));
        $this->assertSame(303, $this->post("$url/export", $form)->status);
        $this->post("$url/export", $form);
        $commands = $this->databaseHeartbeat($beat);
        $this->assertCount(1, $commands);
        $export = $commands[0];
        $this->assertSame('restore.export', $export['kind']);
        $payload = $export['payload'];
        $job = $form['job_id'];
        $this->assertSame(['task_id' => $task, 'job_id' => $job, 'task_revision' => 1, 'approval' => $form['approval']], $payload);
        $path = "agent/commands/{$export['id']}";
        $receipt = ['job_id' => $job, 'bytes' => 500, 'sha256' => hash('sha256', 'test zip'), 'path' => 'PRIVATE-FILE'];
        $done = ['status' => 'done', 'restore' => ['export' => $receipt], 'message' => 'PRIVATE-FILE'];
        $this->assertSame(400, $this->client->call('POST', "$path/result", $done)->status);
        $this->assertFalse($this->client->call('POST', "$path/restore-export", ['job_id' => Crypto::uuid4()] + $payload)->data()['permitted']);
        $this->assertTrue($this->client->call('POST', "$path/restore-export", $payload)->data()['permitted']);
        $this->assertFalse($this->client->call('POST', "$path/restore-export", $payload)->data()['permitted']);
        $this->assertTrue($this->client->call('POST', "$path/result", $done)->ok());
        $page = $this->get($url)->body;
        $this->assertStringContainsString("/srv/custos-restores/$job.zip", $page);
        $this->assertStringContainsString($receipt['sha256'], $page);
        $this->assertStringNotContainsString("$url/export", $page);
        $stored = json_encode($this->app->commands()->find($export['id']));
        $this->assertStringNotContainsString(self::PASSWORD, $stored);
        $this->assertStringNotContainsString('PRIVATE-FILE', $stored);
    }

    public function testRestoreExportRechecksDowngradeAndRevocationDuringPreparation(): void
    {
        [$url, $beat, $form] = $this->restoreForExport(false);
        $this->post("$url/export", $form);
        $this->assertSame([], $this->databaseHeartbeat());
        $this->assertStringNotContainsString("$url/export", $this->get($url)->body);
        $this->assertSame([], $this->databaseHeartbeat($beat));
        $this->post("$url/export", $form);
        $export = $this->databaseHeartbeat($beat)[0];
        $this->app->users()->setPassword(1, 'different-password');
        $this->assertFalse($this->client->call('POST', "agent/commands/{$export['id']}/restore-export", $export['payload'])->data()['permitted']);
    }

    public function testRestoreExportRefusesPartialResultsAndJobsRequestedByAnotherAccount(): void
    {
        [$url, $beat, $form] = $this->restoreForExport(false, ['files_skipped' => 1]);
        $this->post("$url/export", $form);
        $this->assertSame([], $this->databaseHeartbeat($beat));
        [$url, $beat, $form] = $this->restoreForExport(false);
        $this->app->db()->exec('UPDATE users SET workspace_owner = 1 WHERE id = ?', [$this->operator]);
        $this->login('operator');
        $this->assertStringNotContainsString("$url/export", $this->get($url)->body);
        $this->post("$url/export", $form);
        $this->assertSame([], $this->databaseHeartbeat($beat));
    }

    public function testOnlyProtectedTaskCanRunAndOnlyOwnerCanRestoreOrDelete(): void
    {
        $this->databaseHeartbeat();
        $agent = $this->client->agentId;
        $taskId = Crypto::uuid4();
        $url = "/agents/$agent/tasks/$taskId";
        $info = ['id' => $taskId, 'name' => 'Daily', 'enabled' => true, 'revision' => 1, 'workspace_database' => true,
            'db_servers' => [['workspace_instance_id' => 'SECRET', 'include' => ['SECRET']]], 'destinations' => [['path' => '/SECRET']]];
        $this->config(2, [$info]);
        $task = $this->app->tasks()->find($agent, $taskId);
        $this->assertStringNotContainsString('SECRET', $task['data']);
        $this->assertStringContainsString('workspace_database', $task['data']);
        $this->assertSame('application.local', TaskForm::editError(json_decode($task['data'], true), 'linux'));
        $page = $this->get($url)->body;
        $this->assertStringContainsString('workspace/dbdelete', $page);
        $this->assertStringNotContainsString('id="restore-local"', $page);
        $this->assertSame(303, $this->get("/agents/$agent/tasks/new", ['from' => $taskId])->status);
        foreach (['run', 'stop', 'delete', 'enable', 'disable'] as $action) {
            $this->assertSame(403, $this->post("$url/$action")->status);
        }
        $this->grant(['database', 'run_database']);
        $this->login('operator');
        $this->assertSame(403, $this->get("$url/backup-restore")->status);
        $this->assertSame(403, $this->post("$url/backup-restore/list")->status);
        $this->assertSame(403, $this->post($this->base . '/dbdelete')->status);
        $this->post($this->base . '/dbrun', ['request_id' => Crypto::uuid4(), 'revision' => $this->revision,
            'task_id' => Crypto::uuid4(), 'current' => self::PASSWORD]);
        $this->assertSame([], $this->databaseHeartbeat());
        foreach (['run', 'stop'] as $action) {
            $operation = $this->send('db' . $action, ['task_id' => $taskId]);
            $wire = $this->databaseHeartbeat()[0]['payload']['database'];
            $this->assertSame($taskId, $wire['task_id']);
            $this->assertSame($action, $wire['action']);
            $this->reply($operation, ['database' => ['ok' => true]]);
            $this->assertStringContainsString($url, $this->get($this->base, ['operation' => $operation])->body);
        }
        $run = Crypto::uuid4();
        $start = ['run_id' => $run, 'task_id' => $taskId, 'task_revision' => 1,
            'backup_type' => 'full', 'trigger' => 'remote', 'started_at' => gmdate('c')];
        $this->assertTrue($this->client->call('POST', 'agent/runs/start', $start)->ok());
        $this->databaseHeartbeat(['state' => 'running', 'running' => ['task_id' => $taskId, 'run_id' => $run]]);
        $this->assertStringContainsString('workspace/dbstop', $this->get($this->base)->body);
        $finish = ['run_id' => $run, 'task_id' => $taskId, 'finished_at' => gmdate('c'), 'status' => 'error',
            'error_message' => 'workspace_database:storage', 'log_tail' => 'SECRET', 'databases' => [
                ['engine' => 'postgresql', 'name' => '#2', 'bytes' => 32, 'ok' => true, 'error' => 'SECRET'],
                ['engine' => 'postgresql', 'name' => 'SECRET', 'ok' => false, 'credential' => 'SECRET']],
            'destinations' => [['destination_id' => Crypto::uuid4(), 'set_name' => '#3', 'error' => 'SECRET', 'status' => 'error']]];
        $response = $this->client->call('POST', 'agent/runs/finish', $finish);
        $this->assertTrue($response->ok(), $response->describe());
        $report = $this->get('/runs/' . $run)->body;
        $this->assertStringContainsString('#2', $report);
        $this->assertStringContainsString('#3', $report);
        $this->assertStringNotContainsString('#restore-local', $report);
        $this->assertStringNotContainsString('SECRET', $report);
        $this->assertStringNotContainsString('workspace_database:storage', $report);
        $this->assertStringNotContainsString('SECRET', json_encode($this->app->db()->all('SELECT * FROM runs')));
        $machine = $this->get("/agents/$agent")->body;
        $this->assertStringContainsString(t('machine.copies.target', ['n' => '#3']), $machine);
        $this->assertStringNotContainsString($finish['destinations'][0]['destination_id'], $machine);
        $this->assertStringNotContainsString("$url/backup-restore", $machine);
        $this->login('owner');
        $this->databaseHeartbeat();
        $this->assertSame(200, $this->get("$url/backup-restore")->status);
        $this->assertSame(303, $this->post("$url/backup-restore/list")->status);
        $list = $this->databaseHeartbeat()[0];
        $this->assertSame('restore.list', $list['kind']);
        $destination = $finish['destinations'][0]['destination_id'];
        $setRun = Crypto::uuid4();
        $result = ['sets' => [['set_run_id' => $setRun, 'destination_id' => $destination, 'destination_number' => 4, 'name' => 'Daily',
            'started_at' => gmdate('c'), 'backup_type' => 'full', 'storage' => 'zip', 'parts' => 1, 'bytes' => 184]],
            'truncated' => false, 'partial' => false];
        $this->assertTrue($this->client->call('POST', "agent/commands/{$list['id']}/result", ['status' => 'done', 'restore' => $result])->ok());
        $restorePage = $this->get("$url/backup-restore")->body;
        $this->assertStringContainsString('workspace-db-restore', $restorePage);
        $this->assertStringContainsString('#4', $restorePage);
        $this->assertStringNotContainsString('#3', $restorePage);
        $this->assertSame(303, $this->post("$url/backup-restore/start", ['list_id' => $list['id'], 'set' => "$setRun:$destination",
            'path' => '/ignored', 'database' => 'ignored'])->status);
        $restore = $this->databaseHeartbeat()[0];
        $this->assertSame('restore.start', $restore['kind']);
        $this->assertSame(['task_id' => $taskId, 'set_run_id' => $setRun, 'destination_id' => $destination], $restore['payload']);
        $form = ['task_id' => $taskId, 'revision' => $this->revision, 'task_revision' => '1', 'current' => self::PASSWORD];
        $this->assertSame(403, $this->post($this->base . '/dbdelete', ['task_revision' => '2'] + $form)->status);
        $this->assertSame(403, $this->post($this->base . '/dbdelete', ['current' => 'wrong'] + $form)->status);
        $this->assertSame(303, $this->post($this->base . '/dbdelete', $form)->status);
        $delete = $this->databaseHeartbeat()[0];
        $this->assertSame('task.delete', $delete['kind']);
        $this->assertSame(['task_id' => $taskId, 'workspace_database' => true, 'task_revision' => 1], $delete['payload']);
        $this->assertSame($this->revision, $delete['workspace_revision']);
    }
}
