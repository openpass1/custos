<?php

declare(strict_types=1);

namespace Custos\Domain;

use DateTimeImmutable;
use DateTimeZone;

/** Scheduled intervals and comparisons use UTC instants. Only calendar rules use the agent's wall clock. */
final class StorageSchedule
{
    public const MARGIN = 600;

    public static function median(array $values): ?int
    {
        if ($values === []) {
            return null;
        }
        sort($values, SORT_NUMERIC);
        $middle = intdiv(count($values), 2);
        return count($values) % 2 ? (int) $values[$middle] : (int) round(($values[$middle - 1] + $values[$middle]) / 2);
    }

    public static function slots(array $task, array $samples, int $from, int $to): array
    {
        $zone = new DateTimeZone($task['zone']);
        $schedule = $task['schedule'];
        $force = $task['force'];
        $events = [];
        $lastDate = null;
        // Include earlier slots on the first day for the once-a-day forced full rule.
        $midnight = (new DateTimeImmutable('@' . $from))->setTimezone($zone)->setTime(0, 0)->getTimestamp();
        foreach (Schedule::between($schedule, $task['zone'], $midnight - 1, $to, PHP_INT_MAX) as $start) {
            $local = (new DateTimeImmutable('@' . $start))->setTimezone($zone);
            $date = $local->format('Y-m-d');
            $type = $task['type'];
            if (in_array($type, ['incremental', 'differential'], true) && $lastDate !== $date
                && (($force['weekday'] ?? null) === (int) $local->format('N') || Schedule::isMonthDay([$force['month_day'] ?? null], $local))) {
                $type = 'full';
            }
            $lastDate = $date;
            if ($start < $from) {
                continue;
            }
            $sample = $samples[$type] ?? [];
            $duration = $sample['duration'] ?? null;
            // The run counter is held by the agent. Reserve the longer of an ordinary and a full run.
            if ($type !== 'full' && ($force['every_runs'] ?? 0) > 0) {
                $full = $samples['full'] ?? [];
                $duration = isset($duration, $full['duration']) ? max($duration, $full['duration']) : null;
                $sample['count'] = min($sample['count'] ?? 0, $full['count'] ?? 0);
            }
            $events[] = ['start' => $start, 'end' => $duration === null ? null : $start + $duration,
                'task' => $task['key'], 'samples' => $sample['count'] ?? 0, 'run' => null];
        }
        return $events;
    }

    /** Sorted conflict pairs, capped for display. Unknown end times still establish a minimum overlap/gap. */
    public static function conflicts(array $events, int $from, int $to, int $limit = 100): array
    {
        usort($events, fn($a, $b) => $a['start'] <=> $b['start']);
        $active = [];
        $pairs = [];
        foreach ($events as $b) {
            if ($b['start'] >= $to) {
                break;
            }
            foreach ($active as $i => $a) {
                $end = $a['end'] ?? $a['start'];
                if ($end + self::MARGIN < $b['start']) {
                    unset($active[$i]);
                    continue;
                }
                if ($a['task'] === $b['task'] || (isset($a['groups']) && !array_intersect($a['groups'], $b['groups']))
                    || min($end + self::MARGIN, ($b['end'] ?? $b['start']) + self::MARGIN) < $from) {
                    continue;
                }
                $seconds = min($end, $b['end'] ?? $b['start']) - $b['start'];
                $pairs[] = ['a' => $a, 'b' => $b, 'seconds' => $seconds,
                    'uncertain' => $a['end'] === null || $b['end'] === null];
                if (count($pairs) >= $limit) {
                    return $pairs;
                }
            }
            $active[] = $b;
        }
        return $pairs;
    }

    /** Move one daily wall-clock start, checking each occurrence against every destination and the task's other slots. */
    public static function suggest(array $task, string $original, array $samples, array $eventsByGroup, int $now, int $until, ?string $requested = null): ?array
    {
        $times = $task['schedule']['times'] ?? [];
        if (!in_array($original, $times, true)) {
            return null;
        }
        $busy = [];
        foreach ($task['groups'] as $group) {
            foreach ($eventsByGroup[$group] ?? [] as $event) {
                if ($event['task'] !== $task['key']) {
                    if ($event['end'] === null) {
                        return null;
                    }
                    $busy[] = [$event['start'], $event['end']];
                }
            }
        }
        sort($busy);
        $zone = new DateTimeZone($task['zone']);
        $dates = function (string $time) use ($task, $now, $until, $zone): array {
            $schedule = $task['schedule'];
            $schedule['times'] = [$time];
            $starts = Schedule::between($schedule, $task['zone'], $now - 1, $until - 1);
            $result = [];
            foreach ($starts as $start) {
                $result[$start] = (new DateTimeImmutable('@' . $start))->setTimezone($zone)->format('Y-m-d');
            }
            return $result;
        };
        $originalDates = array_values($dates($original));
        if (!$originalDates) {
            return null;
        }
        $padding = max(array_column($samples, 'duration') ?: [0]) + self::MARGIN;
        foreach (self::candidates($original, $requested) as $time) {
            if ($time !== $original && in_array($time, $times, true)) {
                continue;
            }
            $starts = $dates($time);
            // Moving a slot behind "now" must not resolve a conflict by dropping that occurrence.
            if (array_values($starts) !== $originalDates) {
                continue;
            }
            $candidate = $task;
            $candidate['schedule']['times'] = array_values(array_unique([...array_diff($times, [$original]), $time]));
            $events = $otherSlots = [];
            foreach (self::slots($candidate, $samples, $now - $padding, $until + $padding) as $slot) {
                if (isset($starts[$slot['start']])) {
                    $events[] = $slot;
                } elseif ($slot['end'] === null) {
                    continue 2;
                } else {
                    $otherSlots[] = [$slot['start'], $slot['end']];
                }
            }
            if ($events && self::fits($events, $busy) && self::fits($events, $otherSlots)) {
                return ['time' => $time, 'events' => $events];
            }
        }
        return null;
    }

    private static function candidates(string $original, ?string $requested): iterable
    {
        if ($requested !== null) {
            if (preg_match('/^([01][0-9]|2[0-3]):[0-5][0-9]$/D', $requested)) {
                yield $requested;
            }
            return;
        }
        [$hour, $minute] = array_map('intval', explode(':', $original));
        $base = 60 * $hour + $minute;
        for ($distance = 5; $distance < 1440; $distance += 5) {
            foreach ([$base + $distance, $base - $distance] as $at) {
                if ($at >= 0 && $at < 1440) {
                    yield sprintf('%02d:%02d', intdiv($at, 60), $at % 60);
                }
            }
        }
    }

    private static function fits(array $events, array $busy): bool
    {
        $i = 0;
        $lastEnd = null;
        foreach ($events as $event) {
            if ($event['end'] === null || ($lastEnd !== null && $lastEnd + self::MARGIN >= $event['start'])) {
                return false;
            }
            while (isset($busy[$i]) && $busy[$i][1] + self::MARGIN < $event['start']) {
                $i++;
            }
            if (isset($busy[$i]) && $busy[$i][0] <= $event['end'] + self::MARGIN) {
                return false;
            }
            $lastEnd = $event['end'];
        }
        return true;
    }
}
