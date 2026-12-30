<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\Domain\Tasks;
use Custos\Infra\Db;
use Custos\Infra\DbSnapshot;
use Custos\Infra\Migrator;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\TestCase;

final class ReportSummaryMigrationTest extends TestCase
{
    public function testUpgradeBackfillsAvailableReportsAndKeepsPrunedErrorsUntilANewerSuccess(): void
    {
        $db = TestEnv::emptyDatabase($this);
        $sql = file_get_contents(dirname(__DIR__, 2) . '/migrations/029_task_report_summary.sql');
        self::assertSame(['tasks'], DbSnapshot::touchedTables(Migrator::statements($sql)));
        $migrator = new Migrator($db, dirname(__DIR__, 2) . '/migrations');
        $migrator->migrate(function (string $file) use ($db): void {
            if ($file === '028_inventory_completeness.sql') {
                $this->seedOldTasks($db);
            }
        });

        $tasks = new Tasks($db);
        $kept = $tasks->find('agent', 'kept');
        self::assertTrue((bool) $kept['last_run_available']);
        self::assertSame(4294967297, $kept['last_bytes_written']);
        self::assertSame(['2026-03-03 01:00:00', '2026-03-03 01:01:00', '2026-03-03 01:02:00'],
            [$kept['last_run_at'], $kept['last_run_finished_at'], $kept['last_run_received_at']]);
        self::assertSame(['2026-03-02 01:00:00', '2026-03-02 01:03:00', '2026-03-02 01:04:00'],
            [$kept['last_result_at'], $kept['last_result_finished_at'], $kept['last_result_received_at']]);
        self::assertSame(['warning', 'previous', '2026-03-01 04:10:00', '2026-03-01 02:00:00'],
            [$kept['last_success_status'], $kept['last_success_run_id'], $kept['last_success_finished_at'], $kept['last_success_received_at']]);

        $pruned = $tasks->find('agent', 'pruned');
        self::assertFalse((bool) $pruned['last_run_available']);
        self::assertSame(['abort-old', 'aborted', '2026-01-03 01:00:00', 'error-old', 'error'],
            [$pruned['last_run_id'], $pruned['last_run_status'], $pruned['last_run_at'],
                $pruned['last_result_run_id'], $pruned['last_result']]);
        self::assertNull($pruned['last_bytes_written']);
        self::assertNull($pruned['last_run_finished_at']);
        self::assertNull($pruned['last_run_received_at']);
        self::assertNull($pruned['last_result_finished_at']);
        self::assertNull($pruned['last_result_received_at']);

        // The error's start time was lost. Only a success newer than the abort can safely replace it.
        $success = "INSERT INTO runs (id, agent_id, task_id, status, started_at, finished_at, received_at, bytes_written)
                    VALUES (?, 'agent', 'pruned', 'success', ?, ?, '2026-03-05 00:00:00', 512)";
        $db->exec($success, ['late', '2026-01-02 01:00:00', '2026-01-02 01:01:00']);
        $tasks->refreshRunCache('agent', 'pruned');
        $late = $tasks->find('agent', 'pruned');
        self::assertSame(['abort-old', 'error-old', 'error', null],
            [$late['last_run_id'], $late['last_result_run_id'], $late['last_result'], $late['last_bytes_written']]);

        $db->exec($success, ['tied', '2026-01-03 01:00:00', '2026-01-03 01:00:15']);
        $tasks->refreshRunCache('agent', 'pruned');
        $tied = $tasks->find('agent', 'pruned');
        self::assertSame(['abort-old', 'error-old', 'error', null],
            [$tied['last_run_id'], $tied['last_result_run_id'], $tied['last_result'], $tied['last_bytes_written']]);

        $db->exec($success, ['new', '2026-01-04 01:00:00', '2026-01-04 01:01:00']);
        $tasks->refreshRunCache('agent', 'pruned');
        $new = $tasks->find('agent', 'pruned');
        self::assertSame(['new', 'new', 'success', 512],
            [$new['last_run_id'], $new['last_result_run_id'], $new['last_result'], $new['last_bytes_written']]);
    }

    private function seedOldTasks(Db $db): void
    {
        $db->exec("INSERT INTO agents (id, hostname, machine_guid, public_key, key_sha256, key_fingerprint, first_seen_at)
                   VALUES ('agent', 'host', 'guid', 'key', 'sha', 'fp', '2026-01-01 00:00:00')");
        $db->exec("INSERT INTO tasks (agent_id, id, revision, name, enabled, data, first_seen_at,
                       last_run_id, last_run_status, last_run_at, last_result_run_id, last_result) VALUES
                   ('agent', 'kept', 1, 'Kept', 1, '{}', '2026-01-01 00:00:00',
                       'abort', 'aborted', '2026-03-03 01:00:00', 'error', 'error'),
                   ('agent', 'pruned', 1, 'Pruned', 1, '{}', '2026-01-01 00:00:00',
                       'abort-old', 'aborted', '2026-01-03 01:00:00', 'error-old', 'error')");
        $db->exec("UPDATE tasks SET last_success_at = '2026-03-01 02:00:00' WHERE id = 'kept'");
        $db->exec("INSERT INTO runs (id, agent_id, task_id, status, started_at, finished_at, received_at, bytes_written) VALUES
                   ('earlier', 'agent', 'kept', 'success', '2026-03-01 02:00:00', '2026-03-01 03:30:00', '2026-03-01 02:00:00', 512),
                   ('previous', 'agent', 'kept', 'warning', '2026-03-01 02:00:00', '2026-03-01 04:10:00', '2026-03-01 02:00:00', 768),
                   ('error', 'agent', 'kept', 'error', '2026-03-02 01:00:00', '2026-03-02 01:03:00', '2026-03-02 01:04:00', 17),
                   ('abort', 'agent', 'kept', 'aborted', '2026-03-03 01:00:00', '2026-03-03 01:01:00', '2026-03-03 01:02:00', 4294967297)");
    }
}
