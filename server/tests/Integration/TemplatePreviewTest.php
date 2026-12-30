<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\Input;
use Custos\Domain\TaskForm;
use Custos\Domain\Templates;
use Custos\Infra\Crypto;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\TestCase;

final class TemplatePreviewTest extends TestCase
{
    private App $app;
    private Templates $templates;
    private array $user;
    private string $first;
    private string $second;

    protected function setUp(): void
    {
        $this->app = TestEnv::app($this);
        $this->templates = $this->app->templates();
        $users = $this->app->users();
        $this->user = $users->find($users->create('reviewer', 'test-operator-password'));
        $this->first = $this->machine(1);
        $this->second = $this->machine(2);
    }

    private function machine(int $n): string
    {
        $info = ['hostname' => "Backup-$n", 'machine_guid' => Crypto::uuid4(), 'os' => 'Windows 11',
            'agent_version' => '2.0.1', 'time_zone' => 'UTC'];
        $id = $this->app->agents()->register($info, TestEnv::agentKey($n), '192.0.2.' . $n)['id'];
        $this->app->agents()->approve($id);
        $this->app->db()->exec('UPDATE agents SET last_heartbeat_at = ? WHERE id = ?', [Time::now(), $id]);
        $this->snapshot($id, 1);
        return $id;
    }

    private function snapshot(string $id, int $revision, array $tasks = [], array $credentials = []): void
    {
        $data = ['config_revision' => $revision, 'settings' => ['allow_remote_edit' => true], 'tasks' => $tasks,
            'credentials' => $credentials, 'changed' => [], 'deleted_task_ids' => [], 'overwritten' => []];
        $this->app->configSnapshots()->apply($id, new Input($data), json_encode($data));
    }

    private function template(string $kind = 'local'): array
    {
        $task = TaskForm::defaults();
        $task['name'] = 'Shared';
        $task['sources'] = [['id' => Crypto::uuid4(), 'kind' => 'folder', 'path' => 'D:\Data']];
        $credentials = $kind === 'unc' ? [Crypto::uuid4() => ['kind' => 'windows', 'user' => 'backup']] : [];
        $task['destinations'] = [['id' => Crypto::uuid4(), 'kind' => $kind, 'path' => 'Backups',
            'credential_id' => array_key_first($credentials)]];
        return $this->templates->find($this->templates->save(null, $task, $credentials, 'reviewer'));
    }

    /** Refusal must not have replaced a queued command, created a link or touched an existing link. */
    private function refuse(array $template, array $scope, string $fingerprint, string $reason = Templates::STALE): void
    {
        $db = $this->app->db();
        $before = $db->all('SELECT * FROM commands ORDER BY id');
        $links = $this->templates->links($template['id']);
        try {
            $this->templates->applyReviewed($template, $scope, [], $this->user, $fingerprint);
            $this->fail('An unreviewed plan was accepted.');
        } catch (\InvalidArgumentException $e) {
            $this->assertSame($reason, $e->getMessage());
        }
        $this->assertSame($before, $db->all('SELECT * FROM commands ORDER BY id'));
        $this->assertSame($links, $this->templates->links($template['id']));
    }

    public function testPreviewIsReadOnlyAndDeliversOnlyTheReviewedEligibleRows(): void
    {
        $template = $this->template();
        $scope = ['target' => 'group', 'group_id' => 'none'];
        $this->app->agents()->setDisabled($this->second, true);
        $review = $this->templates->preview($template, $scope, $this->user);
        $rows = $review['rows'];
        $rows = array_combine(array_column(array_column($rows, 'agent'), 'id'), $rows);
        $this->assertCount(2, $rows);
        $this->assertNull($rows[$this->first]['before']);
        $this->assertSame(Templates::machineTask($template, $this->first), $rows[$this->first]['after']);
        $this->assertSame('templates.apply.not_approved', $rows[$this->second]['error']['key']);
        $this->assertNull($rows[$this->second]['after']);
        $this->assertSame([], $this->templates->links($template['id']));
        $this->assertSame([], $this->app->db()->all('SELECT id FROM commands'));
        $this->assertStringNotContainsString($this->user['password_hash'], serialize($review));
        $this->refuse($template, $scope, 'invalid');
        $this->refuse($template, ['target' => 'selected', 'agent_ids' => [$this->first, $this->second]], $review['fingerprint']);
        $this->app->db()->exec('UPDATE agents SET last_heartbeat_at = ? WHERE id = ?', [Time::db(time() - 3), $this->first]);
        $this->assertSame($review['fingerprint'], $this->templates->preview($template, $scope, $this->user)['fingerprint']);
        $result = $this->templates->applyReviewed($template, $scope, [], $this->user, $review['fingerprint']);
        $this->assertCount(1, array_filter(array_column($result, 'command')));
        $this->assertSame([$this->first], array_column($this->templates->links($template['id']), 'agent_id'));
        $this->refuse($template, $scope, $review['fingerprint']);
    }

    public function testChangingGroupMembershipOrRevisionInvalidatesTheWholeDispatch(): void
    {
        $template = $this->template();
        $group = $this->app->groups()->create('Lab');
        $this->app->agents()->setGroup($this->first, $group);
        $scope = ['target' => 'group', 'group_id' => (string) $group];
        $review = $this->templates->preview($template, $scope, $this->user);
        $this->assertSame('Lab', $review['rows'][0]['agent']['group_name']);
        $this->app->agents()->setGroup($this->second, $group);
        $this->refuse($template, $scope, $review['fingerprint']);
        $review = $this->templates->preview($template, $scope, $this->user);
        $this->app->agents()->setGroup($this->first, null);
        $this->refuse($template, $scope, $review['fingerprint']);
        $review = $this->templates->preview($template, $scope, $this->user);
        $this->templates->save($template['id'], $template['task'], [], 'reviewer', 1);
        $this->refuse($template, $scope, $review['fingerprint']);
        $this->refuse($this->templates->find($template['id']), $scope, $review['fingerprint']);
    }

    public function testChangingTaskDefinitionLinkOrQueuedEditInvalidatesTheReview(): void
    {
        $template = $this->template();
        $one = ['target' => 'selected', 'agent_ids' => [$this->first]];
        $review = $this->templates->preview($template, $one, $this->user);
        $this->templates->applyReviewed($template, $one, [], $this->user, $review['fingerprint']);
        $commands = $this->app->commands();
        $sent = $commands->deliver($this->first, configRevision: 1)[0];
        $commands->result($this->first, $sent['id'], new Input(['status' => 'done']));
        $task = json_decode(json_encode($sent['payload']->task), true);
        $task['revision'] = 1;
        $this->snapshot($this->first, 2, [$task]);
        $template['task']['comment'] = 'New version';
        $this->templates->save($template['id'], $template['task'], [], 'reviewer', 1);
        $template = $this->templates->find($template['id']);
        $linked = ['target' => 'linked'];
        $review = $this->templates->preview($template, $linked, $this->user);
        $this->assertCount(1, $review['rows']);
        $this->assertSame($task['id'], $review['rows'][0]['before']['id']);
        $this->assertSame('New version', $review['rows'][0]['after']['comment']);
        $fingerprint = $review['fingerprint'];
        $this->snapshot($this->first, 2, [['comment' => 'Another definition'] + $task]);
        $this->refuse($template, $linked, $fingerprint);
        $this->snapshot($this->first, 2, [$task]);
        $this->assertSame($fingerprint, $this->templates->preview($template, $linked, $this->user)['fingerprint']);
        $pending = $commands->queue($this->first, 'task.disable', ['task_id' => $task['id']], $this->user);
        $this->refuse($template, $linked, $fingerprint);
        $this->assertTrue($commands->cancel($this->first, $pending));
        $this->app->db()->exec('UPDATE template_links SET command_done = 0 WHERE command_id = ?', [$sent['id']]);
        $this->refuse($template, $linked, $fingerprint);
        $this->app->db()->exec('DELETE FROM template_links WHERE command_id = ?', [$sent['id']]);
        $this->refuse($template, $linked, $fingerprint);
    }

    public function testMissingPasswordDoesNotSendEvenToMachinesWithASavedPassword(): void
    {
        $template = $this->template('unc');
        $ref = array_key_first($template['credential_list']);
        $scope = ['target' => 'selected', 'agent_ids' => [$this->first, $this->second]];
        $agents = [$this->first, $this->second];
        sort($agents);
        $agent = $this->app->agents()->find($agents[0]);
        $passwords = [$ref => 'new-test-password'];
        $command = $this->templates->apply($template, [$agent], $passwords, $this->user)[0]['command'];
        $payload = $this->app->commands()->deliver($agents[0], configRevision: 1)[0]['payload'];
        $this->app->commands()->result($agents[0], $command, new Input(['status' => 'done']));
        $task = json_decode(json_encode($payload->task), true);
        $task['revision'] = 1;
        $this->snapshot($agents[0], 2, [$task], [['id' => array_key_first((array) $payload->secrets), 'kind' => 'windows',
            'user' => 'backup', 'has_secret' => true]]);
        $review = $this->templates->preview($template, $scope, $this->user);
        $this->assertSame([[], [$ref]], array_column($review['rows'], 'required'));
        $this->refuse($template, $scope, $review['fingerprint'], Templates::MISSING_PASSWORD);
        $result = $this->templates->applyReviewed($template, $scope, $passwords, $this->user, $review['fingerprint']);
        $this->assertCount(2, array_filter(array_column($result, 'command')));
        $this->assertStringNotContainsString($passwords[$ref], serialize($result));
        foreach ($result as $row) {
            $json = $this->app->commands()->find($row['command'])['payload'];
            $this->assertStringNotContainsString($passwords[$ref], $json);
            $this->assertTrue(json_decode($json, true)['require_base_revision']);
        }

        // Supersede a queued password change. Leaving it blank now means keep the password on the machine.
        $single = ['target' => 'selected', 'agent_ids' => [$agents[0]]];
        $again = $this->templates->preview($template, $single, $this->user);
        $this->assertSame([], $again['rows'][0]['required']);
        $retry = $this->templates->applyReviewed($template, $single, [], $this->user, $again['fingerprint'])[0];
        $this->assertSame('cancelled', $this->app->commands()->find($result[0]['command'])['status']);
        $current = $this->app->commands()->find($retry['command']);
        $this->assertSame([], json_decode($current['payload'], true)['secrets']);
    }

    public function testCloudBindingAvailabilityAndPermissionsAreCheckedAgainAtConfirmation(): void
    {
        $template = $this->template('gdrive');
        $scope = ['target' => 'selected', 'agent_ids' => [$this->first]];
        $preview = fn() => $this->templates->preview($template, $scope, $this->user);
        $this->assertSame('templates.apply.cloud_account', $preview()['rows'][0]['error']['key']);
        $account = ['id' => Crypto::uuid4(), 'kind' => 'gdrive', 'user' => 'local-account', 'has_secret' => true];
        foreach ([['user' => null], ['user' => '   '], ['has_secret' => false]] as $incomplete) {
            $this->snapshot($this->first, 2, [], [$incomplete + $account]);
            $this->assertSame('templates.apply.cloud_account', $preview()['rows'][0]['error']['key']);
        }
        $unrelated = ['id' => Crypto::uuid4(), 'kind' => 's3', 'user' => 'private-access-key', 'has_secret' => true];
        $this->snapshot($this->first, 2, [], [$account, $unrelated]);
        $review = $preview();
        $this->assertSame($account['id'], $review['rows'][0]['after']['destinations'][0]['credential_id']);
        $view = $review['rows'][0]['agent'];
        $this->assertSame('UTC', $view['time_zone']);
        $this->assertSame([['id' => $account['id'], 'kind' => 'gdrive', 'user' => 'local-account']], json_decode($view['credentials'], true));
        $this->assertArrayNotHasKey('workspace', $view);
        $this->assertArrayNotHasKey('public_key', $view);
        $this->assertStringNotContainsString($unrelated['user'], serialize($review));
        $this->snapshot($this->first, 2, [], [['user' => 'changed'] + $account, $unrelated]);
        $this->refuse($template, $scope, $review['fingerprint']);
        $db = $this->app->db();
        foreach (['last_heartbeat_at' => Time::db(time() - 7200), 'time_zone' => 'Europe/Berlin',
            'config_revision' => 3, 'allow_remote_edit' => 0] as $field => $value) {
            $previous = $preview();
            $db->exec("UPDATE agents SET $field = ? WHERE id = ?", [$value, $this->first]);
            $this->refuse($template, $scope, $previous['fingerprint']);
        }
        $this->assertSame('templates.apply.remote_edit_off', $preview()['rows'][0]['error']['key']);
        $db->exec('UPDATE agents SET allow_remote_edit = 1 WHERE id = ?', [$this->first]);
        $setGrant = fn(string $revision) => $db->exec('UPDATE agents SET workspace_managed = 1, workspace = ? WHERE id = ?',
            [json_encode(['version' => 1, 'revision' => str_repeat($revision, 64), 'browse' => true, 'check' => true, 'helper' => false]), $this->first]);
        $setGrant('A');
        $previous = $preview();
        $this->assertNull($previous['rows'][0]['error']);
        $setGrant('B');
        $this->refuse($template, $scope, $previous['fingerprint']);
        $previous = $preview();
        $db->exec('UPDATE users SET workspace_owner = 0 WHERE id = ?', [$this->user['id']]);
        $this->refuse($template, $scope, $previous['fingerprint']);
    }

    public function testCloudReconnectAfterConfirmationIsCheckedAgainstTheSelectedAccount(): void
    {
        $template = $this->template('gdrive');
        $scope = ['target' => 'selected', 'agent_ids' => [$this->first, $this->second]];
        $account = ['id' => Crypto::uuid4(), 'kind' => 'gdrive', 'user' => 'Пользователь@example.org', 'has_secret' => true];
        foreach ($scope['agent_ids'] as $id) {
            $this->snapshot($id, 2, [], [$account]);
        }
        $plan = $this->templates->preview($template, $scope, $this->user);
        $results = $this->templates->applyReviewed($template, $scope, [], $this->user, $plan['fingerprint']);
        $this->assertCount(2, array_filter(array_column($results, 'command')));
        $commands = $this->app->commands();
        $this->snapshot($this->first, 3, [], [['user' => 'another@example.org'] + $account]);
        $this->assertSame([], $commands->deliver($this->first, configRevision: 3));
        $this->assertSame('cancelled', $commands->forAgent($this->first)[0]['status']);
        $this->snapshot($this->second, 3, [], [$account]);
        $sent = $commands->deliver($this->second, configRevision: 3);
        $this->assertCount(1, $sent);
        $payload = $sent[0]['payload'];
        $this->assertSame([$account['id'] => hash('sha256', $account['user'])], (array) $payload->cloud_bindings);
        $this->assertStringNotContainsString('example.org', json_encode($payload));
        $this->assertFalse(isset($payload->task->cloud_bindings));
    }

    public function testFreshTemplateCannotUseTheAccountOfAPreviousRegistration(): void
    {
        $template = $this->template('gdrive');
        $scope = ['target' => 'selected', 'agent_ids' => [$this->first]];
        $this->snapshot($this->first, 2, [], [[
            'id' => Crypto::uuid4(), 'kind' => 'gdrive', 'user' => 'previous@example.org', 'has_secret' => true,
        ]]);
        $this->app->db()->exec('UPDATE agents SET config_revision = NULL WHERE id = ?', [$this->first]);
        $review = $this->templates->preview($template, $scope, $this->user);
        $this->assertSame('templates.apply.await_snapshot', $review['rows'][0]['error']['key']);
        $this->assertStringNotContainsString('previous@example.org', serialize($review));
        $this->assertNull($review['rows'][0]['after']);
        $this->assertSame([], $this->templates->links($template['id']));
    }

    public function testCloudDistributionFromAnOldQueueNeedsAReview(): void
    {
        $template = $this->template('gdrive');
        $scope = ['target' => 'selected', 'agent_ids' => [$this->first]];
        $this->snapshot($this->first, 2, [], [[
            'id' => Crypto::uuid4(), 'kind' => 'gdrive', 'user' => 'local-account', 'has_secret' => true,
        ]]);
        $review = $this->templates->preview($template, $scope, $this->user);
        $result = $this->templates->applyReviewed($template, $scope, [], $this->user, $review['fingerprint']);
        $id = $result[0]['command'];
        $this->app->db()->exec("UPDATE commands SET payload = JSON_REMOVE(payload, '$.cloud_bindings') WHERE id = ?", [$id]);
        $this->assertSame([], $this->app->commands()->deliver($this->first, configRevision: 2));
        $this->assertSame('cancelled', $this->app->commands()->find($id)['status']);
    }

    public function testTheTransactionRollsBackEarlierRecipientsWhenTheLastKeyCannotBeRead(): void
    {
        $template = $this->template('unc');
        $scope = ['target' => 'group', 'group_id' => 'none'];
        $ids = [$this->first, $this->second];
        sort($ids);
        $db = $this->app->db();
        $original = $this->templates->preview($template, $scope, $this->user);
        $db->exec('UPDATE agents SET public_key = ? WHERE id = ?', ['corrupt test key', $ids[1]]);
        $this->refuse($template, $scope, $original['fingerprint']);
        $review = $this->templates->preview($template, $scope, $this->user);
        $passwords = [array_key_first($template['credential_list']) => 'test-only'];
        try {
            $this->templates->applyReviewed($template, $scope, $passwords, $this->user, $review['fingerprint']);
            $this->fail('Invalid test key was accepted.');
        } catch (\RuntimeException $e) {
            $this->assertStringContainsString('agent key', $e->getMessage());
        }
        $this->assertSame([], $db->all('SELECT id FROM commands'));
        $this->assertSame([], $this->templates->links($template['id']));
    }
}
