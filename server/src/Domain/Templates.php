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
    // The link is written when queuing. Only an exact command match or its retained result proves success.
    // A command for a different task or machine must not expose its result or revive an older success.
    private const LINK_MATCH = "c.agent_id = l.agent_id AND c.task_id = l.task_id AND c.kind = 'task.upsert'";
    private const LINK_STATUS = "CASE WHEN " . self::LINK_MATCH . " THEN c.status
        WHEN c.id IS NULL AND l.command_id IS NOT NULL THEN CASE l.command_done WHEN 1 THEN 'done' WHEN 0 THEN 'failed' END END";
    public const STALE = 'templates.error.stale';
    public const MISSING_PASSWORD = 'templates.preview.password_missing';

    public function __construct(private readonly Db $db, private readonly TaskEdits $edits)
    {
    }

    /** Count recipients, requests for an older revision and requests without confirmed success separately. */
    public function all(): array
    {
        return $this->db->all(
            "SELECT t.*, COUNT(l.agent_id) AS machines, COALESCE(SUM(l.template_revision < t.revision), 0) AS outdated,
                    COUNT(l.agent_id) - COALESCE(SUM((" . self::LINK_STATUS . ") = 'done'), 0) AS unconfirmed
             FROM templates t LEFT JOIN template_links l ON l.template_id = t.id
             LEFT JOIN commands c ON c.id = l.command_id
             GROUP BY t.id ORDER BY t.name"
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

    /** The latest distribution requested for each machine, including queued or failed attempts. */
    public function links(int $templateId): array
    {
        return $this->db->all(
            "SELECT l.*, a.hostname, a.display_name, a.status AS agent_status, t.name AS task_name, t.deleted AS task_deleted,
                    (t.id IS NOT NULL OR (" . self::LINK_MATCH . " AND (c.status = 'done'
                        OR (c.status IN ('queued', 'delivered') AND c.expires_at > ?)))) AS has_task_page,
                    " . self::LINK_STATUS . " AS command_status,
                    CASE WHEN " . self::LINK_MATCH . " THEN c.result_message END AS result_message
             FROM template_links l
             JOIN agents a ON a.id = l.agent_id
             LEFT JOIN tasks t ON t.agent_id = l.agent_id AND t.id = l.task_id
             LEFT JOIN commands c ON c.id = l.command_id
             WHERE l.template_id = ? ORDER BY COALESCE(a.display_name, a.hostname)",
            [Time::now(), $templateId]
        );
    }

    /** Last requested template revision and the outcome of that request, if known. */
    public function linkOf(string $agentId, string $taskId): ?array
    {
        return $this->db->one(
            'SELECT t.id, t.name, t.revision, l.template_revision, ' . self::LINK_STATUS . ' AS command_status
             FROM template_links l JOIN templates t ON t.id = l.template_id
             LEFT JOIN commands c ON c.id = l.command_id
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

    /** Look at precisely the same recipients, links, capabilities and accounts as at confirmation. No writes. */
    public function preview(array $template, array $scope, array $user): array
    {
        return $this->db->transaction(function () use ($template, $scope, $user) {
            $plan = $this->reviewLocked($template, $scope, $user);
            $rows = [];
            foreach ($plan['items'] as $item) {
                $rows[] = ['agent' => self::previewAgent($item), 'before' => $item['error'] === null ? $item['before'] : null,
                    'after' => $item['after'],
                    'error' => $item['error'], 'required' => $item['required']];
            }
            return ['fingerprint' => $plan['fingerprint'], 'rows' => $rows];
        });
    }

    /** The fingerprint is from the server session. Do not accept the recipient list or task definitions from a confirmation form. */
    public function applyReviewed(array $template, array $scope, array $passwords, array $user, string $fingerprint): array
    {
        return $this->db->transaction(function () use ($template, $scope, $passwords, $user, $fingerprint) {
            $plan = $this->reviewLocked($template, $scope, $user);
            if (!hash_equals($plan['fingerprint'], $fingerprint)) {
                throw new \InvalidArgumentException(self::STALE);
            }
            foreach ($plan['items'] as $item) {
                foreach ($item['required'] as $ref) {
                    if (!is_string($passwords[$ref] ?? null) || $passwords[$ref] === '') {
                        throw new \InvalidArgumentException(self::MISSING_PASSWORD);
                    }
                }
            }
            return $this->sendLocked($plan['template'], $plan['items'], $passwords, $plan['user']);
        });
    }

    private function lockTemplate(array $template): array
    {
        $row = $this->db->one('SELECT * FROM templates WHERE id = ? FOR UPDATE', [$template['id']]);
        if ($row === null || (int) $row['revision'] !== (int) $template['revision']) {
            throw new \InvalidArgumentException(self::STALE);
        }
        return self::decode($row);
    }

    private function reviewLocked(array $template, array $scope, array $user): array
    {
        $template = $this->lockTemplate($template);
        // Delivery takes the same locks in agent then operator order for workspace-managed machines.
        $agents = $this->recipients((int) $template['id'], $scope);
        $actor = $this->db->one('SELECT id, login, auth_epoch, workspace_owner FROM users WHERE id = ? AND disabled = 0 FOR UPDATE',
            [$user['id']]);
        if ($actor === null || $actor['login'] !== $user['login']
            || (isset($user['auth_epoch']) && (int) $actor['auth_epoch'] !== (int) $user['auth_epoch'])
            || (isset($user['workspace_owner']) && (bool) $actor['workspace_owner'] !== (bool) $user['workspace_owner'])) {
            throw new \InvalidArgumentException(self::STALE);
        }
        $items = $this->planLocked($template, $agents, $actor);
        $review = [$actor, $template['id'], $template['uuid'], $template['name'], $template['revision'],
            $template['task'], $template['credential_list'], $scope['target'], $scope['group_id'] ?? ''];
        foreach ($items as $item) {
            // Stable input only. Never include a password, an encrypted secret or a ticking heartbeat timestamp.
            $item['agent'] = self::agentState($item['agent']);
            $review[] = $item;
        }
        $fingerprint = hash('sha256', json_encode($review, self::JSON_FLAGS | JSON_THROW_ON_ERROR));
        return ['template' => $template, 'user' => $actor, 'items' => $items, 'fingerprint' => $fingerprint];
    }

    /** Re-resolve the scope under the template and agent locks. Disabled machines have explicit refusal rows. */
    private function recipients(int $templateId, array $scope): array
    {
        $join = '';
        $params = [];
        switch ($scope['target'] ?? '') {
            case 'selected':
                $ids = $scope['agent_ids'] ?? [];
                if (!is_array($ids)) {
                    throw new \InvalidArgumentException(self::STALE);
                }
                if ($ids === []) {
                    return [];
                }
                foreach ($ids as $id) {
                    if (!is_string($id) || !preg_match(WorkspaceProtocol::UUID, $id)) {
                        throw new \InvalidArgumentException(self::STALE);
                    }
                }
                $params = array_values(array_unique($ids));
                $where = 'a.id IN (' . implode(',', array_fill(0, count($params), '?')) . ')';
                break;
            case 'group':
                $group = $scope['group_id'] ?? '';
                if ($group === '') {
                    return [];
                }
                if ($group === 'none') {
                    $where = 'a.group_id IS NULL';
                } elseif (is_string($group) && preg_match('/\A[1-9][0-9]{0,9}\z/', $group)) {
                    $where = 'a.group_id = ?';
                    $params[] = $group;
                } else {
                    throw new \InvalidArgumentException(self::STALE);
                }
                break;
            case 'linked':
                $join = 'JOIN template_links l ON l.agent_id = a.id';
                $where = 'l.template_id = ?';
                $params[] = $templateId;
                break;
            default:
                throw new \InvalidArgumentException(self::STALE);
        }
        $agents = $this->db->all("SELECT a.*, g.name AS group_name FROM agents a $join
            LEFT JOIN agent_groups g ON g.id = a.group_id WHERE a.status <> 'pending' AND $where ORDER BY a.id FOR UPDATE", $params);
        if ($scope['target'] === 'selected' && count($agents) !== count($params)) {
            throw new \InvalidArgumentException(self::STALE);
        }
        $timeout = $this->db->value("SELECT value FROM settings WHERE name = 'offline_after_min' FOR UPDATE")
            ?? Settings::DEFAULTS['offline_after_min'];
        foreach ($agents as $i => $agent) {
            $agents[$i]['online'] = Agents::isOnline($agent, (int) $timeout);
        }
        return $agents;
    }

    /** Keep account identities and permissions in the server-side comparison, away from the view. */
    private static function agentState(array $agent): array
    {
        $fields = ['id', 'hostname', 'display_name', 'time_zone', 'machine_guid', 'key_sha256', 'public_key', 'group_id', 'group_name',
            'status', 'online', 'config_revision', 'allow_remote_edit', 'workspace_managed', 'workspace_revoked', 'workspace',
            'agent_version', 'edition', 'cloud_destinations'];
        $state = array_intersect_key($agent, array_flip($fields));
        $state['supports_shortening'] = TaskForm::supportsPathShortening($agent);
        $accounts = TaskEdits::credentials($agent);
        ksort($accounts);
        foreach ($accounts as $id => $account) {
            $state['accounts'][$id] = [$account['kind'] ?? '', $account['user'] ?? '', $account['domain'] ?? null,
                !empty($account['has_secret'])];
        }
        return $state;
    }

    /** The view needs only the cloud identities used by these two definitions, never the whole A.6. */
    private static function previewAgent(array $item): array
    {
        $agent = $item['agent'];
        $view = array_intersect_key($agent, array_flip(['id', 'hostname', 'display_name', 'time_zone', 'group_name', 'online']));
        $accounts = TaskEdits::credentials($agent);
        $shown = [];
        foreach ($item['error'] === null ? [$item['before'], $item['after']] : [] as $task) {
            foreach ((array) ($task['destinations'] ?? []) as $d) {
                $id = $d['credential_id'] ?? null;
                if (is_string($id) && in_array($d['kind'] ?? null, TaskForm::CLOUD_KINDS, true)
                    && ($accounts[$id]['kind'] ?? null) === $d['kind']) {
                    $shown[$id] = ['id' => $id, 'kind' => $d['kind'], 'user' => $accounts[$id]['user'] ?? ''];
                }
            }
        }
        $view['credentials'] = json_encode(array_values($shown), self::JSON_FLAGS);
        return $view;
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
            $template = $this->lockTemplate($template);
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
            return $this->sendLocked($template, $this->planLocked($template, $selected, $user), $passwords, $user);
        });
    }

    private function planLocked(array $template, array $agents, array $user): array
    {
        // SQL Server and MongoDB may have no account. Once one is specified it needs a password,
        // just like Oracle and Firebird. A shared account must satisfy every engine that uses it.
        $requiresPassword = [];
        foreach ((array) ($template['task']['db_servers'] ?? []) as $server) {
            if (is_string($server['credential_id'] ?? null) && in_array($server['engine'] ?? '', ['mssql', 'mongodb', 'oracle', 'firebird'], true)) {
                $requiresPassword[$server['credential_id']] = true;
            }
        }
        $items = [];
        foreach ($agents as $agent) {
            $link = $this->db->one('SELECT * FROM template_links WHERE template_id = ? AND agent_id = ? FOR UPDATE',
                [$template['id'], $agent['id']]);
            $namespace = $link['id_namespace'] ?? $agent['id'];
            $taskId = self::machineId($template, $namespace, $template['uuid']);
            $target = $this->db->one('SELECT * FROM tasks WHERE agent_id = ? AND id = ? FOR UPDATE', [$agent['id'], $taskId]);
            $previous = $link === null ? null : $this->db->one(
                "SELECT agent_id, task_id, kind, status, JSON_EXTRACT(payload, '$.base_revision') AS base_revision,
                        (status IN ('queued', 'delivered') AND expires_at > ?) AS active FROM commands WHERE id = ? FOR UPDATE",
                [Time::now(), $link['command_id']]
            );
            if ($previous !== null) {
                $previous['base_revision'] = json_decode($previous['base_revision'] ?? 'null', true);
            }
            $conflicts = $this->conflicts($agent['id'], $taskId, $target, $link, $previous);
            $task = null;
            $error = null;
            $required = [];
            $bindings = [];
            if ($agent['status'] !== 'approved') {
                $error = ['key' => 'templates.apply.not_approved', 'params' => []];
            } elseif (!empty($agent['workspace_managed']) && (empty($user['workspace_owner'])
                || empty(json_decode($agent['workspace'] ?? 'null', true)['revision']))) {
                $error = ['key' => 'workspace.denied', 'params' => []];
            } elseif (TaskEdits::remoteEditOff($agent)) {
                $error = ['key' => 'templates.apply.remote_edit_off', 'params' => []];
            } elseif (($reason = self::sourceError($template['task'])) !== null) {
                $error = ['key' => $reason, 'params' => []];
            } elseif (($reason = TaskForm::editError($template['task'], $agent['edition'] ?? '')) !== null) {
                $error = ['key' => $reason, 'params' => []];
            } elseif (($reason = self::destinationError($template['task'], $agent)) !== null) {
                $error = ['key' => $reason, 'params' => []];
            } else {
                $task = self::machineTask($template, $namespace);
                $existing = TaskEdits::credentials($agent);
                $reason = $this->targetError($agent, $link, $task, $target, $previous, $conflicts);
                $error = $reason !== null ? ['key' => $reason, 'params' => []] : $this->cloudAccounts($agent, $task, $existing);
                foreach ($error === null ? TaskForm::credentialRefs($template['task']) : [] as $ref) {
                    $c = $template['credential_list'][$ref] ?? null;
                    if ($c === null || (isset($requiresPassword[$ref]) && $c['kind'] !== 'db')) {
                        $error = ['key' => 'task_form.error.credential_missing', 'params' => ['id' => $ref]];
                        break;
                    }
                    $machineId = self::machineId($template, $namespace, $ref);
                    if (isset($existing[$machineId]) && ($link === null || !self::sameAccount($existing[$machineId], $c))) {
                        $error = ['key' => 'templates.apply.account_conflict', 'params' => ['account' => $c['kind'] === 's3' ? 'S3' : self::accountName($c)]];
                        break;
                    }
                    $allowEmpty = $c['kind'] === 'db' && !isset($requiresPassword[$ref]);
                    $bindings[$ref] = ['id' => $machineId, 'create_empty' => $allowEmpty && !isset($existing[$machineId])];
                    if (!$allowEmpty && empty($existing[$machineId]['has_secret'])) {
                        $required[] = $ref;
                    }
                }
            }
            $items[] = [
                'agent' => $agent, 'namespace' => $namespace, 'link' => $link, 'previous' => $previous, 'conflicts' => $conflicts,
                'before' => $target && !$target['deleted'] ? TaskEdits::decode($target['data']) : null,
                'after' => $error === null ? $task : null, 'error' => $error, 'required' => $error === null ? $required : [],
                'bindings' => $bindings, 'base' => $error === null ? $this->edits->baseRevision($agent, $taskId) : null,
            ];
        }
        return $items;
    }

    /** Encrypt only after the entire review has been verified, with links and commands committed together. */
    private function sendLocked(array $template, array $items, array $passwords, array $user): array
    {
        $results = [];
        foreach ($items as $item) {
            $agent = $item['agent'];
            $task = $item['after'];
            $error = $item['error'];
            $command = null;
            $secrets = [];
            foreach ($error === null ? $item['bindings'] : [] as $ref => $binding) {
                $c = $template['credential_list'][$ref];
                $password = is_string($passwords[$ref] ?? null) ? $passwords[$ref] : '';
                if ($password !== '' || $binding['create_empty']) {
                    $secrets[$binding['id']] = ['kind' => $c['kind'], 'user' => $c['user'], 'domain' => $c['domain'], 'password' => $password];
                } elseif (in_array($ref, $item['required'], true)) {
                    $error = ['key' => 'templates.apply.no_password', 'params' => ['account' => $c['kind'] === 's3' ? 'S3' : self::accountName($c)]];
                    break;
                }
            }
            if ($error === null) {
                $base = $item['base'];
                $command = $this->edits->upsert($agent, $task, $base, $secrets, $user, requireBaseRevision: true);
                $values = [$template['revision'], $base, $command, Time::now(), $user['login']];
                $this->db->exec(
                    'INSERT INTO template_links (template_id, agent_id, task_id, id_namespace, template_revision, base_revision,
                                                 command_id, applied_at, applied_by)
                     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
                     ON DUPLICATE KEY UPDATE template_revision = ?, base_revision = ?, command_id = ?, applied_at = ?, applied_by = ?,
                                             command_done = NULL',
                    [$template['id'], $agent['id'], $task['id'], $item['namespace'], ...$values, ...$values]
                );
            }
            $results[] = ['agent' => $agent, 'command' => $command, 'error' => $error];
        }
        return $results;
    }

    /** The queued edit of this link alone may be replaced. A completed edit still needs a newer A.6 snapshot. */
    private function conflicts(string $agentId, string $taskId, ?array $target, ?array $link, ?array $previous): array
    {
        $replaceable = ($previous['status'] ?? null) === 'queued' ? $link['command_id'] : null;
        return $this->db->all(
            "SELECT id, kind, status FROM commands WHERE agent_id = ? AND task_id = ? AND id <> ?
             AND kind IN ('task.upsert', 'task.delete', 'task.enable', 'task.disable', 'task.schedule')
             AND ((status IN ('queued', 'delivered') AND expires_at > ?)
                  OR (kind = 'task.upsert' AND status = 'done' AND JSON_EXTRACT(payload, '$.base_revision') >= ?))
             ORDER BY id FOR UPDATE",
            [$agentId, $taskId, $replaceable ?? '', Time::now(), (int) ($target['revision'] ?? 0)]
        );
    }

    /** Check the same destination features when reviewing the template and delivering the approved task. */
    public static function destinationError(array $task, array $agent): ?string
    {
        if (($edition = Agents::withoutCloud($agent)) !== null && TaskForm::cloudKinds($task) !== []) {
            return 'templates.apply.cloud_' . $edition;
        }
        if (!empty($task['layout']['shorten_incompatible_paths']) && TaskForm::canShortenPaths($task)
            && !TaskForm::supportsPathShortening($agent)) {
            return 'templates.apply.path_shortening_unsupported';
        }
        return null;
    }

    /** Exact label from the A.6 snapshot. Only an authenticated cloud connection can be selected. */
    public static function cloudBinding(?array $account, string $kind): ?string
    {
        $user = $account['user'] ?? null;
        if (($account['kind'] ?? null) !== $kind || !is_string($user) || !preg_match('/\S/u', $user)
            || ($account['has_secret'] ?? null) !== true) {
            return null;
        }
        return hash('sha256', $user);
    }

    public static function sameAccount(array $existing, array $expected): bool
    {
        // The local domain may come back as "." even when the editor sent null.
        $domain = fn(array $c) => ($c['domain'] ?? '.') === '.' ? '' : (string) $c['domain'];
        return ($existing['kind'] ?? null) === $expected['kind'] && ($existing['user'] ?? '') === $expected['user']
            && $domain($existing) === $domain($expected);
    }

    /** A template must never take over a different task or silently supersede a manual edit. */
    private function targetError(array $agent, ?array $link, array $task, ?array $target, ?array $previous, array $conflicts): ?string
    {
        $taskId = $task['id'];
        if ($link !== null && ($link['task_id'] !== $taskId || $link['id_namespace'] === null)) {
            // The original registration may already have been replaced before migration 027.
            return 'templates.apply.link_conflict';
        }
        // Before the first A.6, even an unlinked template might pick up cloud account metadata
        // left by the former registration. Wait until the machine itself has confirmed its state.
        if ($agent['config_revision'] === null) {
            return 'templates.apply.await_snapshot';
        }
        if (ApplicationTasks::protectedTask($target)) {
            return 'application.local';
        }
        if ($target !== null && ($link === null || $target['deleted'] || !str_starts_with((string) $target['updated_by'], 'server:'))) {
            return 'templates.apply.task_conflict';
        }
        if ($previous !== null && ($previous['agent_id'] !== $agent['id'] || $previous['task_id'] !== $taskId || $previous['kind'] !== 'task.upsert')) {
            return 'templates.apply.link_conflict';
        }
        if ($conflicts !== []) {
            return 'templates.apply.task_conflict';
        }
        // A.4 applies base + 1. Keep the base on the link even after command history expires.
        // Older links have it in the command, if retained.
        $base = $link['base_revision'] ?? $previous['base_revision'] ?? null;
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
            if (is_string($kept) && self::cloudBinding($existing[$kept] ?? null, $kind) !== null) {
                $task['destinations'][$i]['credential_id'] = $kept;
                continue;
            }
            $accounts = array_values(array_filter($existing, fn($c) => self::cloudBinding($c, $kind) !== null));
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
