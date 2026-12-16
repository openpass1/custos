<?php

declare(strict_types=1);

namespace Custos\Domain;

/**
 * Database discovery returns labels for display and opaque identifiers for selection.
 * Only the operator's plan form can supply destinations. Save takes a single-use service token.
 */
final class WorkspaceDatabase
{
    public const ACTIONS = ['dbdiscover', 'dbinspect', 'dbtrial', 'dbplan', 'dbsave', 'dbrun', 'dbstop'];
    private const RUN_MESSAGES = [
        'workspace_database:permission' => 'workspace.db_failure.permission',
        'workspace_database:source' => 'workspace.db_failure.source',
        'workspace_database:storage' => 'workspace.db_failure.storage',
        'workspace_database:failed' => 'workspace.db_failure.failed',
    ];

    public static function messageKey(mixed $message): ?string
    {
        return is_string($message) ? (self::RUN_MESSAGES[$message] ?? null) : null;
    }

    private const ERRORS = ['not_allowed', 'bad_request', 'stale_revision', 'unavailable', 'unsafe_path', 'not_writable',
        'conflict', 'unknown', 'expired', 'internal_error', 'tools_missing', 'access_denied', 'export_failed', 'stale_source',
        'unsupported', 'too_many', 'timeout', 'missing_database', 'volume_changed', 'busy', 'task_missing', 'not_running'];

    private static function id(mixed $value): bool
    {
        return is_string($value) && preg_match('/\A[a-f0-9]{64}\z/', $value) === 1;
    }

    private static function list(mixed $value, int $min, int $max): bool
    {
        return is_array($value) && array_is_list($value) && count($value) >= $min && count($value) <= $max;
    }

    private static function keys(array $object, array $keys): bool
    {
        return !array_diff(array_keys($object), $keys) && !array_diff($keys, array_keys($object));
    }

    /** Parent has been resolved on this server with the same operator, machine, revision and expiry. */
    public static function request(string $action, array $form, ?array $parent): array
    {
        $fields = match ($action) {
            'dbdiscover' => [],
            'dbinspect' => ['parent', 'instance_id'],
            'dbtrial' => ['parent', 'ids'],
            'dbplan' => ['parent', 'ids', 'name', 'destinations', 'hour', 'format'],
            'dbsave' => ['parent'],
            'dbrun', 'dbstop' => ['task_id'],
            default => throw new \DomainException('workspace.db_invalid'),
        };
        unset($form['revision'], $form['request_id']);
        if (!self::keys($form, $fields)) {
            throw new \DomainException('workspace.db_invalid');
        }
        $request = ['action' => substr($action, 2)];
        if ($action === 'dbdiscover') {
            return $request;
        }
        if (isset($form['task_id'])) {
            if (!is_string($form['task_id']) || !preg_match(WorkspaceProtocol::UUID, $form['task_id'])) {
                throw new \DomainException('workspace.db_invalid');
            }
            return $request + ['task_id' => $form['task_id']];
        }
        $prior = $parent['result']['database'] ?? [];
        $expected = match ($action) {
            'dbinspect' => ['dbdiscover'],
            'dbtrial' => ['dbinspect'],
            'dbplan' => ['dbinspect', 'dbtrial'],
            'dbsave' => ['dbplan'],
            default => [],
        };
        if (($prior['ok'] ?? null) !== true || ($form['parent'] ?? '') !== $parent['id']
            || !in_array($parent['action'], $expected, true)) {
            throw new \DomainException('workspace.stale');
        }
        if ($action === 'dbsave') {
            if (!isset($prior['confirmation'])) {
                throw new \DomainException('workspace.stale');
            }
            return $request + ['confirmation' => $prior['confirmation']];
        }
        if ($action === 'dbinspect') {
            foreach ($prior['instances'] as $instance) {
                if ($instance['id'] === $form['instance_id'] && $instance['ready']) {
                    return $request + ['instance_id' => $instance['id']];
                }
            }
            throw new \DomainException('workspace.stale');
        }
        $ids = $form['ids'];
        $available = array_column($prior['databases'], 'id');
        if (!self::list($ids, 1, 64) || array_filter($ids, self::id(...)) !== $ids
            || count(array_unique($ids)) !== count($ids) || array_diff($ids, $available)) {
            throw new \DomainException('workspace.db_invalid');
        }
        $request += ['instance_id' => $prior['instance']['id'], 'ids' => $ids];
        if ($action === 'dbtrial') {
            return $request;
        }
        $hour = filter_var($form['hour'], FILTER_VALIDATE_INT);
        $name = $form['name'];
        $paths = $form['destinations'];
        if (!self::list($paths, 1, 4) || !WorkspaceProtocol::text($name, 128) || trim($name) !== $name
            || !is_int($hour) || $hour < -1 || $hour > 23 || !in_array($form['format'], ['zip', 'none'], true)) {
            throw new \DomainException('workspace.db_invalid');
        }
        $destinations = [];
        foreach ($paths as $path) {
            if ($path === '') {
                continue;
            }
            if (!WorkspaceProtocol::path($path)) {
                throw new \DomainException('workspace.invalid');
            }
            foreach ($destinations as $other) {
                if (str_starts_with($path . '/', $other . '/') || str_starts_with($other . '/', $path . '/')) {
                    throw new \DomainException('workspace.db_overlap');
                }
            }
            $destinations[] = $path;
        }
        if (!$destinations) {
            throw new \DomainException('workspace.db_invalid');
        }
        return $request + ['name' => $name, 'destinations' => $destinations, 'hour' => $hour, 'format' => $form['format']];
    }

    private static function instance(mixed $item): bool
    {
        if (!is_array($item)) {
            return false;
        }
        if (array_key_exists('code', $item)) {
            if (($item['ready'] ?? null) !== false || !in_array($item['code'], self::ERRORS, true)) {
                return false;
            }
            unset($item['code']);
        }
        return self::keys($item, ['id', 'engine', 'port', 'version', 'ready']) && self::id($item['id'])
            && in_array($item['engine'], ['postgresql', 'mysql', 'mariadb'], true)
            && is_int($item['port']) && $item['port'] >= 1 && $item['port'] <= 65535
            && WorkspaceProtocol::text($item['version'], 128) && is_bool($item['ready']);
    }

    private static function success(array $input, array $data): bool
    {
        $action = $input['action'];
        if ($action === 'discover') {
            if (!self::keys($data, ['ok', 'instances']) || !self::list($data['instances'], 0, 32)) {
                return false;
            }
            $seen = [];
            foreach ($data['instances'] as $instance) {
                if (!self::instance($instance) || isset($seen[$instance['id']])) {
                    return false;
                }
                $seen[$instance['id']] = true;
            }
            return true;
        }
        if ($action === 'save') {
            return self::keys($data, ['ok', 'task_id']) && is_string($data['task_id']) && preg_match(WorkspaceProtocol::UUID, $data['task_id']);
        }
        if ($action === 'run' || $action === 'stop') {
            return self::keys($data, ['ok']);
        }
        if (!self::instance($data['instance'] ?? null) || !$data['instance']['ready']
            || $data['instance']['id'] !== $input['instance_id'] || !self::list($data['databases'] ?? null, 0, 128)) {
            return false;
        }
        $seen = [];
        foreach ($data['databases'] as $item) {
            if (!is_array($item) || !self::keys($item, ['name', 'id']) || !self::id($item['id'])
                || isset($seen[$item['id']]) || !WorkspaceProtocol::text($item['name'], 256)) {
                return false;
            }
            $seen[$item['id']] = true;
        }
        $keys = ['ok', 'instance', 'databases'];
        if ($action !== 'inspect' && array_keys($seen) !== $input['ids']) {
            return false;
        }
        if ($action === 'inspect' || $action === 'trial') {
            return self::keys($data, $keys);
        }
        if ($action !== 'plan') {
            return false;
        }
        foreach (['name', 'hour', 'destinations', 'format'] as $field) {
            if (($data[$field] ?? null) !== $input[$field]) {
                return false;
            }
            $keys[] = $field;
        }
        if ($input['hour'] >= 0) {
            $keys[] = 'next_utc';
            if (!WorkspaceProtocol::utc($data['next_utc'] ?? null)) {
                return false;
            }
        }
        $count = count($input['destinations']);
        return self::keys($data, [...$keys, 'confirmation', 'zone', 'free_bytes'])
            && WorkspaceProtocol::text($data['zone'], 128) && in_array($data['zone'], \DateTimeZone::listIdentifiers(\DateTimeZone::ALL_WITH_BC), true)
            && is_string($data['confirmation'])
            && preg_match('/\A[a-f0-9]{32}\z/', $data['confirmation'])
            && self::list($data['free_bytes'], $count, $count)
            && !array_filter($data['free_bytes'], static fn($n) => !is_int($n) || $n < 0);
    }

    /** Every subsequent display must still describe the server and database names the operator selected. */
    public static function verifySelection(array $result, array $prior): void
    {
        $instance = $result['instance'];
        $servers = array_column($prior['instances'] ?? [$prior['instance'] ?? []], null, 'id');
        $server = $servers[$instance['id']] ?? [];
        ksort($instance);
        ksort($server);
        if ($server !== $instance) {
            throw new InvalidInput('database instance changed');
        }
        if (isset($prior['databases'])) {
            $names = array_column($prior['databases'], 'name', 'id');
            foreach ($result['databases'] as $entry) {
                if (($names[$entry['id']] ?? null) !== $entry['name']) {
                    throw new InvalidInput('database selection changed');
                }
            }
        }
    }

    /** No database-specific messages, commands or raw diagnostics can reach the browser or operation log. */
    public static function result(array $input, array $data, string $status, string $revision): array
    {
        if ($status !== 'done' && ($data['ok'] ?? null) === false && self::keys($data, ['ok', 'code'])) {
            return ['code' => in_array($data['code'], self::ERRORS, true) ? $data['code'] : 'internal_error'];
        }
        if ($status === 'done' && ($data['ok'] ?? null) === true && self::success($input, $data)) {
            return ['revision' => $revision, 'database' => $data];
        }
        throw new InvalidInput('invalid workspace database reply');
    }
}
