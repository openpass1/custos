<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Schedule;
use Custos\Domain\StorageAnalytics;
use Custos\Domain\StorageLocation;
use Custos\Domain\StorageSchedule;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use DateTimeImmutable;
use DateTimeZone;

final class StorageAnalyticsController extends Controller
{
    private const VIEWS = ['forecast', 'history', 'duration', 'protection', 'night'];

    public function index(): Response
    {
        $now = time();
        $zone = new DateTimeZone($this->app->config->timezone());
        $today = (new DateTimeImmutable('@' . $now))->setTimezone($zone)->setTime(0, 0);
        $until = $today->modify('+7 days')->getTimestamp();
        $mode = $this->query('view');
        $mode = in_array($mode, self::VIEWS, true) ? $mode : 'forecast';
        $deadline = $this->app->settings()->get('analytics_deadline');
        $analytics = new StorageAnalytics($this->app->db(), $now);
        $history = ['groups' => [], 'unmapped' => 0];
        $events = $protection = [];
        if ($mode === 'forecast') {
            $events = $analytics->forecast($until);
        } elseif ($mode === 'protection') {
            $protection = $analytics->protection();
        } else {
            // Include the evening before the earliest report date.
            $history = $analytics->history($today->modify('-31 days')->getTimestamp());
            $events = $history['groups'];
        }
        asort($analytics->groups, SORT_NATURAL | SORT_FLAG_CASE);
        $group = $this->query('group');
        if (!isset($analytics->groups[$group])) {
            $group = (string) array_key_first($analytics->groups);
            foreach ($analytics->groups as $id => $label) {
                if (!empty($events[$id]) || !empty($protection[$id])) {
                    $group = $id;
                    break;
                }
            }
        }
        $rows = $events[$group] ?? [];
        $first = $mode === 'forecast' ? $today : $today->modify('-29 days');
        $last = $mode === 'forecast' ? $today->modify('+6 days') : $today;
        $date = $this->query('date');
        $day = DateTimeImmutable::createFromFormat('!Y-m-d', $date, $zone);
        if (!$day || $day->format('Y-m-d') !== $date || $day < $first || $day > $last) {
            $day = $today;
        }
        $start = $day->getTimestamp();
        $end = $day->modify('+1 day')->getTimestamp();
        $timeline = $pairs = $choices = [];
        $selected = $suggestion = null;
        if ($mode === 'forecast' || $mode === 'history') {
            $from = $mode === 'forecast' ? $now : $first->getTimestamp();
            $to = $mode === 'forecast' ? $until : $now + 1;
            foreach ($rows as $event) {
                if ($event['start'] < min($end, $to) && ($event['end'] ?? $event['start']) >= max($start, $from)) {
                    $timeline[] = $event;
                }
            }
            usort($timeline, fn($a, $b) => $a['start'] <=> $b['start']);
            $pairs = StorageSchedule::conflicts($rows, $from, $to, 101);
        }
        if ($mode === 'forecast') {
            foreach ($analytics->tasks as $task) {
                if (!$task['enabled'] || !in_array($group, $task['groups'], true) || !Schedule::hasSlots($task['schedule'])) {
                    continue;
                }
                foreach ((array) $task['schedule']['times'] as $time) {
                    if (!is_string($time)) {
                        continue;
                    }
                    $choices[$task['key'] . '@' . $time] = ['task' => $task, 'slot' => $time];
                }
            }
            $selected = $choices[$this->query('plan')] ?? null;
            if ($selected !== null) {
                $suggestion = $analytics->suggest($selected['task'], $selected['slot'], $events, $until, $this->query('at') ?: null);
            }
        }
        return $this->render('analytics/index', [
            'section' => 'analytics', 'views' => self::VIEWS, 'mode' => $mode, 'group' => $group, 'analytics' => $analytics,
            'day' => $day, 'first' => $first, 'last' => $last, 'start' => $start, 'end' => $end, 'zone' => $zone->getName(),
            'timeline' => $timeline, 'pairs' => $pairs, 'choices' => $choices, 'selected' => $selected, 'suggestion' => $suggestion,
            'requested' => $this->query('at'), 'unmapped' => $history['unmapped'], 'coverage' => $protection[$group] ?? [], 'deadline' => $deadline,
            'nights' => $mode === 'night' ? StorageAnalytics::nights($rows, $zone, $deadline, $now) : [],
            'slow' => $mode === 'duration' ? $analytics->slowRuns($rows) : [],
        ], $this->t('nav.analytics'));
    }

    public function settings(): Response
    {
        if ($this->post('change') === 'deadline') {
            $deadline = $this->post('deadline');
            if (!preg_match('/^(0[0-9]|1[01]):[0-5][0-9]$/D', $deadline)) {
                return Response::text($this->t('analytics.deadline.valid'), 422);
            }
            $this->app->settings()->set('analytics_deadline', $deadline);
            $this->audit('analytics.deadline', details: ['deadline' => $deadline]);
            return $this->redirect('/analytics', ['view' => 'night', 'group' => $this->post('group')]);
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
        if ($name === '') {
            $this->app->db()->exec('DELETE FROM storage_aliases WHERE location_key=?', [$key]);
        } else {
            $this->app->db()->exec('INSERT INTO storage_aliases (location_key, group_name) VALUES (?,?) ON DUPLICATE KEY UPDATE group_name=?', [$key,$name,$name]);
        }
        $this->audit('analytics.alias', details: ['location' => $key, 'name' => $name]);
        return $this->redirect('/analytics', ['group' => $name === '' ? $analytics->locations[$key]['default_group'] : StorageLocation::aliasGroup($name)]);
    }
}
