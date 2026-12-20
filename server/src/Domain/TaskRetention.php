<?php

declare(strict_types=1);

namespace Custos\Domain;

/** Describe the policy that BackupEngine applies, including fields hidden by the current layout. */
final class TaskRetention
{
    /** @return array{string, array<string, int>} translation key and its parameters */
    public static function describe(array $task): array
    {
        $retention = $task['retention'] ?? [];
        if (($task['backup_type'] ?? '') === 'mirror') {
            if (($task['mirror_mode'] ?? '') !== 'safe') {
                return ['task.rotation.exact', []];
            }
            $days = $retention['safe_mirror_days'] ?? null;
            return match (true) {
                $days === 0 => ['task.rotation.safe_all', []],
                is_int($days) && $days > 0 => ['task.rotation.safe', ['days' => $days]],
                default => ['task.rotation.unknown', []],
            };
        }
        if (($task['layout']['separate_folders'] ?? true) === false
            && ($task['archive']['format'] ?? 'none') === 'none'
            && !in_array('ssh', array_column((array) ($task['sources'] ?? []), 'kind'), true)) {
            return ['task.rotation.shared', []];
        }
        $count = $retention['keep_full'] ?? null;
        $age = $retention['max_age_days'] ?? null;
        $gfs = $retention['gfs'] ?? [];
        $mode = $retention['mode'] ?? null;
        return match (true) {
            $mode === 'count' && is_int($count) && $count > 0 => ['task.rotation.count', ['n' => $count]],
            $mode === 'age' && is_int($age) && $age > 0 => ['task.rotation.age', ['days' => $age]],
            $mode === 'gfs' && is_int($gfs['daily'] ?? null) && is_int($gfs['weekly'] ?? null) && is_int($gfs['monthly'] ?? null)
                => ['task.rotation.gfs', array_intersect_key($gfs, array_flip(['daily', 'weekly', 'monthly']))],
            $mode === 'none' => ['task.rotation.none', []],
            default => ['task.rotation.unknown', []],
        };
    }
}
