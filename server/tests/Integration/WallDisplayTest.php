<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\StorageLocation;
use Custos\Domain\WallDisplay;
use Custos\Http\Request;
use Custos\Infra\Crypto;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\TestCase;

final class WallDisplayTest extends TestCase
{
    private App $app;
    private string $agent;
    private string $task;
    private array $destinations;

    protected function setUp(): void
    {
        $this->app = TestEnv::app($this);
        $this->app->integrations()->ensureTokens();
        $this->app->settings()->set('server_name', 'SecretPanel');
        $this->app->settings()->set('cron_last_run', Time::now());
        $this->agent = Crypto::uuid4();
        $this->task = Crypto::uuid4();
        $this->destinations = [
            ['id' => Crypto::uuid4(), 'kind' => 'local', 'path' => '/SecretLocal'],
            ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//SecretNAS/SecretShare'],
        ];
        $db = $this->app->db();
        $db->exec("INSERT INTO agents (id,status,hostname,machine_guid,public_key,key_sha256,key_fingerprint,first_seen_at,last_heartbeat_at)
                   VALUES (?, 'approved', 'SecretHost', 'guid', 'key', 'sha', 'fp', ?, ?)", [$this->agent, Time::now(), Time::now()]);
        $db->exec("INSERT INTO tasks (agent_id,id,revision,name,enabled,data,first_seen_at) VALUES (?, ?, 1, 'SecretTask', 1, ?, ?)",
            [$this->agent, $this->task, json_encode(['destinations' => $this->destinations]), Time::now()]);
    }

    private function wall(bool $live = true): string
    {
        $query = ['token' => $this->app->settings()->get('wall_token')];
        $path = $live ? '/wall/live' : '/wall';
        $response = $this->app->handle(new Request('GET', $path . '?' . http_build_query($query), [], '192.0.2.10', query: $query));
        $this->assertSame(200, $response->status, $response->content());
        return $live ? json_decode($response->content(), true)['parts']['board'] : $response->content();
    }

    public function testSharedWallWithholdsNamesMessagesPathsAndRawIdentifiersOnBothEndpoints(): void
    {
        $this->app->monitor()->openProblem($this->agent, $this->task, 'error', time(), message: 'SecretLog');
        $db = $this->app->db();
        $db->exec("INSERT INTO storage_space (agent_id,task_id,destination_id,kind,path,free_bytes,recorded_at)
                   VALUES (?,?,?,'unc','//SecretNAS/SecretShare',5000,?)",
            [$this->agent, $this->task, $this->destinations[1]['id'], Time::now()]);
        $operator = $this->wall(false);
        foreach (['SecretHost', 'SecretTask', 'SecretLog', 'SecretNAS', 'SecretPanel'] as $name) {
            $this->assertStringContainsString($name, $operator);
        }
        $this->app->settings()->set('wall_shared', '1');
        foreach ([$this->wall(false), $this->wall()] as $html) {
            foreach (['Secret', $this->agent, $this->task, $this->destinations[1]['id'], $this->app->settings()->get('wall_token')] as $value) {
                $this->assertStringNotContainsString($value, $html);
            }
            $this->assertStringContainsString(WallDisplay::alias($this->agent), $html);
            $this->assertStringContainsString(WallDisplay::alias($this->task), $html);
            $this->assertStringContainsString(WallDisplay::alias($this->destinations[1]['id']), $html);
            $this->assertStringContainsString($this->app->lang()->get('wall.reason.error'), $html);
        }
    }

    public function testAllIncidentsReachOverviewAndPinnedSuccessBelongsToTheFailingTask(): void
    {
        $db = $this->app->db();
        $now = time();
        $db->exec("UPDATE tasks SET last_success_at = '2026-03-04 01:23:00'");
        $this->app->monitor()->openProblem($this->agent, $this->task, 'error', $now);
        for ($i = 1; $i <= 7; $i++) {
            $task = Crypto::uuid4();
            $db->exec("INSERT INTO tasks (agent_id,id,revision,name,enabled,data,first_seen_at,last_success_at)
                       VALUES (?,?,1,?,1,'{}',?,'2026-03-04 02:56:00')", [$this->agent, $task, 'Other' . $i, Time::now()]);
            $this->app->monitor()->openProblem($this->agent, $task, 'error', $now - $i);
        }
        $this->app->settings()->set('wall_display_mode', 'overview');
        $html = $this->wall();
        $this->assertStringContainsString('data-incidents="8"', $html);
        $this->assertSame(8, substr_count($html, 'data-kind="error"'));
        $this->assertSame(5, preg_match_all('/data-wall-item="[^"]+" hidden/', $html));
        $this->assertStringContainsString('Other7', $html);
        $this->assertMatchesRegularExpression('/class="wall-first-problem".*?SecretTask.*?01:23/s', $html);
        $this->assertStringNotContainsString('04.03.2026 02:56', $html);
    }

    public function testOldProgressRetainsPercentButDropsEtaAndPauseIsNotStale(): void
    {
        $db = $this->app->db();
        $run = Crypto::uuid4();
        $db->exec("UPDATE agents SET running = ?, state = 'running'", [json_encode(['task_id' => $this->task, 'run_id' => $run])]);
        $db->exec("INSERT INTO run_progress (agent_id,run_id,phase,percent,eta_s,current_file,updated_at)
                   VALUES (?,?,'copy',63,44,'SecretFile',?)", [$this->agent, $run, Time::now()]);
        $this->app->settings()->set('wall_shared', '1');
        $this->assertStringContainsString('class="wall-eta"', $this->wall());
        $db->exec('UPDATE run_progress SET updated_at = ?', [Time::db(time() - 130)]);
        $html = $this->wall();
        $this->assertStringContainsString('data-stale', $html);
        $this->assertStringContainsString('63 %', $html);
        $this->assertStringNotContainsString('class="wall-eta"', $html);
        $this->assertStringNotContainsString('Secret', $html);
        $db->exec("UPDATE agents SET state = 'paused'");
        $paused = $this->wall();
        $this->assertStringContainsString($this->app->lang()->get('status.paused'), $paused);
        $this->assertStringNotContainsString('data-stale', $paused);
        $this->assertStringNotContainsString('class="wall-eta"', $paused);
        $db->exec('UPDATE run_progress SET run_id = ?', [Crypto::uuid4()]);
        $this->assertStringNotContainsString('63 %', $this->wall());
    }

    public function testSeparateDestinationReportsAndChecksWithNoInferredSuccess(): void
    {
        $db = $this->app->db();
        [$local, $nas] = $this->destinations;
        $now = time();
        foreach ([3600, 300] as $age) {
            $run = Crypto::uuid4();
            $start = Time::db($now - $age);
            $db->exec("INSERT INTO runs (id,agent_id,task_id,task_revision,started_at,finished_at,status,received_at)
                       VALUES (?,?,?,1,?,?,'error',?)", [$run, $this->agent, $this->task, $start, Time::db($now - $age + 20), Time::now()]);
            $db->exec("INSERT INTO run_destinations (run_id,destination_id,status,set_name) VALUES (?,?,'success','SecretSet'),(?,?,'error',NULL)",
                [$run, $local['id'], $run, $nas['id']]);
            $this->app->monitor()->openProblem($this->agent, $this->task, 'error', $now - $age, $run);
        }
        $db->exec("INSERT INTO storage_sets (agent_id,task_id,destination_id,location_key,name,set_time,verified_at,verify_ok,updated_at,incomplete)
                   VALUES (?,?,?,?,'SecretSet',?,?,1,?,0)",
            [$this->agent, $this->task, $local['id'], StorageLocation::inventoryKey($local), $start, Time::db($now - 100), Time::now()]);
        $this->app->tasks()->refreshRunCache($this->agent, $this->task);
        $facts = fn() => WallDisplay::destinations($db, $this->app->board());
        $targets = $facts()['pages'][0]['targets'];
        $this->assertSame(['success', 'error'], array_column($targets, 'write'));
        $this->assertSame(['verified', 'unknown'], array_column($targets, 'check'));
        $this->assertSame(2, $targets[1]['failures']);
        $this->assertSame(Time::db($now - 280), $targets[0]['at']);
        $this->assertSame(Time::db($now - 100), $targets[0]['checked']);
        $this->app->settings()->set('wall_shared', '1');
        $html = $this->wall();
        $this->assertStringContainsString('data-wall-issues="1"', $html);
        $this->assertStringNotContainsString('Secret', $html);
        $db->exec('UPDATE storage_sets SET incomplete = NULL');
        $this->assertSame('bytes_only', $facts()['pages'][0]['targets'][0]['check']);
        $this->assertStringContainsString($this->app->lang()->get('storage.set.bytes_only'), $this->wall());
        $db->exec('UPDATE storage_sets SET incomplete = 1');
        $target = $facts()['pages'][0]['targets'][0];
        $this->assertSame('incomplete', $target['check']);
        $this->assertSame('incomplete', $target['write']);
        $this->assertSame(2, $facts()['issues']);
        // A set with the same name and timestamp at another location cannot contradict this write.
        $db->exec('UPDATE storage_sets SET location_key = ?', [StorageLocation::inventoryKey($nas)]);
        $target = $facts()['pages'][0]['targets'][0];
        $this->assertSame('unknown', $target['check']);
        $this->assertSame('success', $target['write']);
        $db->exec('UPDATE storage_sets SET incomplete = 0, location_key = ?', [StorageLocation::inventoryKey($local)]);
        foreach (['error', 'aborted', 'warning'] as $status) {
            $db->exec('UPDATE run_destinations SET status = ? WHERE run_id = ? AND destination_id = ?', [$status, $run, $local['id']]);
            $this->assertSame('incomplete', $facts()['pages'][0]['targets'][0]['check']);
            $this->assertSame(2, $facts()['issues']);
            $this->assertStringNotContainsString($this->app->lang()->get('application.state.verified'), $this->wall());
        }
        $db->exec("UPDATE run_destinations SET status = 'success' WHERE run_id = ? AND destination_id = ?", [$run, $local['id']]);
        $db->exec('UPDATE runs SET db_dumps = ? WHERE id = ?', ['[{"ok":false}]', $run]);
        $this->assertSame('incomplete', $facts()['pages'][0]['targets'][0]['check']);
        $db->exec('UPDATE runs SET db_dumps = NULL WHERE id = ?', [$run]);
        $db->exec('UPDATE storage_sets SET location_key = ?', [str_repeat('a', 64)]);
        $db->exec('DELETE FROM run_destinations WHERE run_id = ? AND destination_id = ?', [$run, $nas['id']]);
        $targets = $facts()['pages'][0]['targets'];
        $this->assertSame('unknown', $targets[1]['write']);
        $this->assertSame('unknown', $targets[0]['check']);
        $this->assertNull($targets[1]['at']);
        $db->exec("UPDATE run_destinations SET set_name = '', bytes = 0 WHERE run_id = ?", [$run]);
        $target = $facts()['pages'][0]['targets'][0];
        $this->assertSame('no_set', $target['write']);
        $this->assertNull($target['at']);
        $this->assertFalse($target['issue']);
        $this->assertStringContainsString($this->app->lang()->get('machine.copies.no_set'), $this->wall());
        $db->exec("UPDATE run_destinations SET set_name = NULL, bytes = NULL WHERE run_id = ?", [$run]);
        $target = $facts()['pages'][0]['targets'][0];
        $this->assertSame('unknown', $target['write']);
        $this->assertNull($target['at']);
        $db->exec("UPDATE run_destinations SET bytes = 42 WHERE run_id = ?", [$run]);
        $this->assertSame('success', $facts()['pages'][0]['targets'][0]['write']);
        $db->exec('UPDATE tasks SET revision = 2');
        $this->assertSame('unknown', $facts()['pages'][0]['targets'][0]['write']);
        $this->assertNull($facts()['issues']);
    }

    public function testDatabasePositionIsNotASetNameAndApplicationReceiptIsIndependentOfAbort(): void
    {
        $db = $this->app->db();
        $dest = Crypto::uuid4();
        $run = Crypto::uuid4();
        $now = Time::now();
        $db->exec('UPDATE tasks SET data = ?', [json_encode(['workspace_database' => true, 'destinations' => []])]);
        $db->exec("INSERT INTO runs (id,agent_id,task_id,task_revision,started_at,finished_at,status,received_at)
                   VALUES (?,?,?,1,?,?,'success',?)", [$run, $this->agent, $this->task, $now, $now, $now]);
        $db->exec("INSERT INTO run_destinations (run_id,destination_id,status,set_name) VALUES (?,?,'success','#3')", [$run, $dest]);
        $this->app->tasks()->refreshRunCache($this->agent, $this->task);
        $target = fn() => WallDisplay::destinations($db, $this->app->board())['pages'][0]['targets'][0];
        $this->assertSame(3, $target()['number']);
        $this->assertSame('unknown', $target()['write']);
        $this->assertNull($target()['at']);
        $html = $this->wall();
        $this->assertStringContainsString('data-wall-target="3"', $html);
        $this->assertStringNotContainsString($dest, $html);
        $db->exec('UPDATE run_destinations SET bytes = 0');
        $this->assertSame('no_set', $target()['write']);
        $db->exec('UPDATE run_destinations SET bytes = 32');
        $this->assertSame('success', $target()['write']);

        $plan = str_repeat('D7', 32);
        $db->exec('UPDATE tasks SET data = ?', [json_encode(['application' => ['kind' => 'wordpress', 'version' => 1, 'plan_id' => $plan]])]);
        $check = ['task_id' => $this->task, 'task_revision' => 1, 'plan_id' => $plan, 'remote' => false,
            'readiness' => 'ready', 'destinations' => [[
                'destination_id' => $dest, 'state' => 'verified', 'verified_at' => $now, 'run_id' => $run, 'verified_run_id' => $run,
            ]]];
        $db->exec("UPDATE agents SET edition = 'linux', application_version = 1, application_checks = ?", [json_encode([$this->task => $check])]);
        $db->exec("UPDATE runs SET status = 'aborted'");
        $db->exec("UPDATE run_destinations SET set_name = NULL, status = 'aborted'");
        $this->app->tasks()->refreshRunCache($this->agent, $this->task);
        $this->assertSame('aborted', $target()['write']);
        $this->assertSame('verified', $target()['check']);
        $this->assertSame($now, $target()['checked']);
    }

    public function testSevenDayCountsDistinguishUnknownAndZeroAndDeduplicateMachines(): void
    {
        $days = ['2026-12-26', '2026-12-27', '2026-12-28'];
        $cells = array_combine($days, [['counts' => []], ['counts' => ['success' => 3]], ['counts' => ['error' => 2, 'missed' => 1]]]);
        $map = ['days' => $days, 'total' => $cells, 'rows' => [['cells' => $cells]]];
        $this->assertSame([null, 0, 1], array_values(WallDisplay::days($map)));
        $this->assertSame(7, substr_count($this->wall(), 'data-wall-day='));
    }
}
