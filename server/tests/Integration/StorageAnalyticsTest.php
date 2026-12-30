<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\Input;
use Custos\Domain\MachineCopies;
use Custos\Domain\StorageAnalytics;
use Custos\Domain\StorageLocation;
use Custos\Domain\StorageSchedule;
use Custos\Infra\Crypto;
use Custos\Infra\Db;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\Attributes\TestWith;
use PHPUnit\Framework\TestCase;

final class StorageAnalyticsTest extends TestCase
{
    private App $app;
    private Db $db;
    private int $now;

    protected function setUp(): void
    {
        $this->app = TestEnv::app($this);
        $this->db = $this->app->db();
        $this->now = Time::unix('2026-12-01 00:00:00');
    }

    private function task(string $host, string $zone, string $slot, array $destinations, string $type = 'full'): array
    {
        $agent = Crypto::uuid4();
        $id = Crypto::uuid4();
        $this->db->exec("INSERT INTO agents (id,status,hostname,time_zone,machine_guid,public_key,key_sha256,key_fingerprint,first_seen_at)
            VALUES (?,'approved',?,?,?,'key',?,'fingerprint',?)", [$agent, $host, $zone, $agent, hash('sha256', $agent), Time::db($this->now - 90 * 86400)]);
        $data = ['verify' => ['stored_every_days' => 7], 'destinations' => $destinations, 'backup_type' => $type, 'schedule' => ['type' => 'daily', 'times' => [$slot]]];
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
        $this->assertCount(1, $analytics->locations, 'shares on the same host have a single settings row');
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
        $coverage = $analytics->protection()[implode('/', $first)];
        $row = array_values(array_filter($coverage, fn($r) => $r['verified'] !== null))[0];
        $this->assertSame(Time::db($start + 8 * 3600 + 30), $row['success'], 'one destination succeeded during a warning run');
        $this->assertSame(Time::db($start), $row['verified']);
        $this->assertSame(Time::db($start - 86400), $row['verified_copy']);
        $nights = StorageAnalytics::nights($history, new \DateTimeZone('UTC'), '07:00', $this->now);
        $this->assertTrue($nights['2026-11-30']['late']);
        $this->assertSame($last, $nights['2026-11-30']['run']['run']);
    }

    public function testMonthEndMoveChecksDailyRunsAndKeepsUnselectedMachinesFixed(): void
    {
        $dest = ['kind' => 'unc', 'id' => Crypto::uuid4(), 'path' => '//nas/docs'];
        $first = $this->task('Daily', 'UTC', '01:00', [$dest]);
        $second = $this->task('Month-end', 'Europe/Moscow', '04:10', [$dest]);
        $data = ['destinations' => [$dest], 'backup_type' => 'full', 'schedule' => [
            'type' => 'monthly', 'times' => ['04:10'], 'days_of_month' => [-1],
        ]];
        $this->db->exec('UPDATE tasks SET data=? WHERE agent_id=? AND id=?', [json_encode($data), ...$second]);
        $this->recordRun($first, [$dest], $this->now - 86400, 900);
        $this->recordRun($second, [$dest], $this->now - 86400, 900);
        $analytics = new StorageAnalytics($this->db, $this->now);
        $key = implode('/', $second);
        $zone = new \DateTimeZone('UTC');
        $plan = $analytics->planner($zone, '22:00', '06:00')->fit([], [[$key, 0]]);
        $this->assertSame([$key => ['04:30']], (array) $plan['changes']);
        $this->assertSame([], (array) $plan['issues']);
        $this->assertSame([], $analytics->planner($zone, '22:00', '06:00')->validate((array) $plan['changes']));
        $this->assertSame('conflict', $analytics->planner($zone, '22:00', '06:00')->validate([$key => ['04:25']])[$key]['reason']);
        $tight = $analytics->planner($zone, '01:00', '01:15')->fit([], [[$key, 0]]);
        $this->assertArrayHasKey($key, (array) $tight['issues']);
    }

    public function testAllStorageDeduplicatesRunsAndOnlyComparesSharedResources(): void
    {
        $nasA = ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//a/share'];
        $nasB = ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//b/share'];
        $local = ['id' => Crypto::uuid4(), 'kind' => 'local', 'path' => '/home/work'];
        $first = $this->task('First', 'UTC', '01:00', [$nasA]);
        $second = $this->task('Second', 'UTC', '01:00', [$nasB]);
        $both = $this->task('Both', 'UTC', '01:00', [$nasA, $nasB]);
        $localTask = $this->task('Local', 'UTC', '01:00', [$local]);
        $this->db->exec("UPDATE tasks SET data=JSON_REMOVE(data,'$.verify') WHERE agent_id=?", [$second[0]]);
        $analytics = new StorageAnalytics($this->db, $this->now);
        $this->assertCount(2, $analytics->groups);
        $this->assertCount(2, $analytics->locations);
        $this->assertArrayHasKey(implode('/', $localTask), $analytics->protection());
        $this->assertArrayNotHasKey(implode('/', $second), $analytics->protection());
        $day = $this->now + 86400;
        $events = StorageAnalytics::eventsFor($analytics->forecast($day), StorageAnalytics::ALL);
        $this->assertCount(3, $events);
        $pairs = StorageSchedule::conflicts($events, $this->now, $day);
        $this->assertCount(2, $pairs);
        foreach ($pairs as $pair) {
            $this->assertContains(implode('/', $both), [$pair['a']['task'], $pair['b']['task']]);
        }
        $this->assertTrue(StorageAnalytics::usesGroup($analytics->tasks[implode('/', $first)], StorageAnalytics::ALL));
        $this->assertFalse(StorageAnalytics::usesGroup($analytics->tasks[implode('/', $localTask)], StorageAnalytics::ALL));
    }

    public function testGuardedUndoWaitsForSuccessfulDeliveryAcknowledgement(): void
    {
        [$agent, $task] = $this->task('Client', 'UTC', '01:00', []);
        $commands = $this->app->commands();
        $original = $commands->queue($agent, 'task.schedule', ['task_id' => $task, 'base_revision' => 1, 'times' => ['02:00']], null);
        $this->assertSame([], $commands->deliver($agent), 'old clients cannot receive guarded edits');
        $this->assertSame([$original], array_column($commands->deliver($agent, false, true), 'id'));
        $undo = $commands->queue($agent, 'task.schedule', ['task_id' => $task, 'base_revision' => 2, 'times' => ['01:00']], null);
        $this->db->exec('UPDATE commands SET schedule_after=? WHERE id=?', [$original, $undo]);
        $this->assertSame([], $commands->deliver($agent, false, true));
        $commands->result($agent, $original, new Input(['status' => 'done']));
        $this->assertSame([$undo], array_column($commands->deliver($agent, false, true), 'id'));
        $rejected = $commands->queue($agent, 'task.schedule', ['task_id' => $task, 'base_revision' => 3, 'times' => ['02:00']], null);
        $commands->deliver($agent, false, true);
        $inverse = $commands->queue($agent, 'task.schedule', ['task_id' => $task, 'base_revision' => 4, 'times' => ['01:00']], null);
        $this->db->exec('UPDATE commands SET schedule_after=? WHERE id=?', [$rejected, $inverse]);
        $commands->result($agent, $rejected, new Input(['status' => 'failed', 'message' => 'schedule_revision_conflict']));
        $this->assertSame('cancelled', $commands->find($inverse)['status']);
        $this->assertSame([], $commands->deliver($agent, false, true));

    }

    public function testHostAliasAppliesToSiblingFoldersAndCanClearALegacyAlias(): void
    {
        $docs = ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//nas/docs'];
        $photos = ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//NAS/photos'];
        [$agent] = $this->task('Client', 'UTC', '01:00', [$docs, $photos]);
        $loc = StorageLocation::identify($docs, $agent, '');
        $this->db->exec("INSERT INTO storage_aliases VALUES (?,'Vault')", [$loc['key']]);
        $this->assertSame(['Vault'], array_values((new StorageAnalytics($this->db, $this->now))->groups));
        $this->db->exec("INSERT INTO storage_aliases VALUES (?,'')", [$loc['group']]);
        $this->assertSame(['nas'], array_values((new StorageAnalytics($this->db, $this->now))->groups));
    }

    public function testRunDestinationsIncludeTheirDeviceWithoutUrlCredentials(): void
    {
        $this->assertSame('sftp nas:2222 /db', StorageLocation::runCaption([
            'kind' => 'sftp', 'host' => 'nas', 'port' => 2222, 'path' => '/db',
        ]));
        $this->assertSame('s3 store.example.org/media daily', StorageLocation::runCaption([
            'kind' => 's3', 'endpoint' => 'https://user:pw@store.example.org/?token=xyz', 'bucket' => 'media', 'path' => 'daily',
        ]));
        $this->assertSame('usb Vault files', StorageLocation::runCaption(['kind' => 'usb', 'usb_label' => 'Vault', 'path' => 'files']));
    }

    public function testInventoryCannotFollowAnIdToAnotherLocationOrOverwriteANewerCheck(): void
    {
        $dest = ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//old/share'];
        $task = $this->task('PC', 'UTC', '01:00', [$dest]);
        $key = implode('/', $task);
        $inventory = function (?int $revision, string $path, bool $ok) use ($task, $dest): void {
            $this->app->reports()->inventory($task[0], new Input(['destinations' => [[
                'task_id' => $task[1], 'task_revision' => $revision, 'destination_id' => $dest['id'],
                'kind' => 'unc', 'path' => $path, 'free_bytes' => 1000000000,
                'sets' => [[
                    'name' => 'copy', 'type' => 'full', 'time' => '2026-11-29T01:00:00Z',
                    'verified_at' => '2026-11-30T01:00:00Z', 'verify_ok' => $ok,
                ]],
            ]]]));
        };
        $storage = $this->app->storage();
        $coverage = fn() => (new StorageAnalytics($this->db, time()))->protection()[$key][0];
        $inventory(1, $dest['path'], true);
        $storage->recalculate(time());
        $this->assertSame('2026-11-29 01:00:00', $coverage()['verified_copy']);
        $this->assertCount(1, $storage->forAgent($task[0]));

        // Same destination UUID, same second, different NAS.
        $dest['path'] = '//new/share';
        $this->db->exec('UPDATE tasks SET revision=2,data=? WHERE agent_id=? AND id=?',
            [json_encode(['verify' => ['every_runs' => 1], 'destinations' => [$dest]]), ...$task]);
        $this->db->exec("INSERT INTO task_versions (agent_id,task_id,revision,data,source,received_at)
            SELECT agent_id,id,revision,data,'local',(SELECT MAX(updated_at) FROM storage_sets) FROM tasks");
        $this->assertNull($coverage()['verified_copy']);
        $this->assertSame([], $storage->forAgent($task[0]));
        $this->assertNull($storage->summary()['least']);
        $inventory(2, $dest['path'], true);
        $inventory(2, $dest['path'], false);
        $inventory(1, '//old/share', true);
        $inventory(null, '//old/share', true); // Older clients still send a comparable path for UNC.
        $this->assertSame(1, $coverage()['bad']);
        $this->assertNull($coverage()['verified']);
        $this->assertSame(1, $storage->forAgent($task[0])[0]['bad_sets']);
        $this->assertNull($storage->forAgent($task[0])[0]['forecast']);
        $storage->recalculate(time());
        $this->assertSame(2, (int) $storage->forAgent($task[0])[0]['forecast']['points']);
        $this->db->exec("UPDATE tasks SET data=JSON_REMOVE(data,'$.verify')");
        $this->assertSame(1, $coverage()['bad'], 'a chain failure also matters when periodic checks are off');
    }

    public function testLegacyInventoryPreservesKnownIncompletenessOnlyForTheSameSet(): void
    {
        $dest = ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//nas/archive'];
        $task = $this->task('PC', 'UTC', '01:00', [$dest]);
        $key = implode('/', $task);
        $this->recordRun($task, [$dest], $this->now - 300, 20);
        $this->app->tasks()->refreshRunCache(...$task);
        $set = ['name' => 'copy', 'type' => 'full', 'time' => gmdate('c', $this->now - 300), 'bytes' => 12000,
            'verified_at' => gmdate('c', $this->now), 'verify_ok' => true];
        $send = function (array $changes, array $fields = []) use ($task, $dest, $set): void {
            $this->app->reports()->inventory($task[0], new Input(['destinations' => [$fields + [
                'task_id' => $task[1], 'destination_id' => $dest['id'], 'kind' => $dest['kind'], 'path' => $dest['path'],
                'sets' => [$changes + $set],
            ]]]));
        };
        $coverage = fn() => (new StorageAnalytics($this->db, $this->now))->protection()[$key][0];
        $assertWarning = function (bool $warning) use ($key): void {
            $row = $this->app->board(now: $this->now)->tasks[$key];
            $board = $this->app->board(now: $this->now, forPanel: false);
            $zabbix = ((array) $this->app->integrations()->status($board)['tasks'])[$key];
            $this->assertSame($warning ? ['warning', 1] : ['ok', null], [$row['status'], $row['copy_issues'] ?? null]);
            $this->assertSame($warning ? ['warning', 2, 1] : ['ok', 0, null],
                [$zabbix['status'], $zabbix['status_code'], $zabbix['copy_issues']]);
        };

        $revision = ['task_revision' => 1];
        $send(['incomplete' => true, 'verify_ok' => null, 'verified_at' => null], $revision);
        $assertWarning(true);
        foreach ([[], ['incomplete' => null]] as $legacy) {
            $send($legacy);
            $assertWarning(true);
            $this->assertSame(1, (int) $this->app->storage()->forAgent($task[0])[0]['sets'][0]['verify_ok']);
            $this->assertNull($coverage()['verified_copy'], 'a byte check cannot certify the incomplete set');
        }
        $send(['incomplete' => false], $revision);
        $assertWarning(false);
        $this->assertSame(Time::db($this->now - 300), $coverage()['verified_copy']);
        $this->assertFalse($coverage()['unknown_composition']);
        $send([]);
        $this->assertTrue($coverage()['unknown_composition'], 'a legacy inventory cannot attest completeness');

        foreach (['name' => 'Copy', 'type' => 'incremental', 'time' => gmdate('c', $this->now - 299), 'bytes' => 12001] as $field => $value) {
            $send(['incomplete' => true], $revision);
            $send([$field => $value]);
            $this->assertTrue($coverage()['unknown_composition'], $field);
            $assertWarning(false);
        }
        // Two unknown sizes cannot establish that the same set was observed twice.
        $send(['incomplete' => true, 'bytes' => null], $revision);
        $send(['bytes' => null]);
        $this->assertTrue($coverage()['unknown_composition']);
        $assertWarning(false);
        // The destination ID can survive a move to a different folder.
        $send(['incomplete' => true], $revision);
        $this->db->exec("UPDATE tasks SET revision=2, data=JSON_SET(data,'$.destinations[0].path',?) WHERE agent_id=? AND id=?",
            ['//nas/moved', ...$task]);
        $send([], ['path' => '//nas/moved']);
        $this->assertTrue($coverage()['unknown_composition']);
        $assertWarning(false);
    }

    public function testIncompleteSetOnlyContradictsAWriteAtTheSameOrUnknownLocation(): void
    {
        $dest = ['id' => Crypto::uuid4(), 'kind' => 'unc', 'path' => '//new/share'];
        $task = $this->task('PC', 'UTC', '01:00', [$dest]);
        $key = implode('/', $task);
        $previous = $this->recordRun($task, [$dest], $this->now - 3600, 20);
        $latest = $this->recordRun($task, [$dest], $this->now - 300, 20);
        $this->db->exec("UPDATE run_destinations SET set_name='archive'");
        $this->app->tasks()->refreshRunCache(...$task);
        $this->app->reports()->inventory($task[0], new Input(['destinations' => [[
            'task_id' => $task[1], 'task_revision' => 1, 'destination_id' => $dest['id'], 'kind' => 'unc', 'path' => $dest['path'],
            'sets' => [['name' => 'archive', 'time' => gmdate('c', $this->now - 300), 'incomplete' => true]],
        ]]]));
        $storage = fn() => $this->app->storage()->forAgent($task[0]);
        $machine = fn(array $stores) => MachineCopies::forAgent($this->db, $task[0],
            array_values($this->app->board(now: $this->now)->tasks), $stores)[$task[1]][0];
        $coverage = fn() => (new StorageAnalytics($this->db, $this->now))->protection()[$key][0];
        foreach ([StorageLocation::inventoryKey($dest), null] as $location) {
            $this->db->exec('UPDATE storage_sets SET location_key=?', [$location]);
            $this->assertSame($previous, $machine([])['write']['id']);
            $this->assertSame(1, (int) $storage()[0]['last_set_incomplete']);
            $this->assertSame(Time::db($this->now - 3580), $coverage()['success']);
        }

        // Even the same UUID, name and manifest start cannot carry over an incomplete set from the old NAS.
        $old = ['path' => '//archive/share'] + $dest;
        $this->db->exec('UPDATE storage_sets SET location_key=?', [StorageLocation::inventoryKey($old)]);
        $copy = $machine([]);
        $stores = $storage();
        $report = $coverage();
        $this->assertSame($latest, $copy['write']['id']);
        $this->assertSame(0, (int) $copy['attempt']['incomplete']);
        $this->assertSame(0, (int) $stores[0]['last_set_incomplete']);
        $this->assertSame('unknown', $machine($stores)['state']);
        $this->assertSame(Time::db($this->now - 280), $report['success']);
        $this->assertSame(0, $report['failed_writes']);

        // An older location's successful verification cannot certify an incomplete set at the current one.
        $this->db->exec('UPDATE storage_sets SET incomplete=0, verify_ok=1, verified_at=?', [Time::db($this->now)]);
        $this->db->exec('INSERT INTO storage_sets (agent_id,task_id,destination_id,location_key,name,set_time,updated_at,incomplete)
            SELECT agent_id,task_id,destination_id,?,name,set_time,updated_at,1 FROM storage_sets', [StorageLocation::inventoryKey($dest)]);
        $this->assertSame($previous, $machine([])['write']['id']);
        $this->assertSame('incomplete', $machine($storage())['state']);
        $report = $coverage();
        $this->assertSame(1, $report['failed_writes']);
        $this->assertNull($report['verified']);

        $this->db->exec('UPDATE storage_sets SET location_key=NULL, verify_ok=0 WHERE incomplete=0');
        $report = $coverage();
        $this->assertSame(1, $report['bad'], 'legacy checks matched by revision still warn');
        $this->assertSame(1, $report['failed_writes']);
    }

    public function testNoChangesDoesNotCountAsANewCopyAndEachDestinationHasItsOwnStatus(): void
    {
        $destinations = [
            ['kind' => 'local', 'id' => Crypto::uuid4(), 'path' => '/backups'],
            ['kind' => 'unc', 'id' => Crypto::uuid4(), 'path' => '//nas/db'],
        ];
        $task = $this->task('Linux', 'UTC', '01:00', $destinations);
        $this->recordRun($task, $destinations, $this->now - 86400, 50);
        $partial = $this->recordRun($task, $destinations, $this->now - 3600, 20, 'error');
        $this->db->exec("UPDATE run_destinations SET status='error' WHERE run_id=? AND destination_id=?", [$partial, $destinations[1]['id']]);
        $unchanged = $this->recordRun($task, $destinations, $this->now - 600, 5);
        $this->db->exec("UPDATE runs SET backup_type='incremental' WHERE id=?", [$unchanged]);
        $this->db->exec("UPDATE run_destinations SET bytes=0, set_name=NULL WHERE run_id=?", [$unchanged]);
        $coverage = (new StorageAnalytics($this->db, $this->now))->protection()[implode('/', $task)];
        $this->assertSame([Time::db($this->now - 3580), Time::db($this->now - 86350)], array_column($coverage, 'success'));
    }

    public function testByteChecksCannotCertifyAFailedBackupAndDatesStayPaired(): void
    {
        $local = ['kind' => 'local', 'id' => Crypto::uuid4(), 'path' => '/archive'];
        $nas = ['kind' => 'unc', 'id' => Crypto::uuid4(), 'path' => '//nas/db'];
        $task = $this->task('Linux', 'UTC', '01:00', [$local, $nas]);
        $key = implode('/', $task);
        $old = $this->now - 3 * 86400;
        $previous = $this->now - 2 * 86400;
        $current = $this->now - 86400;
        $this->recordRun($task, [$local, $nas], $previous, 20);
        $run = $this->recordRun($task, [$local, $nas], $current, 20, 'error');
        $this->db->exec("UPDATE run_destinations SET set_name='latest' WHERE run_id=?", [$run]);
        $this->db->exec("UPDATE run_destinations SET status='error' WHERE run_id=? AND destination_id=?", [$run, $nas['id']]);
        $this->app->tasks()->refreshRunCache(...$task);
        $set = static fn(string $name, int $time, int $checked) => [
            'name' => $name, 'type' => 'full', 'time' => gmdate('c', $time), 'verified_at' => gmdate('c', $checked), 'verify_ok' => true,
        ];
        $inventory = [];
        foreach ([$local, $nas] as $destination) {
            $inventory[] = ['task_id' => $task[1], 'task_revision' => 1, 'destination_id' => $destination['id'],
                'kind' => $destination['kind'], 'path' => $destination['path'], 'sets' => [
                    $set('old', $old, $this->now), $set('previous', $previous, $previous + 20), $set('latest', $current, $current + 20),
                ]];
        }
        $this->app->reports()->inventory($task[0], new Input(['destinations' => $inventory]));
        $coverage = fn() => (new StorageAnalytics($this->db, $this->now))->protection()[$key];
        $storage = fn() => array_column($this->app->storage()->forAgent($task[0]), null, 'destination_id');
        $this->assertSame([Time::db($current), Time::db($previous)], array_column($coverage(), 'verified_copy'));
        $this->assertSame([Time::db($current + 20), Time::db($previous + 20)], array_column($coverage(), 'verified'));
        $this->assertSame([0, 1], array_column($coverage(), 'failed_writes'));
        $this->assertSame('success', $storage()[$local['id']]['last_destination_status']);
        $nasRow = $storage()[$nas['id']];
        $this->assertSame('error', $nasRow['last_destination_status']);
        $this->assertSame(1, (int) $nasRow['sets'][0]['verify_ok'], 'the original integrity check is retained');
        $this->assertSame(1, (int) $nasRow['sets'][0]['write_failed']);
        $this->assertSame(0, $nasRow['bad_sets'], 'failed writes and failed integrity checks are distinct');

        // A failed dump affects all destinations of this run, even if an old agent reported a successful write.
        $this->db->exec('UPDATE runs SET db_dumps=? WHERE id=?', [json_encode([['engine' => 'mysql', 'ok' => false]]), $run]);
        $this->assertSame([1, 1], array_column($coverage(), 'failed_writes'));
        $this->assertSame([Time::db($previous), Time::db($previous)], array_column($coverage(), 'verified_copy'));
        $this->assertSame([Time::db($previous + 20), Time::db($previous + 20)], array_column($coverage(), 'success'));
        $this->assertSame(1, $storage()[$local['id']]['failed_writes']);
        $this->assertSame(1, (int) $storage()[$local['id']]['last_dump_failed']);
        $this->db->exec('UPDATE runs SET db_dumps=? WHERE id=?', [json_encode([['error' => 'database unreachable']]), $run]);
        $this->assertSame([1, 1], array_column($coverage(), 'failed_writes'));
        $this->db->exec('UPDATE runs SET db_dumps=? WHERE id=?', [
            json_encode([['error' => null, 'ok' => true], ['error' => '', 'ok' => true]]), $run,
        ]);
        $this->assertSame([0, 1], array_column($coverage(), 'failed_writes'));

        // An older client can omit the NAS result. Its previous set is still visible, with no inferred new outcome.
        $this->recordRun($task, [$local], $this->now - 60, 10);
        $this->app->tasks()->refreshRunCache(...$task);
        $this->assertNull($storage()[$nas['id']]['last_destination_status']);
        $this->assertSame('success', $storage()[$local['id']]['last_destination_status']);
        $this->assertSame(Time::db($previous), $coverage()[1]['verified_copy']);
        $this->assertTrue($coverage()[1]['unknown_composition']);
        $this->assertNull($storage()[$nas['id']]['sets'][0]['incomplete']);

        // The manifest survives retention of run history. Positive evidence never overrides a failed write.
        $inventory[0]['sets'][2]['incomplete'] = true;
        $inventory[1]['sets'][2]['incomplete'] = false;
        $this->app->reports()->inventory($task[0], new Input(['destinations' => $inventory]));
        $this->assertSame([1, 1], array_column($coverage(), 'failed_writes'));
        $this->db->exec('DELETE FROM runs WHERE id = ?', [$run]);
        $this->assertSame([1, 0], array_column($coverage(), 'failed_writes'));
        $this->assertSame([Time::db($previous), Time::db($current)], array_column($coverage(), 'verified_copy'));
        $this->assertSame([true, false], array_column($coverage(), 'unknown_composition'));
        $this->assertSame(1, (int) $storage()[$local['id']]['sets'][0]['incomplete']);
        $this->assertSame(1, $this->app->board(now: $this->now)->tasks[$key]['copy_issues']);
        $this->assertSame('warning', $this->app->board(now: $this->now)->tasks[$key]['status']);
        $inventory[0]['sets'][] = ['incomplete' => false] + $set('newer', $this->now - 60, $this->now - 50);
        $this->app->reports()->inventory($task[0], new Input(['destinations' => $inventory]));
        $this->assertSame('ok', $this->app->board(now: $this->now)->tasks[$key]['status']);
        $this->assertSame(1, $storage()[$local['id']]['failed_writes'], 'the older incomplete set remains visible');
    }

    #[TestWith([true], 'failed database dump despite successful writes')]
    #[TestWith([false], 'only the first destination failed')]
    #[TestWith([true, 'incremental'], 'incremental plan fell back to a full set')]
    #[TestWith([false, 'differential'], 'differential plan fell back to a full set')]
    public function testCleanupPreservesFailedWritesAcrossInventoryRefreshes(bool $dumpFailed, string $plan = 'full'): void
    {
        $this->now = time();
        $this->app->settings()->set('history_months', '1');
        $destinations = [
            ['kind' => 'local', 'id' => Crypto::uuid4(), 'path' => '/archive'],
            ['kind' => 'unc', 'id' => Crypto::uuid4(), 'path' => '//nas/archive'],
        ];
        [$agent, $task] = $this->task('Linux', 'UTC', '01:00', $destinations, $plan);
        $start = $this->now - 45 * 86400;
        $previous = $start - 86400;
        $identity = ['run_id' => Crypto::uuid4(), 'task_id' => $task];
        $reports = $this->app->reports();
        $reports->start($agent, new Input($identity + ['task_revision' => 1, 'backup_type' => $plan,
            'trigger' => 'manual', 'started_at' => gmdate('c', $start)]));
        $write = ['set_name' => 'Archive', 'bytes' => 4294967297];
        $reports->finish($agent, new Input($identity + [
            'status' => 'error', 'finished_at' => gmdate('c', $start + 20),
            'verify' => ['performed' => true, 'ok' => true],
            'databases' => $dumpFailed ? [['engine' => 'mysql', 'name' => 'books', 'ok' => false]] : [],
            'destinations' => [
                $write + ['destination_id' => $destinations[0]['id'], 'status' => $dumpFailed ? 'success' : 'error'],
                $write + ['destination_id' => $destinations[1]['id'], 'status' => 'success'],
            ],
        ]));
        // A later task revision still points to both original locations.
        $this->db->exec('UPDATE tasks SET revision=2 WHERE agent_id=? AND id=?', [$agent, $task]);
        $inventory = [];
        foreach ($destinations as $dest) {
            $inventory[] = ['task_id' => $task, 'destination_id' => $dest['id'], 'kind' => $dest['kind'], 'path' => $dest['path'],
                'sets' => [
                    ['name' => 'Previous', 'type' => 'full', 'time' => gmdate('c', $previous), 'bytes' => 512,
                        'verify_ok' => true, 'verified_at' => gmdate('c', $previous + 20), 'incomplete' => false],
                    ['name' => 'Archive', 'type' => 'full', 'time' => gmdate('c', $start), 'bytes' => 4294967297,
                        'verify_ok' => true, 'verified_at' => gmdate('c', $start + 20)],
                ]];
        }
        $send = function () use ($reports, $agent, &$inventory): void {
            $reports->inventory($agent, new Input(['destinations' => $inventory]));
        };
        $check = function (array $failed, ?int $incomplete) use ($agent, $task, $destinations, $start, $previous): void {
            $coverage = (new StorageAnalytics($this->db, $this->now))->protection()["$agent/$task"];
            $storage = array_column($this->app->storage()->forAgent($agent), null, 'destination_id');
            $this->assertSame($failed, array_column($coverage, 'failed_writes'));
            foreach ($destinations as $i => $dest) {
                $set = $storage[$dest['id']]['sets'][0];
                $this->assertSame([1, $incomplete, $failed[$i]], [$set['verify_ok'], $set['incomplete'], (int) $set['write_failed']]);
                $this->assertSame(Time::db($failed[$i] ? $previous : $start), $coverage[$i]['verified_copy']);
            }
        };
        $failed = [1, (int) $dumpFailed];
        $send();
        $check($failed, null);
        // Simulate upgrading with both reports already present. Migration 030 adds an empty column.
        $this->assertSame(array_sum($failed), $this->db->exec('UPDATE storage_sets SET report_failed=NULL WHERE report_failed=1'));
        $this->assertNull($this->db->value('SELECT MAX(report_failed) FROM storage_sets'));
        $this->assertSame(1, $this->app->maintenance()->cleanup($this->now)['runs']);
        $this->assertSame(array_sum($failed), (int) $this->db->value('SELECT SUM(report_failed) FROM storage_sets'));
        $this->assertSame([], $this->db->column('SELECT run_id FROM run_destinations'));
        $check($failed, null);
        $send();
        $check($failed, null);
        $inventory[0]['sets'][1]['incomplete'] = $inventory[1]['sets'][1]['incomplete'] = false;
        $send();
        $check($failed, 0);

        // Replacing a set or moving a target with its UUID must release the old evidence.
        $inventory[0]['sets'][1]['bytes']++;
        $inventory[1]['path'] = '//other/archive';
        $this->db->exec("UPDATE tasks SET revision=3, data=JSON_SET(data,'$.destinations[1].path',?) WHERE agent_id=? AND id=?",
            [$inventory[1]['path'], $agent, $task]);
        $send();
        $check([0, 0], 0);
    }

    public function testCleanupDoesNotAssociateASimilarSetWithAnExpiredFailure(): void
    {
        $this->now = time();
        $this->app->settings()->set('history_months', '1');
        $dest = ['kind' => 'unc', 'id' => Crypto::uuid4(), 'path' => '//nas/archive'];
        $moved = ['id' => Crypto::uuid4()] + $dest;
        $task = $this->task('PC', 'UTC', '01:00', [$dest, $moved]);
        $start = $this->now - 45 * 86400;
        $run = $this->recordRun($task, [$dest, $moved], $start, 20, 'error');
        $this->db->exec("UPDATE run_destinations SET status='error', set_name='Archive', bytes=512 WHERE run_id=?", [$run]);
        $this->db->exec("UPDATE tasks SET revision=2, data=JSON_SET(data,'$.destinations[1].path','//other/archive')
            WHERE agent_id=? AND id=?", $task);
        $set = ['name' => 'Archive', 'time' => gmdate('c', $start), 'type' => 'full', 'bytes' => 512,
            'verified_at' => gmdate('c', $this->now), 'verify_ok' => true];
        $similar = [];
        foreach ([['name' => 'archive'], ['name' => 'Archive '], ['type' => 'incremental'],
            ['time' => gmdate('c', $start + 1)], ['bytes' => 513], ['bytes' => null]] as $change) {
            $similar[] = $change + $set;
        }
        // Even equal fields cannot identify an archive if its name, size or source location is unknown.
        foreach ([['', 512, 1], ['Unknown size', null, 1], ['Unknown revision', 512, null]] as [$name, $bytes, $revision]) {
            $at = $start + count($similar) * 60;
            $id = $this->recordRun($task, [$dest], $at, 20, 'error');
            $this->db->exec('UPDATE runs SET task_revision=? WHERE id=?', [$revision, $id]);
            $this->db->exec("UPDATE run_destinations SET status='error', set_name=?, bytes=? WHERE run_id=?", [$name, $bytes, $id]);
            $similar[] = ['name' => $name, 'bytes' => $bytes, 'time' => gmdate('c', $at)] + $set;
        }
        $target = ['task_id' => $task[1], 'destination_id' => $dest['id'], 'kind' => 'unc', 'path' => $dest['path']];
        $this->app->reports()->inventory($task[0], new Input(['destinations' => [
            ['sets' => $similar] + $target,
            ['sets' => [$set], 'destination_id' => $moved['id'], 'path' => '//other/archive'] + $target,
        ]]));
        // An identical archive on the same NAS can belong to a different task or machine.
        [$other] = $this->task('Peer', 'UTC', '01:00', [$dest]);
        foreach ([[$task[0], Crypto::uuid4()], [$other, $task[1]]] as [$agent, $taskId]) {
            $this->db->exec('INSERT INTO tasks (agent_id,id,revision,name,enabled,data,first_seen_at)
                SELECT ?,?,revision,name,enabled,data,first_seen_at FROM tasks WHERE agent_id=? AND id=?', [$agent, $taskId, ...$task]);
            $this->app->reports()->inventory($agent, new Input(['destinations' => [
                ['task_id' => $taskId, 'sets' => [$set]] + $target,
            ]]));
        }
        $this->assertSame(4, $this->app->maintenance()->cleanup($this->now)['runs']);
        $rows = [...$this->app->storage()->forAgent($task[0]), ...$this->app->storage()->forAgent($other)];
        $this->assertCount(count($similar) + 3, array_merge(...array_column($rows, 'sets')));
        $this->assertSame([0, 0, 0, 0], array_column($rows, 'failed_writes'));
    }

    public function testCleanupDoesNotMoveAFailureWhenTheTaskRevisionIsReused(): void
    {
        $this->now = time();
        $this->app->settings()->set('history_months', '1');
        $dest = ['kind' => 'unc', 'id' => Crypto::uuid4(), 'path' => '//old/archive'];
        $task = $this->task('PC', 'UTC', '01:00', [$dest]);
        $start = $this->now - 45 * 86400;
        $run = $this->recordRun($task, [$dest], $start, 20, 'error');
        $this->db->exec("UPDATE run_destinations SET status='error', set_name='Archive', bytes=512 WHERE run_id=?", [$run]);
        // task_versions still records the original location for revision 1. The current task reused that number.
        $this->db->exec("UPDATE tasks SET data=JSON_SET(data,'$.destinations[0].path','//new/archive')
            WHERE agent_id=? AND id=? AND revision=1", $task);
        $this->app->reports()->inventory($task[0], new Input(['destinations' => [[
            'task_id' => $task[1], 'task_revision' => 1, 'destination_id' => $dest['id'], 'kind' => 'unc', 'path' => '//new/archive',
            'sets' => [['name' => 'Archive', 'time' => gmdate('c', $start), 'type' => 'full', 'bytes' => 512,
                'verified_at' => gmdate('c', $this->now), 'verify_ok' => true]],
        ]]]));
        $this->assertSame(1, $this->app->maintenance()->cleanup($this->now)['runs']);
        $set = $this->app->storage()->forAgent($task[0])[0]['sets'][0];
        $this->assertSame([0, 1, null], [(int) $set['write_failed'], $set['verify_ok'], $set['incomplete']]);
        $coverage = (new StorageAnalytics($this->db, $this->now))->protection()[implode('/', $task)][0];
        $this->assertSame(Time::db($start), $coverage['verified_copy']);
        $this->assertTrue($coverage['unknown_composition']);
    }

    #[TestWith([true], 'inventory arrives before finish')]
    #[TestWith([false], 'finish arrives before inventory')]
    public function testBoardKeepsTheFailedDestinationUntilANewerSetIsReported(bool $inventoryFirst): void
    {
        $this->now = time();
        $this->app->settings()->set('history_months', '1');
        $dest = ['kind' => 'unc', 'id' => Crypto::uuid4(), 'path' => '//nas/archive'];
        [$agent, $task] = $this->task('PC', 'UTC', '01:00', [$dest], 'incremental');
        $reports = $this->app->reports();
        $start = $this->now - 45 * 86400;
        $begin = function (int $at) use ($reports, $agent, $task): array {
            $ids = ['task_id' => $task, 'run_id' => Crypto::uuid4()];
            $reports->start($agent, new Input($ids + ['task_revision' => 1, 'backup_type' => 'incremental',
                'trigger' => 'manual', 'started_at' => gmdate('c', $at)]));
            return $ids;
        };
        $set = ['name' => 'Archive', 'time' => gmdate('c', $start), 'type' => 'incremental', 'bytes' => 512,
            'verified_at' => gmdate('c', $start + 20), 'verify_ok' => true, 'incomplete' => false];
        $send = fn(array $sets) => $reports->inventory($agent, new Input(['destinations' => [[
            'task_id' => $task, 'task_revision' => 1, 'destination_id' => $dest['id'],
            'kind' => $dest['kind'], 'path' => $dest['path'], 'sets' => $sets,
        ]]]));
        $row = fn() => $this->app->board(now: $this->now)->tasks["$agent/$task"];
        $ids = $begin($start);
        if ($inventoryFirst) {
            $send([$set]);
            $this->assertNull($row()['copy_issues'] ?? null);
        }
        $reports->finish($agent, new Input($ids + [
            'status' => 'error', 'finished_at' => gmdate('c', $start + 20),
            'destinations' => [['destination_id' => $dest['id'], 'status' => 'error', 'set_name' => 'Archive', 'bytes' => 512]],
        ]));
        if (!$inventoryFirst) {
            $send([$set]);
        }
        $this->assertSame(1, $row()['copy_issues'] ?? null);
        $send([$set]);
        $this->assertSame(1, $row()['copy_issues'] ?? null);

        // A successful no-change run closes the incident but cannot repair the stored archive.
        $reports->finish($agent, new Input($begin($this->now - 300) + [
            'status' => 'success', 'finished_at' => gmdate('c', $this->now - 280),
            'destinations' => [['destination_id' => $dest['id'], 'status' => 'success', 'bytes' => 0]],
        ]));
        $current = $row();
        $this->assertSame(['success', 'warning', 1], [$current['last_run_status'], $current['status'], $current['copy_issues'] ?? null]);
        $this->assertSame(1, $this->app->maintenance()->cleanup($this->now)['runs']);
        $this->assertSame(1, $row()['copy_issues'] ?? null);
        $send([$set]);
        $this->assertSame(1, $row()['copy_issues'] ?? null);
        $send([$set, ['name' => 'New', 'time' => gmdate('c', $this->now - 60), 'verified_at' => gmdate('c', $this->now)] + $set]);
        $current = $row();
        $this->assertSame(['ok', null], [$current['status'], $current['copy_issues'] ?? null]);
        $this->assertSame(1, $this->app->storage()->forAgent($agent)[0]['failed_writes']);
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
            [json_encode(['verify' => ['every_runs' => 1], 'destinations' => [$dest]]), ...$machine]);
        foreach ([[$machine[0], $dest], [$linux[0], $mount]] as [$agent,$location]) {
            $this->db->exec("INSERT INTO storage_aliases VALUES (?,'Shared NAS')", [StorageLocation::identify($location, $agent, '')['key']]);
        }
        $analytics = new StorageAnalytics($this->db, $this->now);
        $this->assertSame(['Shared NAS'], array_values($analytics->groups));
        $this->assertNull($analytics->protection()[implode('/', $machine)][0]['success']);
        $history = $analytics->history($this->now - 86400);
        $this->assertSame(0, $history['unmapped']);
        $old = array_search('old', $analytics->groups, true);
        $this->assertArrayHasKey($run, $history['groups'][$old]);
        $slots = $analytics->forecast($this->now + 86400);
        $this->assertNull($slots[StorageLocation::aliasGroup('Shared NAS')][0]['end']);
    }
}
