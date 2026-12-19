<?php

declare(strict_types=1);

namespace Custos\Domain;

/** A.4 carries summaries only. Task selection, filters and every endpoint stay on the client. */
final class TaskTests
{
    /** @return ?list<array> */
    public static function read(Input $in): ?array
    {
        if (!$in->has('task_tests')) {
            return null;
        }
        $rows = [];
        foreach ($in->objects('task_tests') as $item) {
            $id = $item->uuid('task_id');
            $state = $item->string('state', 16);
            $files = $item->int('selected_files', true);
            $bytes = $item->int('selected_bytes', true);
            if (isset($rows[$id]) || !in_array($state, ['queued', 'checking', 'complete', 'cancelled'], true)
                || ($files === null) !== ($bytes === null) || ($files !== null && $state !== 'complete')) {
                throw new InvalidInput('task_tests contains an inconsistent report');
            }
            $rows[$id] = [
                'task_id' => $id,
                'task_revision' => $item->int('task_revision', min: 1),
                'command_id' => $item->uuid('command_id'),
                'state' => $state,
                'selected_files' => $files,
                'selected_bytes' => $bytes,
            ];
        }
        return array_values($rows);
    }

    public static function supported(array $agent): bool
    {
        return ($agent['status'] ?? '') === 'approved' && !empty($agent['allow_remote_edit'])
            && !Agents::isLegacy($agent) && isset($agent['task_tests'], $agent['task_path_checks']);
    }

    public static function payload(?array $agent, ?array $task): ?array
    {
        if (!$agent || !$task || !self::supported($agent) || $agent['id'] !== $task['agent_id']
            || !empty($task['deleted']) || !empty($task['new']) || (int) $task['revision'] < 1
            || ApplicationTasks::protectedTask($task)) {
            return null;
        }
        $def = $task['def'] ?? json_decode($task['data'] ?? '{}', true);
        if (!is_array($def) || in_array('ssh', array_column($def['sources'] ?? [], 'kind'), true)) {
            return null;
        }
        return ['task_id' => $task['id'], 'task_revision' => (int) $task['revision']];
    }

    /** The command result acknowledges queuing only. Never reuse an earlier scan as its result. */
    public static function progress(array $agent, array $task, array $commands): ?array
    {
        $payload = self::payload($agent, $task);
        if ($payload === null) {
            return null;
        }
        foreach ($commands as $cmd) {
            if ($cmd['kind'] !== 'task.test' || json_decode($cmd['payload'], true) !== $payload) {
                continue;
            }
            if (!in_array($cmd['status'], ['queued', 'delivered', 'done'], true)) {
                return ['state' => 'cancelled'];
            }
            foreach (json_decode($agent['task_tests'], true) ?? [] as $test) {
                if ($test['task_id'] === $task['id'] && $test['task_revision'] === $payload['task_revision']
                    && $test['command_id'] === $cmd['id']) {
                    return $test;
                }
            }
            return ['state' => $cmd['status'] === 'done' ? 'missing' : 'sending'];
        }
        return null;
    }
}
