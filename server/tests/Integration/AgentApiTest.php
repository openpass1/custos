<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\Agents;
use Custos\Domain\ApplicationTasks;
use Custos\Domain\Monitor;
use Custos\Domain\RegistrationKey;
use Custos\Http\Request;
use Custos\Http\Response;
use Custos\Infra\Crypto;
use Custos\Tests\TestEnv;
use Custos\Tools\AgentClient;
use Custos\Tools\FakeAgent;
use PHPUnit\Framework\TestCase;

/**
 * The agent API in-process, driven by the reference agent implementation (tools/src/AgentClient.php).
 */
final class AgentApiTest extends TestCase
{
    private App $app;

    protected function setUp(): void
    {
        $this->app = TestEnv::app($this);
    }

    public function testRegistrationIsCheckedBothWays(): void
    {
        $client = $this->client(1);
        $result = $client->register($this->code(), $this->info());
        $this->assertTrue($result['ok'], $result['reason']);
        $this->assertSame('pending', $result['status']);
        $this->assertSame($this->app->keys()->publicPem(), $client->serverPublicKey);
        $headers = $result['result']->headers;
        $this->assertArrayHasKey('x-custos-registration-mac', $headers);

        $agent = $this->app->agents()->find($client->agentId);
        $this->assertSame('pending', $agent['status']);
        $this->assertSame(Crypto::fingerprint(TestEnv::agentKey(1)), $agent['key_fingerprint']);

        // The same key registering again is the same agent, not a new pending one.
        $again = $this->client(1)->register(RegistrationKey::format($this->key()), $this->info());
        $this->assertTrue($again['ok'], $again['reason']);
        $this->assertSame(1, (int) $this->app->db()->value('SELECT COUNT(*) FROM agents'));

        // It keeps its status too: an approved machine connected again after "Reset the binding" needs no new approval.
        $this->app->agents()->approve($client->agentId);
        $reconnected = $this->client(1);
        $result = $reconnected->register(RegistrationKey::format($this->key()), $this->info());
        $this->assertTrue($result['ok'], $result['reason']);
        $this->assertSame(['approved', $client->agentId], [$result['status'], $reconnected->agentId]);
    }

    public function testAgentRejectsServerWithAnotherFingerprint(): void
    {
        $result = $this->client(1)->register(RegistrationKey::format($this->key()) . '#0000-0000-0000-0000', $this->info());
        $this->assertFalse($result['ok']);
        $this->assertStringContainsString('fingerprint', $result['reason']);
    }

    public function testBadRegistrationKeyIsSignedOnlyByServerKey(): void
    {
        $result = $this->client(1)->register('AAAAA-BBBBB-CCCCC-DDDDD-EEEEE', $this->info());
        $this->assertFalse($result['ok']);
        $this->assertSame('the registration key was not accepted', $result['reason']);
        /** @var \Custos\Tools\ApiResult $answer */
        $answer = $result['result'];
        $this->assertSame(403, $answer->status);
        $this->assertSame('bad_registration_key', $answer->error());
        $this->assertArrayNotHasKey('x-custos-registration-mac', $answer->headers);
        $this->assertSame(0, (int) $this->app->db()->value('SELECT COUNT(*) FROM agents'));
    }

    public function testSigningKeyLossLeavesTheCommandQueuedForTheNextSignedHeartbeat(): void
    {
        $agent = $this->approved(1);
        $command = $this->app->commands()->queue($agent->agentId, 'inventory.refresh', [], null);
        $key = $this->app->config->keysDir() . '/server.key';
        $client = new AgentClient('http://custos.test', TestEnv::agentKey(1), $agent->agentId,
            $agent->serverPublicKey, TestEnv::transport(new App($this->app->config)));
        $status = fn() => $this->app->db()->value('SELECT status FROM commands WHERE id = ?', [$command]);
        rename($key, $key . '.bak');
        try {
            $reply = $client->call('POST', 'agent/heartbeat', $this->heartbeat());
            $this->assertSame(503, $reply->status);
            $this->assertSame('queued', $status());
        } finally {
            rename($key . '.bak', $key);
        }
        $reply = $client->call('POST', 'agent/heartbeat', $this->heartbeat());
        $this->assertOk($reply);
        $this->assertSame([$command], array_column($reply->data()['commands'], 'id'));
        $this->assertSame('delivered', $status());
    }

    public function testPendingAgentMaySendOnlyHeartbeats(): void
    {
        $client = $this->registered(1);
        $heartbeat = $client->call('POST', 'agent/heartbeat', $this->heartbeat());
        $this->assertTrue($heartbeat->ok(), $heartbeat->describe());
        $this->assertSame('pending', $heartbeat->data()['status']);
        $this->assertSame(20, $heartbeat->data()['heartbeat_interval_s'], 'the default interval');
        $this->assertFalse($heartbeat->data()['want_config']);
        $this->assertSame([], $heartbeat->data()['commands']);

        $start = $client->call('POST', 'agent/runs/start', $this->runStart(Crypto::uuid4(), Crypto::uuid4()));
        $this->assertTrue($start->signed, 'errors are signed too');
        $this->assertSame(403, $start->status);
        $this->assertSame('pending', $start->error());
    }

    public function testHeartbeatRefreshesTheOsAndOlderAgentsKeepTheLastReport(): void
    {
        $client = $this->approved(1);
        $send = fn(array $fields) => $client->call('POST', 'agent/heartbeat', $this->heartbeat($fields));
        $os = fn() => $this->app->agents()->find($client->agentId)['os'];
        $this->assertOk($send([]));
        $this->assertSame($this->info()['os'], $os());
        $updated = 'Windows 11 Pro 25H2 (26200.1234)';
        $this->assertOk($send(['os' => $updated]));
        foreach ([[], ['os' => null], ['os' => '   ']] as $fields) {
            $this->assertOk($send($fields));
            $this->assertSame($updated, $os());
        }
        $this->assertSame(400, $send(['os' => str_repeat('X', 256)])->status);
        $this->assertSame($updated, $os());
    }

    public function testLinuxInstallationIsIndependentOfTheOsAndUpdateEdition(): void
    {
        $client = $this->client(1);
        $os = 'Linux: Ubuntu Desktop 26.04 LTS (arm64)';
        $info = ['os' => $os, 'edition' => 'linux', 'linux_client' => 'cli'] + $this->info();
        $this->assertTrue($client->register($this->code(), $info)['ok']);
        $get = fn() => $this->app->agents()->find($client->agentId);
        $this->assertSame('cli', $get()['linux_client']);
        $this->app->agents()->approve($client->agentId);
        foreach (['cli_gui', 'cli', 'desktop', 'future', null] as $variant) {
            $fields = ['edition' => 'linux'] + ($variant === null ? [] : ['linux_client' => $variant]);
            $this->assertOk($client->call('POST', 'agent/heartbeat', $this->heartbeat($fields)));
            $agent = $get();
            $this->assertSame($variant === 'future' ? null : $variant, $agent['linux_client']);
            $this->assertSame($os, $agent['os']);
            $this->assertSame('linux', \Custos\Domain\Packages::agentKind($agent));
        }
        $this->assertOk($client->call('POST', 'agent/heartbeat', $this->heartbeat(['linux_client' => 'desktop'])));
        $this->assertNull($get()['linux_client']);
        $this->assertTrue($client->register($this->code(), $info)['ok']);
        $this->assertSame('cli', $get()['linux_client']);
        $new = $this->client(2);
        $this->assertTrue($new->register($this->code(), ['linux_client' => 'desktop'] + $info)['ok']);
        $this->app->agents()->replace($new->agentId);
        $this->assertSame('desktop', $this->app->agents()->find($new->agentId)['linux_client']);
    }

    public function testCloudDestinationsFollowTheLinuxAgentThroughRegistrationAndHeartbeat(): void
    {
        $old = $this->client(1);
        $oldInfo = ['edition' => 'linux'] + $this->info();
        $newInfo = ['cloud_destinations' => true] + $oldInfo;
        $withoutCloud = fn(AgentClient $client) => Agents::withoutCloud($this->app->agents()->find($client->agentId));

        $result = $old->register($this->code(), $oldInfo);
        $this->assertTrue($result['ok'], $result['reason']);
        $this->assertSame('linux', $withoutCloud($old), 'an agent that omits the field has no cloud drives');
        $this->app->agents()->approve($old->agentId);

        $this->assertOk($old->call('POST', 'agent/heartbeat', $this->heartbeat(['edition' => 'linux', 'cloud_destinations' => true])));
        $this->assertNull($withoutCloud($old), 'an agent can advertise support after updating in place');
        $this->assertOk($old->call('POST', 'agent/heartbeat', $this->heartbeat(['edition' => 'linux'])));
        $this->assertSame('linux', $withoutCloud($old), 'an older agent reporting again clears the flag');

        $result = $old->register($this->code(), $newInfo);
        $this->assertTrue($result['ok'], $result['reason']);
        $this->assertNull($withoutCloud($old), 'registration with a known key also refreshes the flag');

        $new = $this->client(2);
        $result = $new->register($this->code(), $oldInfo);
        $this->assertTrue($result['ok'], $result['reason']);
        $this->assertSame('linux', $withoutCloud($new));
        $this->assertSame($old->agentId, $this->app->agents()->replace($new->agentId));
        $this->assertSame('linux', $withoutCloud($new), 'reinstalling with an older agent does not inherit support');

        $result = $old->register($this->code(), $newInfo);
        $this->assertTrue($result['ok'], $result['reason']);
        $this->assertNull($withoutCloud($old), 'new registrations can advertise support before their first heartbeat');
    }

    public function testApplicationReportsAndCommandsAreBoundToAnApprovedLinuxRevision(): void
    {
        $client = $this->client(1);
        $info = ['edition' => 'linux', 'application_version' => 1] + $this->info();
        $this->assertTrue($client->register($this->code(), $info)['ok']);
        $agentId = $client->agentId;
        $agents = $this->app->agents();
        $agents->approve($agentId);
        $commands = $this->app->commands();
        $this->assertSame(1, (int) $agents->find($agentId)['application_version']);
        $taskId = Crypto::uuid4();
        $destinationId = Crypto::uuid4();
        $plan = str_repeat('A3', 32);
        $task = $this->task($taskId, 3) + [
            'application' => ['kind' => 'wordpress', 'version' => 1, 'plan_id' => $plan, 'root' => '/private/root'],
            'destinations' => [['id' => $destinationId, 'path' => '/private/storage']],
            'db_servers' => [['name' => '/private/database']], 'sources' => [['path' => '/private/source']],
        ];
        // An ordinary queued edit cannot overwrite a task that was approved locally in the meantime.
        $old = $commands->queue($agentId, 'task.upsert', ['task' => $this->task($taskId, 1)], null);
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(1, [$task])));
        $stored = $this->app->tasks()->find($agentId, $taskId);
        $this->assertStringNotContainsString('/private/', $stored['data']);
        $this->assertStringNotContainsString('/private/', $this->app->db()->value('SELECT data FROM task_versions WHERE task_id = ?', [$taskId]));
        $binding = ['task_id' => $taskId, 'task_revision' => 3, 'plan_id' => $plan];
        $destination = ['destination_id' => $destinationId, 'state' => 'incomplete', 'checked_at' => '2026-10-12T08:03:04+03:00',
            'run_id' => Crypto::uuid4(), 'verified_at' => '2026-10-10T01:20:00Z', 'verified_run_id' => Crypto::uuid4(), 'path' => '/private/copy'];
        $report = $binding + ['remote' => true, 'readiness' => 'blocked', 'reason' => 'database', 'checked_at' => '2026-10-12T08:04:00+03:00',
            'destinations' => [$destination], 'details' => '/private/error'];
        $linux = ['edition' => 'linux', 'application_version' => 1];
        $beat = fn(array $reports, array $fields = []) => $client->call('POST', 'agent/heartbeat',
            $this->heartbeat($fields + $linux + ['application_checks' => $reports]));
        $this->assertOk($beat([$report]));
        $this->assertSame('cancelled', $commands->find($old)['status']);
        $agent = $agents->find($agentId);
        $this->assertStringNotContainsString('/private/', $agent['application_checks']);
        $current = ApplicationTasks::check($agent, $stored);
        $this->assertSame('2026-10-12 05:04:00', $current['checked_at']);
        $this->assertSame('incomplete', $current['destinations'][0]['state']);
        $this->assertSame('2026-10-10 01:20:00', $current['destinations'][0]['verified_at']);
        $this->assertSame($destination['verified_run_id'], $current['destinations'][0]['verified_run_id']);
        $this->assertNull(ApplicationTasks::check($agent, ['revision' => 4] + $stored));
        $this->assertNull(ApplicationTasks::check($agent, ['agent_id' => Crypto::uuid4()] + $stored));
        $this->assertNull(ApplicationTasks::check(['edition' => 'legacy'] + $agent, $stored));
        $this->assertNull(ApplicationTasks::payload(['allow_remote_edit' => 0] + $agent, $stored, ApplicationTasks::ANALYZE));
        foreach ([[$report, $report], array_fill(0, 129, $report), [['task_revision' => 0] + $report],
                  [['reason' => '/private/error'] + $report], [['plan_id' => strtolower($plan)] + $report],
                  [['destinations' => [$destination, $destination]] + $report],
                  [['destinations' => [['state' => 'untrusted'] + $destination]] + $report]] as $bad) {
            $this->assertSame(400, $beat($bad)->status);
            $this->assertSame($agent['application_checks'], $agents->find($agentId)['application_checks']);
        }
        $user = ['id' => 1, 'login' => 'admin'];
        $queue = fn(string $kind, array $payload) => $commands->queue($agentId, $kind, $payload, $user);
        foreach ([
            ['task.run', $binding], ['task.delete', ['task_id' => $taskId]], ['task.upsert', ['task' => $this->task($taskId, 5)]],
            ['application.analyze', ['plan_id' => str_repeat('B', 64)] + $binding],
            ['application.analyze', ['task_revision' => 2] + $binding], ['application.analyze', $binding + ['path' => '/private/new']],
        ] as [$kind, $payload]) {
            try {
                $queue($kind, $payload);
                $this->fail("Unexpected $kind");
            } catch (\DomainException $e) {
                $this->assertStringStartsWith('application.', $e->getMessage());
            }
        }
        $id = $queue('application.analyze', $binding);
        $result = fn() => $client->call('POST', "agent/commands/$id/result", ['status' => 'failed', 'message' => '/private/error']);
        $this->assertOk($result());
        $this->assertSame('queued', $commands->find($id)['status']);
        $delivery = $beat([$report])->data()['commands'];
        $this->assertCount(1, $delivery);
        $this->assertSame($binding, $delivery[0]['payload']);
        $this->assertSame('application.analyze', $delivery[0]['kind']);
        $this->assertEqualsWithDelta(300, strtotime($delivery[0]['expires_at']) - time(), 3);
        $this->assertSame([], $beat([$report])->data()['commands']);
        $this->assertOk($result());
        $this->assertSame('failed', $commands->find($id)['status']);
        $this->assertNull($commands->find($id)['result_message']);
        try {
            $queue('application.analyze', $binding);
            $this->fail('A fast completion must not defeat rate limiting.');
        } catch (\DomainException $e) {
            $this->assertSame('application.busy', $e->getMessage());
        }
        $ready = ['readiness' => 'ready', 'reason' => null] + $report;
        $this->assertOk($beat([$ready]));
        foreach ([['remote' => false], ['reason' => 'approval'], ['reason' => 'checking'], ['task_revision' => 4],
                  ['plan_id' => str_repeat('B', 64)]] as $change) {
            $run = $queue('task.run', $binding);
            $this->assertSame([], $beat([$change + $ready])->data()['commands']);
            $this->assertSame('cancelled', $commands->find($run)['status']);
            $this->assertOk($beat([$ready]));
        }
        $run = $queue('task.run', $binding);
        $this->assertSame([], $client->call('POST', 'agent/heartbeat', $this->heartbeat(['edition' => 'linux']))->data()['commands']);
        $this->assertSame('cancelled', $commands->find($run)['status']);
        $this->assertNull($agents->find($agentId)['application_checks']);
        $this->assertOk($beat([$ready]));
        $run = $queue('task.run', $binding);
        $this->assertTrue($client->register($this->code(), $info)['ok']);
        $this->assertSame('cancelled', $commands->find($run)['status']);
        $this->assertNull($agents->find($agentId)['application_checks']);
    }

    public function testApplicationAttemptIsScopedAndDoesNotChangeMonitoringOrPermissions(): void
    {
        $client = $this->approved(1);
        $agentId = $client->agentId;
        $taskId = Crypto::uuid4();
        $plan = str_repeat('D7', 32);
        $task = ['application' => ['kind' => 'wordpress', 'version' => 1, 'plan_id' => $plan],
            'schedule' => ['type' => 'manual']] + $this->task($taskId, 1);
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(1, [$task])));
        $report = ['task_id' => $taskId, 'task_revision' => 1, 'plan_id' => $plan, 'remote' => false, 'readiness' => 'ready',
            'destinations' => [['destination_id' => Crypto::uuid4(), 'state' => 'unknown']]];
        $beat = fn(array $change = [], array $fields = []) => $client->call('POST', 'agent/heartbeat', $this->heartbeat(
            $fields + ['edition' => 'linux', 'application_version' => 1, 'application_checks' => [$change + $report]]));
        $current = fn(?int $now = null) => $this->app->board($agentId, $now)->task($agentId, $taskId);
        $attempt = ['run_id' => Crypto::uuid4(), 'started_at' => '2026-10-12T08:03:04.1234567+03:00', 'status' => 'aborted'];
        $normalized = ['started_at' => '2026-10-12 05:03:04'] + $attempt;
        $running = ['last_attempt' => ['status' => 'running'] + $attempt];
        $live = ['state' => 'running', 'running' => ['task_id' => $taskId, 'run_id' => $attempt['run_id']]];
        $this->assertOk($beat($running, $live));
        $this->assertSame('running', $current()['application_check']['last_attempt']['status']);
        $expired = $current(time() + $this->app->monitor()->freshSeconds() + 1);
        $this->assertArrayNotHasKey('last_attempt', $expired['application_check']);
        $this->assertOk($beat($running));
        $this->assertArrayNotHasKey('last_attempt', $current()['application_check']);
        foreach (['success', 'warning', 'error', 'aborted'] as $status) {
            $this->assertOk($beat(['last_attempt' => ['status' => $status, 'path' => 'PRIVATE_MARKER', 'remote' => true] + $attempt]));
            $this->assertEquals(['status' => $status] + $normalized, $current()['application_check']['last_attempt']);
            $this->assertSame(match ($status) {
                'success' => 'never', 'aborted' => 'warning', default => $status,
            }, $current()['status']);
        }
        $agent = $this->app->agents()->find($agentId);
        $this->assertStringNotContainsString('PRIVATE_MARKER', $agent['application_checks']);
        $this->assertNull(ApplicationTasks::payload($agent, $current(), 'task.run'));
        $this->assertSame('warning', $current()['status']);
        $summary = $this->app->board(forPanel: false)->task($agentId, $taskId);
        $this->assertSame('warning', $summary['status']);
        $this->assertSame('aborted', $summary['last_attempt_status']);
        $this->assertFalse($summary['last_attempt_reported']);
        $this->assertArrayNotHasKey('application_check', $summary);
        $this->assertNull($current()['last_run_id']);
        $this->assertNull($current()['last_success_at']);
        foreach (['oops', [], ['run_id' => 'bad'] + $attempt, ['run_id' => '00000000-0000-0000-0000-000000000000'] + $attempt,
                  ['started_at' => '2026-02-31T12:00:00Z'] + $attempt, ['status' => 'verified'] + $attempt,
                  ['status' => null] + $attempt] as $bad) {
            $this->assertSame(400, $beat(['last_attempt' => $bad])->status);
            $this->assertSame($agent['application_checks'], $this->app->agents()->find($agentId)['application_checks']);
        }
        foreach ([['task_revision' => 2], ['plan_id' => str_repeat('F', 64)]] as $change) {
            $this->assertOk($beat($change + ['last_attempt' => $attempt]));
            $this->assertNull($current()['application_check']);
            $this->assertSame('never', $current()['status']);
        }
        foreach ([[], ['last_attempt' => null]] as $legacy) {
            $this->assertOk($beat(['last_attempt' => $attempt]));
            $this->assertOk($beat($legacy));
            $this->assertArrayNotHasKey('last_attempt', $current()['application_check']);
            $this->assertSame('never', $current()['status']);
        }

        // The retry can first appear in the live heartbeat, a start report or a finish report.
        $retry = ['trigger' => 'manual', 'scheduled_for' => null] + $this->runStart(Crypto::uuid4(), $taskId);
        $this->assertOk($beat(['last_attempt' => $attempt], ['state' => 'running', 'running' => $retry]));
        $this->assertSame('running', $current()['status']);
        $this->assertArrayNotHasKey('last_attempt', $current()['application_check']);
        $this->assertOk($beat(['last_attempt' => $attempt]));
        $this->assertOk($client->call('POST', 'agent/runs/start', $retry));
        $this->assertArrayNotHasKey('last_attempt', $current()['application_check']);
        $this->assertOk($client->call('POST', 'agent/runs/finish', $retry + ['finished_at' => '2026-10-12T21:00:03Z', 'status' => 'error']));
        $this->assertArrayNotHasKey('last_attempt', $current()['application_check']);
        $this->assertOk($beat(['last_attempt' => ['started_at' => '2026-10-13T08:00:00Z'] + $attempt]));
        $this->assertSame('aborted', $current()['application_check']['last_attempt']['status']);
        $this->assertSame('error', $current()['status']);
    }

    public function testCarbonioIsManualAndLocalEvenWhenTheAgentIncorrectlyAllowsRemoteCommands(): void
    {
        $this->checkLocalProfile(['kind' => 'carbonio', 'version' => 1], true);
    }

    public function testLogicalProfileKeepsItsScheduleButCannotBeControlledByMonitor(): void
    {
        $this->checkLocalProfile(['kind' => 'office-example', 'version' => 2, 'capture' => 'logical'], false);
    }

    public function testPhysicalProfileIsManualAndCannotBeControlledByMonitor(): void
    {
        $this->checkLocalProfile(['kind' => 'mail-2', 'version' => 2, 'capture' => 'lvm'], true);
    }

    private function checkLocalProfile(array $profile, bool $manual): void
    {
        $client = $this->approved(1);
        $agentId = $client->agentId;
        $commands = $this->app->commands();
        $taskId = Crypto::uuid4();
        $plan = str_repeat('C4', 32);
        $binding = ['task_id' => $taskId, 'task_revision' => 3, 'plan_id' => $plan];
        $reference = $profile + ['plan_id' => $plan];
        $task = ['backup_type' => 'full', 'application' => $reference + ['mail_root' => '/private/zone',
            'credential_id' => Crypto::uuid4(), 'secret' => '/private/secret'], 'sources' => [['path' => '/private/source']],
            'destinations' => [['id' => Crypto::uuid4(), 'path' => '/private/route']],
            'db_servers' => [['name' => '/private/database']]] + $this->task($taskId, 3);
        $report = $binding + ['remote' => true, 'readiness' => 'ready',
            'destinations' => [['destination_id' => $task['destinations'][0]['id'], 'state' => 'verified']]];
        $beat = fn() => $client->call('POST', 'agent/heartbeat', $this->heartbeat([
            'edition' => 'linux', 'application_version' => 1, 'application_checks' => [$report],
            'remote_restore' => true, 'schedule_edit' => true, 'config_revision' => 7,
        ]));
        $legacy = $client->call('POST', 'agent/heartbeat', $this->heartbeat())->data();
        $this->assertArrayNotHasKey('carbonio_version', $legacy);
        $this->assertArrayNotHasKey('profile_version', $legacy);
        // A server upgraded in place can already have the same revision without this task.
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(7, [])));
        $answer = $beat()->data();
        $this->assertSame(1, $answer['carbonio_version']);
        $this->assertSame(2, $answer['profile_version']);
        $this->assertFalse($answer['want_config']);
        $queued = [];
        try {
            $commands->queue($agentId, 'task.run', ['task_id' => $taskId], null);
            $this->fail('A task missing from the snapshot cannot be started.');
        } catch (\DomainException $e) {
            $this->assertSame('commands.error.task_changed', $e->getMessage());
        }
        foreach (['task.stop', 'task.pause', 'task.resume'] as $kind) {
            $queued[] = $commands->queue($agentId, $kind, ['task_id' => $taskId], null);
        }
        $older = ['revision' => 2] + $task;
        $oldest = ['revision' => 1] + $task;
        unset($oldest['application']);
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(7, [$task], null, [$older, $oldest])));
        $this->assertSame([], $beat()->data()['commands']);
        foreach ($queued as $command) {
            $this->assertSame('cancelled', $commands->find($command)['status']);
        }
        $stored = $this->app->tasks()->find($agentId, $taskId);
        $this->assertStringNotContainsString('/private/', $stored['data']);
        $schedule = Monitor::schedule($stored['data']);
        $this->assertSame($manual ? 'manual' : 'daily', $schedule['type']);
        $this->assertSame($manual ? [] : ['00:00'], $schedule['times'] ?? []);
        $history = $this->app->taskEdits();
        $this->assertCount(3, $history->versions($agentId, $taskId));
        foreach ([1, 2, 3] as $revision) {
            $version = $history->version($agentId, $taskId, $revision);
            $this->assertStringNotContainsString('/private/', $version['data']);
            $this->assertEquals($revision === 1 ? ['version' => 0] : $reference, $version['task']['application']);
            if ($revision !== 1 && $profile['version'] === 2) {
                $this->assertSame([], $version['task']['destinations']);
            }
        }
        $agent = $this->app->agents()->find($agentId);
        $check = ApplicationTasks::check($agent, $stored);
        $this->assertSame('verified', $check['destinations'][0]['state']);
        $this->assertFalse($check['remote']);
        $this->assertFalse(ApplicationTasks::canRun($agent, $check));
        $this->assertFalse(ApplicationTasks::canAnalyze($agent, $check));
        try {
            $commands->create($agentId, 'task.schedule', ['task_id' => $taskId], 60);
            $this->fail('A bulk schedule must not change a local profile');
        } catch (\DomainException $e) {
            $this->assertSame('application.local', $e->getMessage());
        }
        foreach (['application.analyze', 'task.run', 'task.stop', 'task.pause', 'task.resume', 'task.enable',
            'task.disable', 'task.schedule', 'task.delete', 'task.upsert', 'restore.start', 'restore.list'] as $kind) {
            $payload = match ($kind) {
                'task.run', 'application.analyze' => $binding,
                'task.upsert' => ['task' => $this->task($taskId, 4)],
                default => ['task_id' => $taskId],
            };
            try {
                $commands->queue($agentId, $kind, $payload, ['id' => 1, 'login' => 'admin']);
                $this->fail("Unexpected $kind for a local profile");
            } catch (\DomainException $e) {
                $this->assertStringStartsWith('application.', $e->getMessage());
            }
        }
    }

    public function testCustomProfileRequiresAnUnreservedAsciiIdAndAKnownCapture(): void
    {
        $client = $this->approved(1);
        $id = Crypto::uuid4();
        $reference = ['version' => 2, 'kind' => 'office-example', 'capture' => 'logical', 'plan_id' => str_repeat('5A', 32)];
        $send = fn(array $app) => $client->call('POST', 'agent/config',
            $this->snapshot(1, [['application' => $app] + $this->task($id, 1)]));
        foreach (['x', 'a1-2-b', str_repeat('a', 48)] as $kind) {
            $this->assertOk($send(['kind' => $kind] + $reference));
        }
        foreach (['', 'a--b', 'a-', '-a', '2-app', 'A', 'а', 'a_b', 'a.b', 'a/b', "a\n", str_repeat('a', 49),
            'wordpress', 'dovecot', 'carbonio'] as $kind) {
            $this->assertSame(400, $send(['kind' => $kind] + $reference)->status, $kind);
        }
        foreach ([['capture' => null], ['capture' => 'script'], ['version' => 1], ['version' => 3],
            ['plan_id' => 'invalid']] as $invalid) {
            $this->assertSame(400, $send($invalid + $reference)->status);
        }
    }

    public function testApplicationExpiryTemplatesAndClientRollbackCannotRemoveProtection(): void
    {
        $client = $this->approved(1);
        $agentId = $client->agentId;
        $tasks = $this->app->tasks();
        $commands = $this->app->commands();
        $user = ['id' => 1, 'login' => 'admin'];
        $id = Crypto::uuid4();
        $plan = str_repeat('78', 32);
        $ordinary = $this->task($id, 1);
        $application = ['revision' => 2, 'application' => ['kind' => 'dovecot', 'plan_id' => $plan, 'version' => 1]] + $ordinary;
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(1, [$ordinary])));
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(2, [$application])));
        $binding = ['task_id' => $id, 'task_revision' => 2, 'plan_id' => $plan];
        $heartbeat = ['edition' => 'linux', 'config_revision' => 2, 'application_version' => 1,
            'application_checks' => [$binding + ['remote' => true, 'readiness' => 'ready', 'destinations' => []]]];
        $beat = fn(array $change = []) => $client->call('POST', 'agent/heartbeat', $this->heartbeat($change + $heartbeat));
        $this->assertOk($beat(['config_revision' => 1]));
        $this->assertNull($this->app->agents()->find($agentId)['application_checks']);
        $this->assertOk($beat());
        $agent = $this->app->agents()->find($agentId);
        $templates = $this->app->templates();
        foreach ([
            fn() => $templates->fromTask($agent, $application),
            fn() => $templates->save(null, $application, [], 'admin'),
            fn() => $this->app->taskEdits()->restore($agent, $id, 1, $user),
            fn() => $this->app->taskEdits()->upsert($agent, $ordinary, 2, [], $user),
        ] as $edit) {
            try {
                $edit();
                $this->fail('Cannot clone, template or replace a local approval');
            } catch (\InvalidArgumentException|\DomainException $e) {
                $this->assertSame('application.local', $e->getMessage());
            }
        }
        $this->assertSame([], $beat()->data()['commands']);
        $command = $commands->queue($agentId, 'application.analyze', $binding, $user);
        $this->assertSame($command, $beat()->data()['commands'][0]['id']);
        $this->app->db()->exec('UPDATE commands SET created_at = NOW() - INTERVAL 90 SECOND WHERE id = ?', [$command]);
        try {
            $commands->queue($agentId, 'application.analyze', $binding, $user);
            $this->fail('A delivered analysis still owns the slot after cooldown');
        } catch (\DomainException $e) {
            $this->assertSame('application.busy', $e->getMessage());
        }
        $this->app->db()->exec('UPDATE commands SET expires_at = NOW() - INTERVAL 1 SECOND WHERE id = ?', [$command]);
        $commands->expire(time());
        $this->assertOk($client->call('POST', "agent/commands/$command/result", ['status' => 'done']));
        $this->assertSame('expired', $commands->find($command)['status']);

        // Older agents may silently drop extension fields when round-tripping tasks.
        $rollback = ['revision' => 3, 'sources' => [['path' => '/private/stripped']]] + $ordinary;
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(3, [$rollback])));
        $locked = $tasks->find($agentId, $id);
        $this->assertTrue(ApplicationTasks::protectedTask($locked));
        $this->assertNull(ApplicationTasks::check($agent, $locked));
        $this->assertStringNotContainsString('/private/', $locked['data']);
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(4, [])));
        $this->assertSame(1, (int) $tasks->find($agentId, $id)['deleted']);
    }

    public function testRestrictedRegistrationBlocksOrdinaryEditsUntilPermissionsArrive(): void
    {
        $client = new AgentClient('https://custos.test', TestEnv::agentKey(1), null, null, TestEnv::transport($this->app));
        $info = ['edition' => Agents::LINUX, 'workspace_managed' => true] + $this->info();
        $this->assertTrue($client->register($this->code(), $info)['ok']);
        $agent = $client->agentId;
        $this->app->agents()->approve($agent);
        $this->assertOk($client->call('POST', 'agent/heartbeat', $this->heartbeat(['edition' => Agents::LINUX])));
        $machine = $this->app->agents()->find($agent);
        $this->assertSame(1, (int) $machine['workspace_managed']);
        $this->assertNull($machine['workspace']);
        $this->expectException(\DomainException::class);
        $this->app->commands()->queue($agent, 'task.upsert', ['task' => $this->task(Crypto::uuid4(), 1)], null);
    }

    public function testManualChecksBindToSavedRevisionAndTheLatestAuthenticatedHeartbeat(): void
    {
        $client = new AgentClient('https://custos.test', TestEnv::agentKey(1), null, null, TestEnv::transport($this->app));
        $this->assertTrue($client->register($this->code(), $this->info())['ok']);
        $agent = $client->agentId;
        $this->app->agents()->approve($agent);
        $id = Crypto::uuid4();
        $task = $this->task($id, 3) + ['sources' => [['kind' => 'folder', 'path' => '/files']]];
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(1, [$task])));
        $beat = fn(array $extra) => $client->call('POST', 'agent/heartbeat', $this->heartbeat($extra + ['task_path_checks' => []]));
        $offer = ['task_tests' => []];
        $this->assertOk($beat($offer));
        $payload = ['task_id' => $id, 'task_revision' => 3];
        $queue = fn(array $request) => $this->app->commands()->queue($agent, 'task.test', $request, null);
        foreach ([$payload + ['destination' => '/other'], ['task_revision' => 1] + $payload, ['task_id' => $id]] as $bad) {
            try {
                $queue($bad);
                $this->fail('A test command cannot carry a path or refer to a different revision.');
            } catch (\DomainException $error) {
                $this->assertSame('task.test.changed', $error->getMessage());
            }
        }
        $queued = $queue($payload);
        $this->assertSame($queued, $queue($payload));
        $delivered = $beat($offer)->data()['commands'];
        $this->assertCount(1, $delivered);
        $this->assertSame($payload, $delivered[0]['payload']);
        $row = $payload + ['command_id' => $queued, 'state' => 'complete', 'selected_files' => 0, 'selected_bytes' => 0];
        $this->assertOk($beat(['task_tests' => [$row + ['filename' => 'private.log']]]));
        $machine = fn() => $this->app->agents()->find($agent);
        $this->assertEquals([$row], json_decode($machine()['task_tests'], true));
        $this->assertSame(400, $beat(['task_tests' => [$row, $row]])->status);
        $this->assertSame(400, $beat(['task_tests' => [['state' => 'queued'] + $row]])->status);
        $this->assertSame(400, $beat(['task_tests' => [['selected_files' => -1] + $row]])->status);
        $queue($payload);
        $this->assertSame([], $beat([])->data()['commands']);
        $this->assertNull($machine()['task_tests']);
        $this->assertOk($beat($offer));
        $queue($payload);
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(2, [$this->task($id, 4)])));
        $this->assertSame([], $beat($offer)->data()['commands']);
        $this->assertOk($beat($offer + ['edition' => Agents::LEGACY]));
        $this->assertNull($machine()['task_tests']);
    }

    public function testPathChecksFollowTheReportingAgentAndCurrentTaskRevision(): void
    {
        $client = $this->approved(1);
        $replacement = $this->registered(2);
        $id = Crypto::uuid4();
        $task = ['agent_id' => $client->agentId, 'id' => $id, 'revision' => '3'];
        $row = [
            'task_id' => strtoupper($id), 'task_revision' => 3, 'checked_at' => '2026-10-12T08:03:04.991+03:00',
            'issues' => 5, 'unresolved_issues' => 2, 'incomplete' => true, 'check_failed' => false,
        ];
        $agents = $this->app->agents();
        $this->assertNull($agents->find($client->agentId)['task_path_checks']);
        $send = fn(AgentClient $from, array $fields) => $from->call('POST', 'agent/heartbeat', $this->heartbeat($fields));
        $this->assertOk($send($client, ['task_path_checks' => [$row + ['filename' => 'private-filename.pdf']]]));
        $agent = $agents->find($client->agentId);
        $stored = $agent['task_path_checks'];
        $this->assertStringNotContainsString('private-filename', $stored);
        $expected = ['task_id' => $id, 'checked_at' => '2026-10-12 05:03:04'] + $row;
        $this->assertEquals($expected, Agents::pathCheck($agent, $task));
        $this->assertNull(Agents::pathCheck($agent, ['revision' => 4] + $task));
        $this->assertNull(Agents::pathCheck($agent, ['agent_id' => $replacement->agentId] + $task));
        $this->assertNull(Agents::pathCheck(['task_path_checks' => '{broken'] + $agent, $task));
        $this->assertNull(Agents::pathCheck(['task_path_checks' => json_encode([['task_id' => $id]])] + $agent, $task));

        foreach ([
            'unexpected', ['wrong' => $row], [$row, ['task_id' => $id] + $row], [['task_id' => 'foreign-id'] + $row],
            [['task_revision' => 0] + $row], [['issues' => -1] + $row], [['unresolved_issues' => 6] + $row],
            [['incomplete' => 0] + $row], [['check_failed' => null] + $row], [['checked_at' => 'yesterday'] + $row],
        ] as $invalid) {
            $this->assertSame(400, $send($client, ['task_path_checks' => $invalid])->status);
            $this->assertSame($stored, $agents->find($client->agentId)['task_path_checks']);
        }

        // A reinstalled machine retains the task history but reports under a new key.
        $this->assertOk($send($replacement, ['task_path_checks' => []]));
        $agents->replace($replacement->agentId);
        $newAgent = $agents->find($replacement->agentId);
        $this->assertSame('[]', $newAgent['task_path_checks']);
        $this->assertNull(Agents::pathCheck($newAgent, ['agent_id' => $replacement->agentId] + $task));
        foreach ([['task_path_checks' => []], ['task_path_checks' => null], []] as $empty) {
            $this->assertOk($send($replacement, ['task_path_checks' => [$row]]));
            $this->assertOk($send($replacement, $empty));
            $this->assertSame(isset($empty['task_path_checks']) ? '[]' : null, $agents->find($replacement->agentId)['task_path_checks']);
        }
    }

    public function testReportsAreStored(): void
    {
        $client = $this->approved(1);
        $taskId = Crypto::uuid4();
        $runId = Crypto::uuid4();
        $destinationId = Crypto::uuid4();

        $heartbeat = $client->call('POST', 'agent/heartbeat', $this->heartbeat(['config_revision' => 5]));
        $this->assertTrue($heartbeat->data()['want_config'], 'an approved agent without a snapshot is asked for one');
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(5, [$this->task($taskId, 3)])));
        $heartbeat = $client->call('POST', 'agent/heartbeat', $this->heartbeat(['config_revision' => 5]));
        $this->assertFalse($heartbeat->data()['want_config']);

        $this->assertOk($client->call('POST', 'agent/runs/start', $this->runStart($runId, $taskId)));
        $this->assertOk($client->call('POST', 'agent/runs/start', $this->runStart($runId, $taskId)), 'start is idempotent');
        $this->assertOk($client->call('POST', 'agent/runs/progress', [
            'run_id' => $runId, 'phase' => 'copy', 'percent' => 37.5, 'files_done' => 1200, 'files_total' => 3200,
            'bytes_done' => 104857600, 'bytes_total' => 279620266, 'speed_bps' => 52428800, 'eta_s' => 210,
            'current_file' => 'D:\\Data\\reports\\2026-10.pdf',
        ]));
        $this->assertSame('37.50', (string) $this->app->db()->value('SELECT percent FROM run_progress'));

        $log = "строка 1\nline 2\n";
        $finish = [
            'run_id' => $runId, 'task_id' => $taskId, 'status' => 'warning', 'finished_at' => gmdate('Y-m-d\TH:i:s\Z', time()),
            'source_files' => 3200, 'source_bytes' => 279620266, 'files_processed' => 3197, 'bytes_written' => 98112000,
            'errors' => 0, 'warnings' => 3, 'error_message' => null,
            'destinations' => [['destination_id' => $destinationId, 'status' => 'success', 'set_name' => 'Documents 2026-10-12 21-00 (Incremental)', 'bytes' => 98112000, 'error' => null]],
            'verify' => ['performed' => true, 'ok' => true, 'scope' => 'new', 'sets_checked' => 1, 'failed_sets' => []],
            'retention' => ['deleted_sets' => 1],
            'log_tail' => $log,
            'log_gz_b64' => base64_encode(gzencode($log)),
        ];
        $this->assertOk($client->call('POST', 'agent/runs/finish', $finish));
        $this->assertOk($client->call('POST', 'agent/runs/finish', ['status' => 'error'] + $finish), 'finish is idempotent');

        $db = $this->app->db();
        $run = $db->one('SELECT * FROM runs WHERE id = ?', [$runId]);
        $this->assertSame('warning', $run['status']);
        $this->assertSame(98112000, (int) $run['bytes_written']);
        $this->assertSame('schedule', $run['trigger_type']);
        $this->assertSame($log, gzdecode($db->value('SELECT log_gz FROM run_logs WHERE run_id = ?', [$runId])));
        $this->assertSame(1, (int) $db->value('SELECT COUNT(*) FROM run_destinations WHERE run_id = ?', [$runId]));
        $this->assertSame(0, (int) $db->value('SELECT COUNT(*) FROM run_progress'), 'finish clears the progress');
        $task = $this->app->tasks()->find($client->agentId, $taskId);
        $this->assertSame($runId, $task['last_run_id']);
        $this->assertSame('warning', $task['last_run_status']);
        $this->assertNotNull($task['last_success_at']);

        $this->assertOk($client->call('POST', "agent/runs/$runId/log", ['log_gz_b64' => base64_encode(gzencode("full\n"))]));
        $this->assertSame("full\n", gzdecode($db->value('SELECT log_gz FROM run_logs WHERE run_id = ?', [$runId])));
        $unknownRun = $client->call('POST', 'agent/runs/' . Crypto::uuid4() . '/log', ['log_gz_b64' => base64_encode(gzencode('x'))]);
        $this->assertSame(400, $unknownRun->status);
        $notGzip = $client->call('POST', "agent/runs/$runId/log", ['log_gz_b64' => base64_encode('plain text')]);
        $this->assertSame(400, $notGzip->status);

        $this->assertOk($client->call('POST', 'agent/inventory', ['destinations' => [[
            'task_id' => $taskId, 'destination_id' => $destinationId, 'kind' => 'unc', 'path' => '\\\\fileserver\\docs',
            'total_bytes' => 4000000000000, 'free_bytes' => 1250000000000,
            'sets' => [['name' => 'Documents 2026-10-12 00-30 (Full)', 'type' => 'full', 'time' => '2026-10-11T21:30:00Z',
                        'bytes' => 5100000000, 'verified_at' => null, 'verify_ok' => null]],
        ]]]));
        $this->assertSame(1, (int) $db->value('SELECT COUNT(*) FROM storage_sets'));
        $this->assertSame(1250000000000, (int) $db->value('SELECT free_bytes FROM storage_space'));

        $bad = $client->call('POST', 'agent/runs/start', ['run_id' => 'not-a-uuid'] + $this->runStart($runId, $taskId));
        $this->assertSame(400, $bad->status);
        $this->assertTrue($bad->signed);
        $this->assertStringContainsString('run_id', $bad->data()['message']);
    }

    public function testConfigSnapshotKeepsTasksAsSent(): void
    {
        $client = $this->approved(1);
        $keep = Crypto::uuid4();
        $gone = Crypto::uuid4();
        $task = $this->task($keep, 2) + ['future_field' => ['nested' => true], 'empty_object' => new \stdClass()];
        $settings = ['allow_remote_edit' => false, 'program_password_hash' => 'pbkdf2-sha256$200000$c2FsdA==$aGFzaA==', 'theme' => 'dark'];
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(1, [$task, $this->task($gone, 1)], $settings)));

        $stored = $this->app->tasks()->find($client->agentId, $keep);
        $this->assertSame(json_encode($task, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES), $stored['data'],
            'unknown fields and empty objects survive (A.9)');
        $agent = $this->app->agents()->find($client->agentId);
        $this->assertSame(0, (int) $agent['allow_remote_edit']);
        $this->assertSame(1, (int) $agent['program_password_set']);
        $this->assertStringNotContainsString('pbkdf2', $agent['settings'], 'the program password hash is not kept');
        $this->assertStringNotContainsString('must not be kept', $agent['credentials'], 'only known credential fields are kept');

        $old = $this->task($keep, 2);
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(2, [$this->task($keep, 4)], null, [$old])));
        $this->assertSame(1, (int) $this->app->tasks()->find($client->agentId, $gone)['deleted'], 'a task missing from the snapshot is deleted');
        $versions = $this->app->db()->all('SELECT revision, overwritten FROM task_versions WHERE task_id = ? ORDER BY revision', [$keep]);
        $this->assertSame([['revision' => 2, 'overwritten' => 1], ['revision' => 4, 'overwritten' => 0]], $versions);
    }

    public function testTaskControlsRequireTheSameTaskRevisionWhenQueuedAndDelivered(): void
    {
        $client = $this->approved(1);
        $agent = $client->agentId;
        $commands = $this->app->commands();
        $id = Crypto::uuid4();
        $target = ['task_id' => $id];
        $heartbeat = fn(int $revision) => $client->call('POST', 'agent/heartbeat', $this->heartbeat(['config_revision' => $revision]))->data();
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(7, [$this->task($id, 3)])));
        $kinds = ['task.run', 'task.enable', 'task.disable', 'task.delete'];
        $stale = [];
        foreach ($kinds as $kind) {
            $stale[] = $command = $commands->queue($agent, $kind, $target, null);
            $this->assertSame($command, $commands->queue($agent, $kind, $target + ['base_revision' => 3], null));
            $this->assertSame(3, json_decode($commands->find($command)['payload'], true)['base_revision']);
        }
        // An update on the machine with the same task id. Withhold the controls even from older agents.
        $this->assertSame([], $heartbeat(8)['commands']);
        $this->assertSame('queued', $commands->find($stale[0])['status']);
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(8, [['enabled' => false] + $this->task($id, 4)])));
        foreach ([3, '4', null, true, 0] as $base) {
            try {
                $commands->queue($agent, 'task.run', $target + ['base_revision' => $base], null);
                $this->fail('Stale or malformed revision accepted');
            } catch (\DomainException $e) {
                $this->assertSame('commands.error.task_changed', $e->getMessage());
            }
        }
        // Simulate commands stored by an older Panel and one with an invalid revision type.
        foreach ([$target, $target + ['base_revision' => '4']] as $payload) {
            $stale[] = $legacy = $commands->create($agent, 'task.run', $target, 60);
            $this->app->db()->exec('UPDATE commands SET payload = ? WHERE id = ?', [json_encode($payload), $legacy]);
        }
        $current = [];
        foreach ($kinds as $kind) {
            $current[] = $commands->queue($agent, $kind, $target, null);
        }
        $delivered = $heartbeat(8)['commands'];
        $this->assertEqualsCanonicalizing($current, array_column($delivered, 'id'));
        foreach ($delivered as $command) {
            $this->assertSame($target + ['base_revision' => 4], $command['payload']);
        }
        foreach ($stale as $command) {
            $this->assertSame('cancelled', $commands->find($command)['status']);
        }
        $edit = $commands->queue($agent, 'task.upsert', ['task' => $this->task($id, 4), 'base_revision' => 4], null);
        $delete = $commands->queue($agent, 'task.delete', $target, null);
        $stop = $commands->queue($agent, 'task.stop', $target, null);
        $this->assertSame([$stop], array_column($heartbeat(9)['commands'], 'id'), 'stop does not depend on configuration');
        $this->assertOk($client->call('POST', 'agent/config', $this->snapshot(9, [])));
        $this->assertSame([], $heartbeat(9)['commands']);
        $this->assertSame('cancelled', $commands->find($delete)['status']);
        $this->assertSame('cancelled', $commands->find($edit)['status']);
    }

    public function testCommandsAreDeliveredOnceWithoutKeepingSecrets(): void
    {
        $client = $this->approved(1);
        $publicKey = Crypto::loadPublicKey(Crypto::publicPem(TestEnv::agentKey(1)));
        $credentialId = Crypto::uuid4();
        $id = $this->app->commands()->create($client->agentId, 'task.upsert', [
            'task' => $this->task(Crypto::uuid4(), 1),
            'base_revision' => 0,
            'secrets' => [$credentialId => ['kind' => 'windows', 'user' => 'svc-backup', 'domain' => '.', 'secret_enc' => Crypto::encryptSecret('s3cret', $publicKey)]],
        ], 3600);
        $this->app->commands()->create($client->agentId, 'inventory.refresh', [], -10);

        $commands = $client->call('POST', 'agent/heartbeat', $this->heartbeat())->data()['commands'];
        $this->assertCount(1, $commands, 'expired commands are not delivered');
        $this->assertSame($id, $commands[0]['id']);
        $this->assertSame('s3cret', $client->decryptSecret($commands[0]['payload']['secrets'][$credentialId]['secret_enc']));
        $stored = $this->app->db()->one('SELECT status, payload FROM commands WHERE id = ?', [$id]);
        $this->assertSame('delivered', $stored['status']);
        $this->assertNull(json_decode($stored['payload'], true)['secrets'][$credentialId]['secret_enc'], 'secrets are erased after delivery');
        $this->assertSame([], $client->call('POST', 'agent/heartbeat', $this->heartbeat())->data()['commands']);

        $this->assertOk($client->call('POST', "agent/commands/$id/result", ['status' => 'done', 'message' => 'conflict: local revision 3 overwritten']));
        $this->assertOk($client->call('POST', "agent/commands/$id/result", ['status' => 'failed', 'message' => null]));
        $this->assertSame('done', $this->app->db()->value('SELECT status FROM commands WHERE id = ?', [$id]));
        $this->assertSame(400, $client->call('POST', 'agent/commands/' . Crypto::uuid4() . '/result', ['status' => 'done'])->status);
    }

    public function testRemoteRestoreCommandsAndResultsBelongToTheApprovedCapableAgent(): void
    {
        $client = $this->client(1);
        $this->assertTrue($client->register($this->code(), $this->info() + ['edition' => 'linux', 'remote_restore' => true])['ok']);
        $commands = $this->app->commands();
        $id = $commands->queue($client->agentId, 'restore.start', [
            'task_id' => Crypto::uuid4(), 'set_run_id' => Crypto::uuid4(), 'destination_id' => Crypto::uuid4(),
        ], null);
        $beat = $this->heartbeat(['edition' => 'linux']);
        $capable = $beat + ['remote_restore' => true];
        $resultPath = "agent/commands/$id/result";
        $finish = ['status' => 'done', 'message' => 'private detail', 'restore' => ['job' => [
            'job_id' => $id, 'state' => 'running', 'files_done' => 0, 'path' => '/private/path',
        ]]];

        $this->assertSame([], $client->call('POST', 'agent/heartbeat', $capable)->data()['commands']);
        $this->assertSame(403, $client->call('POST', $resultPath, $finish)->status);

        $this->app->agents()->approve($client->agentId);
        $this->assertSame([], $client->call('POST', 'agent/heartbeat', $beat)->data()['commands']);
        $this->assertFalse(Agents::canRemoteRestore($this->app->agents()->find($client->agentId)));
        $this->assertSame(400, $client->call('POST', $resultPath, $finish)->status, 'result requires a delivered command');
        $this->assertSame([$id], array_column($client->call('POST', 'agent/heartbeat', $capable)->data()['commands'], 'id'));
        $this->assertTrue(Agents::canRemoteRestore($this->app->agents()->find($client->agentId)));

        $other = $this->approved(2);
        $this->assertSame(400, $other->call('POST', $resultPath, $finish)->status);
        $wrong = $finish;
        $wrong['restore']['job']['job_id'] = Crypto::uuid4();
        $this->assertSame(400, $client->call('POST', $resultPath, $wrong)->status);
        $this->assertSame('delivered', $commands->find($id)['status']);
        $this->assertOk($client->call('POST', $resultPath, $finish));
        $stored = $commands->find($id);
        $this->assertSame('done', $stored['status']);
        $this->assertNull($stored['result_message']);
        $this->assertSame(['job' => ['job_id' => $id, 'state' => 'running', 'files_done' => 0]], json_decode($stored['result_data'], true));

        $replayed = $commands->queue($client->agentId, 'restore.start', ['task_id' => Crypto::uuid4()], null);
        $this->assertSame([$replayed], array_column($client->call('POST', 'agent/heartbeat', $capable)->data()['commands'], 'id'));
        $job = ['job_id' => $replayed, 'state' => 'interrupted'];
        $this->assertOk($client->call('POST', "agent/commands/$replayed/result", ['status' => 'done', 'restore' => ['job' => $job]]));
        $this->assertSame(['job' => $job], json_decode($commands->find($replayed)['result_data'], true));
    }

    public function testSignatureTimeAndReplayChecks(): void
    {
        $client = $this->registered(1);
        $body = json_encode($this->heartbeat());
        $headers = $this->signedHeaders(TestEnv::agentKey(1), 'POST', 'agent/heartbeat', $body) + ['x-custos-agent' => $client->agentId];

        $first = $this->raw('/api/v1/agent/heartbeat', $headers, $body);
        $this->assertSame(200, $first->status);
        $this->assertSignedFor($first, $headers['x-custos-nonce']);

        $replay = $this->raw('/api/v1/agent/heartbeat', $headers, $body);
        $this->assertSame(401, $replay->status);
        $this->assertSame('bad_signature', json_decode($replay->body, true)['error']);
        $this->assertSignedFor($replay, $headers['x-custos-nonce']);

        $tampered = $this->signedHeaders(TestEnv::agentKey(1), 'POST', 'agent/heartbeat', $body) + ['x-custos-agent' => $client->agentId];
        $this->assertSame(401, $this->raw('/api/v1/agent/heartbeat', $tampered, $body . ' ')->status);

        $otherKey = $this->signedHeaders(TestEnv::agentKey(2), 'POST', 'agent/heartbeat', $body) + ['x-custos-agent' => $client->agentId];
        $this->assertSame(401, $this->raw('/api/v1/agent/heartbeat', $otherKey, $body)->status);

        $old = $this->signedHeaders(TestEnv::agentKey(1), 'POST', 'agent/heartbeat', $body, time() - 301) + ['x-custos-agent' => $client->agentId];
        $skew = $this->raw('/api/v1/agent/heartbeat', $old, $body);
        $this->assertSame(401, $skew->status);
        $data = json_decode($skew->body, true);
        $this->assertSame('clock_skew', $data['error']);
        $this->assertArrayHasKey('server_time', $data);
        $this->assertSignedFor($skew, $old['x-custos-nonce']);

        // The signed PATH does not depend on a subfolder in front of /api/v1/.
        $sub = $this->signedHeaders(TestEnv::agentKey(1), 'POST', 'agent/heartbeat', $body) + ['x-custos-agent' => $client->agentId];
        $this->assertSame(200, $this->raw('/custos/api/v1/agent/heartbeat', $sub, $body, '/custos')->status);
    }

    public function testErrorsAreSigned(): void
    {
        $client = $this->registered(1);
        $client->agentId = Crypto::uuid4();
        $unknown = $client->call('POST', 'agent/heartbeat', $this->heartbeat());
        $this->assertTrue($unknown->signed);
        $this->assertSame([404, 'unknown_agent'], [$unknown->status, $unknown->error()]);

        $body = json_encode($this->heartbeat());
        $headers = $this->signedHeaders(TestEnv::agentKey(1), 'POST', 'agent/heartbeat', $body);
        $tooLarge = $this->raw('/api/v1/agent/heartbeat', ['content-length' => (string) (8 * 1024 * 1024 + 1)] + $headers, $body);
        $this->assertSame(413, $tooLarge->status);
        $this->assertSignedFor($tooLarge, $headers['x-custos-nonce']);

        $headers = $this->signedHeaders(TestEnv::agentKey(1), 'POST', 'agent/heartbeat', $body);
        unset($headers['x-custos-protocol']);
        $noProtocol = $this->raw('/api/v1/agent/heartbeat', $headers, $body);
        $this->assertSame(400, $noProtocol->status);
        $this->assertSignedFor($noProtocol, $headers['x-custos-nonce']);

        $headers = $this->signedHeaders(TestEnv::agentKey(1), 'GET', 'agent/nothing', '');
        $unknownEndpoint = $this->raw('/api/v1/agent/nothing', $headers, '', method: 'GET');
        $this->assertSame(400, $unknownEndpoint->status);
        $this->assertSignedFor($unknownEndpoint, $headers['x-custos-nonce']);
    }

    public function testAllowListAndDisabledAgent(): void
    {
        $client = $this->approved(1);
        $this->app->settings()->set('ip_allow_agents', '198.51.100.0/24');
        $blocked = $client->call('POST', 'agent/heartbeat', $this->heartbeat());
        $this->assertTrue($blocked->signed);
        $this->assertSame([403, 'forbidden'], [$blocked->status, $blocked->error()]);
        $this->app->settings()->set('ip_allow_agents', "198.51.100.0/24\n192.0.2.0/24");
        $this->assertOk($client->call('POST', 'agent/heartbeat', $this->heartbeat()));

        $this->app->agents()->setDisabled($client->agentId, true);
        $heartbeat = $client->call('POST', 'agent/heartbeat', $this->heartbeat());
        $this->assertSame('disabled', $heartbeat->data()['status']);
        // A disabled agent checks in every 5 minutes, so it comes back soon after it is enabled (A.4).
        $this->assertSame(Monitor::DISABLED_HEARTBEAT_S, $heartbeat->data()['heartbeat_interval_s']);
        $this->assertSame([403, 'disabled'], [
            ($r = $client->call('POST', 'agent/runs/start', $this->runStart(Crypto::uuid4(), Crypto::uuid4())))->status, $r->error(),
        ]);
    }

    public function testReplacementMustConfirmTheWholeTaskBeforeReceivingControlsOrEdits(): void
    {
        $old = $this->approved(1);
        $commands = $this->app->commands();
        $same = $this->task(Crypto::uuid4(), 1);
        $changed = $this->task(Crypto::uuid4(), 1) + ['sources' => [['kind' => 'folder', 'path' => '01']]];
        $missing = $this->task(Crypto::uuid4(), 1);
        $secret = $this->task(Crypto::uuid4(), 1);
        $this->assertOk($old->call('POST', 'agent/config', $this->snapshot(1, [$same, $changed, $missing, $secret])));
        $edit = fn(array $task, array $secrets = []) => $commands->queue($old->agentId, 'task.upsert',
            ['task' => ['name' => 'Queued edit'] + $task, 'base_revision' => $task['revision'], 'secrets' => $secrets], null);
        $expected = [$commands->queue($old->agentId, 'task.run', ['task_id' => $same['id']], null), $edit($same)];
        $invalid = [$edit($changed), $edit($missing)];
        foreach (['task.run', 'task.enable', 'task.disable', 'task.delete'] as $kind) {
            $invalid[] = $commands->queue($old->agentId, $kind, ['task_id' => $changed['id']], null);
        }
        $create = $edit($this->task(Crypto::uuid4(), 0));
        $password = $edit($secret, [Crypto::uuid4() => ['secret_enc' => 'OLD-KEY']]);
        $new = $this->registered(2);
        $this->app->agents()->replace($new->agentId);
        $beat = fn() => $new->call('POST', 'agent/heartbeat', $this->heartbeat())->data();
        $this->assertSame([], $beat()['commands']);
        $this->assertSame('cancelled', $commands->find($create)['status']);
        $this->assertSame('cancelled', $commands->find($password)['status']);
        $this->assertStringNotContainsString('OLD-KEY', $commands->find($password)['payload']);
        $changed['sources'][0]['path'] = '1';
        $this->assertOk($new->call('POST', 'agent/config', $this->snapshot(1, [array_reverse($same), $changed, $secret])));
        $this->assertEqualsCanonicalizing($expected, array_column($beat()['commands'], 'id'));
        foreach ($invalid as $command) {
            $this->assertSame('cancelled', $commands->find($command)['status']);
        }
    }

    public function testReplacingAReinstalledMachineKeepsItsHistory(): void
    {
        $old = $this->approved(1);
        $taskId = Crypto::uuid4();
        $runId = Crypto::uuid4();
        $this->assertOk($old->call('POST', 'agent/config', $this->snapshot(1, [$this->task($taskId, 1)])));
        $this->assertOk($old->call('POST', 'agent/runs/start', $this->runStart($runId, $taskId)));
        $this->app->agents()->rename($old->agentId, 'Accounting PC');

        $new = $this->registered(2);
        $pending = $this->app->agents()->find($new->agentId);
        $this->assertSame($old->agentId, $pending['reregistration_of'], 'same machine_guid with a new key is a re-registration');

        $this->assertSame($old->agentId, $this->app->agents()->replace($new->agentId));
        $this->assertNull($this->app->agents()->find($old->agentId));
        $merged = $this->app->agents()->find($new->agentId);
        $this->assertSame('approved', $merged['status']);
        $this->assertSame('Accounting PC', $merged['display_name']);
        $this->assertSame($new->agentId, $this->app->db()->value('SELECT agent_id FROM runs WHERE id = ?', [$runId]));
        $this->assertNotNull($this->app->tasks()->find($new->agentId, $taskId));

        $this->assertSame(404, $old->call('POST', 'agent/heartbeat', $this->heartbeat())->status);
        $heartbeat = $new->call('POST', 'agent/heartbeat', $this->heartbeat());
        $this->assertSame('approved', $heartbeat->data()['status']);
        $this->assertTrue($heartbeat->data()['want_config'], 'the new installation is asked for its configuration');
    }

    public function testFakeAgentRunsAgainstTheApi(): void
    {
        $state = TestEnv::dir() . '/fake-' . uniqid() . '.json';
        $make = fn() => new FakeAgent($state, [
            'url' => 'http://custos.test', 'code' => $this->code(), 'hostname' => 'FAKE-PC-01', 'time_zone' => 'Europe/Berlin',
            'run_seconds' => 2, 'skip_schedule' => false, 'offline_min' => null, 'pause_s' => null, 'result' => 'error',
        ], fn(string $line) => null, TestEnv::transport($this->app));

        $agent = $make();
        $this->assertTrue($agent->once(30));
        $this->assertSame('pending', $agent->status());
        $this->app->agents()->approve($agent->agentId());
        $this->app->commands()->create($agent->agentId(), 'inventory.refresh', new \stdClass(), 3600);

        $agent = $make();
        $this->assertTrue($agent->once(30));
        $db = $this->app->db();
        $this->assertSame(2, (int) $db->value("SELECT COUNT(*) FROM runs WHERE status = 'error'"), 'the run kept while pending arrives too');
        $this->assertSame(2, (int) $db->value('SELECT COUNT(*) FROM run_logs'), 'error runs bring their log');
        $this->assertSame(4, (int) $db->value('SELECT COUNT(*) FROM tasks'));
        $this->assertSame('done', $db->value("SELECT status FROM commands WHERE kind = 'inventory.refresh'"));
    }

    // ---- helpers ----

    private function key(): string
    {
        return $this->app->settings()->get('registration_key');
    }

    private function code(): string
    {
        return RegistrationKey::code($this->key(), $this->app->keys()->fingerprint());
    }

    private function client(int $key): AgentClient
    {
        return new AgentClient('http://custos.test', TestEnv::agentKey($key), null, null, TestEnv::transport($this->app));
    }

    private function registered(int $key): AgentClient
    {
        $client = $this->client($key);
        $result = $client->register($this->code(), $this->info());
        $this->assertTrue($result['ok'], $result['reason']);
        return $client;
    }

    private function approved(int $key): AgentClient
    {
        $client = $this->registered($key);
        $this->app->agents()->approve($client->agentId);
        return $client;
    }

    private function info(): array
    {
        return [
            'hostname' => 'PC-01', 'machine_guid' => 'f5a6b7c8-0000-4000-8000-000000000001',
            'os' => 'Windows 11 Pro 24H2 (26100)', 'agent_version' => '1.0.0', 'time_zone' => 'Europe/Berlin',
        ];
    }

    private function heartbeat(array $overrides = []): array
    {
        return $overrides + [
            'agent_version' => '1.0.0', 'config_revision' => 1, 'time_zone' => 'Europe/Berlin',
            'service_started_at' => '2026-10-12T05:01:10Z', 'state' => 'idle', 'running' => null, 'queue' => [],
        ];
    }

    private function runStart(string $runId, string $taskId): array
    {
        return [
            'run_id' => $runId, 'task_id' => $taskId, 'task_revision' => 1, 'backup_type' => 'incremental',
            'trigger' => 'schedule', 'scheduled_for' => '2026-10-12T21:00:00Z', 'started_at' => '2026-10-12T21:00:02Z',
        ];
    }

    private function task(string $id, int $revision): array
    {
        return [
            'id' => $id, 'revision' => $revision, 'updated_at' => '2026-10-12T10:00:00Z', 'updated_by' => 'local:OFFICE\\admin',
            'name' => 'Documents', 'enabled' => true, 'backup_type' => 'incremental',
            'schedule' => ['type' => 'daily', 'times' => ['00:00'], 'days_of_week' => [1, 2, 3, 4, 5, 6, 7]],
        ];
    }

    private function snapshot(int $revision, array $tasks, ?array $settings = null, array $overwritten = []): array
    {
        return [
            'config_revision' => $revision,
            'changed' => [],
            'settings' => $settings ?? ['allow_remote_edit' => true],
            'credentials' => [['id' => Crypto::uuid4(), 'kind' => 'windows', 'user' => 'svc-backup', 'domain' => '.', 'has_secret' => true, 'secret' => 'must not be kept']],
            'tasks' => $tasks,
            'deleted_task_ids' => [],
            'overwritten' => $overwritten,
        ];
    }

    private function signedHeaders(\OpenSSLAsymmetricKey $key, string $method, string $path, string $body, ?int $time = null): array
    {
        $time = (string) ($time ?? time());
        $nonce = bin2hex(random_bytes(16));
        openssl_sign(AgentClient::requestString($method, $path, $time, $nonce, $body), $signature, $key, OPENSSL_ALGO_SHA256);
        return [
            'content-type' => 'application/json', 'x-custos-protocol' => '1', 'x-custos-time' => $time,
            'x-custos-nonce' => $nonce, 'x-custos-signature' => base64_encode($signature),
        ];
    }

    private function raw(string $uri, array $headers, string $body, string $basePath = '', string $method = 'POST'): Response
    {
        $headers += ['content-length' => (string) strlen($body)];
        return $this->app->handle(new Request($method, $uri, $headers, '192.0.2.10', $basePath, body: $body));
    }

    private function assertSignedFor(Response $response, string $nonce): void
    {
        $string = AgentClient::responseString($response->status, (string) $response->header('X-Custos-Time'), $nonce, $response->body);
        $signature = base64_decode((string) $response->header('X-Custos-Signature'), true);
        $this->assertSame(1, openssl_verify($string, (string) $signature, $this->app->keys()->publicPem(), OPENSSL_ALGO_SHA256),
            "HTTP {$response->status} must be signed with the server key");
    }

    private function assertOk(\Custos\Tools\ApiResult $result, string $message = ''): void
    {
        $this->assertTrue($result->ok(), trim($message . ' ' . $result->describe()));
    }
}
