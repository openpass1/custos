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

    public function testUpgradeAfterRollbackReconcilesRetainedReportsWithTheRestoredTaskSummary(): void
    {
        $db = TestEnv::emptyDatabase($this);
        $migrator = new Migrator($db, dirname(__DIR__, 2) . '/migrations');
        $migrator->migrate(function (string $file) use ($db): void {
            if ($file !== '028_inventory_completeness.sql') {
                return;
            }
            $this->seedOldTasks($db);
            // Rollback restored tasks from the backup, but runs kept reports received after the upgrade.
            $db->exec("INSERT INTO tasks (agent_id, id, revision, name, enabled, data, first_seen_at)
                       VALUES ('agent', 'first', 1, 'First', 1, '{}', '2026-01-01 00:00:00')");
            $db->exec("UPDATE tasks SET last_success_at = '2026-01-01 05:00:00', anomaly = 1 WHERE id = 'pruned'");
            $db->exec("INSERT INTO runs (id, agent_id, task_id, status, started_at, finished_at, received_at, bytes_written, anomaly) VALUES
                       ('z-success', 'agent', 'kept', 'success', '2026-03-04 01:00:00', '2026-03-04 01:01:00', '2026-03-04 01:02:00', 1024, NULL),
                       ('a-warning', 'agent', 'kept', 'warning', '2026-03-04 01:00:00', '2026-03-04 01:01:00', '2026-03-04 01:02:00', 2048, NULL),
                       ('b-warning', 'agent', 'kept', 'warning', '2026-03-04 01:00:00', '2026-03-04 01:01:00', '2026-03-04 01:02:00', 4096, '{}'),
                       ('new-error', 'agent', 'kept', 'error', '2026-03-05 01:00:00', '2026-03-05 01:03:00', '2026-03-05 01:04:00', 17, NULL),
                       ('new-abort', 'agent', 'kept', 'aborted', '2026-03-06 01:00:00', '2026-03-06 01:05:00', '2026-03-06 01:06:00', 8589934593, NULL),
                       ('unfinished', 'agent', 'kept', 'running', '2026-03-07 01:00:00', NULL, '2026-03-07 01:00:00', NULL, NULL),
                       ('first-copy', 'agent', 'first', 'success', '2026-03-08 01:00:00', '2026-03-08 01:01:00', '2026-03-08 01:02:00', 512, NULL),
                       ('old-copy', 'agent', 'pruned', 'success', '2026-01-01 01:00:00', '2026-01-01 01:01:00', '2026-03-09 01:00:00', 256, NULL),
                       ('tied-copy', 'agent', 'pruned', 'success', '2026-01-01 05:00:00', '2026-01-01 05:01:00', '2026-03-09 01:00:00', 256, NULL),
                       ('tied-error', 'agent', 'pruned', 'error', '2026-01-03 01:00:00', '2026-01-03 01:01:00', '2026-03-09 01:00:00', 32, NULL)");
        });

        // Check the migration itself before any new A.5 can refresh the summary.
        $tasks = new Tasks($db);
        $kept = $tasks->find('agent', 'kept');
        self::assertTrue((bool) $kept['last_run_available']);
        self::assertSame(['new-abort', 'aborted', 8589934593, '2026-03-06 01:00:00', '2026-03-06 01:05:00', '2026-03-06 01:06:00'],
            [$kept['last_run_id'], $kept['last_run_status'], $kept['last_bytes_written'],
                $kept['last_run_at'], $kept['last_run_finished_at'], $kept['last_run_received_at']]);
        self::assertSame(['new-error', 'error', '2026-03-05 01:00:00', '2026-03-05 01:03:00', '2026-03-05 01:04:00'],
            [$kept['last_result_run_id'], $kept['last_result'], $kept['last_result_at'], $kept['last_result_finished_at'], $kept['last_result_received_at']]);
        self::assertSame(['b-warning', 'warning', 1, '2026-03-04 01:00:00', '2026-03-04 01:01:00', '2026-03-04 01:02:00'],
            [$kept['last_success_run_id'], $kept['last_success_status'], $kept['anomaly'],
                $kept['last_success_at'], $kept['last_success_finished_at'], $kept['last_success_received_at']]);

        $first = $tasks->find('agent', 'first');
        self::assertSame(['first-copy', 'first-copy', 'first-copy', 512],
            [$first['last_run_id'], $first['last_result_run_id'], $first['last_success_run_id'], $first['last_bytes_written']]);

        // A late arrival with an equal start cannot supersede a pruned report with unknown finish time.
        $pruned = $tasks->find('agent', 'pruned');
        self::assertFalse((bool) $pruned['last_run_available']);
        self::assertSame(['abort-old', 'aborted', null, 'error-old', 'error', '2026-01-01 05:00:00', 1],
            [$pruned['last_run_id'], $pruned['last_run_status'], $pruned['last_bytes_written'],
                $pruned['last_result_run_id'], $pruned['last_result'], $pruned['last_success_at'], $pruned['anomaly']]);
        self::assertNull($pruned['last_success_run_id']);
        foreach ([$kept, $first, $pruned] as $row) {
            $tasks->refreshRunCache('agent', $row['id']);
            self::assertSame($row, $tasks->find('agent', $row['id']));
        }
    }

    public function testRetainedAbortCanBeSupersededByALaterFinishWithTheSameStart(): void
    {
        $db = TestEnv::emptyDatabase($this);
        $migrator = new Migrator($db, dirname(__DIR__, 2) . '/migrations');
        $migrator->migrate(function (string $file) use ($db): void {
            if ($file !== '028_inventory_completeness.sql') {
                return;
            }
            $this->seedOldTasks($db);
            $db->exec("INSERT INTO runs (id, agent_id, task_id, status, started_at, finished_at, received_at) VALUES
                       ('abort-old', 'agent', 'pruned', 'aborted', '2026-01-03 01:00:00', '2026-01-03 01:01:00', '2026-01-03 01:02:00'),
                       ('recovered', 'agent', 'pruned', 'success', '2026-01-03 01:00:00', '2026-01-03 01:02:00', '2026-01-03 01:03:00')");
        });
        $tasks = new Tasks($db);
        $row = $tasks->find('agent', 'pruned');
        self::assertSame(['recovered', 'recovered', 'success', 'recovered'],
            [$row['last_run_id'], $row['last_result_run_id'], $row['last_result'], $row['last_success_run_id']]);
        $tasks->refreshRunCache('agent', 'pruned');
        self::assertSame($row, $tasks->find('agent', 'pruned'));
    }

    public function testKnownAnomalyDoesNotHideANewerCleanCopyAtTheSameStart(): void
    {
        $db = TestEnv::emptyDatabase($this);
        $migrator = new Migrator($db, dirname(__DIR__, 2) . '/migrations');
        $migrator->migrate(function (string $file) use ($db): void {
            if ($file !== '028_inventory_completeness.sql') {
                return;
            }
            $this->seedOldTasks($db);
            // Both copies are still available. Their finish times tell us which one is newer.
            $db->exec("UPDATE tasks SET anomaly = 1 WHERE id = 'kept'");
            $db->exec("UPDATE runs SET anomaly = '{}' WHERE id = 'previous'");
            $db->exec("INSERT INTO runs (id, agent_id, task_id, status, started_at, finished_at, received_at, bytes_written)
                       VALUES ('clean', 'agent', 'kept', 'success', '2026-03-01 02:00:00', '2026-03-01 05:00:00', '2026-03-01 05:01:00', 512)");
        });
        $tasks = new Tasks($db);
        $row = $tasks->find('agent', 'kept');
        self::assertSame(['abort', 'error', 'clean', 'success', 0],
            [$row['last_run_id'], $row['last_result_run_id'], $row['last_success_run_id'], $row['last_success_status'], $row['anomaly']]);
        $tasks->refreshRunCache('agent', 'kept');
        self::assertSame($row, $tasks->find('agent', 'kept'));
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
