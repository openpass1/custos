<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\RegistrationKey;
use Custos\Domain\TaskForm;
use Custos\Http\Request;
use Custos\Http\Response;
use Custos\Infra\Config;
use Custos\Infra\Crypto;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use Custos\Tools\AgentClient;
use PHPUnit\Framework\Attributes\RunTestsInSeparateProcesses;
use PHPUnit\Framework\TestCase;

#[RunTestsInSeparateProcesses]
final class ServiceSettingsWebTest extends TestCase
{
    private App $app;
    private AgentClient $client;
    private string $path;
    private array $task;
    private const LOCAL = ['allow_remote_edit' => true, 'log_retention_days' => 28, 'default_log_level' => 'files'];
    private const CURRENT = ['language' => 'en', 'history_retention_days' => 87, 'process_priority' => 'low',
        'debug_logging' => false, 'program_password_set' => true] + self::LOCAL;

    protected function setUp(): void
    {
        TestEnv::app($this);
        $url = 'https://custos.test';
        $app = $this->app = new App(Config::fromArray(['url' => $url] + TestEnv::config(), dirname(__DIR__, 2)));
        $app->users()->create('owner', 'panel-fixture-password');
        $client = $this->client = new AgentClient($url, TestEnv::agentKey(1), null, null, TestEnv::transport($app));
        $code = RegistrationKey::code($app->settings()->get('registration_key'), $app->keys()->fingerprint());
        $registered = $client->register($code, ['hostname' => 'SERVICE-01', 'machine_guid' => Crypto::uuid4(), 'edition' => 'linux',
            'os' => 'Ubuntu 24.04', 'agent_version' => '2.0.0', 'time_zone' => 'UTC']);
        $this->assertTrue($registered['ok'], $registered['reason']);
        $app->agents()->approve($client->agentId);
        $this->path = '/agents/' . $client->agentId . '/settings';
        $this->task = ['revision' => 1, 'name' => 'Daily', 'updated_at' => Time::isoNow(), 'updated_by' => 'local:owner']
            + TaskForm::defaults(['edition' => 'linux']);
        $app->handle(new Request('GET', '/login', https: true));
        $response = $app->handle(new Request('POST', '/login', https: true, post: [
            '_csrf' => $_SESSION['csrf'], 'login' => 'owner', 'password' => 'panel-fixture-password',
        ]));
        $this->assertSame(303, $response->status);
    }

    protected function tearDown(): void
    {
        if (session_status() === PHP_SESSION_ACTIVE) {
            session_destroy();
        }
    }

    private function report(int $revision, array $settings): void
    {
        $result = $this->client->call('POST', 'agent/config', [
            'config_revision' => $revision, 'settings' => $settings, 'credentials' => [],
            'tasks' => [$this->task], 'deleted_task_ids' => [], 'changed' => [], 'overwritten' => [],
        ]);
        $this->assertTrue($result->ok(), $result->describe());
    }

    private function heartbeat(int $revision, array $machine = ['edition' => 'linux']): array
    {
        $result = $this->client->call('POST', 'agent/heartbeat', $machine + [
            'agent_version' => '2.0.0', 'config_revision' => $revision, 'state' => 'idle',
            'time_zone' => 'UTC', 'running' => null, 'queue' => [],
        ]);
        $this->assertTrue($result->ok() && $result->signed, $result->describe());
        return $result->data()['commands'];
    }

    private function get(?string $path = null): string
    {
        $response = $this->app->handle(new Request('GET', $path ?? $this->path, https: true));
        $this->assertSame(200, $response->status, $response->body);
        return $response->body;
    }

    private function post(int $revision, array $fields): Response
    {
        return $this->app->handle(new Request('POST', $this->path, https: true, post: [
            '_csrf' => $_SESSION['csrf'], 'base_revision' => (string) $revision,
        ] + $fields));
    }

    public function testFreshAndUpgradedAgentSendOnlyChangedAndSupportedFields(): void
    {
        $this->assertStringContainsString('data-scope disabled', $this->get());
        $this->assertSame(422, $this->post(0, ['log_retention_days' => '30'])->status);
        $this->report(1, self::LOCAL);
        $page = $this->get();
        $this->assertStringContainsString('name="log_retention_days"', $page);
        $this->assertStringNotContainsString('name="history_retention_days"', $page);
        $this->assertSame(422, $this->post(1, ['history_retention_days' => '33'])->status);
        $this->assertSame([], $this->heartbeat(1, ['edition' => 'linux', 'linux_client' => 'desktop']));
        $this->report(2, self::CURRENT + ['future_permission' => 'PRIVATE', 'tray_mode' => 'full', 'allow_all_users_edit' => false]);
        $this->assertStringNotContainsString('PRIVATE', $this->app->agents()->find($this->client->agentId)['settings']);
        $page = $this->get();
        foreach (['language', 'default_log_level', 'process_priority', 'history_retention_days'] as $name) {
            $this->assertStringContainsString('name="' . $name . '"', $page);
        }
        foreach (['PRIVATE', 'name="debug_logging"', 'name="tray_mode"', 'name="program_password"', 'name="allow_all_users_edit"'] as $text) {
            $this->assertStringNotContainsString($text, $page);
        }
        $this->assertStringContainsString('id="service-retention"', $page);
        $taskPage = $this->get('/agents/' . $this->client->agentId . '/tasks/' . $this->task['id']);
        $this->assertStringContainsString($this->app->lang()->get('task_form.fold.vss_linux'), $taskPage);
        $this->assertStringContainsString('/edit#task-retention', $taskPage);
        $this->assertStringContainsString('/settings#service-retention', $taskPage);
        $this->assertSame(1, substr_count($taskPage, $this->app->lang()->get('task.rotation.count', ['n' => 12])));
        $this->assertStringContainsString($this->app->lang()->get('task_form.log_level.files'), $taskPage);
        $this->assertSame(409, $this->post(1, ['log_retention_days' => '35'])->status);
        foreach (['debug_logging' => '1', 'allow_all_users_edit' => '1', 'password_action' => 'reset', 'tray_mode' => 'status',
                  'allow_remote_edit' => '1', 'server_url' => 'PRIVATE', 'language' => 'no', 'future_permission' => '1',
                  'log_retention_days' => '3651', 'history_retention_days' => '0', 'default_log_level' => ['files']] as $name => $invalid) {
            $this->assertSame(422, $this->post(2, [$name => $invalid])->status, $name);
        }
        $this->assertSame([], $this->heartbeat(2));
        $this->assertSame(303, $this->post(2, ['language' => 'ru', 'default_log_level' => 'files', 'log_retention_days' => '35'])->status);
        $this->assertSame(422, $this->post(2, ['language' => 'ru'])->status);
        $this->assertStringContainsString('data-scope disabled', $this->get());
        $commands = $this->heartbeat(2);
        $this->assertCount(1, $commands);
        $this->assertSame('settings.update', $commands[0]['kind']);
        $this->assertSame(['settings' => ['language' => 'ru', 'log_retention_days' => 35], 'base_revision' => 2], $commands[0]['payload']);
        $this->assertSame([], $this->heartbeat(2));
    }

    public function testRevocationAndNewSnapshotStopQueuedEditsEvenOnOlderAgents(): void
    {
        $this->report(1, self::LOCAL);
        $this->assertSame(303, $this->post(1, ['log_retention_days' => '31'])->status);
        $this->assertSame([], $this->heartbeat(2));
        $this->assertSame('cancelled', $this->app->db()->value("SELECT status FROM commands WHERE kind = 'settings.update'"));
        $this->report(2, self::CURRENT);
        $this->assertSame(303, $this->post(2, ['log_retention_days' => '32'])->status);
        $this->report(3, ['allow_remote_edit' => false] + self::CURRENT);
        $this->assertSame([], $this->heartbeat(3));
        $this->assertSame(422, $this->post(3, ['log_retention_days' => '33'])->status);
        $this->assertSame(2, $this->app->db()->value("SELECT COUNT(*) FROM commands WHERE kind = 'settings.update' AND status = 'cancelled'"));
        $this->report(4, self::CURRENT);
        $older = $this->client->call('POST', 'agent/config', [
            'config_revision' => 5, 'credentials' => [], 'tasks' => [$this->task], 'deleted_task_ids' => [],
            'changed' => [], 'overwritten' => [],
        ]);
        $this->assertTrue($older->ok(), $older->describe());
        $this->assertStringNotContainsString('name="log_retention_days"', $this->get());
        $this->assertSame(422, $this->post(5, ['log_retention_days' => '34'])->status);
    }

    public function testPasswordStateDoesNotExposeAVerifierAndMacHasNoWindowsTray(): void
    {
        $this->heartbeat(1, ['edition' => 'macos']);
        $this->report(1, self::CURRENT + ['allow_all_users_edit' => true, 'tray_mode' => 'status']);
        $page = $this->get();
        $this->assertStringContainsString($this->app->lang()->get('agent_settings.password.state.set'), $page);
        $this->assertStringNotContainsString('name="tray_mode"', $page);
        $this->assertSame(422, $this->post(1, ['tray_mode' => 'full'])->status);
        $this->assertSame(303, $this->post(1, ['password_action' => 'set', 'program_password' => 'test-only-password',
            'program_password_again' => 'test-only-password'])->status);
        $commands = $this->heartbeat(1, ['edition' => 'macos']);
        $settings = $commands[0]['payload']['settings'];
        $this->assertSame(['program_password_hash'], array_keys($settings));
        $this->assertStringStartsWith('pbkdf2-sha256$', $settings['program_password_hash']);
        $saved = $this->app->commands()->find($commands[0]['id']);
        $this->assertStringNotContainsString('pbkdf2', $saved['payload']);
        $this->assertStringNotContainsString('test-only-password', $saved['payload']);
    }

    public function testLogsRequireAFinishedOrdinaryRunAndKeepManagedAccessBoundToTheOwner(): void
    {
        $this->report(1, self::CURRENT);
        $id = Crypto::uuid4();
        $run = ['run_id' => $id, 'task_id' => $this->task['id']];
        $start = $run + ['task_revision' => 1, 'backup_type' => 'full', 'trigger' => 'manual', 'started_at' => Time::isoNow()];
        $this->assertTrue($this->client->call('POST', 'agent/runs/start', $start)->ok());
        $request = fn() => $this->app->handle(new Request('POST', "/runs/$id/fetch-log", https: true, post: ['_csrf' => $_SESSION['csrf']]));
        $this->assertSame(303, $request()->status);
        $this->assertSame([], $this->heartbeat(1));
        $finish = $run + ['status' => 'success', 'finished_at' => Time::isoNow(), 'source_files' => 1, 'source_bytes' => 1,
            'files_processed' => 1, 'bytes_written' => 1, 'errors' => 0, 'warnings' => 0, 'destinations' => [], 'log_tail' => 'run-marker'];
        $this->assertTrue($this->client->call('POST', 'agent/runs/finish', $finish)->ok());
        $this->assertStringContainsString('/settings#service-retention', $this->get("/runs/$id"));
        $this->assertSame(303, $request()->status);
        $commands = $this->heartbeat(1);
        $this->assertSame('log.fetch', $commands[0]['kind']);
        $this->assertSame(['run_id' => $id], $commands[0]['payload']);
        $sent = $this->client->call('POST', "agent/runs/$id/log", ['log_gz_b64' => base64_encode(gzencode('run-marker'))]);
        $this->assertTrue($sent->ok());
        $this->assertStringContainsString('run-marker', $this->get("/runs/$id/log"));
        $this->heartbeat(1, ['edition' => 'linux', 'workspace' => [
            'version' => 1, 'revision' => hash('sha256', 'workspace'), 'browse' => true, 'check' => true, 'helper' => false,
        ]]);
        $this->app->users()->create('restricted', 'another-test-password');
        $this->app->handle(new Request('POST', '/logout', https: true, post: ['_csrf' => $_SESSION['csrf']]));
        $this->get('/login');
        $this->assertSame(303, $this->app->handle(new Request('POST', '/login', https: true, post: [
            '_csrf' => $_SESSION['csrf'], 'login' => 'restricted', 'password' => 'another-test-password',
        ]))->status);
        $this->assertStringNotContainsString('run-marker', $this->get("/runs/$id"));
        foreach (['/log', '/log/download'] as $suffix) {
            $this->assertSame(404, $this->app->handle(new Request('GET', "/runs/$id$suffix", https: true))->status);
        }
        $this->assertSame(403, $request()->status);
        $this->assertSame(1, $this->app->db()->value("SELECT COUNT(*) FROM commands WHERE kind = 'log.fetch'"));
    }
}
