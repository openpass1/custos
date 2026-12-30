<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Cron;
use Custos\Domain\DashboardFleet;
use Custos\Domain\RegistrationKey;
use Custos\Domain\Storage;
use Custos\Http\Request;
use Custos\Http\Response;
use Custos\Infra\Crypto;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use Custos\Tools\AgentClient;
use PHPUnit\Framework\TestCase;

/**
 * Stage 4 in-process: Zabbix endpoints and /api/health, the wall screen, the heat map, storage forecasts, task charts
 * and database dumps of a run. The agent talks through the real agent API.
 */
final class InsightsTest extends TestCase
{
    private const DEST = 'dddddddd-0000-4000-8000-000000000001';
    private const IP = '192.0.2.10';

    private App $app;
    private AgentClient $client;
    private string $agentId;
    private string $taskId;

    protected function setUp(): void
    {
        $this->app = TestEnv::app($this);
        $this->client = new AgentClient('http://custos.test', TestEnv::agentKey(1), null, null, TestEnv::transport($this->app));
        $code = RegistrationKey::code($this->app->settings()->get('registration_key'), $this->app->keys()->fingerprint());
        $result = $this->client->register($code, [
            'hostname' => 'PC-01', 'machine_guid' => 'f5a6b7c8-0000-4000-8000-000000000001',
            'os' => 'Windows 11 Pro', 'agent_version' => '1.0.0', 'time_zone' => 'UTC',
        ]);
        $this->assertTrue($result['ok'], $result['reason']);
        $this->agentId = $this->client->agentId;
        $this->app->agents()->approve($this->agentId);
        $this->taskId = Crypto::uuid4();
        $config = $this->client->call('POST', 'agent/config', [
            'config_revision' => 1, 'changed' => [], 'settings' => ['allow_remote_edit' => true], 'credentials' => [],
            'tasks' => [[
                'id' => $this->taskId, 'revision' => 1, 'updated_at' => gmdate('Y-m-d\TH:i:s\Z'), 'updated_by' => 'local:OFFICE\\admin',
                'name' => 'Documents', 'enabled' => true, 'backup_type' => 'incremental',
                'schedule' => ['type' => 'daily', 'times' => ['02:00'], 'catch_up' => true],
                'destinations' => [['id' => self::DEST, 'kind' => 'unc', 'path' => '\\\\nas\\backup']],
            ]],
            'deleted_task_ids' => [], 'overwritten' => [],
        ]);
        $this->assertTrue($config->ok(), $config->describe());
        $this->assertSame(['zabbix_token', 'wall_token'], $this->app->integrations()->ensureTokens());
        $this->assertSame([], $this->app->integrations()->ensureTokens(), 'existing tokens are kept');
    }

    public function testZabbixEndpointsNeedTheTokenAndTheAddress(): void
    {
        $token = $this->app->settings()->get('zabbix_token');
        $this->assertSame(48, strlen($token));

        $this->assertSame(401, $this->get('/api/zabbix/status')->status);
        $this->assertSame(401, $this->get('/api/zabbix/status', ['token' => 'wrong'])->status);
        $this->assertSame(401, $this->get('/api/zabbix/status', ['token' => $this->app->settings()->get('wall_token')])->status,
            'the wall token is not a Zabbix token');
        $this->assertSame(200, $this->get('/api/zabbix/status', ['token' => $token])->status);
        $this->assertSame(200, $this->get('/api/zabbix/status', [], ['x-custos-token' => $token])->status);
        $this->assertSame(404, $this->get('/api/zabbix/nothing', ['token' => $token])->status);
        $post = $this->app->handle(new Request('POST', '/api/zabbix/status', [], self::IP, query: ['token' => $token]));
        $this->assertSame(405, $post->status);

        $this->app->settings()->set('ip_allow_integrations', '198.51.100.0/24');
        $denied = $this->get('/api/zabbix/status', ['token' => $token]);
        $this->assertSame(403, $denied->status);
        $this->assertSame('ip_not_allowed', json_decode($denied->content(), true)['error']);
        $this->assertSame(200, $this->get('/api/zabbix/status', ['token' => $token], [], '198.51.100.7')->status);
        $this->assertNotSame(403, $this->get('/api/health')->status, '/api/health is open to every address');
        $this->app->settings()->set('ip_allow_integrations', '');

        $this->app->settings()->set('zabbix_token', '');
        $this->assertSame(401, $this->get('/api/zabbix/status', ['token' => ''])->status, 'an empty token lets nobody in');
    }

    public function testZabbixDiscoveryAndStatus(): void
    {
        $token = ['token' => $this->app->settings()->get('zabbix_token')];
        $key = $this->agentId . '/' . $this->taskId;

        $agents = $this->json('/api/zabbix/discovery/agents', $token);
        $this->assertSame([['{#AGENT_ID}' => $this->agentId, '{#AGENT}' => 'PC-01', '{#GROUP}' => '']], $agents);
        $tasks = $this->json('/api/zabbix/discovery/tasks', $token);
        $this->assertCount(1, $tasks);
        $this->assertSame($key, $tasks[0]['{#TASK_KEY}']);
        $this->assertSame('Documents', $tasks[0]['{#TASK}']);

        $status = $this->json('/api/zabbix/status', $token);
        $this->assertSame(9, $status['tasks'][$key]['status_code'], 'not run yet');
        $this->assertSame(-1, $status['tasks'][$key]['last_success_age_s']);
        $this->assertSame(1, $status['summary']['agents']);
        $this->assertArrayHasKey($this->agentId, $status['agents']);

        $this->finishedRun('error', time() - 600);
        $status = $this->json('/api/zabbix/status', $token);
        $this->assertSame(6, $status['tasks'][$key]['status_code']);
        $this->assertSame('error', $status['tasks'][$key]['last_run_status']);
        $this->assertSame(1, $status['summary']['problems']);

        $this->finishedRun('success', time() - 300, written: 4096);
        $status = $this->json('/api/zabbix/status', $token);
        $this->assertSame(0, $status['tasks'][$key]['status_code']);
        $this->assertSame(4096, $status['tasks'][$key]['last_bytes_written']);
        $this->assertGreaterThanOrEqual(0, $status['tasks'][$key]['last_success_age_s']);

        // A machine that is not approved any more drops out of discovery and status.
        $this->app->agents()->setDisabled($this->agentId, true);
        $this->assertSame([], $this->json('/api/zabbix/discovery/tasks', $token));
        $this->assertSame([], (array) $this->json('/api/zabbix/status', $token)['tasks']);
    }

    public function testHistoryCleanupKeepsLastReportOnTheWallAndInZabbix(): void
    {
        $now = time();
        $key = $this->agentId . '/' . $this->taskId;
        $definition = $this->app->board()->tasks[$key]['def'];
        $definition['schedule'] = ['type' => 'manual'];
        $this->db()->exec('UPDATE tasks SET data = ?', [json_encode($definition)]);
        $this->app->settings()->set('history_months', '1');
        $success = $this->finishedRun('success', $now - 50 * 86400, written: 4096);
        $abort = $this->finishedRun('aborted', $now - 40 * 86400, written: 13);
        $zabbix = fn() => $this->json('/api/zabbix/status', ['token' => $this->app->settings()->get('zabbix_token')])['tasks'][$key];
        $before = $zabbix();
        $this->assertSame(['aborted', 13, 2], [$before['last_run_status'], $before['last_bytes_written'], $before['status_code']]);
        $this->assertSame(2, $this->app->maintenance()->cleanup($now)['runs']);
        $this->assertSame([], $this->db()->column('SELECT id FROM runs'));
        $wall = $this->json('/wall/live', ['token' => $this->app->settings()->get('wall_token')])['parts']['board'];
        $this->assertStringContainsString('data-wall-soft="aborted"', $wall);
        $this->assertStringNotContainsString($abort, $wall);
        $row = $zabbix();
        $this->assertSame(['aborted', 13, 'aborted', 1, 2], [$row['last_run_status'], $row['last_bytes_written'],
            $row['last_attempt_status'], $row['last_attempt_reported'], $row['status_code']]);
        $this->assertFalse((bool) $this->app->board()->tasks[$key]['last_run_available']);
        $fresh = $this->finishedRun('aborted', $now - 300, written: 0);
        $task = $this->app->board()->tasks[$key];
        $this->assertTrue((bool) $task['last_run_available']);
        $this->assertSame([$fresh, $success, Time::db($now - 50 * 86400)],
            [$task['last_run_id'], $task['last_result_run_id'], $task['last_success_at']]);
        $row = $zabbix();
        $this->assertSame(['aborted', 0], [$row['last_run_status'], $row['last_bytes_written']]);
        $this->assertGreaterThanOrEqual(50 * 86400, $row['last_success_age_s']);
    }

    public function testLateReportCannotReplaceANewerResultAfterHistoryCleanup(): void
    {
        $now = time();
        $this->app->settings()->set('history_months', '1');
        $error = $this->finishedRun('error', $now - 50 * 86400, written: 700);
        $abort = $this->finishedRun('aborted', $now - 40 * 86400, written: 13);
        $this->assertSame(2, $this->app->maintenance()->cleanup($now)['runs']);
        // Both transport retries and a finish without a start used to recreate expired reports.
        $this->assertTrue($this->client->call('POST', 'agent/runs/start', [
            'run_id' => $abort, 'task_id' => $this->taskId, 'backup_type' => 'incremental',
            'trigger' => 'manual', 'started_at' => gmdate('c', $now - 40 * 86400),
        ])->ok());
        $this->assertTrue($this->client->call('POST', 'agent/runs/finish', [
            'run_id' => $error, 'task_id' => $this->taskId, 'status' => 'error', 'destinations' => [],
            'finished_at' => gmdate('c', $now - 50 * 86400 + 20), 'bytes_written' => 700,
        ])->ok());
        $this->assertSame([], $this->db()->column('SELECT id FROM runs'));
        $this->assertSame([1], $this->db()->column("SELECT occurrences FROM problems WHERE kind = 'error'"));
        // An older Panel could already have accepted a repeated start before upgrading.
        $this->db()->exec("INSERT INTO runs (id,agent_id,task_id,started_at,status,received_at) VALUES (?,?,?,?,'running',?)",
            [$error, $this->agentId, $this->taskId, Time::db($now - 50 * 86400), Time::db($now)]);
        $this->assertTrue($this->client->call('POST', 'agent/runs/finish', [
            'run_id' => $error, 'task_id' => $this->taskId, 'status' => 'error', 'destinations' => [],
            'finished_at' => gmdate('c', $now - 50 * 86400 + 20), 'bytes_written' => 700,
        ])->ok());
        $this->assertSame([1], $this->db()->column("SELECT occurrences FROM problems WHERE kind = 'error'"));
        $this->finishedRun('success', $now - 60 * 86400, written: 100);
        $task = $this->app->tasks()->find($this->agentId, $this->taskId);
        $this->assertSame([$abort, $error, Time::db($now - 60 * 86400)],
            [$task['last_run_id'], $task['last_result_run_id'], $task['last_success_at']]);
        $this->assertSame([$error], $this->db()->column("SELECT last_run_id FROM problems WHERE kind = 'error' AND closed_at IS NULL"));
        $newer = $this->finishedRun('success', $now - 45 * 86400, written: 500);
        $task = $this->app->tasks()->find($this->agentId, $this->taskId);
        $this->assertSame([$abort, $newer, Time::db($now - 45 * 86400)],
            [$task['last_run_id'], $task['last_result_run_id'], $task['last_success_at']]);
        $this->assertSame([], $this->db()->column("SELECT id FROM problems WHERE kind = 'error' AND closed_at IS NULL"));
    }

    public function testLaterFinishAfterRetainedAbortClosesTheSameErrorThatTheTaskSummaryClears(): void
    {
        $start = time() - 300;
        $error = $this->finishedRun('error', $start - 600);
        $this->finishedRun('aborted', $start, duration: 30);
        // Simulate a migrated error with only the old abort's start as an upper bound.
        $this->db()->exec('DELETE FROM runs WHERE id = ?', [$error]);
        $this->db()->exec('UPDATE tasks SET last_result_at = last_run_at, last_result_finished_at = NULL,
            last_result_received_at = NULL WHERE agent_id = ? AND id = ?', [$this->agentId, $this->taskId]);
        $this->assertSame([$error], $this->db()->column("SELECT last_run_id FROM problems WHERE kind = 'error' AND closed_at IS NULL"));

        $success = $this->finishedRun('success', $start, duration: 60);
        $task = $this->app->tasks()->find($this->agentId, $this->taskId);
        $this->assertSame([$success, $success, 'success'], [$task['last_run_id'], $task['last_result_run_id'], $task['last_result']]);
        $this->assertSame([$success], $this->db()->column("SELECT closed_run_id FROM problems WHERE kind = 'error'"));
    }

    public function testHistoryCleanupKeepsTheMonthlySlotCoveredByALongRun(): void
    {
        $now = Time::unix('2027-03-01 03:00:00');
        $key = $this->agentId . '/' . $this->taskId;
        $definition = $this->app->board()->tasks[$key]['def'];
        $definition['schedule'] = ['type' => 'monthly', 'days_of_month' => [1], 'times' => ['04:00']];
        $this->db()->exec('UPDATE tasks SET data = ?', [json_encode($definition)]);
        $this->app->monitor()->watchFrom($this->agentId, $this->taskId, Time::unix('2027-02-01 00:00:00'));
        $this->app->settings()->set('history_months', '1');
        $start = Time::unix('2027-02-01 02:00:00');
        $run = $this->finishedRun('success', $start, duration: 7800);
        $this->db()->exec("UPDATE runs SET anomaly = '{}' WHERE id = ?", [$run]);
        $this->app->tasks()->refreshRunCache($this->agentId, $this->taskId);
        $this->assertTrue($this->app->board(now: $now)->tasks[$key]['waiting_for_slot']);
        $this->assertSame(1, $this->app->maintenance()->cleanup($now)['runs']);
        // A late, shorter copy with the same start must not change the finish or anomaly.
        $this->finishedRun('success', $start);
        $board = $this->app->board(now: $now, forPanel: false);
        $task = $board->tasks[$key];
        $this->assertSame([$run, '2027-02-01 04:10:00', 1, true],
            [$task['last_success_run_id'], $task['success_finished_at'], $task['anomaly'], $task['waiting_for_slot']]);
        $row = ((array) $this->app->integrations()->status($board)['tasks'])[$key];
        $this->assertSame([0, 1], [$row['stale'], $row['age_limit_exceeded']]);
    }

    public function testMonthlyAgeDoesNotCreateAMissedSlotAndAbortedRunKeepsLastSuccess(): void
    {
        $now = Time::unix('2026-12-28 15:00:00');
        $key = $this->agentId . '/' . $this->taskId;
        $definition = $this->app->board()->tasks[$key]['def'];
        $definition['schedule'] = ['type' => 'monthly', 'days_of_month' => [-1], 'times' => ['02:00']];
        $this->db()->exec('UPDATE tasks SET data = ?', [json_encode($definition)]);
        $this->app->monitor()->watchFrom($this->agentId, $this->taskId, Time::unix('2026-11-30 00:00:00'));
        $last = Time::unix('2026-11-30 02:00:00');
        $this->finishedRun('success', $last);
        $this->app->monitor()->pass($now);
        $board = $this->app->board(now: $now);
        $task = $board->tasks[$key];
        $this->assertSame('ok', $task['status']);
        $this->assertTrue($task['waiting_for_slot']);
        $this->assertSame(0, $board->summary()['soft']);
        $row = ((array) $this->app->integrations()->status($this->app->board(now: $now, forPanel: false))['tasks'])[$key];
        $this->assertSame([0, 0, 1, $now - $last], [$row['stale'], $row['missed'], $row['age_limit_exceeded'], $row['last_success_age_s']]);
        $this->app->settings()->set('stale_policy', 'age');
        $board = $this->app->board(now: $now);
        $task = $board->tasks[$key];
        $this->assertSame('stale', $task['status']);
        $this->assertSame(Time::unix('2026-12-31 02:00:00'), $task['next_at']);
        $this->assertSame([], $board->problems);
        $this->assertSame(['ok'], $this->db()->column('SELECT result FROM expected_slots'));
        $row = ((array) $this->app->integrations()->status($board)['tasks'])[$key];
        $this->assertSame([1, 0, $now - $last], [$row['stale'], $row['missed'], $row['last_success_age_s']]);
        $this->app->settings()->set('stale_policy', 'schedule');

        $this->finishedRun('success', $now - 86400, written: 456);
        $this->finishedRun('aborted', $now - 900, written: 13);
        $board = $this->app->board(now: $now);
        $this->assertSame('warning', $board->tasks[$key]['status']);
        $this->assertSame([], $board->problems);
        $row = ((array) $this->app->integrations()->status($board)['tasks'])[$key];
        $this->assertSame(['aborted', 13, 86400, 2], [$row['last_run_status'], $row['last_bytes_written'], $row['last_success_age_s'], $row['status_code']]);
        $this->assertSame('aborted', $row['last_attempt_status']);
        $this->assertSame(1, $row['last_attempt_reported']);
        $this->assertNull($row['copy_issues']);
        $this->finishedRun('success', $now - 300);
        $this->assertSame('ok', $this->app->board(now: $now)->tasks[$key]['status']);
        $day = $this->app->analytics()->heatmap($now, 'UTC')['total']['2026-12-28'];
        $this->assertEquals(['success' => 1, 'aborted' => 1], $day['counts']);

        $id = Crypto::uuid4();
        $start = ['run_id' => $id, 'task_id' => $this->taskId, 'task_revision' => 1, 'backup_type' => 'full',
            'trigger' => 'manual', 'started_at' => gmdate('c', $now - 240)];
        $this->assertTrue($this->client->call('POST', 'agent/runs/start', $start)->ok());
        $this->db()->exec('UPDATE runs SET received_at = ? WHERE id = ?', [Time::db($now - 240), $id]);
        $this->db()->exec('UPDATE agents SET last_heartbeat_at = ?, running = ? WHERE id = ?',
            [Time::db($now), json_encode($start), $this->agentId]);
        $this->assertSame('running', $this->app->board(now: $now)->tasks[$key]['status']);
        $later = $now + $this->app->monitor()->freshSeconds() + 1;
        $silent = $this->app->board(now: $later, forPanel: false);
        $row = ((array) $this->app->integrations()->status($silent)['tasks'])[$key];
        $this->assertSame(['warning', 'no_finish', 0, 'success'], [
            $row['status'], $row['last_attempt_status'], $row['last_attempt_reported'], $row['last_run_status'],
        ]);
        $this->assertSame([], $silent->problems);
        $this->assertSame(Time::db($now - 300), $silent->tasks[$key]['last_success_at']);
    }

    public function testMissingApplicationCopiesAndInterruptedAttemptsReachWallAndZabbixWithoutPrivateDetails(): void
    {
        $now = time();
        $this->app->settings()->set('cron_last_run', Time::db($now));
        $key = $this->agentId . '/' . $this->taskId;
        $plan = str_repeat('D7', 32);
        $destinations = [Crypto::uuid4(), Crypto::uuid4()];
        $definition = ['application' => ['kind' => 'wordpress', 'version' => 1, 'plan_id' => $plan],
            'destinations' => array_map(fn($id) => ['id' => $id], $destinations), 'schedule' => ['type' => 'manual']];
        $this->db()->exec('UPDATE tasks SET data = ?', [json_encode($definition)]);
        $previous = $this->finishedRun('success', $now - 86400);
        $attempt = ['run_id' => $previous, 'started_at' => gmdate('c', $now - 86400), 'status' => 'success'];
        $beat = function (array $states, ?array $last, int $revision = 1) use ($plan, $destinations, $previous, $now): void {
            $sets = [];
            foreach ($states as $i => $state) {
                $sets[] = ['destination_id' => $destinations[$i], 'state' => $state, 'checked_at' => gmdate('c', $now),
                    'run_id' => $previous, 'verified_run_id' => $previous, 'verified_at' => gmdate('c', $now - 86000)];
            }
            $response = $this->client->call('POST', 'agent/heartbeat', [
                'edition' => 'linux', 'agent_version' => '2.0.1', 'application_version' => 1, 'config_revision' => 1,
                'state' => 'idle', 'time_zone' => 'UTC', 'application_checks' => [[
                    'task_id' => $this->taskId, 'task_revision' => $revision, 'plan_id' => $plan, 'remote' => false,
                    'readiness' => 'ready', 'destinations' => $sets, 'last_attempt' => $last,
                ]],
            ]);
            $this->assertTrue($response->ok(), $response->describe());
        };
        $wall = fn() => $this->json('/wall/live', ['token' => $this->app->settings()->get('wall_token')])['parts']['board'];
        $zabbix = fn() => $this->json('/api/zabbix/status', ['token' => $this->app->settings()->get('zabbix_token')])['tasks'][$key];
        foreach ([['missing', 'missing'], ['mismatch', 'incomplete']] as $states) {
            $beat($states, $attempt);
            $board = $this->app->board();
            $this->assertSame(1, $board->summary()['warning']);
            $this->assertSame(0, $board->summary()['ok']);
            $this->assertSame([], $board->problems);
            $this->assertSame(['warning'], (new DashboardFleet($board))->machines[$this->agentId]['marks'][$this->taskId]);
            $row = $zabbix();
            $this->assertSame(['warning', 2, 2, 'success'], [$row['status'], $row['status_code'], $row['copy_issues'], $row['last_run_status']]);
            $html = $wall();
            $this->assertStringContainsString('data-wall-soft="copies"', $html);
            $this->assertStringContainsString('class="wall-health" data-state="warn"', $html);
            $this->assertStringContainsString('data-wall-machine="' . $this->agentId . '" data-state="warning"', $html);
            foreach ([$previous, $plan, ...$destinations] as $private) {
                $this->assertStringNotContainsString($private, $html . json_encode($row));
            }
        }
        $beat(['missing'], $attempt, 2);
        $this->assertSame('ok', $zabbix()['status'], 'A.4 for a different revision cannot affect the current task');
        $beat(['verified'], null);
        $this->assertNull($zabbix()['copy_issues'], 'legacy partial coverage is unknown');
        $beat(['unknown', 'verified'], null);
        $this->assertNull($zabbix()['copy_issues']);

        $id = Crypto::uuid4();
        $aborted = ['run_id' => $id, 'started_at' => gmdate('c', $now - 120), 'status' => 'aborted'];
        $this->assertTrue($this->client->call('POST', 'agent/runs/start', $aborted + [
            'task_id' => $this->taskId, 'task_revision' => 1, 'backup_type' => 'full', 'trigger' => 'manual',
        ])->ok());
        $beat(['verified', 'verified'], $aborted);
        $row = $zabbix();
        $this->assertSame(['warning', 'aborted', 0, 'success', 0], [
            $row['status'], $row['last_attempt_status'], $row['last_attempt_reported'], $row['last_run_status'], $row['copy_issues'],
        ]);
        $this->assertStringContainsString('data-wall-soft="aborted"', $wall());
        $this->assertSame('running', $this->db()->value('SELECT status FROM runs WHERE id = ?', [$id]));
        $day = gmdate('Y-m-d', $now - 120);
        $this->assertSame(1, $this->app->analytics()->heatmap($now, 'UTC')['total'][$day]['counts']['no_finish']);
        $this->finishedRun('success', $now - 60);
        $this->assertSame('ok', $zabbix()['status'], 'a newer final report supersedes the older interruption');
    }

    public function testHealthChecksCron(): void
    {
        $response = $this->get('/api/health');
        $this->assertSame(503, $response->status);
        $this->assertSame(['status' => 'fail', 'db' => 'ok', 'cron_lag_s' => null], json_decode($response->content(), true));
        $result = (new Cron($this->app))->run(time());
        $this->assertSame([], $result['errors']);
        $response = $this->get('/api/health');
        $this->assertSame(200, $response->status, $response->content());
        $this->assertSame('ok', json_decode($response->content(), true)['status']);
        $this->assertSame('no-store', $response->header('Cache-Control'));
    }

    public function testWallScreenNeedsItsTokenOnly(): void
    {
        $token = $this->app->settings()->get('wall_token');
        $this->finishedRun('error', time() - 600, error: 'Disk full');
        // The site allow-list does not apply to the wall: it has its own (the integrations one).
        $this->app->settings()->set('ip_allow_site', '198.51.100.0/24');

        $this->assertSame(403, $this->get('/wall')->status);
        $this->assertSame(403, $this->get('/wall', ['token' => 'wrong'])->status);
        $this->assertSame(403, $this->get('/wall', ['token' => $this->app->settings()->get('zabbix_token')])->status);
        $page = $this->get('/wall', ['token' => $token]);
        $this->assertSame(200, $page->status);
        $html = $page->content();
        $this->assertStringContainsString('data-theme="dark"', $html);
        $this->assertStringContainsString('PC-01', $html);
        $this->assertStringContainsString('Documents', $html);
        $this->assertStringContainsString('Disk full', $html);
        $this->assertStringNotContainsString('name="csrf', $html, 'no forms and no session on the wall');

        $live = $this->get('/wall/live', ['token' => $token]);
        $this->assertSame(200, $live->status);
        $this->assertStringContainsString('Documents', json_decode($live->content(), true)['parts']['board']);

        $this->app->settings()->set('ip_allow_integrations', '198.51.100.0/24');
        $this->assertSame(403, $this->get('/wall', ['token' => $token])->status);
        $this->assertSame(200, $this->get('/wall', ['token' => $token], [], '198.51.100.7')->status);

        // The wall token does not open the site: the site keeps its own allow-list and asks for a login.
        $this->assertSame(403, $this->get('/', ['token' => $token])->status);
        $this->app->settings()->set('ip_allow_site', '');
        $site = $this->get('/', ['token' => $token]);
        $this->assertContains($site->status, [302, 303]);
        $this->assertStringContainsString('/login', (string) $site->header('Location'));
    }

    public function testWallCountsCompletedRunsSeparatelyFromCurrentIncidentsAndConnectivity(): void
    {
        $now = time();
        $this->finishedRun('error', $now - 26 * 3600);
        $this->finishedRun('success', $now - 900);
        $this->finishedRun('success', $now - 800);
        $this->finishedRun('warning', $now - 700);
        $this->finishedRun('aborted', $now - 600);
        $this->finishedRun('error', $now - 500);
        $this->db()->exec('UPDATE agents SET last_heartbeat_at = ? WHERE id = ?', [Time::db($now - 3600), $this->agentId]);

        $token = ['token' => $this->app->settings()->get('wall_token')];
        $board = $this->json('/wall/live', $token)['parts']['board'];
        $this->assertStringContainsString('data-mode="overview_fleet"', $board);
        $this->assertStringContainsString('data-seconds="10"', $board);
        $this->assertStringContainsString('data-wall-machine="' . $this->agentId . '"', $board);
        $this->assertStringContainsString('data-incidents="1"', $board, 'an offline agent is not a second open problem');
        foreach (['ok' => 2, 'warning' => 1, 'error' => 1, 'cancelled' => 1] as $status => $n) {
            $this->assertMatchesRegularExpression('/data-wall-result="' . $status . '"[^>]*data-count="' . $n . '"/', $board);
        }

        $this->app->settings()->set('wall_display_mode', 'overview');
        $this->app->settings()->set('wall_interval_seconds', '35');
        $board = $this->json('/wall/live', $token)['parts']['board'];
        $this->assertStringContainsString('data-mode="overview"', $board);
        $this->assertStringContainsString('data-seconds="35"', $board);
        $this->assertStringNotContainsString('data-wall-fleet', $board);
        $this->assertStringContainsString('PC-01', $board, 'its incident is still on the overview');

        $this->app->settings()->set('wall_display_mode', 'overview_fleet');
        $this->app->agents()->setDisabled($this->agentId, true);
        $board = $this->json('/wall/live', $token)['parts']['board'];
        $this->assertStringContainsString($this->app->lang()->get('wall.no_machines'), $board);
        $this->assertStringNotContainsString('data-wall-machine="' . $this->agentId . '"', $board);
        $this->assertStringNotContainsString('PC-01', $board);
    }

    public function testFleetCountsMachinesAndKeepsTheLastCopyAfterFailure(): void
    {
        $now = time();
        $this->finishedRun('success', $now - 900);
        $this->finishedRun('warning', $now - 700);
        $this->finishedRun('error', $now - 500);
        $this->db()->exec('UPDATE agents SET last_heartbeat_at = ? WHERE id = ?', [Time::db($now - 3600), $this->agentId]);

        $fleet = new DashboardFleet($this->app->board());
        $this->assertSame(['' => 1, 'attention' => 1, 'watch' => 1], $fleet->counts);
        $row = $fleet->machines[$this->agentId];
        $this->assertSame(['attention', 'watch'], $row['flags']);
        $this->assertSame(Time::db($now - 700), $row['last']);
        $this->assertSame('error', $row['problems'][0]['kind']);
        $this->db()->exec("UPDATE agents SET status = 'disabled' WHERE id = ?", [$this->agentId]);
        $this->assertSame([], (new DashboardFleet($this->app->board()))->machines);
    }

    public function testBellIncludesUnreadErrorsOutsideTheDashboardPreview(): void
    {
        $notices = $this->app->notices();
        $notices->add('command.failed', null, null);
        $notices->add('site.update_failed', null, null);
        for ($i = 0; $i < 110; $i++) {
            $notices->add('site.updated', null, null);
        }
        $this->assertSame(['count' => 112, 'error' => true], $notices->bell());
        $notices->settleKinds(['command.failed']);
        $this->assertTrue($notices->bell()['error']);
        $notices->settleKinds(['site.update_failed']);
        $this->assertSame(['count' => 110, 'error' => false], $notices->bell());
        $notices->settleKinds(['site.updated']);
        $this->assertSame(['count' => 0, 'error' => false], $notices->bell());
    }

    public function testHeatMapTakesTheWorstResultOfADay(): void
    {
        $now = time();
        $today = gmdate('Y-m-d', $now);
        $yesterday = gmdate('Y-m-d', $now - 86400);
        $twoDaysAgo = gmdate('Y-m-d', $now - 2 * 86400);
        $this->finishedRun('success', $now - 86400);
        $this->finishedRun('warning', $now - 86400 + 60);
        $this->finishedRun('success', $now - 2 * 86400);
        $this->finishedRun('aborted', $now - 2 * 86400 + 60);
        $this->db()->exec("INSERT INTO expected_slots (agent_id, task_id, slot_at, result, decided_at) VALUES (?, ?, ?, 'missed_offline', ?)",
            [$this->agentId, $this->taskId, Time::db($now - 2 * 86400 + 120), Time::db($now)]);
        $this->finishedRun('error', $now - 120);

        $map = $this->app->analytics()->heatmap($now, 'UTC');
        $this->assertCount(30, $map['days']);
        $this->assertSame($today, end($map['days']));
        $this->assertCount(1, $map['rows']);
        $cells = $map['rows'][0]['cells'];
        $this->assertSame('error', $cells[$today]['worst']);
        $this->assertSame('warning', $cells[$yesterday]['worst']);
        $this->assertSame(['success' => 1, 'warning' => 1], $cells[$yesterday]['counts']);
        $this->assertSame('missed_offline', $cells[$twoDaysAgo]['worst']);
        $this->assertSame(['success' => 1, 'aborted' => 1, 'missed_offline' => 1], $cells[$twoDaysAgo]['counts']);
        $this->assertNull($cells[gmdate('Y-m-d', $now - 3 * 86400)]['worst']);
        $this->assertSame('error', $map['total'][$today]['worst']);

        // Runs of deleted tasks leave the map.
        $this->db()->exec('UPDATE tasks SET deleted = 1');
        $this->db()->exec('DELETE FROM tasks');
        $map = $this->app->analytics()->heatmap($now, 'UTC');
        $this->assertSame(['missed_offline' => 1], $map['rows'][0]['cells'][$twoDaysAgo]['counts']);
    }

    public function testTaskChartPoints(): void
    {
        $now = time();
        $first = $this->finishedRun('success', $now - 5 * 86400, sourceFiles: 1000);
        $this->finishedRun('success', $now - 4 * 86400, sourceFiles: 1000);
        $this->finishedRun('success', $now - 3 * 86400, sourceFiles: 1000);
        $this->finishedRun('aborted', $now - 2 * 86400);
        $this->finishedRun('success', $now - 86400, sourceFiles: 300);
        $this->finishedRun('success', $now - 100 * 86400);
        $points = $this->app->analytics()->taskChart($this->agentId, $this->taskId, $now);
        $this->assertCount(4, $points, 'aborted runs and runs older than 90 days are left out');
        $this->assertSame($first, $points[0]['id'], 'oldest first');
        $this->assertSame(1000 * 1000, $points[0]['source_bytes']);
        $this->assertSame(20, $points[0]['duration']);
        $this->assertFalse($points[0]['anomaly']);
        $this->assertTrue($points[3]['anomaly'], 'the source shrank by 70 %');
        $this->assertSame(300 * 1000, $points[3]['source_bytes']);
    }

    public function testInventoryForecastAndSets(): void
    {
        $now = time();
        $result = $this->client->call('POST', 'agent/inventory', ['destinations' => [[
            'task_id' => $this->taskId, 'destination_id' => self::DEST, 'kind' => 'unc', 'path' => '\\\\nas\\backup',
            'total_bytes' => 1000 * 10 ** 9, 'free_bytes' => 50 * 10 ** 9,
            'sets' => [
                ['name' => '2026-11-10 02-00 full', 'type' => 'full', 'time' => '2026-11-10T02:00:00Z', 'bytes' => 10 ** 9, 'verified_at' => '2026-11-10T03:00:00Z', 'verify_ok' => false],
                ['name' => '2026-11-11 02-00 incremental', 'type' => 'incremental', 'time' => '2026-11-11T02:00:00Z', 'bytes' => 10 ** 8, 'verified_at' => null, 'verify_ok' => null],
            ],
        ], [
            // A destination the task does not have (removed from it): not shown.
            'task_id' => $this->taskId, 'destination_id' => 'eeeeeeee-0000-4000-8000-000000000002', 'kind' => 'local', 'path' => 'D:\\Old',
            'total_bytes' => 10 ** 12, 'free_bytes' => 1, 'sets' => [],
        ]]]);
        $this->assertTrue($result->ok(), $result->describe());
        $this->fillingHistory($now);

        $storage = $this->app->storage();
        $this->assertSame(2, $storage->pass($now)['destinations']);
        $this->assertNull($storage->pass($now + 60), 'once an hour');
        $this->assertSame(2, $storage->pass($now + Storage::EVERY_S + 1)['destinations']);

        $rows = $storage->forAgent($this->agentId);
        $this->assertCount(1, $rows);
        $row = $rows[0];
        $this->assertSame('Documents', $row['task_name']);
        $this->assertSame('filling', $row['forecast']['state']);
        $this->assertSame(5, (int) $row['forecast']['days_left']);
        $this->assertCount(2, $row['sets']);
        $this->assertSame('2026-11-11 02-00 incremental', $row['sets'][0]['name'], 'newest set first');
        $this->assertSame(1, $row['bad_sets']);
        $this->assertTrue($row['soon'], 'within the 14 days of space_warn_days');

        $summary = $storage->summary();
        $this->assertSame(self::DEST, $summary['least']['destination_id'], 'the removed destination with 1 byte free does not count');
        $this->assertSame(5, (int) $summary['soonest']['days_left']);
    }

    public function testWallShowsTheSmallestRemainingCapacityAndTheFastestFillingDestination(): void
    {
        $now = time();
        $token = ['token' => $this->app->settings()->get('wall_token')];
        $cold = Crypto::uuid4();
        $task = $this->app->board()->task($this->agentId, $this->taskId)['def'];
        $task['destinations'][] = ['id' => $cold, 'kind' => 'unc', 'path' => '//cold-store/archive'];
        $this->db()->exec('UPDATE tasks SET data = ? WHERE agent_id = ? AND id = ?', [
            json_encode($task, JSON_THROW_ON_ERROR), $this->agentId, $this->taskId,
        ]);
        $this->fillingHistory($now);
        $this->db()->exec("INSERT INTO storage_space (agent_id, task_id, destination_id, kind, path, total_bytes, free_bytes, recorded_at)
                           VALUES (?, ?, ?, 'unc', '//cold-store/archive', 10000000000, 104857600, ?)",
            [$this->agentId, $this->taskId, $cold, Time::db($now)]);
        $this->app->storage()->recalculate($now);
        $summary = $this->app->storage()->summary();
        $this->assertSame($cold, $summary['least']['destination_id']);
        $this->assertSame('cold-store', $summary['least']['label']);
        $this->assertSame(self::DEST, $summary['soonest']['destination_id']);
        $this->assertNotNull($summary['soonest']['recorded_at']);

        $board = $this->json('/wall/live', $token)['parts']['board'];
        $this->assertStringContainsString('cold-store', $board);
        $this->assertStringContainsString('nas', $board);
        $this->assertStringContainsString($this->app->lang()->get('forecast.days', ['n' => $summary['soonest']['days_left']]), $board);
    }

    public function testFillingStorageOpensOneSpaceProblem(): void
    {
        $now = time();
        $sent = [];
        $this->app->notifier()->sender = function (string $channel, string $target, string $subject, string $body) use (&$sent): void {
            $sent[] = $body;
        };
        $this->app->settings()->set('telegram_token', '123:abc');
        $this->app->settings()->set('telegram_chat_ids', '-100123');
        $result = $this->client->call('POST', 'agent/inventory', ['destinations' => [[
            'task_id' => $this->taskId, 'destination_id' => self::DEST, 'kind' => 'unc', 'path' => '\\\\nas\\backup',
            'total_bytes' => 1000 * 10 ** 9, 'free_bytes' => 50 * 10 ** 9, 'sets' => [],
        ]]]);
        $this->assertTrue($result->ok(), $result->describe());
        $this->fillingHistory($now);

        // Cron: the forecast step opens the problem before the notify step, so the message goes out in the same pass.
        $this->app->settings()->set('cron_last_run', Time::db($now - 60));
        $stats = (new Cron($this->app))->run($now);
        $this->assertSame(['destinations' => 1, 'opened' => 1, 'closed' => 0], $stats['stats']['forecast']);
        $problem = $this->db()->one("SELECT * FROM problems WHERE kind = 'space' AND closed_at IS NULL");
        $this->assertSame($this->taskId, $problem['task_id']);
        $this->assertSame('\\\\nas\\backup', $problem['message']);
        $this->assertSame(5, (int) $problem['days_left']);
        $this->assertSame('queued', $problem['notify']);
        $this->assertCount(1, $sent);
        $this->assertStringContainsString('Documents — место в \\\\nas\\backup закончится примерно через 5 дн.', $sent[0]);

        // On the dashboard and in Zabbix; the task status itself does not change.
        $board = $this->app->board();
        $this->assertSame(['space'], array_column($board->problems, 'kind'));
        $this->assertSame('never', $board->task($this->agentId, $this->taskId)['status']);
        $status = $this->json('/api/zabbix/status', ['token' => $this->app->settings()->get('zabbix_token')]);
        $this->assertSame(5, $status['tasks'][$this->agentId . '/' . $this->taskId]['space_days']);
        $this->assertSame(1, $status['summary']['problems']);

        // Still filling an hour later: the same problem, no second message.
        $later = $now + Storage::EVERY_S + 1;
        (new Cron($this->app))->run($later);
        $this->assertSame(1, (int) $this->db()->value("SELECT COUNT(*) FROM problems WHERE kind = 'space'"));
        $this->assertCount(1, $sent);

        // A smaller limit: 5 days is above 3, but within twice 3, so the problem stays (no opening and closing every hour).
        $storage = $this->app->storage();
        $this->app->settings()->set('space_warn_days', '3');
        $this->assertSame(['opened' => 0, 'closed' => 0], $storage->checkSpace($later));
        $this->app->settings()->set('space_warn_days', '2');
        $this->assertSame(['opened' => 0, 'closed' => 1], $storage->checkSpace($later));
        $closed = $this->db()->one('SELECT closed_by, days_left FROM problems WHERE id = ?', [$problem['id']]);
        $this->assertSame('space_ok', $closed['closed_by']);
        $this->assertSame(5, (int) $closed['days_left'], 'the last forecast stays with the closed problem');
        $this->assertSame(-1, $this->json('/api/zabbix/status', ['token' => $this->app->settings()->get('zabbix_token')])
            ['tasks'][$this->agentId . '/' . $this->taskId]['space_days']);
        $this->assertFalse($storage->forAgent($this->agentId)[0]['soon'], 'the red forecast follows the same limit');

        // A limit changed on the settings page applies at once and exactly: back to 14 opens the problem again right
        // away, and 3 closes it although 5 days are within twice 3.
        $this->app->settings()->set('space_warn_days', '14');
        $this->assertSame(['opened' => 1, 'closed' => 0], $storage->checkSpace($later, limitChanged: true));
        $this->app->settings()->set('space_warn_days', '3');
        $this->assertSame(['opened' => 0, 'closed' => 1], $storage->checkSpace($later, limitChanged: true));
        $this->assertSame('space_limit', $this->db()->value("SELECT closed_by FROM problems WHERE kind = 'space' ORDER BY id DESC LIMIT 1"));

        // 0 turns the warning off; a disabled task gets no problem either.
        $this->app->settings()->set('space_warn_days', '0');
        $this->assertSame(['opened' => 0, 'closed' => 0], $storage->checkSpace($later));
        $this->app->settings()->set('space_warn_days', '14');
        $this->db()->exec('UPDATE tasks SET enabled = 0 WHERE id = ?', [$this->taskId]);
        $this->assertSame(['opened' => 0, 'closed' => 0], $storage->checkSpace($later));
        $this->db()->exec('UPDATE tasks SET enabled = 1 WHERE id = ?', [$this->taskId]);
        $this->assertSame(['opened' => 1, 'closed' => 0], $storage->checkSpace($later));

        // The storage stops filling (old sets deleted, space freed): the problem closes.
        $this->db()->exec('INSERT INTO storage_space (agent_id, task_id, destination_id, kind, path, total_bytes, free_bytes, recorded_at)
                           VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
            [$this->agentId, $this->taskId, self::DEST, 'unc', '\\\\nas\\backup', 1000 * 10 ** 9, 900 * 10 ** 9, Time::db($later)]);
        $storage->recalculate($later + 1);
        $this->assertSame(['opened' => 0, 'closed' => 1], $storage->checkSpace($later + 1));
        $this->assertSame([], $this->app->board()->problems);
    }

    public function testRunKeepsDatabaseDumps(): void
    {
        $runId = $this->finishedRun('warning', time() - 60, databases: [
            ['engine' => 'mariadb', 'name' => 'shop', 'bytes' => 123456, 'ok' => true, 'error' => null, 'future' => 'kept'],
            ['engine' => 'postgresql', 'name' => 'crm', 'bytes' => null, 'ok' => false, 'error' => 'connection refused'],
            ['engine' => 'mssql', 'name' => 'accounting', 'bytes' => 5368709120, 'ok' => true],
            ['engine' => 'oracle', 'name' => 'SHOP', 'bytes' => 100, 'ok' => true],
            ['engine' => 'sqlite', 'name' => 'notes.db', 'bytes' => 4096, 'ok' => true],
            ['engine' => 'mongodb', 'name' => 'posts', 'bytes' => 1024, 'ok' => true],
            ['engine' => 'firebird', 'name' => 'warehouse', 'ok' => false, 'error' => 'Backup failed'],
        ]);
        $dumps = json_decode((string) $this->db()->value('SELECT db_dumps FROM runs WHERE id = ?', [$runId]), true);
        $this->assertSame('shop', $dumps[0]['name']);
        $this->assertSame('kept', $dumps[0]['future'], 'fields the server does not know yet are kept');
        $this->assertFalse($dumps[1]['ok']);
        $this->assertSame('connection refused', $dumps[1]['error']);
        $this->assertSame(['mariadb', 'postgresql', 'mssql', 'oracle', 'sqlite', 'mongodb', 'firebird'], array_column($dumps, 'engine'));
        $this->assertSame(5368709120, $dumps[2]['bytes']);
        $this->assertFalse($dumps[6]['ok']);

        $plain = $this->finishedRun('success', time() - 30);
        $this->assertNull($this->db()->value('SELECT db_dumps FROM runs WHERE id = ?', [$plain]), 'older agents send no databases');
    }

    // ---- helpers ----

    /** Ten days of history: 10 GB less free space each day, down to the 50 GB of the inventory, so 5 days are left. */
    private function fillingHistory(int $now): void
    {
        for ($d = 10; $d >= 1; $d--) {
            $this->db()->exec('INSERT INTO storage_space (agent_id, task_id, destination_id, kind, path, total_bytes, free_bytes, recorded_at)
                               VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
                [$this->agentId, $this->taskId, self::DEST, 'unc', '\\\\nas\\backup', 1000 * 10 ** 9, (50 + 10 * $d) * 10 ** 9, Time::db($now - $d * 86400)]);
        }
    }

    private function db(): \Custos\Infra\Db
    {
        return $this->app->db();
    }

    private function get(string $path, array $query = [], array $headers = [], string $ip = self::IP): Response
    {
        $uri = $path . ($query === [] ? '' : '?' . http_build_query($query));
        return $this->app->handle(new Request('GET', $uri, $headers, $ip, query: $query));
    }

    private function json(string $path, array $query): mixed
    {
        $response = $this->get($path, $query);
        $this->assertSame(200, $response->status, $response->content());
        $this->assertStringStartsWith('application/json', (string) $response->header('Content-Type'));
        return json_decode($response->content(), true);
    }

    /** A finished run of the task; returns its id. */
    private function finishedRun(
        string $status,
        int $startedAt,
        int $sourceFiles = 1000,
        int $written = 1000,
        ?string $error = null,
        ?array $databases = null,
        int $duration = 20
    ): string {
        $runId = Crypto::uuid4();
        $iso = fn(int $t) => gmdate('Y-m-d\TH:i:s\Z', $t);
        $start = $this->client->call('POST', 'agent/runs/start', [
            'run_id' => $runId, 'task_id' => $this->taskId, 'task_revision' => 1, 'backup_type' => 'incremental',
            'trigger' => 'manual', 'scheduled_for' => null, 'started_at' => $iso($startedAt),
        ]);
        $this->assertTrue($start->ok(), $start->describe());
        $finish = [
            'run_id' => $runId, 'task_id' => $this->taskId, 'status' => $status, 'finished_at' => $iso($startedAt + $duration),
            'source_files' => $sourceFiles, 'source_bytes' => $sourceFiles * 1000, 'files_processed' => 10, 'bytes_written' => $written,
            'errors' => $status === 'error' ? 1 : 0, 'warnings' => $status === 'warning' ? 1 : 0,
            'error_message' => $status === 'error' ? ($error ?? 'Disk full') : null,
            'destinations' => [], 'verify' => null, 'retention' => null, 'log_tail' => '',
        ];
        if ($databases !== null) {
            $finish['databases'] = $databases;
        }
        $result = $this->client->call('POST', 'agent/runs/finish', $finish);
        $this->assertTrue($result->ok(), $result->describe());
        return $runId;
    }
}
