<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\App;
use Custos\Domain\ApplicationTasks;
use Custos\Domain\Commands;
use Custos\Domain\Schedule;
use Custos\Domain\ScheduleHistory;
use Custos\Domain\StorageAnalytics;
use Custos\Domain\StoragePlanner;
use Custos\Domain\TaskEdits;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use Custos\Infra\Crypto;
use Custos\Infra\Db;
use Custos\Infra\Time;
use DateTimeZone;

final class StoragePlanningController extends Controller
{
    public static function window(App $app): array
    {
        $from = $app->settings()->get('analytics_start');
        $to = $app->settings()->get('analytics_deadline');
        return StoragePlanner::validTime($from) && StoragePlanner::validTime($to) ? [$from, $to] : ['23:00', '07:00'];
    }

    /** Active edits and acknowledged schedules whose new revision has not been reported yet. */
    public static function pending(Db $db, array $exclude = []): array
    {
        $rows = $db->all("SELECT c.agent_id,c.task_id FROM commands c JOIN tasks t ON t.agent_id=c.agent_id AND t.id=c.task_id
            WHERE ((c.kind IN ('task.upsert','task.schedule','task.delete','task.enable','task.disable')
                AND c.status IN ('queued','delivered') AND c.expires_at>?)
            OR (c.kind IN ('task.schedule','task.upsert') AND c.status='done'
                AND t.revision<=CAST(JSON_UNQUOTE(JSON_EXTRACT(c.payload,'$.base_revision')) AS UNSIGNED)))"
            . ($exclude ? ' AND c.id NOT IN (' . implode(',', array_fill(0, count($exclude), '?')) . ')' : ''),
            [Time::now(), ...$exclude]);
        return array_fill_keys(array_map(fn($row) => $row['agent_id'] . '/' . $row['task_id'], $rows), true);
    }

    public function preview(): Response
    {
        return $this->process(false);
    }

    public function apply(): Response
    {
        return $this->process(true);
    }

    private function process(bool $apply): Response
    {
        $group = $this->post('group');
        $from = $this->post('from');
        $to = $this->post('to');
        $draft = json_decode($this->post('draft'), true);
        $targets = json_decode($this->post('targets'), true);
        if (!StoragePlanner::validTime($from) || !StoragePlanner::validTime($to)
            || !is_array($draft) || !is_array($targets) || !array_is_list($targets)) {
            return $this->error('invalid', 422);
        }

        $db = $this->app->db();
        $analytics = new StorageAnalytics($db, time());
        if ($group !== StorageAnalytics::ALL && !isset($analytics->groups[$group])) {
            return $this->error('invalid', 422);
        }
        $pending = self::pending($db);
        $changes = [];
        foreach ($draft as $key => $edit) {
            $task = $analytics->tasks[$key] ?? null;
            $times = $edit['times'] ?? null;
            if (!$this->belongs($task, $group) || isset($pending[$key]) || $task['revision'] !== ($edit['revision'] ?? null)) {
                return $this->error('stale', 409);
            }
            $old = $task['schedule']['times'];
            if (!is_array($times) || !array_is_list($times) || count($times) !== count($old)
                || count(array_filter($times, StoragePlanner::validTime(...))) !== count($times)
                || count(array_unique($times)) !== count($times)) {
                return $this->error('invalid', 422);
            }
            if ($times !== $old && array_diff($times, $old) !== []) {
                $changes[$key] = $times;
            }
        }

        $slots = [];
        foreach ($targets as $target) {
            $key = $target['key'] ?? null;
            $index = $target['index'] ?? null;
            $task = is_string($key) ? ($analytics->tasks[$key] ?? null) : null;
            if (!$this->belongs($task, $group) || isset($pending[$key]) || $task['revision'] !== ($target['revision'] ?? null)
                || !is_int($index) || !isset($task['schedule']['times'][$index])) {
                return $this->error('stale', 409);
            }
            $slots[$key . '@' . $index] = [$key, $index];
        }
        $planner = $analytics->planner(new DateTimeZone($this->app->config->timezone()), $from, $to);
        if (!$apply && $slots) {
            return Response::json(200, $planner->fit($changes, array_values($slots)));
        }
        $issues = $planner->validate($changes);
        if (!$apply || $issues) {
            return Response::json($apply ? 409 : 200, ['issues' => (object) $issues, 'changes' => (object) $changes]);
        }
        if (!$changes) {
            return $this->error('invalid', 422);
        }

        ksort($changes);
        $user = $this->user();
        $batch = Crypto::uuid4();
        $agents = array_unique(array_map(fn($key) => $analytics->tasks[$key]['agent'], array_keys($changes)));
        $scope = count($agents) === 1 ? reset($agents) : 'bulk';
        $record = $db->transaction(function () use ($db, $changes, $analytics, $user, $batch, $scope) {
            $history = new ScheduleHistory($db);
            $versions = $history->lock($scope);
            foreach ($changes as $key => $_) {
                $task = $analytics->tasks[$key];
                $current = $db->one('SELECT t.revision,t.data,t.enabled,t.deleted,a.status,a.schedule_edit,a.allow_remote_edit
                    FROM tasks t JOIN agents a ON a.id=t.agent_id WHERE t.agent_id=? AND t.id=? FOR UPDATE', [$task['agent'], $task['id']]);
                if ($current === null || ApplicationTasks::protectedTask($current) || (int) $current['revision'] !== $task['revision'] || !$current['enabled'] || $current['deleted']
                    || $current['status'] !== 'approved' || !$current['schedule_edit']
                    || TaskEdits::remoteEditOff($current)) {
                    return null;
                }
            }
            if (array_intersect_key(self::pending($db), $changes)) {
                return null;
            }
            $entries = [];
            foreach ($changes as $key => $times) {
                $task = $analytics->tasks[$key];
                $old = $task['schedule']['times'];
                $entries[$key] = [
                    'id' => $this->queue($task['agent'], $task['id'], $task['revision'], $times, $user),
                    'agent' => $task['agent'], 'task' => $task['id'], 'revision' => $task['revision'],
                    'old' => $old, 'new' => $times, 'machine' => $task['machine'],
                    'rule' => array_diff_key($task['schedule'], ['times' => true]), 'caption' => $task['machine'] . ' · ' . $task['name'],
                ];
                $this->audit('analytics.schedule.apply', 'agent', $task['agent'], ['batch' => $batch, 'task' => $task['name'], 'old' => $old, 'new' => $times]);
            }
            $record = ['id' => $batch, 'scope' => $scope, 'created' => Time::now(), 'author' => $user['login'], 'entries' => $entries];
            $history->save($scope, [$batch => $record] + $versions);
            return $record;
        });
        if ($record === null) {
            return $this->error('stale', 409);
        }
        $_SESSION['analytics_schedule'] = $record;
        return $this->status();
    }

    public function undo(): Response
    {
        $batch = $_SESSION['analytics_schedule'] ?? null;
        if ($batch === null || $batch['id'] !== $this->post('batch')) {
            return $this->error('stale', 409);
        }
        try {
            $_SESSION['analytics_schedule'] = $this->restoreBatch($batch['scope'] ?? '', $batch['id'], null, $batch);
        } catch (\DomainException) {
            return $this->error('stale', 409);
        }
        return $this->status();
    }

    public function restore(): Response
    {
        try {
            $_SESSION['analytics_schedule'] = $this->restoreBatch($this->post('scope'), $this->post('batch'), $this->post('revision'));
            $this->session->flash('info', $this->t('analytics.history.accepted'));
        } catch (\DomainException) {
            $this->session->flash('error', $this->t('analytics.history.conflict'));
        }
        return $this->redirect('/analytics', ['view' => 'settings']);
    }

    /** The immediate Undo can also withdraw in-flight edits. Historical restores use the revisions reviewed in Settings. */
    private function restoreBatch(string $scope, string $id, ?string $token, ?array $sessionBatch = null): array
    {
        $db = $this->app->db();
        $user = $this->user();
        return $db->transaction(function () use ($db, $scope, $id, $token, $sessionBatch, $user) {
            $history = new ScheduleHistory($db);
            // Old sessions and batches rotated out of history still support the immediate Undo.
            $versions = $scope === '' ? [] : $history->batches($scope, true);
            $batch = $versions[$id] ?? $sessionBatch ?? throw new \DomainException();
            if ($token === null && !empty($batch['undone'])) {
                return $batch;
            }
            $locked = [];
            foreach ($batch['entries'] as $key => $entry) {
                $locked[$key] = $db->one('SELECT t.revision,t.data,t.enabled,t.deleted,a.status,a.allow_remote_edit,a.schedule_edit
                    FROM tasks t JOIN agents a ON a.id=t.agent_id WHERE t.agent_id=? AND t.id=? FOR UPDATE', [$entry['agent'], $entry['task']]);
            }
            $revisions = array_map(fn($task) => (int) ($task['revision'] ?? 0), $locked);
            if ($token !== null && !hash_equals(ScheduleHistory::revisionToken($revisions), $token)) {
                throw new \DomainException();
            }
            $pending = self::pending($db, array_values(array_column($batch['entries'], 'id')));
            foreach ($batch['entries'] as $key => $entry) {
                $batch['entries'][$key] = $this->restoreEntry($entry, $locked[$key], isset($pending[$key]), $token === null, $user);
                $this->audit('analytics.schedule.undo', 'agent', $entry['agent'], ['batch' => $id, 'task' => $entry['caption']]);
            }
            $batch['undone'] = true;
            if (isset($versions[$id])) {
                $versions[$id] = $batch;
                $history->save($scope, $versions);
            }
            return $batch;
        });
    }

    private function restoreEntry(array $entry, ?array $task, bool $pending, bool $immediate, array $user): array
    {
        $db = $this->app->db();
        $original = $db->one('SELECT status,delivered_at FROM commands WHERE id=? AND agent_id=? FOR UPDATE', [$entry['id'], $entry['agent']]);
        $state = $original['status'] ?? '';
        if ($state === 'queued') {
            \Custos\Domain\Workspace::ordinary($db, $entry['agent'], (int) $user['id'], true);
            $this->app->commands()->cancel($entry['agent'], $entry['id']);
            return $entry;
        }
        $revision = (int) ($task['revision'] ?? 0);
        if (isset($entry['undo'])) {
            $inverse = $db->one('SELECT status,expires_at FROM commands WHERE id=? FOR UPDATE', [$entry['undo']]);
            if ($inverse && ((in_array($inverse['status'], ['queued', 'delivered'], true) && $inverse['expires_at'] > Time::now())
                || ($inverse['status'] === 'done' && $revision < ($entry['undo_revision'] ?? $entry['revision'] + 2)))) {
                return $entry;
            }
        }
        if ($task === null || $task['deleted'] || $pending || ApplicationTasks::protectedTask($task)) {
            throw new \DomainException();
        }
        $schedule = json_decode($task['data'], true)['schedule'] ?? [];
        $originalRevision = $entry['revision'] + 1;
        $matchesOriginal = $revision === $originalRevision && ($schedule['times'] ?? null) === $entry['new'];
        $awaiting = ($original['delivered_at'] ?? null) !== null && in_array($state, ['delivered', 'done', 'expired'], true)
            && ($revision === $entry['revision'] || ($state !== 'done' && $matchesOriginal));
        if (!$awaiting && ($schedule['times'] ?? null) === $entry['old']) {
            $entry['unchanged'] = true;
            unset($entry['undo'], $entry['undo_revision']);
            return $entry;
        }
        if (!$task['enabled'] || $task['status'] !== 'approved' || !$task['schedule_edit'] || TaskEdits::remoteEditOff($task)
            || !Schedule::hasSlots($schedule) || count($schedule['times']) !== count($entry['old'])
            || (isset($entry['rule']) && array_diff_key($schedule, ['times' => true]) != $entry['rule'])
            || ($immediate && !$awaiting && ($state !== 'done' || !$matchesOriginal))) {
            throw new \DomainException();
        }
        $base = $awaiting ? $originalRevision : $revision;
        unset($entry['unchanged']);
        $entry['undo'] = $this->queue($entry['agent'], $entry['task'], $base, $entry['old'], $user);
        $entry['undo_revision'] = $base + 1;
        if ($awaiting) {
            $db->exec('UPDATE commands SET schedule_after=? WHERE id=?', [$entry['id'], $entry['undo']]);
        }
        return $entry;
    }

    public function status(): Response
    {
        $batch = $_SESSION['analytics_schedule'] ?? null;
        if ($batch === null) {
            return Response::json(200, ['batch' => null]);
        }
        if (isset($batch['scope'])) {
            $versions = (new ScheduleHistory($this->app->db()))->batches($batch['scope']);
            $batch = $versions[$batch['id']] ?? $batch;
        }
        $ids = array_column($batch['entries'], 'id');
        $ids = array_merge($ids, array_column($batch['entries'], 'undo'));
        $marks = implode(',', array_fill(0, count($ids), '?'));
        $rows = $this->app->db()->all("SELECT c.id,c.status,c.result_message,c.expires_at,c.agent_id,t.revision
            FROM commands c LEFT JOIN tasks t ON t.agent_id=c.agent_id AND t.id=c.task_id WHERE c.id IN ($marks)", $ids);
        $commands = array_column($rows, null, 'id');
        $entries = [];
        foreach ($batch['entries'] as $key => $entry) {
            $command = $commands[$entry['undo'] ?? $entry['id']] ?? null;
            $original = $commands[$entry['id']] ?? null;
            $state = ($command['agent_id'] ?? null) === $entry['agent'] ? $command['status'] : 'expired';
            if (in_array($state, ['queued', 'delivered'], true) && Time::unix($command['expires_at']) <= time()) {
                $state = 'expired';
            }
            if (isset($entry['undo']) && !isset($entry['undo_revision']) && in_array($original['status'] ?? '', ['failed', 'rejected', 'cancelled'], true)) {
                $state = 'cancelled';
            }
            $expected = $entry['undo_revision'] ?? ($entry['revision'] + (isset($entry['undo']) ? 2 : 1));
            if (!empty($entry['unchanged'])) {
                $state = 'done';
            }
            $entries[$key] = [
                'caption' => $entry['caption'], 'state' => $state,
                'message' => $command['result_message'] ?? null,
                'times' => empty($batch['undone']) ? $entry['new'] : $entry['old'],
                'revision' => $expected,
                'observed' => (int) ($command['revision'] ?? 0) >= $expected,
                'current_revision' => (int) ($command['revision'] ?? 0),
                'applied' => $state === 'done' && (empty($batch['undone']) || isset($entry['undo'])),
            ];
        }
        return Response::json(200, ['batch' => $batch['id'], 'undone' => !empty($batch['undone']), 'entries' => (object) $entries]);
    }

    private function queue(string $agent, string $task, int $revision, array $times, array $user): string
    {
        return $this->app->commands()->create($agent, 'task.schedule', [
            'task_id' => $task, 'base_revision' => $revision, 'times' => $times, 'login' => $user['login'],
        ], Commands::TTL['task.schedule'], $user['id'], $user['login']);
    }

    private function belongs(?array $task, string $group): bool
    {
        if ($task === null || !$task['enabled'] || !StorageAnalytics::usesGroup($task, $group) || !Schedule::hasSlots($task['schedule'])) {
            return false;
        }
        $times = $task['schedule']['times'];
        return array_is_list($times) && count(array_filter($times, StoragePlanner::validTime(...))) === count($times)
            && count(array_unique($times)) === count($times);
    }

    private function error(string $reason, int $status): Response
    {
        return Response::json($status, ['error' => $this->t('analytics.plan.' . $reason)]);
    }
}
