<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Crypto;
use Custos\Infra\Db;
use Custos\Infra\Time;

/**
 * Task templates (section 8). A template is a task object with its own ids plus the accounts it needs, without
 * passwords. Applied to a machine it becomes a task of that machine through task.upsert. Every id is turned into a
 * machine id the same way each time (Crypto::uuidFrom), so applying the template again updates the same task, and the
 * accounts it created are reused.
 */
final class Templates
{
    private const JSON_FLAGS = JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES;
    public const STALE = 'templates.error.stale';

    public function __construct(private readonly Db $db, private readonly TaskEdits $edits)
    {
    }

    /** All templates with the number of machines they were applied to and how many of those have an older revision. */
    public function all(): array
    {
        return $this->db->all(
            'SELECT t.*, COUNT(l.agent_id) AS machines, COALESCE(SUM(l.template_revision < t.revision), 0) AS outdated
             FROM templates t LEFT JOIN template_links l ON l.template_id = t.id
             GROUP BY t.id ORDER BY t.name'
        );
    }

    public function find(int $id): ?array
    {
        $row = $this->db->one('SELECT * FROM templates WHERE id = ?', [$id]);
        return $row === null ? null : self::decode($row);
    }

    private static function decode(array $row): array
    {
        $row['task'] = TaskEdits::decode($row['data']);
        $row['credential_list'] = self::credentialMap((string) $row['credentials']);
        return $row;
    }

    /** @return array<string, array{id: string, kind: string, user: string, domain: ?string}> */
    public static function credentialMap(string $json): array
    {
        $result = [];
        foreach ((array) json_decode($json, true) as $c) {
            if (is_array($c) && is_string($c['id'] ?? null)) {
                $result[$c['id']] = ['id' => $c['id'], 'kind' => (string) ($c['kind'] ?? ''), 'user' => (string) ($c['user'] ?? ''),
                                     'domain' => $c['domain'] ?? null, 'has_secret' => false];
            }
        }
        return $result;
    }

    /** A template cannot distribute machine-bound tasks or the private key for an SSH source. */
    public static function sourceError(array $task): ?string
    {
        if (isset($task['application']) || Workspace::protectedDefinition($task)) {
            return 'application.local';
        }
        return in_array('ssh', array_column((array) ($task['sources'] ?? []), 'kind'), true) ? 'templates.error.ssh' : null;
    }

    /**
     * Creates ($id = null) or updates the revision the editor opened. Only referenced accounts are kept.
     *
     * @param array<string, array> $credentials template accounts by id
     * @return int the template id
     */
    public function save(?int $id, array $task, array $credentials, string $login, ?int $expectedRevision = null): int
    {
        if (($error = self::sourceError($task)) !== null) {
            throw new \InvalidArgumentException($error);
        }
        $refs = TaskForm::credentialRefs($task);
        $kept = [];
        foreach ($refs as $ref) {
            if (isset($credentials[$ref])) {
                $c = $credentials[$ref];
                $kept[] = ['id' => $ref, 'kind' => (string) $c['kind'], 'user' => (string) ($c['user'] ?? ''), 'domain' => $c['domain'] ?? null];
            }
        }
        $name = (string) $task['name'];
        unset($task['revision'], $task['updated_at'], $task['updated_by']);
        $data = json_encode(TaskEdits::object($task), self::JSON_FLAGS);
        $now = Time::now();
        if ($this->db->value('SELECT id FROM templates WHERE name = ?' . ($id === null ? '' : ' AND id <> ?'),
                array_merge([$name], $id === null ? [] : [$id])) !== null) {
            throw new \InvalidArgumentException('templates.error.exists');
        }
        if ($id === null) {
            $this->db->exec(
                'INSERT INTO templates (uuid, name, data, credentials, created_at, created_by, updated_at, updated_by)
                 VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
                [Crypto::uuid4(), $name, $data, json_encode($kept, self::JSON_FLAGS), $now, $login, $now, $login]
            );
            return $this->db->lastInsertId();
        }
        $changed = $this->db->exec(
            'UPDATE templates SET name = ?, data = ?, credentials = ?, revision = revision + 1, updated_at = ?, updated_by = ?
             WHERE id = ? AND revision = ?',
            [$name, $data, json_encode($kept, self::JSON_FLAGS), $now, $login, $id, $expectedRevision]
        );
        if ($changed !== 1) {
            throw new \InvalidArgumentException(self::STALE);
        }
        return $id;
    }

    public function delete(int $id, int $expectedRevision): bool
    {
        return $this->db->exec('DELETE FROM templates WHERE id = ? AND revision = ?', [$id, $expectedRevision]) === 1;
    }

    /**
     * A template made from a task of a machine: the task under new ids, and its accounts copied without passwords.
     *
     * @return array{task: array, credentials: array<string, array>}
     */
    public function fromTask(array $agent, array $task): array
    {
        if (($error = self::sourceError($task)) !== null) {
            throw new \InvalidArgumentException($error);
        }
        $copy = TaskForm::copy($task);
        $machine = TaskEdits::credentials($agent);
        $map = [];
        $credentials = [];
        // A missing database login must stay an unresolved reference in the editor. Dropping
        // it would silently select integrated SQL Server authentication or anonymous MongoDB.
        foreach (array_column((array) ($copy['db_servers'] ?? []), 'credential_id') as $ref) {
            if (is_string($ref) && !isset($machine[$ref])) {
                $map[$ref] = Crypto::uuid4();
            }
        }
        foreach (TaskForm::credentialRefs($copy) as $ref) {
            if (!isset($machine[$ref]) || in_array($machine[$ref]['kind'] ?? '', TaskForm::CLOUD_KINDS, true)) {
                // A cloud drive account stays on its machine: the template takes the one connected on each machine.
                continue;
            }
            $id = Crypto::uuid4();
            $map[$ref] = $id;
            $credentials[$id] = ['id' => $id, 'kind' => (string) $machine[$ref]['kind'], 'user' => (string) ($machine[$ref]['user'] ?? ''),
                                 'domain' => $machine[$ref]['domain'] ?? null, 'has_secret' => false];
        }
        return ['task' => self::mapCredentials($copy, fn($id) => $map[$id] ?? null), 'credentials' => $credentials];
    }

    /** Machines the template was applied to, with the state of their task. */
    public function links(int $templateId): array
    {
        return $this->db->all(
            "SELECT l.*, a.hostname, a.display_name, a.status AS agent_status, t.name AS task_name, t.deleted AS task_deleted,
                    c.status AS command_status, c.result_message
             FROM template_links l
             JOIN agents a ON a.id = l.agent_id
             LEFT JOIN tasks t ON t.agent_id = l.agent_id AND t.id = l.task_id
             LEFT JOIN commands c ON c.id = l.command_id AND c.agent_id = l.agent_id AND c.task_id = l.task_id AND c.kind = 'task.upsert'
             WHERE l.template_id = ? ORDER BY COALESCE(a.display_name, a.hostname)",
            [$templateId]
        );
    }

    /** The template whose task this is, if any: [id, name, revision, template_revision]. */
    public function linkOf(string $agentId, string $taskId): ?array
    {
        return $this->db->one(
            'SELECT t.id, t.name, t.revision, l.template_revision FROM template_links l JOIN templates t ON t.id = l.template_id
             WHERE l.agent_id = ? AND l.task_id = ?',
            [$agentId, $taskId]
        );
    }

    /** Use the agent id at the first application, which survives re-registration as template_links.id_namespace. */
    public static function machineId(array $template, string $agentId, string $id): string
    {
        return Crypto::uuidFrom("custos-template\n{$template['uuid']}\n$agentId\n" . strtolower($id));
    }

    /** The template's task as it is sent to one machine. */
    public static function machineTask(array $template, string $agentId): array
    {
        $map = fn(string $id) => self::machineId($template, $agentId, $id);
        $task = $template['task'];
        if (($error = self::sourceError($task)) !== null) {
            throw new \InvalidArgumentException($error);
        }
        $task['id'] = $map((string) $template['uuid']);
        $task['name'] = $template['name'];
        foreach (TaskForm::ITEM_LISTS as $list) {
            foreach ((array) ($task[$list] ?? []) as $i => $item) {
                if (is_array($item) && is_string($item['id'] ?? null)) {
                    $task[$list][$i]['id'] = $map($item['id']);
                }
            }
        }
        return self::mapCredentials($task, $map);
    }

    /**
     * Applies the template to machines. Passwords are needed for the template's accounts, except on machines that
     * already have that account from an earlier application.
     *
     * @param list<array> $agents agent rows
     * @param array<string, string> $passwords template account id => password (may be empty)
     * @param array{id: int, login: string} $user
     * @return list<array{agent: array, command: ?string, error: ?array{key: string, params: array}}>
     */
    public function apply(array $template, array $agents, array $passwords, array $user): array
    {
        return $this->db->transaction(function () use ($template, $agents, $passwords, $user) {
            $row = $this->db->one('SELECT * FROM templates WHERE id = ? FOR UPDATE', [$template['id']]);
            if ($row === null || (int) $row['revision'] !== (int) $template['revision']) {
                throw new \InvalidArgumentException(self::STALE);
            }
            if ($agents === []) {
                return [];
            }
            // Lock in a consistent order, before reading any task or credential. ConfigSnapshots and
            // Agents::replace take the same agent lock. Command and link must commit together.
            $selected = array_column($agents, null, 'id');
            $placeholders = implode(',', array_fill(0, count($selected), '?'));
            $current = $this->db->all("SELECT * FROM agents WHERE id IN ($placeholders) ORDER BY id FOR UPDATE", array_keys($selected));
            $locked = array_column($current, null, 'id');
            foreach ($selected as $id => $agent) {
                $selected[$id] = $locked[$id] ?? array_replace($agent, ['status' => 'missing']);
            }
            return $this->applyLocked(self::decode($row), $selected, $passwords, $user);
        });
    }

    private function applyLocked(array $template, array $agents, array $passwords, array $user): array
    {
        // SQL Server and MongoDB may have no account. Once one is specified it needs a password,
        // just like Oracle and Firebird. A shared account must satisfy every engine that uses it.
        $requiresPassword = [];
        foreach ((array) ($template['task']['db_servers'] ?? []) as $server) {
            if (is_string($server['credential_id'] ?? null) && in_array($server['engine'] ?? '', ['mssql', 'mongodb', 'oracle', 'firebird'], true)) {
                $requiresPassword[$server['credential_id']] = true;
            }
        }
        $results = [];
        foreach ($agents as $agent) {
            $error = null;
            $command = null;
            if ($agent['status'] !== 'approved') {
                $error = ['key' => 'templates.apply.not_approved', 'params' => []];
            } elseif (!empty($agent['workspace_managed']) && empty($user['workspace_owner'])) {
                $error = ['key' => 'workspace.denied', 'params' => []];
            } elseif (TaskEdits::remoteEditOff($agent)) {
                $error = ['key' => 'templates.apply.remote_edit_off', 'params' => []];
            } elseif (($reason = self::sourceError($template['task'])) !== null) {
                $error = ['key' => $reason, 'params' => []];
            } elseif (($reason = TaskForm::editError($template['task'], $agent['edition'] ?? '')) !== null) {
                $error = ['key' => $reason, 'params' => []];
            } elseif (($edition = Agents::withoutCloud($agent)) !== null && TaskForm::cloudKinds($template['task']) !== []) {
                $error = ['key' => 'templates.apply.cloud_' . $edition, 'params' => []];
            } elseif (!empty($template['task']['layout']['shorten_incompatible_paths']) && TaskForm::canShortenPaths($template['task'])
                && !TaskForm::supportsPathShortening($agent)) {
                $error = ['key' => 'templates.apply.path_shortening_unsupported', 'params' => []];
            } else {
                $link = $this->db->one('SELECT * FROM template_links WHERE template_id = ? AND agent_id = ? FOR UPDATE',
                    [$template['id'], $agent['id']]);
                $namespace = $link['id_namespace'] ?? $agent['id'];
                $task = self::machineTask($template, $namespace);
                $existing = TaskEdits::credentials($agent);
                $reason = $this->targetError($agent, $link, $task);
                $error = $reason !== null ? ['key' => $reason, 'params' => []] : $this->cloudAccounts($agent, $task, $existing);
                $secrets = [];
                foreach ($error === null ? TaskForm::credentialRefs($template['task']) : [] as $ref) {
                    $c = $template['credential_list'][$ref] ?? null;
                    if ($c === null || (isset($requiresPassword[$ref]) && $c['kind'] !== 'db')) {
                        $error = ['key' => 'task_form.error.credential_missing', 'params' => ['id' => $ref]];
                        break;
                    }
                    $machineId = self::machineId($template, $namespace, $ref);
                    if (isset($existing[$machineId]) && ($link === null || !self::sameAccount($existing[$machineId], $c))) {
                        $error = ['key' => 'templates.apply.account_conflict', 'params' => ['account' => self::accountName($c)]];
                        break;
                    }
                    $password = (string) ($passwords[$ref] ?? '');
                    $allowEmpty = $c['kind'] === 'db' && !isset($requiresPassword[$ref]);
                    if ($password !== '' || ($allowEmpty && !isset($existing[$machineId]))) {
                        $secrets[$machineId] = ['kind' => $c['kind'], 'user' => $c['user'], 'domain' => $c['domain'], 'password' => $password];
                    } elseif (!$allowEmpty && empty($existing[$machineId]['has_secret'])) {
                        $error = ['key' => 'templates.apply.no_password', 'params' => ['account' => self::accountName($c)]];
                        break;
                    }
                }
                if ($error === null) {
                    $base = $this->edits->baseRevision($agent, $task['id']);
                    $command = $this->edits->upsert($agent, $task, $base, $secrets, $user, requireBaseRevision: true);
                    $values = [$template['revision'], $base, $command, Time::now(), $user['login']];
                    $this->db->exec(
                        'INSERT INTO template_links (template_id, agent_id, task_id, id_namespace, template_revision, base_revision,
                                                     command_id, applied_at, applied_by)
                         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
                         ON DUPLICATE KEY UPDATE template_revision = ?, base_revision = ?, command_id = ?, applied_at = ?, applied_by = ?,
                                                 command_done = NULL',
                        [$template['id'], $agent['id'], $task['id'], $namespace, ...$values, ...$values]
                    );
                }
            }
            $results[] = ['agent' => $agent, 'command' => $command, 'error' => $error];
        }
        return $results;
    }

    public static function sameAccount(array $existing, array $expected): bool
    {
        // The local domain may come back as "." even when the editor sent null.
        $domain = fn(array $c) => ($c['domain'] ?? '.') === '.' ? '' : (string) $c['domain'];
        return ($existing['kind'] ?? null) === $expected['kind'] && ($existing['user'] ?? '') === $expected['user']
            && $domain($existing) === $domain($expected);
    }

    /** A template must never take over a different task or silently supersede a manual edit. */
    private function targetError(array $agent, ?array $link, array $task): ?string
    {
        $taskId = $task['id'];
        if ($link !== null && ($link['task_id'] !== $taskId || $link['id_namespace'] === null)) {
            // The original registration may already have been replaced before migration 027.
            return 'templates.apply.link_conflict';
        }
        if ($link !== null && $agent['config_revision'] === null) {
            return 'templates.apply.await_snapshot';
        }
        $target = $this->db->one('SELECT * FROM tasks WHERE agent_id = ? AND id = ? FOR UPDATE', [$agent['id'], $taskId]);
        if (ApplicationTasks::protectedTask($target)) {
            return 'application.local';
        }
        if ($target !== null && ($link === null || $target['deleted'] || !str_starts_with((string) $target['updated_by'], 'server:'))) {
            return 'templates.apply.task_conflict';
        }
        $previous = $link === null ? null : $this->db->one(
            'SELECT agent_id, task_id, kind, status, payload FROM commands WHERE id = ? FOR UPDATE', [$link['command_id']]
        );
        if ($previous !== null && ($previous['agent_id'] !== $agent['id'] || $previous['task_id'] !== $taskId || $previous['kind'] !== 'task.upsert')) {
            return 'templates.apply.link_conflict';
        }
        // Only a queued command of this link may be superseded. Agents::replace cancels it
        // when the registration key changes. Once delivered, wait for the outcome and snapshot.
        // A done edit with no newer snapshot is still pending (A.4), even if two edits
        // were created in the same second and their order cannot be inferred from timestamps.
        $replaceable = ($previous['status'] ?? null) === 'queued' ? $link['command_id'] : null;
        if ($this->db->value(
            "SELECT id FROM commands WHERE agent_id = ? AND task_id = ? AND id <> ?
             AND kind IN ('task.upsert', 'task.delete', 'task.enable', 'task.disable', 'task.schedule')
             AND ((status IN ('queued', 'delivered') AND expires_at > ?)
                  OR (kind = 'task.upsert' AND status = 'done' AND JSON_EXTRACT(payload, '$.base_revision') >= ?))
             LIMIT 1 FOR UPDATE",
            [$agent['id'], $taskId, $replaceable ?? '', Time::now(), (int) ($target['revision'] ?? 0)]
        ) !== null) {
            return 'templates.apply.task_conflict';
        }
        // A.4 applies base + 1. Keep the base on the link even after command history expires.
        // Older links have it in the command, if retained.
        $base = $link['base_revision'] ?? json_decode($previous['payload'] ?? '{}', true)['base_revision'] ?? null;
        if ($link !== null && ($base === null || ($previous === null && $link['command_done'] === null))) {
            // No evidence of the outcome after history cleanup. Only an unchanged definition is safe.
            $stored = TaskEdits::decode($target['data'] ?? '{}');
            unset($stored['revision'], $stored['updated_at'], $stored['updated_by']);
            if ($stored !== $task) {
                return 'templates.apply.link_conflict';
            }
        } elseif ($base !== null) {
            $done = $previous !== null ? $previous['status'] === 'done' : (bool) $link['command_done'];
            $expected = (int) $base + (int) $done;
            if ((int) ($target['revision'] ?? 0) !== $expected) {
                return 'templates.apply.task_conflict';
            }
        }
        return null;
    }

    /**
     * A template names no cloud drive account (7.5): each machine uses the account of that service connected on it.
     * One the machine's task already uses is kept (the administrator may have chosen among several).
     *
     * @return array{key: string, params: array}|null what is missing, or null
     */
    private function cloudAccounts(array $agent, array &$task, array $existing): ?array
    {
        $before = [];
        foreach ((array) ($this->edits->current($agent, (string) $task['id'])['task']['destinations'] ?? []) as $d) {
            if (is_array($d) && is_string($d['id'] ?? null)) {
                $before[$d['id']] = $d['credential_id'] ?? null;
            }
        }
        foreach ((array) ($task['destinations'] ?? []) as $i => $d) {
            $kind = is_array($d) ? (string) ($d['kind'] ?? '') : '';
            if (!in_array($kind, TaskForm::CLOUD_KINDS, true)) {
                continue;
            }
            $kept = $before[(string) ($d['id'] ?? '')] ?? null;
            if (is_string($kept) && ($existing[$kept]['kind'] ?? null) === $kind) {
                $task['destinations'][$i]['credential_id'] = $kept;
                continue;
            }
            $accounts = array_values(array_filter($existing, fn($c) => ($c['kind'] ?? null) === $kind));
            if (count($accounts) !== 1) {
                return ['key' => $accounts === [] ? 'templates.apply.cloud_account' : 'templates.apply.cloud_accounts',
                        'params' => ['service' => ['key' => 'credential.kind.' . $kind, 'params' => []]]];
            }
            $task['destinations'][$i]['credential_id'] = (string) $accounts[0]['id'];
        }
        return null;
    }

    public static function accountName(array $c): string
    {
        if (($c['kind'] ?? '') === 'archive_password') {
            return 'archive_password';
        }
        $domain = (string) ($c['domain'] ?? '');
        return ($domain !== '' && $domain !== '.' ? $domain . '\\' : '') . ($c['user'] ?? '');
    }

    /** Replaces the account ids a task refers to; $map returns the new id or null to drop the reference. */
    private static function mapCredentials(array $task, callable $map): array
    {
        foreach (TaskForm::ITEM_LISTS as $list) {
            foreach ((array) ($task[$list] ?? []) as $i => $item) {
                if (is_array($item) && is_string($item['credential_id'] ?? null)) {
                    $task[$list][$i]['credential_id'] = $map($item['credential_id']);
                }
            }
        }
        if (is_string($task['archive']['password_credential_id'] ?? null)) {
            $task['archive']['password_credential_id'] = $map($task['archive']['password_credential_id']);
        }
        return $task;
    }
}
