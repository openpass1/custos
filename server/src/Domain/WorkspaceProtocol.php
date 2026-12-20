<?php

declare(strict_types=1);

namespace Custos\Domain;

/** Closed wire format. Never forward a form, a task definition, a raw error or an arbitrary agent object. */
final class WorkspaceProtocol
{
    private const HASH = '/\A[a-f0-9]{64}\z/';
    private const REFERENCE = '/\A[a-f0-9]{32}\z/';
    private const HOST_KEY = '~\ASHA256:[a-zA-Z0-9+/]{43}\z~';
    public const UUID = '/\A[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}\z/';
    public const ACTIONS = ['list', 'check', 'connections', 'prepare', 'probe', 'confirm', 'test', 'inspect', 'revoke',
                            'plan', 'save', 'review', 'approve', 'run', ...WorkspaceDatabase::ACTIONS, ...WorkspaceApplication::ACTIONS,
                            ...WorkspaceCloud::ACTIONS, ...WorkspaceSftp::ACTIONS];
    public const CONFIRM = ['prepare', 'confirm', 'revoke', 'save', 'approve', 'run', 'dbsave', 'dbrun', 'dbstop', 'appsave',
                            ...WorkspaceCloud::CONFIRM, 'sftpcheck', 'sftpconfirm'];
    private const CODES = ['not_allowed', 'bad_request', 'stale_revision', 'unavailable', 'unsafe_path',
        'not_writable', 'conflict', 'unknown', 'expired', 'internal_error'];

    /** An old client, a future version or malformed/missing consent always withdraws the feature. */
    public static function capabilities(mixed $value): ?array
    {
        if (!is_array($value) || ($value['version'] ?? null) !== 1 || !self::matches($value['revision'] ?? null, self::HASH)) {
            return null;
        }
        foreach (['browse', 'check', 'helper'] as $key) {
            if (!is_bool($value[$key] ?? null)) {
                return null;
            }
        }
        foreach (['database', 'application', 'cloud', 'sftp'] as $key) {
            if (array_key_exists($key, $value) && !is_bool($value[$key])) {
                return null;
            }
        }
        return array_intersect_key($value, array_flip(['version', 'revision', 'browse', 'check', 'helper', 'database', 'application', 'cloud', 'sftp']));
    }

    private static function matches(mixed $value, string $pattern): bool
    {
        return is_string($value) && preg_match($pattern, $value) === 1;
    }

    public static function text(mixed $value, int $bytes): bool
    {
        return is_string($value) && $value !== '' && strlen($value) <= $bytes
            && preg_match('/[\p{Cc}\p{Cf}]/u', $value) === 0;
    }

    public static function path(mixed $path): bool
    {
        return self::text($path, 1024) && str_starts_with($path, '/') && !str_contains($path, '\\')
            && !preg_match('~/(?:\.{1,2})?(?:/|$)~D', $path);
    }

    private static function host(mixed $host): bool
    {
        return self::text($host, 253) && (filter_var($host, FILTER_VALIDATE_IP) !== false
            || filter_var($host, FILTER_VALIDATE_DOMAIN, FILTER_FLAG_HOSTNAME) !== false);
    }

    private static function range(mixed $value, int $min, int $max): bool
    {
        return is_int($value) && $value >= $min && $value <= $max;
    }

    private static function fields(array $object, array $keys): bool
    {
        return !array_diff(array_keys($object), $keys);
    }

    /** The caller resolves a confirmation reference to a prior result from the same user, machine and revision. */
    public static function request(string $action, array $form, ?array $parent): array
    {
        $revision = $form['revision'] ?? null;
        if (in_array($action, WorkspaceDatabase::ACTIONS, true) && self::matches($revision, self::HASH)) {
            return ['revision' => $revision, 'database' => WorkspaceDatabase::request($action, $form, $parent)];
        }
        if (in_array($action, WorkspaceApplication::ACTIONS, true) && self::matches($revision, self::HASH)) {
            return ['revision' => $revision, 'application' => WorkspaceApplication::request($action, $form, $parent)];
        }
        if (in_array($action, WorkspaceCloud::ACTIONS, true) && self::matches($revision, self::HASH)) {
            return ['revision' => $revision, 'cloud' => WorkspaceCloud::request($action, $form, $parent)];
        }
        if (in_array($action, WorkspaceSftp::ACTIONS, true) && self::matches($revision, self::HASH)) {
            return ['revision' => $revision, 'sftp' => WorkspaceSftp::request($action, $form, $parent)];
        }
        $reference = $form['connection_id'] ?? '';
        $task = $form['task_id'] ?? '';
        $keys = match ($action) {
            'list', 'check' => ['path'],
            'connections' => [],
            'prepare' => ['host', 'port', 'root', 'signing_key_sha256', 'release', 'offline', 'reserve_mi_b', 'timeout_seconds',
                ...WorkspaceHelperScope::FORM_FIELDS],
            'probe', 'test', 'inspect', 'revoke' => ['connection_id'],
            'plan' => ['connection_id', 'name', 'destination', 'hour'],
            'confirm', 'save', 'approve' => ['parent'],
            'review', 'run' => ['task_id'],
            default => throw new \DomainException('workspace.invalid'),
        };
        $args = array_intersect_key($form, array_flip($keys));
        if (!self::matches($revision, self::HASH) || !self::fields($form, [...$keys, 'revision', 'request_id'])
            || array_filter($args, 'is_string') !== $args
            || (in_array('connection_id', $keys, true) && !self::matches($reference, self::REFERENCE))
            || (in_array('task_id', $keys, true) && !self::matches($task, self::UUID))) {
            throw new \DomainException('workspace.invalid');
        }
        if ($action === 'list' || $action === 'check') {
            $path = $args['path'] ?? null;
            if (!(($action === 'list' && $path === '') || self::path($path))) {
                throw new \DomainException('workspace.invalid');
            }
            return ['revision' => $revision, 'path' => $path];
        }

        $helper = ['action' => match ($action) { 'connections' => 'list', 'test' => 'check', default => $action }];
        if ($action === 'prepare') {
            $args = WorkspaceHelperScope::prepare($args);
            $args['signing_key_sha256'] = strtolower($args['signing_key_sha256'] ?? '');
            foreach (['port', 'reserve_mi_b', 'timeout_seconds'] as $key) {
                $args[$key] = filter_var($args[$key] ?? '', FILTER_VALIDATE_INT);
            }
            if (!self::host($args['host'] ?? null) || !self::range($args['port'], 1, 65535)
                || !self::path($args['root'] ?? null) || !self::matches($args['signing_key_sha256'] ?? '', self::HASH)
                || !self::matches($args['release'] ?? '', '/\A2(?:\.(?:0|[1-9][0-9]{0,4})){2}\z/')
                || !self::range($args['reserve_mi_b'], 16, 1048576) || !self::range($args['timeout_seconds'], 10, 3600)
                || !in_array($args['offline'] ?? '0', ['0', '1'], true)) {
                throw new \DomainException('workspace.invalid');
            }
            $args['offline'] = ($args['offline'] ?? '0') === '1';
        } elseif ($action === 'plan') {
            $args['hour'] = filter_var($args['hour'] ?? '', FILTER_VALIDATE_INT);
            if (!self::text($args['name'] ?? '', 512) || mb_strlen($args['name']) > 128 || trim($args['name']) !== $args['name']
                || !self::path($args['destination'] ?? '') || !self::range($args['hour'], -1, 23)) {
                throw new \DomainException('workspace.invalid');
            }
        } elseif (in_array('parent', $keys, true)) {
            $source = $parent['payload']['helper'] ?? [];
            $data = $parent['result']['helper'] ?? [];
            $expected = match ($action) { 'confirm' => 'probe', 'save' => 'plan', 'approve' => 'review' };
            if (($source['action'] ?? '') !== $expected || ($data['ok'] ?? null) !== true
                || !isset($data[$action === 'confirm' ? 'host_key_sha256' : 'confirmation'])) {
                throw new \DomainException('workspace.stale');
            }
            $args = match ($action) {
                'confirm' => ['connection_id' => $source['connection_id'], 'host_key_sha256' => $data['host_key_sha256']],
                'save' => ['confirmation' => $data['confirmation']],
                'approve' => ['task_id' => $source['task_id'], 'confirmation' => $data['confirmation']],
            };
        }
        return ['revision' => $revision, 'helper' => $helper + $args];
    }

    public static function action(string $kind, array $payload): string
    {
        return match ($kind) {
            'workspace.check' => 'check',
            'workspace.list' => 'list',
            'workspace.application' => 'app' . ($payload['application']['action'] ?? ''),
            'workspace.database' => 'db' . ($payload['database']['action'] ?? ''),
            'workspace.cloud' => 'cloud' . ($payload['cloud']['action'] ?? ''),
            'workspace.sftp' => 'sftp' . ($payload['sftp']['action'] ?? ''),
            'workspace.helper' => match ($payload['helper']['action'] ?? '') {
                'list' => 'connections', 'check' => 'test', default => $payload['helper']['action'] ?? '',
            },
            default => '',
        };
    }

    public static function result(string $kind, array $payload, string $status, mixed $data): array
    {
        $helper = $kind === 'workspace.helper';
        $database = $kind === 'workspace.database';
        $application = $kind === 'workspace.application';
        $cloud = $kind === 'workspace.cloud';
        $sftp = $kind === 'workspace.sftp';
        if (!is_array($data) || strlen(json_encode($data, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES)) > ($helper || $database || $application || $cloud ? 49152 : 32768)) {
            throw new InvalidInput('invalid workspace reply');
        }
        if ($status !== 'done' && isset($data['code'])) {
            if (($application || $cloud || $sftp) && (!self::fields($data, ['revision', 'code'])
                || (array_key_exists('revision', $data) && $data['revision'] !== $payload['revision']))) {
                throw new InvalidInput('invalid workspace error');
            }
            return ['code' => in_array($data['code'], self::CODES, true) ? $data['code'] : 'internal_error'];
        }
        if (($data['revision'] ?? '') !== $payload['revision']) {
            throw new InvalidInput('stale workspace reply');
        }
        if ($database && self::fields($data, ['revision', 'database']) && is_array($data['database'] ?? null)) {
            return WorkspaceDatabase::result($payload['database'], $data['database'], $status, $payload['revision']);
        }
        if ($application && self::fields($data, ['revision', 'application']) && is_array($data['application'] ?? null)) {
            return WorkspaceApplication::result($payload['application'], $data['application'], $status, $payload['revision']);
        }
        if ($cloud && self::fields($data, ['revision', 'cloud']) && is_array($data['cloud'] ?? null)) {
            return WorkspaceCloud::result($payload['cloud'], $data['cloud'], $status, $payload['revision']);
        }
        if ($sftp && self::fields($data, ['revision', 'sftp']) && is_array($data['sftp'] ?? null)) {
            return WorkspaceSftp::result($payload['sftp'], $data['sftp'], $status, $payload['revision']);
        }
        if ($helper && self::fields($data, ['revision', 'helper']) && is_array($data['helper'] ?? null)) {
            $part = $data['helper'];
            if (($part['ok'] ?? null) === false && $status !== 'done') {
                // Only the service's localised message, never exception or remote diagnostic fields.
                return self::fields($part, ['ok', 'error']) && self::text($part['error'] ?? null, 2048)
                    && mb_strlen($part['error']) <= 512 ? ['code' => 'unavailable', 'error' => $part['error']] : ['code' => 'unavailable'];
            }
            if ($status === 'done' && ($part['ok'] ?? null) === true && self::helperReply($payload['helper'], $part)) {
                return $data;
            }
        } elseif ($kind === 'workspace.check' && $status === 'done' && self::fields($data, ['revision', 'path', 'free_bytes', 'volume'])
            && ($data['path'] ?? null) === $payload['path'] && self::matches($data['volume'] ?? '', self::HASH)
            && self::range($data['free_bytes'] ?? null, 0, PHP_INT_MAX)) {
            return $data;
        } elseif ($kind === 'workspace.list' && $status === 'done' && self::fields($data, ['revision', 'entries', 'truncated'])
            && is_bool($data['truncated'] ?? null) && is_array($data['entries'] ?? null)
            && array_is_list($data['entries']) && count($data['entries']) <= 100) {
            foreach ($data['entries'] as $entry) {
                if (!is_array($entry) || !self::fields($entry, ['name','path']) || !self::text($entry['name'] ?? '', 1024)
                    || !self::path($entry['path'] ?? '') || ($payload['path'] !== '' &&
                        (str_contains($entry['name'], '/') || $entry['path'] !== $payload['path'] . '/' . $entry['name']))) {
                    throw new InvalidInput('invalid workspace child');
                }
            }
            return $data;
        }
        throw new InvalidInput('invalid workspace reply');
    }

    public static function utc(mixed $value): bool
    {
        if (!self::matches($value, '/\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|\+00:00)\z/')) {
            return false;
        }
        try {
            return (new \DateTimeImmutable($value))->format('Y-m-d\\TH:i:s') === substr($value, 0, 19);
        } catch (\Exception) {
            return false;
        }
    }

    private static function connection(mixed $value, ?string $expected = null): bool
    {
        return is_array($value) && self::fields($value, ['id', 'host', 'port', 'root', 'scope', 'confirmed', 'host_key_sha256', 'file_system', 'mount', 'checked_utc'])
            && self::matches($value['id'] ?? '', self::REFERENCE) && ($expected === null || $value['id'] === $expected)
            && self::host($value['host'] ?? '') && self::range($value['port'] ?? null, 1, 65535)
            && self::path($value['root'] ?? '') && is_bool($value['confirmed'] ?? null)
            && ((!$value['confirmed'] && empty($value['host_key_sha256'])) || self::matches($value['host_key_sha256'] ?? '', self::HOST_KEY))
            && (!isset($value['file_system']) || $value['file_system'] === '' || self::text($value['file_system'], 80))
            && (!isset($value['mount']) || $value['mount'] === '' || self::text($value['mount'], 1024))
            && (!isset($value['checked_utc']) || self::utc($value['checked_utc']))
            && WorkspaceHelperScope::valid($value);
    }

    /** A remote executor cannot supply arbitrary shell code to the operator. Pin the embedded program and
     * reconstruct the exact command line from the submitted form, allowing only an Ed25519 public key. */
    private static function installBlock(array $input, array $data): bool
    {
        $text = $data['install_block'] ?? null;
        $server = $data['connection'];
        $extended = isset($input['scope']);
        if (!is_string($text) || strlen($text) > ($extended ? 32768 : 24576) || $server['host'] !== $input['host']
            || $server['root'] !== $input['root'] || $server['port'] !== $input['port'] || $server['confirmed']
            || $extended !== isset($server['scope'])) {
            return false;
        }
        $source = $extended ? WorkspaceHelperScope::encode($input['scope'], $input['root']) : base64_encode($input['root']);
        if ($extended && $source !== WorkspaceHelperScope::encode($server['scope'], $server['root'])) {
            return false;
        }
        $end = 'CUSTOS_SNAPSHOT_INSTALL_EOF';
        $prefix = '/usr/bin/sudo /usr/bin/env -i PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C /usr/bin/python3 -I -S - '
            . $server['id'] . ' ';
        $key = substr($text, strlen($prefix), 68);
        $blob = base64_decode($key, true);
        if ($blob === false || strlen($blob) !== 51 || !str_starts_with($blob, "\0\0\0\x0bssh-ed25519\0\0\0\x20")) {
            return false;
        }
        $header = $prefix . implode(' ', [base64_encode($blob), $source, $input['signing_key_sha256'],
            $input['release'], $input['offline'] ? 'offline' : 'github', $input['reserve_mi_b'], $input['timeout_seconds']]) . " <<'$end'\n";
        $footer = "\n$end\n";
        if (!str_starts_with($text, $header) || !str_ends_with($text, $footer)) {
            return false;
        }
        $hash = hash('sha256', rtrim(substr($text, strlen($header), -strlen($footer)), "\n") . "\n");
        return $hash === 'da39926396e9f44ae27c04281eae343844deb143807722905abc63cdd5224104'
            || $hash === 'b193a656a3e54544d512c7dc3a0980ea922356b3f4e45351a667691918c20d6f'
            || (!$extended && $hash === '7ab935e3469f1785e0549f734cca16e460b4725cc87674a1a29931340c5fcfa3');
    }

    private static function helperReply(array $input, array $data): bool
    {
        $action = $input['action'];
        if ($action === 'list') {
            if (!self::fields($data, ['ok', 'connections']) || !is_array($data['connections'] ?? null)
                || !array_is_list($data['connections']) || count($data['connections']) > 256) {
                return false;
            }
            foreach ($data['connections'] as $connection) {
                if (!self::connection($connection)) {
                    return false;
                }
            }
            return true;
        }
        if (in_array($action, ['prepare', 'confirm', 'check', 'inspect', 'plan'], true)
            && !self::connection($data['connection'] ?? null, $input['connection_id'] ?? null)) {
            return false;
        }
        if ($action === 'inspect') {
            $connection = $data['connection'];
            $rows = $data['applications'] ?? null;
            $scope = $connection['scope'] ?? [];
            $roots = $scope['roots'] ?? [$connection['root']];
            if (!self::fields($data, ['ok', 'connection', 'applications']) || !$connection['confirmed']
                || !is_array($rows) || !array_is_list($rows) || count($rows) !== count($roots)) {
                return false;
            }
            $masks = $scope['excludes'] ?? [];
            if (($scope['engine'] ?? '') === 'sqlite') {
                $masks = [...$masks, ...$scope['databases']];
            }
            foreach ($rows as $i => $row) {
                if (!is_array($row) || !self::fields($row, ['state', 'database_index', 'default_uploads'])
                    || !in_array($row['state'] ?? null, ['missing', 'excluded', 'unsafe', 'outside', 'database', 'matched', 'unapproved'], true)
                    || !is_bool($row['default_uploads'] ?? null) || !is_int($row['database_index'] ?? null)) {
                    return false;
                }
                $excluded = (bool) array_filter($masks, static fn(string $path): bool => str_starts_with($path, $roots[$i] . '/'));
                if ($excluded !== ($row['state'] === 'excluded')) {
                    return false;
                }
                if ($row['state'] === 'matched') {
                    if (!in_array($scope['engine'] ?? '', ['mariadb', 'mysql'], true)
                        || !isset($scope['databases'][$row['database_index']])) {
                        return false;
                    }
                } elseif ($row['database_index'] !== -1 || $row['default_uploads']) {
                    return false;
                }
            }
            return true;
        }
        if ($action === 'review') {
            $review = $data['review'] ?? null;
            $numbers = ['added', 'removed', 'changed', 'previous_bytes', 'current_bytes'];
            if (!self::fields($data, ['ok', 'confirmation', 'review']) || !self::matches($data['confirmation'] ?? '', self::REFERENCE)
                || !is_array($review) || !self::fields($review, [...$numbers, 'rollback', 'examples'])
                || !is_bool($review['rollback'] ?? null) || !is_array($review['examples'] ?? null)
                || !array_is_list($review['examples']) || count($review['examples']) > 100) {
                return false;
            }
            foreach ($numbers as $key) {
                if (!self::range($review[$key] ?? null, 0, PHP_INT_MAX)) {
                    return false;
                }
            }
            foreach ($review['examples'] as $example) {
                if (!self::text($example, 1024)) {
                    return false;
                }
            }
            return true;
        }
        return match ($action) {
            'prepare' => self::fields($data, ['ok', 'connection', 'install_block']) && self::installBlock($input, $data),
            'probe' => self::fields($data, ['ok', 'host_key_sha256']) && self::matches($data['host_key_sha256'] ?? '', self::HOST_KEY),
            'confirm', 'check' => self::fields($data, ['ok', 'connection']) && $data['connection']['confirmed']
                && ($action === 'check' || $data['connection']['host_key_sha256'] === $input['host_key_sha256']),
            'plan' => self::fields($data, ['ok', 'confirmation', 'connection', 'name', 'destination', 'hour'])
                && self::matches($data['confirmation'] ?? '', self::REFERENCE)
                && ($data['name'] ?? null) === $input['name'] && ($data['destination'] ?? null) === $input['destination']
                && ($data['hour'] ?? null) === $input['hour'] && $data['connection']['confirmed'],
            'save' => self::fields($data, ['ok', 'task_id']) && self::matches($data['task_id'] ?? '', self::UUID),
            'approve', 'run', 'revoke' => self::fields($data, ['ok']),
            default => false,
        };
    }
}
