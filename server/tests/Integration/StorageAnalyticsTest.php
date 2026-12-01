<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\Domain\StorageAnalytics;
use Custos\Domain\StorageLocation;
use Custos\Domain\StorageSchedule;
use Custos\Infra\Crypto;
use Custos\Infra\Db;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\TestCase;

final class StorageAnalyticsTest extends TestCase
{
    private Db $db;
    private int $now;

    protected function setUp(): void
    {
        $this->db = TestEnv::app($this)->db();
        $this->now = Time::unix('2026-12-01 00:00:00');
    }

    private function task(string $host, string $zone, string $slot, array $destinations): array
    {
        $agent = Crypto::uuid4();
        $id = Crypto::uuid4();
        $this->db->exec("INSERT INTO agents (id,status,hostname,time_zone,machine_guid,public_key,key_sha256,key_fingerprint,first_seen_at)
            VALUES (?,'approved',?,?,?,'key',?,'fingerprint',?)", [$agent, $host, $zone, $agent, hash('sha256', $agent), Time::db($this->now - 90 * 86400)]);
        $data = ['destinations' => $destinations, 'backup_type' => 'full', 'schedule' => ['type' => 'daily', 'times' => [$slot]]];
        $this->db->exec('INSERT INTO tasks (agent_id,id,revision,name,enabled,data,first_seen_at) VALUES (?,?,1,?,1,?,?)',
            [$agent, $id, $host, json_encode($data), Time::db($this->now - 90 * 86400)]);
        $this->db->exec("INSERT INTO task_versions (agent_id,task_id,revision,data,source,received_at) VALUES (?,?,1,?,'local',?)",
            [$agent, $id, json_encode($data), Time::db($this->now - 90 * 86400)]);
        return [$agent, $id];
    }

    private function recordRun(array $task, array $destinations, int $start, int $duration, string $status = 'success'): string
    {
        $id = Crypto::uuid4();
        $this->db->exec("INSERT INTO runs (id,agent_id,task_id,task_revision,backup_type,started_at,finished_at,duration_s,source_bytes,status,received_at)
            VALUES (?,?,?,1,'full',?,?,?,?,?,?)", [$id, ...$task, Time::db($start), Time::db($start + $duration), $duration, 12000, $status, Time::db($this->now)]);
        foreach ($destinations as $dest) {
            $this->db->exec("INSERT INTO run_destinations (run_id,destination_id,status) VALUES (?,?,'success')", [$id,$dest['id']]);
        }
        return $id;
    }

    public function testTwoMachinesOneNasWithForecastNightTimingAndVerification(): void
    {
        $docs = ['kind' => 'unc', 'id' => Crypto::uuid4(), 'path' => '//NAS/Docs'];
        $db = ['kind' => 'unc', 'id' => Crypto::uuid4(), 'path' => '\\\\nas\\DB'];
        $first = $this->task('PC', 'Europe/Moscow', '04:00', [$docs,$db]);
        $second = $this->task('DB', 'UTC', '01:30', [$db]);
        $start = $this->now - 86400 + 3600;
        for ($i = 1; $i <= 3; $i++) {
            $this->recordRun($first, [$docs,$db], $start - $i * 86400, 1200);
        }
        $slow = $this->recordRun($first, [$docs,$db], $start, 2400);
        $this->recordRun($second, [$db], $start + 1800, 900);
        $last = $this->recordRun($first, [$docs], $start + 8 * 3600, 30, 'warning');
        $this->db->exec("INSERT INTO storage_sets (agent_id,task_id,destination_id,name,set_time,verified_at,verify_ok,updated_at) VALUES (?,?,?,'copy',?,?,1,?)",
            [...$first, $docs['id'], Time::db($start - 86400), Time::db($start), Time::db($start)]);
        $analytics = new StorageAnalytics($this->db, $this->now);
        $this->assertCount(1, $analytics->groups);
        $group = array_key_first($analytics->groups);
        $week = $this->now + 7 * 86400;
        $forecast = $analytics->forecast($week);
        $pairs = StorageSchedule::conflicts($forecast[$group], $this->now, $week);
        $this->assertCount(7, $pairs);
        $this->assertSame(-600, $pairs[0]['seconds'], 'exactly ten minutes is included');
        $task = $analytics->tasks[implode('/', $second)];
        $suggestion = $analytics->suggest($task, '01:30', $forecast, $week, null);
        $this->assertSame('01:35', $suggestion['time']);
        $this->assertCount(7, $suggestion['events']);
        $this->assertNull($analytics->suggest($task, '01:30', $forecast, $week, '01:00'));
        $this->assertSame($this->now + 5400, $analytics->nextConflict($week)['time']);

        $history = $analytics->history($this->now - 30 * 86400)['groups'][$group];
        $this->assertCount(6, $history, 'two shares on one NAS are one interval per run');
        $this->assertSame(600, StorageSchedule::conflicts($history, $start, $this->now)[0]['seconds']);
        $regression = $analytics->slowRuns($history)[0];
        $this->assertSame($slow, $regression['run']['run']);
        $this->assertSame(1200, $regression['typical']);
        $this->assertSame(1, $regression['others']);
        $coverage = $analytics->protection()[$group];
        $row = array_values(array_filter($coverage, fn($r) => $r['verified'] !== null))[0];
        $this->assertSame(Time::db($start + 8 * 3600 + 30), $row['success'], 'one destination succeeded during a warning run');
        $this->assertSame(Time::db($start), $row['verified']);
        $this->assertSame(Time::db($start - 86400), $row['verified_copy']);
        $nights = StorageAnalytics::nights($history, new \DateTimeZone('UTC'), '07:00', $this->now);
        $this->assertTrue($nights['2026-11-30']['late']);
        $this->assertSame($last, $nights['2026-11-30']['run']['run']);
    }

    public function testHistoricalRunKeepsItsStorageAfterEditAndAliasesCombineMounts(): void
    {
        $dest = ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//old/share'];
        $machine = $this->task('PC', 'UTC', '01:00', [$dest]);
        $run = $this->recordRun($machine, [$dest], $this->now - 8000, 30);
        $mount = ['id' => Crypto::uuid4(), 'kind' => 'local', 'path' => '/mnt/storage'];
        $linux = $this->task('Linux', 'UTC', '01:00', [$mount]);
        $dest['path'] = '//new/share';
        $this->db->exec('UPDATE tasks SET revision=2,data=? WHERE agent_id=? AND id=?',
            [json_encode(['destinations' => [$dest]]), ...$machine]);
        foreach ([[$machine[0], $dest], [$linux[0], $mount]] as [$agent,$location]) {
            $this->db->exec("INSERT INTO storage_aliases VALUES (?,'Shared NAS')", [StorageLocation::identify($location, $agent, '')['key']]);
        }
        $analytics = new StorageAnalytics($this->db, $this->now);
        $this->assertSame(['Shared NAS'], array_values($analytics->groups));
        $this->assertNull($analytics->protection()[StorageLocation::aliasGroup('Shared NAS')][0]['success']);
        $history = $analytics->history($this->now - 86400);
        $this->assertSame(0, $history['unmapped']);
        $old = array_search('old', $analytics->groups, true);
        $this->assertArrayHasKey($run, $history['groups'][$old]);
        $slots = $analytics->forecast($this->now + 86400);
        $this->assertNull($slots[StorageLocation::aliasGroup('Shared NAS')][0]['end']);
    }
}
