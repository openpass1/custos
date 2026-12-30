<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\Input;
use Custos\Domain\TaskForm;
use Custos\Infra\Crypto;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use Custos\Tools\AgentClient;
use Custos\Tools\ApiResult;
use PHPUnit\Framework\TestCase;

final class TemplateDeliveryTest extends TestCase
{
    private const USER = ['id' => 1, 'login' => 'admin'];
    private const MACHINE = ['hostname' => 'Backup', 'machine_guid' => 'cccccccc-1111-4444-8111-123456789abc',
        'os' => 'Windows 11', 'agent_version' => '1.7.2', 'time_zone' => 'UTC'];
    private App $app;
    private string $agentId;

    protected function setUp(): void
    {
        $this->app = TestEnv::app($this);
        $this->agentId = $this->app->agents()->register(self::MACHINE, TestEnv::agentKey(1), '192.0.2.1')['id'];
        $this->app->agents()->approve($this->agentId);
        $this->snapshot(1);
    }

    private function snapshot(int $revision, array $tasks = [], array $credentials = []): void
    {
        $data = ['config_revision' => $revision, 'settings' => ['allow_remote_edit' => true],
            'tasks' => $tasks, 'credentials' => $credentials, 'changed' => [], 'deleted_task_ids' => [], 'overwritten' => []];
        $this->app->configSnapshots()->apply($this->agentId, new Input($data), json_encode($data));
    }

    private function heartbeat(array $state = []): array
    {
        return $this->heartbeatResponse($state)->data()['commands'];
    }

    private function heartbeatResponse(array $state): ApiResult
    {
        $client = new AgentClient('http://custos.test', TestEnv::agentKey(1), $this->agentId,
            $this->app->keys()->publicPem(), TestEnv::transport($this->app));
        $response = $client->call('POST', 'agent/heartbeat', $state + [
            'agent_version' => '2.0.1', 'config_revision' => 1, 'time_zone' => 'UTC', 'state' => 'idle', 'queue' => [],
        ]);
        $this->assertTrue($response->ok(), $response->describe());
        return $response;
    }

    private function template(string $name = 'Shared', string $kind = 'unc', bool $shorten = false): array
    {
        $task = TaskForm::defaults();
        $task['name'] = $name;
        $task['sources'] = [['id' => Crypto::uuid4(), 'kind' => 'folder', 'path' => $kind === 'unc' ? 'D:\\Data' : '/srv/data']];
        if ($shorten) {
            $task['layout']['shorten_incompatible_paths'] = true;
        }
        $credentials = $kind === 'unc' ? [Crypto::uuid4() => ['kind' => 'windows', 'user' => 'backup']] : [];
        $task['destinations'] = [['id' => Crypto::uuid4(), 'kind' => $kind, 'path' => $kind === 'unc' ? '//nas/backups' : 'Backups',
            'credential_id' => array_key_first($credentials)]];
        $templates = $this->app->templates();
        return $templates->find($templates->save(null, $task, $credentials, 'admin'));
    }

    private function revise(array $template): array
    {
        $templates = $this->app->templates();
        $template['task']['comment'] = 'Second revision';
        $templates->save($template['id'], $template['task'], $template['credential_list'], 'admin', 1);
        return $templates->find($template['id']);
    }

    private function apply(array $template): string
    {
        $agent = $this->app->agents()->find($this->agentId);
        $passwords = array_fill_keys(array_keys($template['credential_list']), 'example-password');
        $sent = $this->app->templates()->apply($template, [$agent], $passwords, self::USER)[0];
        $this->assertNull($sent['error']);
        return $sent['command'];
    }

    private function expireAndClean(string $id): void
    {
        $now = time();
        $commands = $this->app->commands();
        $commands->expire($now + 8 * 86400);
        $this->assertSame('expired', $commands->find($id)['status']);
        $this->app->settings()->set('history_months', '1');
        $this->app->maintenance()->cleanup($now + 40 * 86400);
        $this->assertNull($commands->find($id));
    }

    public function testTemplateCreateAndUpdateMatchTheLinuxServiceFixture(): void
    {
        $linux = ['edition' => 'linux'];
        $this->assertSame([], $this->heartbeat($linux));
        $task = TaskForm::defaults($linux);
        $task['name'] = 'Panel template contract';
        $task['enabled'] = false;
        $task['comment'] = 'First revision';
        $task['schedule']['type'] = 'manual';
        $task['sources'] = [['id' => Crypto::uuid4(), 'kind' => 'folder', 'path' => '/srv/custos-fixture/source']];
        $task['destinations'] = [['id' => Crypto::uuid4(), 'kind' => 'local', 'path' => '/srv/custos-fixture/destination']];
        $templates = $this->app->templates();
        $template = $templates->find($templates->save(null, $task, [], 'admin'));
        $answers = [];
        foreach ([1, 2] as $revision) {
            $id = $this->apply($template);
            $response = $this->heartbeatResponse($linux + ['config_revision' => $revision]);
            // Keep empty objects distinct from lists when passing the actual A.4 commands to .NET.
            $commands = json_decode($response->body, flags: JSON_THROW_ON_ERROR)->commands;
            $this->assertSame([$id], array_column($commands, 'id'));
            $this->assertSame($revision - 1, $commands[0]->payload->base_revision);
            $this->assertSame($revision - 1, $commands[0]->payload->task->revision);
            $answers[] = ['commands' => $commands];
            if ($revision === 1) {
                $this->app->commands()->result($this->agentId, $id, new Input(['status' => 'done']));
                $installed = $response->data()['commands'][0]['payload']['task'];
                $installed['revision'] = 1;
                $this->snapshot(2, [$installed]);
                $template = $this->revise($template);
            }
        }

        // A single map preserves identity across revisions, including the source and destination.
        $ids = [];
        $stableId = function (string $id) use (&$ids): string {
            $this->assertMatchesRegularExpression('/^[a-f0-9]{8}-[a-f0-9]{4}-4[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/D', $id);
            return $ids[$id] ??= sprintf('10000000-0000-4000-8000-%012d', count($ids) + 1);
        };
        foreach ($answers as $answer) {
            $command = $answer['commands'][0];
            $task = $command->payload->task;
            $command->id = $stableId($command->id);
            $task->id = $stableId($task->id);
            $task->sources[0]->id = $stableId($task->sources[0]->id);
            $task->destinations[0]->id = $stableId($task->destinations[0]->id);
            $this->assertSame($task->updated_at, Time::iso(Time::parseIso($task->updated_at)));
            $this->assertSame($command->expires_at, Time::iso(Time::parseIso($command->expires_at)));
            $this->assertGreaterThan($task->updated_at, $command->expires_at);
            $task->updated_at = '2030-01-01T00:00:00Z';
            $command->expires_at = '2030-01-08T00:00:00Z';
        }
        $fixture = dirname(__DIR__, 3) . '/client/tests/fixtures/panel/template-delivery.json';
        $this->assertJsonStringEqualsJsonFile($fixture, json_encode($answers, JSON_THROW_ON_ERROR));
    }

    public function testShorteningWaitsForSupportWithoutAConfigurationChange(): void
    {
        $id = $this->apply($this->template(shorten: true));
        $this->assertSame([], $this->heartbeat(['agent_version' => '1.7.1']));
        $this->assertSame('queued', $this->app->commands()->find($id)['status']);

        $supported = ['agent_version' => '1.7.2'];
        $sent = $this->heartbeat($supported);
        $this->assertSame([$id], array_column($sent, 'id'));
        $this->assertTrue($sent[0]['payload']['task']['layout']['shorten_incompatible_paths']);
        $this->assertSame([], $this->heartbeat($supported));
    }

    public function testUndeliveredFirstAssignmentCanBeRetriedAfterExpiryAndCleanup(): void
    {
        $template = $this->template(shorten: true);
        $id = $this->apply($template);
        $this->assertSame([], $this->heartbeat(['agent_version' => '1.7.1']));
        $queued = $this->app->commands()->find($id);
        $this->assertSame('queued', $queued['status']);
        $this->assertNull($queued['delivered_at']);
        $this->assertNull($this->app->tasks()->find($this->agentId, $queued['task_id']));
        $this->expireAndClean($id);

        $this->assertSame([], $this->heartbeat());
        $retry = $this->apply($template);
        $this->assertNotSame($id, $retry);
        $sent = $this->heartbeat();
        $this->assertSame([$retry], array_column($sent, 'id'));
        $this->assertSame($queued['task_id'], $sent[0]['payload']['task']['id']);
        $this->assertSame(0, $sent[0]['payload']['base_revision']);
        $this->assertTrue($sent[0]['payload']['require_base_revision']);
    }

    public function testUnansweredDeliveryStillBlocksReplacementAfterExpiryAndCleanup(): void
    {
        $template = $this->template();
        $id = $this->apply($template);
        $this->assertSame([$id], array_column($this->heartbeat(), 'id'));
        $this->assertNotNull($this->app->commands()->find($id)['delivered_at']);
        $this->expireAndClean($id);

        $templates = $this->app->templates();
        $this->assertNull($templates->links($template['id'])[0]['command_done']);
        $agent = $this->app->agents()->find($this->agentId);
        $passwords = array_fill_keys(array_keys($template['credential_list']), 'example-password');
        $attempt = $templates->apply($this->revise($template), [$agent], $passwords, self::USER)[0];
        $this->assertSame('templates.apply.link_conflict', $attempt['error']['key']);
        $this->assertNull($attempt['command']);
        $this->assertSame([], $this->heartbeat());
    }

    public function testLinuxCloudTemplateWaitsForCloudSupportWithTheSameAccount(): void
    {
        $account = ['id' => Crypto::uuid4(), 'kind' => 'gdrive', 'user' => 'sample-account', 'has_secret' => true];
        $this->snapshot(2, [], [$account]);
        $linux = ['edition' => 'linux', 'config_revision' => 2];
        $supported = $linux + ['cloud_destinations' => true];
        $this->heartbeat($supported);
        $id = $this->apply($this->template(kind: 'gdrive'));
        $this->assertSame([], $this->heartbeat($linux + ['cloud_destinations' => false]));
        $this->assertSame('queued', $this->app->commands()->find($id)['status']);

        $sent = $this->heartbeat($supported);
        $this->assertSame([$id], array_column($sent, 'id'));
        $this->assertSame($account['id'], $sent[0]['payload']['task']['destinations'][0]['credential_id']);
        $this->assertSame([$account['id'] => hash('sha256', $account['user'])], $sent[0]['payload']['cloud_bindings']);
        $this->assertSame([], $this->heartbeat($supported));
    }

    public function testEditingATemplateDoesNotReplaceTheConfirmedRevisionInTransit(): void
    {
        $template = $this->template();
        $id = $this->apply($template);
        $this->assertSame(2, (int) $this->revise($template)['revision']);
        $sent = $this->heartbeat();
        $this->assertSame([$id], array_column($sent, 'id'));
        $this->assertSame($template['task']['comment'], $sent[0]['payload']['task']['comment']);
        $this->assertSame(1, (int) $this->app->templates()->links($template['id'])[0]['template_revision']);
        $this->assertSame([], $this->heartbeat());
    }

    public function testLateResultForExpiredDeliveryCannotConfirmANewerDistribution(): void
    {
        $commands = $this->app->commands();
        $template = $this->template();
        $first = $this->apply($template);
        $this->assertSame([$first], array_column($this->heartbeat(), 'id'));
        $commands->expire(time() + 8 * 86400);
        $this->assertSame('expired', $commands->find($first)['status']);
        $second = $this->apply($this->revise($template));

        $commands->result($this->agentId, $first, new Input(['status' => 'done']));
        $commands->result($this->agentId, $first, new Input(['status' => 'rejected']));
        $this->assertSame('done', $commands->find($first)['status']);
        $link = $this->app->templates()->links($template['id'])[0];
        $this->assertSame($second, $link['command_id']);
        $this->assertNull($link['command_done']);
        $this->assertSame('queued', $link['command_status']);
        $this->assertSame([$second], array_column($this->heartbeat(), 'id'));
        $this->assertSame([], $this->heartbeat());
    }

    public function testDeliveryWaitsForSnapshotAndRefusesAnInterveningEdit(): void
    {
        $commands = $this->app->commands();
        $templates = $this->app->templates();
        $template = $this->template();
        $first = $this->apply($template);
        $this->assertSame([], $commands->deliver($this->agentId, configRevision: 2));
        $this->assertSame('queued', $commands->find($first)['status']);
        $this->snapshot(2);
        $sent = $commands->deliver($this->agentId, configRevision: 2);
        $this->assertSame([$first], array_column($sent, 'id'));
        $this->assertTrue($sent[0]['payload']->require_base_revision);
        $commands->result($this->agentId, $first, new Input(['status' => 'done']));
        $this->assertSame(1, (int) $templates->links($template['id'])[0]['command_done']);
        $this->app->db()->exec('DELETE FROM commands WHERE id = ?', [$first]);

        $task = json_decode(json_encode($sent[0]['payload']->task), true);
        $task['revision'] = 1;
        $this->snapshot(3, [$task]);
        $template['task']['comment'] = 'Next template revision';
        $templates->save($template['id'], $template['task'], $template['credential_list'], 'admin', 1);
        $next = $this->apply($templates->find($template['id']));
        $this->assertNull($templates->links($template['id'])[0]['command_done']);
        $task['revision'] = 2;
        $task['updated_by'] = 'local:user';
        $task['comment'] = 'Changed locally after queuing';
        $this->snapshot(4, [$task]);
        $this->assertSame([], $commands->deliver($this->agentId, configRevision: 4));
        $this->assertSame('cancelled', $commands->find($next)['status']);
    }

    public function testFailedTemplateAndManualRevisionRemainDistinctAfterRetention(): void
    {
        $template = $this->template();
        $commands = $this->app->commands();
        $id = $this->apply($template);
        $payload = $commands->deliver($this->agentId, configRevision: 1)[0]['payload'];
        $commands->result($this->agentId, $id, new Input(['status' => 'failed']));
        $this->assertSame('0', (string) $this->app->templates()->links($template['id'])[0]['command_done']);
        $this->app->db()->exec('DELETE FROM commands WHERE id = ?', [$id]);
        $task = json_decode(json_encode($payload->task), true);
        $task['revision'] = 1;
        $task['updated_by'] = 'server:operator';
        $this->snapshot(2, [$task]);
        $agent = $this->app->agents()->find($this->agentId);
        $result = $this->app->templates()->apply($template, [$agent], [], self::USER)[0];
        $this->assertSame('templates.apply.task_conflict', $result['error']['key']);
        $this->assertNull($result['command']);
    }

    public function testReplacementCancelsBothQueuedAndDeliveredEditsAndErasesSecrets(): void
    {
        $commands = $this->app->commands();
        $first = $this->apply($this->template());
        $this->assertSame([$first], array_column($commands->deliver($this->agentId, configRevision: 1), 'id'));
        $second = $this->apply($this->template('Other'));
        // Also cover an undelivered command from a pre-027 installation.
        $this->app->db()->exec("UPDATE commands SET payload = JSON_REMOVE(payload, '$.require_base_revision') WHERE id = ?", [$second]);
        $new = $this->app->agents()->register(self::MACHINE, TestEnv::agentKey(2), '192.0.2.2')['id'];
        $this->assertSame($this->agentId, $this->app->agents()->replace($new));
        $commands->result($new, $first, new Input(['status' => 'done']));
        foreach ([$first, $second] as $id) {
            $row = $commands->find($id);
            $this->assertSame('cancelled', $row['status']);
            $this->assertSame($new, $row['agent_id']);
            $this->assertStringNotContainsString('secret_enc', $row['payload']);
        }
        $this->assertSame([], $commands->deliver($new, configRevision: 1));
    }

    public function testSupersedingTemplateDropsUnusedSecretAndGuardsPreMigrationCommand(): void
    {
        $template = $this->template();
        $first = $this->apply($template);
        $task = $template['task'];
        $task['destinations'] = [['id' => Crypto::uuid4(), 'kind' => 'local', 'path' => 'F:\\Backup']];
        $templates = $this->app->templates();
        $templates->save($template['id'], $task, [], 'admin', 1);
        $second = $this->apply($templates->find($template['id']));
        $this->assertSame('cancelled', $this->app->commands()->find($first)['status']);
        $this->app->db()->exec("UPDATE commands SET payload = JSON_REMOVE(payload, '$.require_base_revision') WHERE id = ?", [$second]);
        $this->app->db()->exec('UPDATE template_links SET base_revision = NULL WHERE command_id = ?', [$second]);
        $sent = $this->app->commands()->deliver($this->agentId, configRevision: 1);
        $this->assertSame([$second], array_column($sent, 'id'));
        $this->assertSame([], (array) $sent[0]['payload']->secrets);
        $this->assertTrue($sent[0]['payload']->require_base_revision);
    }

    public function testDeliveryRefusesToReplaceChangedLocalAccount(): void
    {
        $template = $this->template();
        $id = $this->apply($template);
        $commands = $this->app->commands();
        $account = array_key_first(json_decode($commands->find($id)['payload'], true)['secrets']);
        $credential = ['id' => $account, 'kind' => 'windows', 'user' => 'other-user', 'has_secret' => true];
        $this->snapshot(2, [], [$credential]);
        $this->assertSame([], $commands->deliver($this->agentId, configRevision: 2));
        $this->assertSame('cancelled', $commands->find($id)['status']);
        $this->assertNull(json_decode($commands->find($id)['payload'], true)['secrets'][$account]['secret_enc']);

        // A reapplication without a new password must still detect a changed account.
        $this->snapshot(3, [], [['user' => 'backup'] + $credential]);
        $agent = $this->app->agents()->find($this->agentId);
        $next = $this->app->templates()->apply($template, [$agent], [], self::USER)[0]['command'];
        $this->assertSame([], json_decode($commands->find($next)['payload'], true)['secrets']);
        $this->snapshot(4, [], [$credential]);
        $this->assertSame([], $commands->deliver($this->agentId, configRevision: 4));
        $this->assertSame('cancelled', $commands->find($next)['status']);
    }
}
