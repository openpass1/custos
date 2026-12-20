<?php

declare(strict_types=1);

namespace Custos\Domain;

/**
 * The browser may select a discovered site and an approved template, or an application to recheck.
 * It cannot provide a profile, source, destination, database, task revision or confirmation token.
 */
final class WorkspaceApplication
{
    public const ACTIONS = ['appdiscover', 'appplan', 'appsave'];
    private const ERRORS = ['bad_request', 'not_allowed', 'expired', 'changed', 'busy', 'database', 'storage',
        'unavailable', 'too_large', 'failed'];
    private const BLOCKED = ['database', 'storage', 'unavailable', 'changed', 'outside', 'local_only'];
    private const CHANGES = ['new', 'profile', 'sources', 'database', 'storage', 'schedule', 'settings', 'unchanged', 'missing'];
    private const ENGINES = ['mysql', 'mariadb', 'postgresql'];

    private static function fields(mixed $value, array $required, array $optional = []): bool
    {
        return is_array($value) && !array_diff($required, array_keys($value))
            && !array_diff(array_keys($value), $required, $optional);
    }

    private static function uuid(mixed $value): bool
    {
        return is_string($value) && $value !== '00000000-0000-0000-0000-000000000000' && preg_match(WorkspaceProtocol::UUID, $value);
    }

    private static function name(mixed $value): bool
    {
        return WorkspaceProtocol::text($value, 160) && !preg_match('/\A\s|\s\z/u', $value);
    }

    private static function confirmation(mixed $value): bool
    {
        return is_string($value) && preg_match('/\A[a-f0-9]{64}\z/', $value);
    }

    public static function request(string $action, array $form, ?array $parent): array
    {
        unset($form['revision'], $form['request_id']);
        $replace = array_key_exists('replace_id', $form);
        $fields = match ($action) {
            'appdiscover' => [],
            'appplan' => $replace ? ['parent', 'replace_id', 'name'] : ['parent', 'site', 'template_id', 'name'],
            'appsave' => ['parent'],
            default => throw new \DomainException('workspace.app_invalid'),
        };
        if (!self::fields($form, $fields) || array_filter($form, 'is_string') !== $form) {
            throw new \DomainException('workspace.app_invalid');
        }
        if ($action === 'appdiscover') {
            return ['action' => 'discover'];
        }
        $prior = $parent['result']['application'] ?? [];
        if (($prior['ok'] ?? null) !== true || $form['parent'] !== $parent['id']
            || $parent['action'] !== ($action === 'appsave' ? 'appplan' : 'appdiscover')) {
            throw new \DomainException('workspace.stale');
        }
        if ($action === 'appsave') {
            $token = $prior['plan']['confirmation'] ?? null;
            if (!self::confirmation($token) || isset($prior['plan']['blocked'])) {
                throw new \DomainException('workspace.stale');
            }
            return ['action' => 'save', 'confirmation' => $token];
        }
        if (!self::name($form['name'])) {
            throw new \DomainException('workspace.app_invalid');
        }
        $discovery = $prior['discovery'];
        if ($replace) {
            $site = array_column($discovery['tasks'], null, 'id')[$form['replace_id']] ?? null;
            $templateId = $site['template_id'] ?? '';
        } else {
            $site = $discovery['sites'][$form['site']] ?? null;
            $templateId = $form['template_id'];
        }
        $template = array_column($discovery['templates'], null, 'id')[$templateId] ?? null;
        if (!$site || !$template) {
            throw new \DomainException('workspace.stale');
        }
        $request = ['action' => 'plan', 'kind' => $site['kind'], 'root' => $site['root'], 'name' => $form['name'],
            'template_id' => $template['id'], 'template_revision' => $template['revision']];
        if ($replace) {
            $request += ['replace_id' => $site['id'], 'replace_revision' => $site['revision']];
        }
        return $request;
    }

    private static function list(mixed $value, int $min = 0, int $max = 64): bool
    {
        return is_array($value) && array_is_list($value) && count($value) >= $min && count($value) <= $max;
    }

    /** Match the executor's refusal of dynamic destination and source paths. */
    private static function path(mixed $value): bool
    {
        return WorkspaceProtocol::path($value) && !str_contains($value, '{') && !preg_match('~%[^%\\\\/:*?"<>|]+%~', $value);
    }

    private static function paths(mixed $value, int $min = 0, int $max = 64): bool
    {
        return self::list($value, $min, $max) && array_filter($value, self::path(...)) === $value
            && count(array_unique($value)) === count($value);
    }

    private static function revision(mixed $value): bool
    {
        return is_int($value) && $value >= 0 && $value <= 2147483647;
    }

    private static function profileHash(mixed $value): bool
    {
        return is_string($value) && preg_match('/\A[A-F0-9]{64}\z/', $value);
    }

    private static function site(array $row, array $roots): bool
    {
        if (!is_string($row['kind']) || strlen($row['kind']) > 48 || !preg_match('/\A[a-z][a-z0-9]*(?:-[a-z0-9]+)*\z/', $row['kind'])
            || !self::path($row['root'])) {
            return false;
        }
        return self::underRoots($row['root'], $roots);
    }

    private static function underRoots(string $path, array $roots): bool
    {
        foreach ($roots as $root) {
            if (str_starts_with($path . '/', $root . '/')) {
                return true;
            }
        }
        return false;
    }

    private static function discovery(mixed $value): bool
    {
        if (!self::fields($value, ['partial', 'roots', 'templates', 'sites', 'tasks']) || !is_bool($value['partial'])
            || !self::paths($value['roots'], 0, 8) || !self::list($value['templates'])
            || !self::list($value['sites']) || !self::list($value['tasks'])) {
            return false;
        }
        $sites = [];
        foreach ($value['sites'] as $site) {
            if (!self::fields($site, ['kind', 'root', 'profile_revision', 'external', 'ready'])
                || !self::site($site, $value['roots']) || !self::revision($site['profile_revision']) || !$site['profile_revision']
                || !is_bool($site['external']) || !is_bool($site['ready']) || isset($sites[$site['kind']][$site['root']])) {
                return false;
            }
            $sites[$site['kind']][$site['root']] = true;
        }
        $ids = [];
        foreach (['templates', 'tasks'] as $key) {
            $task = $key === 'tasks';
            $keys = $task ? ['id', 'revision', 'name', 'kind', 'root', 'template_id'] : ['id', 'revision', 'name'];
            foreach ($value[$key] as $entry) {
                if (!self::fields($entry, $keys) || !self::uuid($entry['id']) || isset($ids[$entry['id']])
                    || !self::revision($entry['revision']) || !self::name($entry['name'])
                    || ($task && ($entry['revision'] === 2147483647 || !self::site($entry, $value['roots']) || !self::uuid($entry['template_id'])
                        || ($ids[$entry['template_id']] ?? '') !== 'templates'))) {
                    return false;
                }
                $ids[$entry['id']] = $key;
            }
        }
        return true;
    }

    private static function database(array $plan, string $prefix = ''): bool
    {
        $engine = $prefix . 'engine';
        $name = $prefix . 'database';
        return (!array_key_exists($engine, $plan) && !array_key_exists($name, $plan))
            || (in_array($plan[$engine] ?? null, self::ENGINES, true) && self::name($plan[$name] ?? null));
    }

    private static function plan(array $input, mixed $plan): bool
    {
        $keys = ['kind', 'root', 'name', 'profile_revision', 'external', 'profile_sha256', 'manual', 'enabled',
            'schedule', 'sources', 'destinations', 'changes'];
        $optional = ['engine', 'database'];
        if (isset($input['replace_id'])) {
            array_push($optional, 'previous_sources', 'previous_engine', 'previous_database',
                'previous_profile_revision', 'previous_profile_sha256');
        }
        $blocked = isset($plan['blocked']);
        $keys[] = $blocked ? 'blocked' : 'confirmation';
        if (!self::fields($plan, $keys, $optional) || $plan['kind'] !== $input['kind'] || $plan['root'] !== $input['root']
            || $plan['name'] !== $input['name'] || !self::revision($plan['profile_revision']) || !$plan['profile_revision']
            || !self::profileHash($plan['profile_sha256']) || !is_bool($plan['external']) || !is_bool($plan['enabled'])
            || !is_bool($plan['manual']) || !in_array($plan['schedule'], ['manual', 'scheduled'], true)
            || (!$plan['manual'] && ($plan['external'] || !in_array($plan['kind'], ['wordpress', 'dovecot'], true)))
            || ($plan['manual'] && $plan['schedule'] !== 'manual')
            || !self::paths($plan['sources'], $blocked ? 0 : 1) || !self::paths($plan['destinations'], 1, 16)
            || !self::list($plan['changes'], 1, 16) || !self::database($plan) || !self::database($plan, 'previous_')) {
            return false;
        }
        foreach ($plan['changes'] as $change) {
            if (!in_array($change, self::CHANGES, true)) {
                return false;
            }
        }
        if (array_key_exists('previous_sources', $plan) && !self::paths($plan['previous_sources'])) {
            return false;
        }
        if (array_key_exists('previous_profile_revision', $plan) || array_key_exists('previous_profile_sha256', $plan)) {
            if (!self::revision($plan['previous_profile_revision'] ?? null) || !$plan['previous_profile_revision']
                || !self::profileHash($plan['previous_profile_sha256'] ?? null)) {
                return false;
            }
        }
        if ($blocked) {
            return in_array($plan['blocked'], self::BLOCKED, true);
        }
        foreach ($plan['sources'] as $source) {
            foreach ($plan['destinations'] as $destination) {
                if (str_starts_with($source . '/', $destination . '/') || str_starts_with($destination . '/', $source . '/')) {
                    return false;
                }
            }
        }
        return self::confirmation($plan['confirmation']);
    }

    /** The discovery is kept on the panel. None of its root grants are forwarded back as browser input. */
    public static function verifySelection(array $result, array $priorInput, array $priorResult, ?string $replaceId = null): void
    {
        if (isset($result['task_id'])) {
            if (($priorInput['action'] ?? '') !== 'plan' || !isset($priorResult['plan']) || isset($priorResult['plan']['blocked'])
                || $result['task_id'] === $priorInput['template_id']
                || (isset($priorInput['replace_id']) && $result['task_id'] !== $priorInput['replace_id'])) {
                throw new InvalidInput('application task changed');
            }
            return;
        }
        $plan = $result['plan'];
        $discovery = $priorResult['discovery'] ?? null;
        if (($priorInput['action'] ?? '') !== 'discover' || !$discovery) {
            throw new InvalidInput('missing application discovery');
        }
        foreach ([...$plan['sources'], ...($plan['previous_sources'] ?? [])] as $path) {
            if (!self::underRoots($path, $discovery['roots'])) {
                throw new InvalidInput('application source outside discovery');
            }
        }
        if (isset($plan['blocked'])) {
            return;
        }
        foreach ($discovery['sites'] as $site) {
            if ($site['kind'] === $plan['kind'] && $site['root'] === $plan['root']) {
                if ($site['external'] !== $plan['external'] || $site['profile_revision'] !== $plan['profile_revision']) {
                    throw new InvalidInput('application profile changed');
                }
                return;
            }
        }
        // The display limit can omit a site that still has its own approved task in the same scan.
        if ($replaceId !== null && $discovery['partial']) {
            foreach ($discovery['tasks'] as $task) {
                if ($task['id'] === $replaceId && $task['kind'] === $plan['kind'] && $task['root'] === $plan['root']) {
                    return;
                }
            }
        }
        throw new InvalidInput('application discovery changed');
    }

    public static function result(array $input, array $data, string $status, string $revision): array
    {
        if ($status !== 'done' && ($data['ok'] ?? null) === false && self::fields($data, ['ok', 'code'])) {
            return ['code' => in_array($data['code'], self::ERRORS, true) ? $data['code'] : 'internal_error'];
        }
        if ($status === 'done' && ($data['ok'] ?? null) === true && match ($input['action']) {
            'discover' => self::fields($data, ['ok', 'discovery']) && self::discovery($data['discovery']),
            'plan' => self::fields($data, ['ok', 'plan']) && self::plan($input, $data['plan']),
            'save' => self::fields($data, ['ok', 'task_id']) && self::uuid($data['task_id']),
            default => false,
        }) {
            return ['revision' => $revision, 'application' => $data];
        }
        throw new InvalidInput('invalid workspace application reply');
    }
}
