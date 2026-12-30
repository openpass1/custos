<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\DashboardFleet;
use Custos\Http\Request;
use Custos\Http\Web\Controller\RunsController;
use Custos\Http\Web\View;
use Custos\Infra\Config;
use Custos\Infra\Crypto;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\TestCase;

final class RunDayTest extends TestCase
{
    private App $app;
    private string $agent;
    private string $task;

    protected function setUp(): void
    {
        $root = TestEnv::app($this)->root();
        $this->app = new App(Config::fromArray(['timezone' => 'Europe/Berlin'] + TestEnv::config(), $root));
        $this->app->useLanguage('en');
        $this->agent = $this->machine('Office');
        $this->task = Crypto::uuid4();
        $this->app->db()->exec(
            "INSERT INTO tasks (agent_id, id, revision, name, enabled, data, first_seen_at)
             VALUES (?, ?, 1, 'Docs <backup>', 1, '{}', '2026-01-01 00:00:00')",
            [$this->agent, $this->task]
        );
    }

    private function machine(string $name, string $status = 'approved'): string
    {
        $id = Crypto::uuid4();
        $this->app->db()->exec(
            "INSERT INTO agents (id, hostname, status, machine_guid, public_key, key_sha256, key_fingerprint, first_seen_at)
             VALUES (?, ?, ?, ?, '', ?, '', '2026-01-01 00:00:00')",
            [$id, $name, $status, $id, $id]
        );
        return $id;
    }

    private function addRun(string $at, string $status, ?string $agent = null): string
    {
        $id = Crypto::uuid4();
        $this->app->db()->exec(
            'INSERT INTO runs (id, agent_id, task_id, task_revision, started_at, finished_at, status, received_at)
             VALUES (?, ?, ?, 1, ?, ?, ?, ?)',
            [$id, $agent ?? $this->agent, $this->task, $at, $status === 'running' ? null : $at, $status, $at]
        );
        return $id;
    }

    private function controller(string $date, array $query = []): RunsController
    {
        $req = new Request('GET', '/panel/runs', basePath: '/panel', query: $query + ['from' => $date, 'to' => $date]);
        return new RunsController($this->app, $req, null, new View($this->app, $req, null));
    }

    public function testMissedOnlyDayShowsTheReasonAndLaterResolutionInsidePanelCalendarBoundaries(): void
    {
        // A 23-hour Sunday. A run just after local midnight resolves a miss but belongs to Monday.
        $run = $this->addRun('2026-03-29 22:00:00', 'warning');
        $this->app->db()->exec(
            "INSERT INTO expected_slots (agent_id, task_id, slot_at, result, closed_at, closed_by, closed_run_id) VALUES
             (?, ?, '2026-03-28 22:59:59', 'pending', NULL, NULL, NULL),
             (?, ?, '2026-03-28 23:00:00', 'missed', '2026-03-29 22:05:00', 'run', ?),
             (?, ?, '2026-03-29 21:59:59', 'missed_offline', NULL, NULL, NULL),
             (?, ?, '2026-03-29 22:00:00', 'pending', NULL, NULL, NULL)",
            [$this->agent, $this->task, $this->agent, $this->task, $run, $this->agent, $this->task, $this->agent, $this->task]
        );
        $html = $this->controller('2026-03-29', ['agent' => $this->agent])->index()->content();
        foreach (['/panel/#fleet-list', 'Europe/Berlin', '2 missed that day', '2026-03-29 00:00', '2026-03-29 23:59',
            'missed while online', 'missed while offline', 'Still open', '2026-03-30 00:05', 'run with warnings',
            'href="/panel/runs/' . $run . '"', 'No runs match', 'Docs &lt;backup&gt;'] as $text) {
            $this->assertStringContainsString($text, $html);
        }
        $this->assertStringNotContainsString('awaiting check', $html);
        $this->assertStringNotContainsString('2026-03-30 00:00', $html);
        $this->assertStringNotContainsString('runs.day.', $html);
    }

    public function testAttemptWithoutFinishUsesOnlyTheMatchingHeartbeatAndDoesNotChangeTheRecordedStatus(): void
    {
        // A 25-hour Sunday. Include the last hour after clocks go back.
        $id = $this->addRun('2026-10-24 22:00:00', 'running');
        $aborted = $this->addRun('2026-10-25 22:30:00', 'aborted');
        $next = $this->addRun('2026-10-25 23:00:00', 'success');
        $plan = str_repeat('A', 64);
        $db = $this->app->db();
        $db->exec('UPDATE tasks SET data = ?', [json_encode([
            'application' => ['kind' => 'wordpress', 'version' => 1, 'plan_id' => $plan],
        ])]);
        $db->exec("UPDATE agents SET edition = 'linux', application_version = 1, application_checks = ?", [json_encode([
            $this->task => [
                'task_id' => $this->task, 'task_revision' => 1, 'plan_id' => $plan, 'remote' => false,
                'readiness' => 'ready', 'destinations' => [],
                'last_attempt' => ['run_id' => $id, 'started_at' => '2026-10-24 22:00:00', 'status' => 'aborted'],
            ],
        ])]);
        $db->exec("INSERT INTO expected_slots (agent_id, task_id, slot_at, result, run_id)
            VALUES (?, ?, '2026-10-25 22:30:00', 'ok', ?)", [$this->agent, $this->task, $aborted]);
        $page = $this->controller('2026-10-25');
        $html = $page->index()->content();
        foreach ([$aborted, $id, 'start recorded', 'aborted', 'The agent reported', $this->app->lang()->get('status.no_finish')] as $text) {
            $this->assertStringContainsString($text, $html);
        }
        $this->assertStringNotContainsString($next, $html);
        $this->assertStringNotContainsString($plan, $html);
        $this->assertStringContainsString('The agent reported', $page->show($id)->content());
        $this->assertSame('running', $db->value('SELECT status FROM runs WHERE id = ?', [$id]));
        $otherId = $this->addRun('2026-10-25 01:00:00', 'running');
        $this->assertStringNotContainsString('The agent reported', $page->show($otherId)->content());
        $db->exec('UPDATE tasks SET revision = 2');
        $this->assertStringNotContainsString('The agent reported', $page->index()->content());
    }

    public function testTaskFilterCannotLinkAResolutionFromAnotherMachineOrAnExpiredRun(): void
    {
        $another = $this->machine('Other');
        $foreign = $this->addRun('2026-12-28 11:00:00', 'success', $another);
        $expired = Crypto::uuid4();
        $this->app->db()->exec(
            "INSERT INTO expected_slots (agent_id, task_id, slot_at, result, closed_at, closed_by, closed_run_id) VALUES
             (?, ?, '2026-12-28 07:00:00', 'missed', '2026-12-28 09:00:00', 'task_disabled', NULL),
             (?, ?, '2026-12-28 08:00:00', 'missed_offline', '2026-12-28 09:00:00', 'catch_up', ?),
             (?, ?, '2026-12-28 09:00:00', 'missed', '2026-12-28 11:00:00', 'run', ?),
             (?, ?, '2026-12-28 10:00:00', 'pending', NULL, NULL, NULL)",
            [$this->agent, $this->task, $this->agent, $this->task, $expired, $this->agent, $this->task, $foreign, $this->agent, Crypto::uuid4()]
        );
        $page = $this->controller('2026-12-28', ['agent' => $this->agent, 'task' => $this->task]);
        $html = $page->index()->content();
        $this->assertStringContainsString('task disabled', $html);
        $this->assertStringContainsString('catch-up run', $html);
        $this->assertStringNotContainsString('awaiting check', $html);
        $this->assertStringNotContainsString($foreign, $html);
        $this->assertStringNotContainsString($expired, $html);
    }

    public function testCalendarGroupTotalsUseExactlyTheMachinesOfTheJournal(): void
    {
        $other = $this->machine('Accounting');
        $group = $this->app->groups()->create('West <region>');
        $this->app->agents()->setGroup($this->agent, $group);
        $this->app->db()->exec("INSERT INTO expected_slots (agent_id, task_id, slot_at, result)
            VALUES (?, ?, '2026-12-27 08:00:00', 'missed'), (?, ?, '2026-12-28 08:00:00', 'missed_offline')",
            [$this->agent, $this->task, $other, $this->task]);
        for ($i = 1; $i <= 3; $i++) {
            $this->addRun('2026-12-28 10:00:0' . $i, 'error');
        }
        $this->addRun('2026-12-28 12:00:00', 'success');
        $now = strtotime('2026-12-28 15:00:00 UTC');
        $fleet = new DashboardFleet($this->app->board(null, $now));
        $heatmap = $this->app->analytics()->heatmap($now, 'Europe/Berlin');
        $groupTotals = $fleet->totals($heatmap);
        $this->assertSame([$other, $this->agent], array_keys($fleet->machines));
        $this->assertSame('error', $groupTotals[$group]['2026-12-28']['worst']);
        $this->assertSame(3, $groupTotals[$group]['2026-12-28']['counts']['error']);
        $this->assertSame('missed_offline', $groupTotals['none']['2026-12-28']['worst']);
        $this->assertArrayNotHasKey('missed_offline', $groupTotals[$group]['2026-12-28']['counts']);
        $view = new View($this->app, new Request('GET', '/'), null);
        $html = $view->partial('dashboard/_attention', compact('fleet', 'heatmap', 'groupTotals') + ['revision' => 'example']);
        $this->assertStringContainsString('West &lt;region&gt;', $html);
        $this->assertStringContainsString('data-failures="' . str_repeat('0', 28) . '11"', $html);
        $this->assertStringContainsString('data-fleet-id="none" data-failures="' . str_repeat('0', 30) . '"', $html);
        $this->assertStringContainsString('from=2026-12-28&amp;to=2026-12-28&amp;fleet=1&amp;fleet_group=' . $group, $html);
    }

    public function testExpectedPaginationPreservesScopeAndDoesNotUseTheRunStatusFilter(): void
    {
        $other = $this->machine('Retired', 'disabled');
        $ungrouped = $this->machine('Lab');
        $group = $this->app->groups()->create('West <region>');
        $this->app->agents()->setGroup($this->agent, $group);
        $this->app->agents()->setGroup($other, $group);
        $hidden = $this->addRun('2026-12-28 10:00:00', 'success', $other);
        $unrelated = $this->addRun('2026-12-28 11:00:00', 'success', $ungrouped);
        $visible = $this->addRun('2026-12-28 10:00:00', 'success');
        $db = $this->app->db();
        $db->exec("INSERT INTO expected_slots (agent_id, task_id, slot_at, result)
            VALUES (?, ?, '2026-12-28 11:00:00', 'missed_offline'), (?, ?, '2026-12-28 11:00:00', 'pending')",
            [$other, $this->task, $ungrouped, $this->task]);
        for ($i = 0; $i <= RunsController::PER_PAGE; $i++) {
            $db->exec("INSERT INTO expected_slots (agent_id, task_id, slot_at, result) VALUES (?, ?, ?, 'missed')",
                [$this->agent, $this->task, sprintf('2026-12-28 10:%02d:00', $i)]);
        }
        $query = ['fleet' => '1', 'fleet_group' => (string) $group, 'status' => 'success'];
        $controller = $this->controller('2026-12-28', $query);
        $html = $controller->index()->content();
        $this->assertStringContainsString('fleet_group=' . $group . '&amp;page=1&amp;slots_page=2#expected', $html);
        $this->assertStringContainsString('name="fleet_group" value="' . $group . '"', $html);
        $this->assertStringContainsString('West &lt;region&gt;', $html);
        $this->assertStringContainsString('51 missed that day', $html);
        $this->assertStringContainsString($visible, $html);
        $csv = $controller->export()->content();
        $this->assertStringContainsString($visible, $csv);
        $this->assertStringNotContainsString($hidden, $html . $csv);
        $this->assertStringNotContainsString($unrelated, $html . $csv);
        $this->assertStringNotContainsString('awaiting check', $html);
        $this->assertStringNotContainsString('Retired', $html);
        $second = $this->controller('2026-12-28', $query + ['slots_page' => '2'])->index()->content();
        $this->assertSame(1, substr_count($second, 'missed while online'));
        $this->assertStringContainsString($visible, $second);
        $this->assertStringNotContainsString('missed while offline', $second);
        $none = $this->controller('2026-12-28', ['fleet_group' => 'none'] + $query)->index()->content();
        $this->assertStringContainsString('No group', $none);
        $this->assertStringContainsString('awaiting check', $none);
        $this->assertStringContainsString($unrelated, $none);
        $this->assertStringNotContainsString($visible, $none);
        $all = $this->controller('2026-12-28', ['fleet' => '1'])->index()->content();
        $this->assertStringContainsString($visible, $all);
        $this->assertStringContainsString($unrelated, $all);
        $this->assertStringNotContainsString($hidden, $all);
        $range = $this->controller('2026-12-28', ['to' => '2026-12-29'])->index()->content();
        $this->assertStringNotContainsString('id="expected"', $range);
        $this->assertStringContainsString($hidden, $range);
    }
}
