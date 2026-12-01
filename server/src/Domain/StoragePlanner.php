<?php

declare(strict_types=1);

namespace Custos\Domain;

use DateTimeImmutable;
use DateTimeZone;

/** Work on complete task schedules so other starts and forced full backups stay in the calculation. */
final class StoragePlanner
{
    public const DAYS = 90;

    private array $busy = [];
    private array $scheduled = [];
    private array $windows = [];
    private readonly int $padding;
    private readonly int $start;
    private readonly int $end;
    public readonly DateTimeImmutable $day;

    public function __construct(
        private readonly array $tasks,
        private readonly array $samples,
        int $now,
        private readonly DateTimeZone $zone,
        private readonly string $from,
        private readonly string $to,
    ) {
        $this->day = (new DateTimeImmutable('@' . $now))->setTimezone($zone)->setTime(0, 0);
        $this->start = $this->day->getTimestamp();
        $this->end = $this->day->modify('+' . self::DAYS . ' days')->getTimestamp();
        $padding = StorageSchedule::MARGIN;
        foreach ($samples as $types) {
            $padding = max($padding, StorageSchedule::MARGIN + max(array_column($types, 'duration') ?: [0]));
        }
        $this->padding = max(86400, $padding);
        foreach ($tasks as $key => $task) {
            if (!$task['enabled'] || !Schedule::hasSlots($task['schedule'])) {
                continue;
            }
            $this->scheduled[$key] = $task['schedule']['times'];
            $this->occupy($key, $this->events($key, $this->scheduled[$key], $this->start - $this->padding, $this->end + $this->padding));
        }
    }

    public static function validTime(mixed $time): bool
    {
        return is_string($time) && preg_match('/^(?:[01][0-9]|2[0-3]):[0-5][0-9]$/D', $time) === 1;
    }

    private static function minutes(string $time): int
    {
        return 60 * (int) substr($time, 0, 2) + (int) substr($time, 3);
    }

    private function windowStart(DateTimeImmutable $day): int
    {
        return Schedule::toUtc($day->format('Y-m-d'), self::minutes($this->from), $this->zone);
    }

    private function contains(int $start, int $end): bool
    {
        if ($this->from === $this->to) {
            return true; // Full-day window.
        }
        $local = (new DateTimeImmutable('@' . $start))->setTimezone($this->zone);
        $day = $local->setTime(0, 0);
        if ($local->format('H:i') < $this->from && $this->to < $this->from) {
            $day = $day->modify('-1 day');
        }
        $date = $day->format('Y-m-d');
        if (!isset($this->windows[$date])) {
            $last = $this->to < $this->from ? $day->modify('+1 day') : $day;
            $this->windows[$date] = [$this->windowStart($day), Schedule::toUtc($last->format('Y-m-d'), self::minutes($this->to), $this->zone)];
        }
        [$left, $right] = $this->windows[$date];
        return $start >= $left && $end <= $right;
    }

    private function events(string $key, array $times, int $from, int $to): array
    {
        $task = $this->tasks[$key];
        $task['schedule']['times'] = $times;
        return StorageSchedule::slots($task, $this->samples[$key] ?? [], $from, $to);
    }

    private function resources(string $key): array
    {
        $task = $this->tasks[$key];
        return ['agent:' . $task['agent'] => 0] + array_fill_keys($task['groups'], StorageSchedule::MARGIN);
    }

    private function occupy(string $key, array $events): void
    {
        foreach ($this->resources($key) as $resource => $margin) {
            foreach ($events as $event) {
                $first = intdiv($event['start'] - $margin, 86400);
                $last = intdiv(($event['end'] ?? $event['start']) + $margin, 86400);
                for ($day = $first; $day <= $last; $day++) {
                    $this->busy[$resource][$day][$key][] = $event;
                }
            }
        }
    }

    private function remove(string $key): void
    {
        foreach ($this->resources($key) as $resource => $_) {
            foreach (array_keys($this->busy[$resource] ?? []) as $day) {
                unset($this->busy[$resource][$day][$key]);
            }
        }
    }

    private function conflict(string $key, array $event): ?string
    {
        foreach ($this->resources($key) as $resource => $margin) {
            $last = intdiv($event['end'], 86400);
            for ($day = intdiv($event['start'], 86400); $day <= $last; $day++) {
                foreach ($this->busy[$resource][$day] ?? [] as $other => $events) {
                    if ($key === $other) {
                        continue;
                    }
                    foreach ($events as $busy) {
                        $separation = max($busy['start'] - $event['end'], $event['start'] - ($busy['end'] ?? $busy['start']));
                        if ($separation <= $margin && ($margin > 0 || $separation < 0)) {
                            return $other;
                        }
                    }
                }
            }
        }
        return null;
    }

    /** @param list<string> $times Complete wall-clock starts in the agent's zone. */
    private function check(string $key, array $times, array $checked, array $prior = []): ?array
    {
        if (count($times) !== count(array_unique($times))) {
            return ['reason' => 'duplicate'];
        }
        if (!$checked) {
            return null;
        }
        $events = $this->events($key, $times, $this->start - $this->padding, $this->end + $this->padding);
        $oldEnds = array_column($prior, 'end', 'start');
        $slots = [];
        foreach ($checked as $time) {
            $schedule = $this->tasks[$key]['schedule'];
            $schedule['times'] = [$time];
            foreach (Schedule::between($schedule, $this->tasks[$key]['zone'], $this->start - 1, $this->end - 1, PHP_INT_MAX) as $at) {
                if (isset($slots[$at])) {
                    return ['reason' => 'duplicate'];
                }
                $slots[$at] = true;
            }
        }
        if (!$slots) {
            return ['reason' => 'no_dates'];
        }
        foreach ($events as $event) {
            $moved = isset($slots[$event['start']]);
            $durationChanged = array_key_exists($event['start'], $oldEnds) && $oldEnds[$event['start']] !== $event['end'];
            if (!$moved && !$durationChanged) {
                continue;
            }
            if ($event['end'] === null) {
                return ['reason' => 'duration'];
            }
            if ($moved && !$this->contains($event['start'], $event['end'])) {
                return ['reason' => 'window'];
            }
            foreach (count($times) > 1 ? $events : [] as $other) {
                if ($other['start'] >= $event['end']) {
                    break;
                }
                if ($event['start'] !== $other['start'] && ($other['end'] ?? $other['start']) > $event['start']) {
                    return ['reason' => 'duplicate'];
                }
            }
            if (($other = $this->conflict($key, $event)) !== null) {
                return ['reason' => 'conflict', 'other' => $this->tasks[$other]['machine'] . ' · ' . $this->tasks[$other]['name']];
            }
        }
        return null;
    }

    /** Replace a set of schedules together so two tasks can trade positions. */
    public function validate(array $proposed): array
    {
        $original = $this->scheduled;
        foreach ($proposed as $key => $times) {
            $this->replace($key, $times);
        }
        $issues = [];
        foreach ($proposed as $key => $times) {
            $prior = $this->events($key, $original[$key], $this->start, $this->end - 1);
            if ($issue = $this->check($key, $times, array_values(array_diff($times, $original[$key])), $prior)) {
                $issues[$key] = $issue;
            }
        }
        return $issues;
    }

    private function replace(string $key, array $times): void
    {
        $this->remove($key);
        $this->scheduled[$key] = $times;
        $this->occupy($key, $this->events($key, $times, $this->start - $this->padding, $this->end + $this->padding));
    }

    /** Prefer keeping known times. If that leaves gaps too small, try again with the most frequent tasks first. */
    public function fit(array $draft, array $targets): array
    {
        $original = $this->scheduled;
        foreach ($draft as $key => $times) {
            $this->replace($key, $times);
        }
        $baseline = $this->scheduled;
        $best = $this->arrange($original, $targets, false);
        if ($best['issues']) {
            foreach (array_unique(array_column($targets, 0)) as $key) {
                $this->replace($key, $baseline[$key]);
            }
            $packed = $this->arrange($original, $targets, true);
            if (count($packed['issues']) < count($best['issues'])) {
                $best = $packed;
            }
        }
        return ['changes' => (object) $best['changes'], 'issues' => (object) $best['issues']];
    }

    private function arrange(array $original, array $targets, bool $pack): array
    {
        if ($pack) {
            $priority = [];
            foreach ($targets as [$key]) {
                $priority[$key] ??= count($this->events($key, $this->scheduled[$key], $this->start, $this->end - 1))
                    / count($this->scheduled[$key]);
            }
            usort($targets, fn($a, $b) => $priority[$b[0]] <=> $priority[$a[0]]);
        }
        $moves = [];
        foreach ($targets as [$key, $index]) {
            $time = $this->scheduled[$key][$index];
            if (!$pack && !$this->check($key, $this->scheduled[$key], [$time])) {
                continue;
            }
            $moves[] = [$key, $index, $time];
            $times = $this->scheduled[$key];
            unset($times[$index]);
            $this->replace($key, $times);
        }
        $failed = [];
        foreach ($moves as [$key, $index, $old]) {
            $times = $this->scheduled[$key];
            $lastIssue = $this->check($key, $times + [$index => $old], [$old]);
            $placed = false;
            foreach ($this->candidates($key, $old, $pack) as $time) {
                $candidate = $times + [$index => $time];
                $issue = $this->check($key, $candidate, [$time]);
                if ($issue === null) {
                    $this->replace($key, $candidate);
                    $placed = true;
                    break;
                }
                if ($issue['reason'] === 'duration' || $issue['reason'] === 'no_dates') {
                    $lastIssue = $issue;
                    break;
                }
            }
            if (!$placed) {
                $failed[$key] = $lastIssue ?? ['reason' => 'window'];
                $this->replace($key, $times + [$index => $old]);
            }
        }
        if ($pack) {
            foreach ($moves as [$key, $index, $old]) {
                $times = $this->scheduled[$key];
                if ($times[$index] === $old) {
                    continue;
                }
                $times[$index] = $old;
                $prior = $this->events($key, $this->scheduled[$key], $this->start, $this->end - 1);
                if (!$this->check($key, $times, [$old], $prior)) {
                    $this->replace($key, $times);
                }
            }
        }
        $changes = [];
        foreach ($this->scheduled as $key => $times) {
            ksort($times);
            $checked = array_values(array_diff($times, $original[$key]));
            if ($checked) {
                $changes[$key] = $times;
                $prior = $this->events($key, $original[$key], $this->start, $this->end - 1);
                if ($issue = $this->check($key, $times, $checked, $prior)) {
                    $failed[$key] ??= $issue;
                }
            }
        }
        return ['changes' => $changes, 'issues' => $failed];
    }

    private function candidates(string $key, string $old, bool $pack): iterable
    {
        $agentZone = new DateTimeZone($this->tasks[$key]['zone']);
        $localStart = (new DateTimeImmutable('@' . $this->windowStart($this->day)))->setTimezone($agentZone)->format('H:i');
        $span = (self::minutes($this->to) - self::minutes($this->from) + 1440) % 1440 ?: 1440;
        $minute = self::minutes($old);
        $start = self::minutes($localStart);
        // Include both offsets if either zone changes clocks during the interval.
        $offsets = [$start];
        foreach ([$this->zone, $agentZone] as $zone) {
            foreach (array_slice($zone->getTransitions($this->start, $this->end) ?: [], 1) as $transition) {
                $date = (new DateTimeImmutable('@' . $transition['ts']))->setTimezone($this->zone)->modify('+1 day');
                $offsets[] = self::minutes((new DateTimeImmutable('@' . $this->windowStart($date)))->setTimezone($agentZone)->format('H:i'));
            }
        }
        $order = [];
        if ($pack) {
            for ($shift = 0; $shift < 1440; $shift += 5) {
                $order[] = ($start + $shift) % 1440;
            }
        } else {
            for ($shift = 0; $shift <= 720; $shift += 5) {
                $order[] = ($minute + $shift) % 1440;
                $order[] = ($minute - $shift + 1440) % 1440;
            }
        }
        foreach (array_unique($order) as $at) {
            foreach ($offsets as $offset) {
                if (($at - $offset + 1440) % 1440 < $span) {
                    yield sprintf('%02d:%02d', intdiv($at, 60), $at % 60);
                    break;
                }
            }
        }
    }
}
