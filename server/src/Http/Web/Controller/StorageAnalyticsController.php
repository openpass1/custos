<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Schedule;
use Custos\Domain\ScheduleHistory;
use Custos\Domain\StorageAnalytics;
use Custos\Domain\StoragePlanner;
use Custos\Domain\StorageSchedule;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use DateTimeImmutable;
use DateTimeZone;

final class StorageAnalyticsController extends Controller
{
    private const VIEWS = ['calendar', 'planner', 'duration', 'protection', 'settings'];

    public function index(): Response
    {
        $now = time();
        $zone = new DateTimeZone($this->app->config->timezone());
        $today = (new DateTimeImmutable('@' . $now))->setTimezone($zone)->setTime(0, 0);
        $first = $today->modify('-30 days');
        $last = $today->modify('+' . (StoragePlanner::DAYS - 1) . ' days');
        $mode = $this->query('view');
        $mode = in_array($mode, self::VIEWS, true) ? $mode : 'calendar';
        [$from, $to] = StoragePlanningController::window($this->app);
        $analytics = new StorageAnalytics($this->app->db(), $now);
        $history = ['groups' => [], 'unmapped' => 0];
        $events = $protection = [];
        $currentGroups = $analytics->groups;
        if (in_array($mode, ['calendar', 'duration'], true)) {
            $history = $analytics->history($first->modify('-1 day')->getTimestamp());
        }
        if ($mode === 'calendar') {
            $events = $analytics->forecast($last->modify('+2 days')->getTimestamp());
        } elseif ($mode === 'protection') {
            $protection = $analytics->protection();
        }
        asort($analytics->groups, SORT_NATURAL | SORT_FLAG_CASE);
        $selection = $_SESSION['analytics_storage'] ?? [];
        $group = $this->query('group') ?: ($selection['id'] ?? StorageAnalytics::ALL);
        if ($group !== StorageAnalytics::ALL && !isset($analytics->groups[$group])) {
            // A historical destination can have no current tasks in the planner.
            if (!empty($selection['historical']) && ($selection['id'] ?? '') === $group && !in_array($mode, ['calendar', 'duration'], true)) {
                $analytics->groups[$group] = $selection['label'];
            } else {
                $group = StorageAnalytics::ALL;
            }
        }
        $_SESSION['analytics_storage'] = ['id' => $group, 'label' => $analytics->groups[$group] ?? '',
            'historical' => $group !== StorageAnalytics::ALL && !isset($currentGroups[$group])];
        $date = $this->query('date');
        $day = DateTimeImmutable::createFromFormat('!Y-m-d', $date, $zone);
        if (!$day || $day->format('Y-m-d') !== $date || $day < $first || $day > $last) {
            $day = $today;
        }
        $dates = $detail = [];
        if ($mode === 'calendar') {
            $rows = array_values(StorageAnalytics::eventsFor($history['groups'], $group));
            foreach (StorageAnalytics::eventsFor($events, $group) as $event) {
                if ($event['start'] >= $now) {
                    $rows[] = $event;
                }
            }
            usort($rows, fn($a, $b) => $a['start'] <=> $b['start']);
            $month = $day->modify('first day of this month');
            for ($cursor = $month; $cursor < $month->modify('+1 month'); $cursor = $cursor->modify('+1 day')) {
                $id = $cursor->format('Y-m-d');
                $dates[$id] = $cursor >= $first && $cursor <= $last
                    ? $this->calendarDay($cursor, $rows, $from, $to) : null;
            }
            $detail = $dates[$day->format('Y-m-d')];
        }

        $machines = [];
        $pending = $mode === 'planner' ? StoragePlanningController::pending($this->app->db()) : [];
        if ($mode === 'planner') {
            foreach ($analytics->tasks as $key => $task) {
                if (!$task['enabled'] || !StorageAnalytics::usesGroup($task, $group) || !Schedule::hasSlots($task['schedule'])) {
                    continue;
                }
                $times = array_values(array_filter($task['schedule']['times'], StoragePlanner::validTime(...)));
                if ($times !== $task['schedule']['times'] || count($times) !== count(array_unique($times))) {
                    continue;
                }
                $id = $task['agent'];
                $machines[$id] ??= ['id' => $id, 'name' => $task['machine'], 'tasks' => []];
                $machines[$id]['tasks'][] = [
                    'key' => $key, 'name' => $task['name'], 'times' => $times, 'revision' => $task['revision'],
                    'zone' => $task['zone'],
                    'rule' => $this->scheduleLabel($task['schedule']),
                    'duration' => $analytics->duration($task), 'editable' => $task['editable'], 'pending' => isset($pending[$key]),
                ];
            }
        }
        return $this->render('analytics/index', [
            'section' => 'analytics', 'views' => self::VIEWS, 'mode' => $mode, 'group' => $group, 'analytics' => $analytics,
            'day' => $day, 'first' => $first, 'last' => $last, 'zone' => $zone->getName(), 'from' => $from, 'to' => $to,
            'dates' => $dates, 'detail' => $detail, 'machines' => array_values($machines), 'now' => $now,
            'batches' => $mode === 'settings' ? (new ScheduleHistory($this->app->db()))->recent() : [],
            'unmapped' => $history['unmapped'], 'coverage' => $protection,
            'slow' => $mode === 'duration' ? $analytics->slowRuns(StorageAnalytics::eventsFor($history['groups'], $group)) : [],
            'horizon' => StoragePlanner::DAYS,
            'scripts' => $mode === 'planner' ? ['storage-window.js', 'storage-planner.js'] : ['storage-window.js'],
        ], $this->t('nav.analytics'));
    }

    private function scheduleLabel(array $schedule): string
    {
        $type = $schedule['type'];
        $days = $type === 'monthly'
            ? array_map(fn($day) => $day === -1 ? $this->t('schedule.last_day') : (string) $day, (array) ($schedule['days_of_month'] ?? []))
            : array_map(fn($day) => $this->t('weekday.' . $day), (array) ($schedule['days_of_week'] ?? []));
        if ($type === 'daily' && count($days) === 7) {
            $days = [];
        }
        return trim($this->t('schedule.' . $type, ['days' => implode(', ', $days), 'times' => '']), ' ,')
            . ($type === 'daily' && $days ? ' · ' . implode(', ', $days) : '');
    }

    private function calendarDay(DateTimeImmutable $day, array $rows, string $from, string $to): array
    {
        $time = static function (DateTimeImmutable $date, string $at): int {
            [$hours, $minutes] = array_map('intval', explode(':', $at));
            return Schedule::toUtc($date->format('Y-m-d'), $hours * 60 + $minutes, $date->getTimezone());
        };
        $next = $day->modify('+1 day');
        $start = $time($day, $from);
        $end = $time($next, $from);
        $closing = $time($to <= $from ? $next : $day, $to);
        $timeline = $near = [];
        $last = null;
        $late = 0;
        foreach ($rows as $event) {
            if ($event['start'] >= $end) {
                break;
            }
            $finish = $event['end'] ?? $event['start'];
            if ($finish + StorageSchedule::MARGIN < $start) {
                continue;
            }
            $near[] = $event;
            if ($finish < $start) {
                continue;
            }
            $timeline[] = $event;
            if ($event['start'] < $closing && $event['end'] !== null && ($last === null || $event['end'] > $last['end'])) {
                $last = $event;
            }
            $late += (int) ($from !== $to && $event['start'] < $closing && $event['end'] !== null && $finish > $closing);
        }
        return compact('start', 'end', 'closing', 'timeline', 'last', 'late') + [
            'pairs' => StorageSchedule::conflicts($near, $start, $end, 101),
        ];
    }

    public function settings(): Response
    {
        if ($this->post('change') === 'window') {
            $from = $this->post('from');
            $to = $this->post('to');
            if (!StoragePlanner::validTime($from) || !StoragePlanner::validTime($to)) {
                return Response::text($this->t('analytics.window.invalid'), 422);
            }
            $this->app->db()->transaction(function () use ($from, $to) {
                $this->app->settings()->set('analytics_start', $from);
                $this->app->settings()->set('analytics_deadline', $to);
                $this->audit('analytics.window', details: ['from' => $from, 'to' => $to]);
            });
            return $this->redirect('/analytics', ['view' => $this->post('view'), 'group' => $this->post('group'), 'date' => $this->post('date')]);
        }
        $key = $this->post('key');
        $name = trim($this->post('alias'));
        if ($this->post('change') !== 'alias' || !preg_match('/^[a-f0-9]{64}$/D', $key) || mb_strlen($name) > 120) {
            return Response::text($this->t('analytics.alias.invalid'), 422);
        }
        $analytics = new StorageAnalytics($this->app->db(), time());
        if (!isset($analytics->locations[$key])) {
            return $this->notFound();
        }
        // A blank host override also clears any legacy per-folder aliases.
        $this->app->db()->exec('INSERT INTO storage_aliases (location_key, group_name) VALUES (?,?) ON DUPLICATE KEY UPDATE group_name=?', [$key,$name,$name]);
        $this->audit('analytics.alias', details: ['location' => $key, 'name' => $name]);
        return $this->redirect('/analytics', ['view' => 'settings']);
    }
}
