<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Crypto;
use Custos\Infra\Db;
use Custos\Infra\Time;

/**
 * Command queue (A.4). Ordinary commands are delivered once. Workspace commands use acknowledged delivery.
 */
final class Commands
{
    public const RESULT_STATUSES = ['done', 'failed', 'rejected'];
    /** States after which nothing happens to a command any more. */
    public const FINAL = ['done', 'failed', 'rejected', 'expired', 'cancelled'];

    /** Commands the agent refuses when "allow the server to change tasks" is off on the machine (A.4). */
    public const EDITS = ['task.test', 'task.upsert', 'task.schedule', 'task.delete', 'task.enable', 'task.disable', 'settings.update'];

    /** These controls refer to the displayed task definition. Stop, pause and resume target work already in progress. */
    public const REVISION_CONTROLS = ['task.run', 'task.enable', 'task.disable', 'task.delete'];

    private const HOUR = 3600;
    private const DAY = 86400;

    /** How long a command waits for its agent (section 8): run, stop and pause an hour, changes a week, updates 3 days. */
    public const TTL = [
        'task.run' => self::HOUR,
        'task.test' => 300,
        ApplicationTasks::ANALYZE => 300,
        'task.stop' => self::HOUR,
        'task.pause' => self::HOUR,
        'task.resume' => self::HOUR,
        'task.enable' => 7 * self::DAY,
        'task.disable' => 7 * self::DAY,
        'task.upsert' => 7 * self::DAY,
        'task.schedule' => 7 * self::DAY,
        'task.delete' => 7 * self::DAY,
        'settings.update' => 7 * self::DAY,
        'log.fetch' => self::DAY,
        'inventory.refresh' => self::DAY,
        'update.install' => 3 * self::DAY,
        'sevenzip.update' => 3 * self::DAY,
        RemoteRestore::LIST => 600,
        RemoteRestore::START => 600,
        RemoteRestore::STATUS => 600,
        RemoteRestore::STOP => 600,
    ];

    /** Commands that only flip something on the agent: a second identical one while the first waits is pointless. */
    private const IDEMPOTENT = ['task.test', 'task.run', 'task.stop', 'task.pause', 'task.resume', 'task.enable', 'task.disable',
                                'task.delete', 'log.fetch', 'inventory.refresh', ...RemoteRestore::COMMANDS];

    private const JSON_FLAGS = JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES;

    public function __construct(private readonly Db $db, private readonly Notices $notices)
    {
    }

    /** Queues a command and returns its id. */
    public function create(string $agentId, string $kind, object|array $payload, int $ttlSeconds, ?int $userId = null, ?string $login = null): string
    {
        $payload = json_decode(json_encode((object) $payload, self::JSON_FLAGS), false);
        if (str_starts_with(strtolower($kind), 'workspace.') || strtolower($kind) === RemoteRestore::EXPORT) {
            throw new \DomainException('workspace.denied');
        }
        if (ApplicationTasks::bound($kind, $payload)) {
            throw new \DomainException('application.denied');
        }
        return $this->db->transaction(function () use ($agentId, $kind, $payload, $ttlSeconds, $userId, $login) {
            Workspace::ordinary($this->db, $agentId, $userId, true);
            $this->checkUnbound($agentId, $kind, $payload, self::taskIdOf($kind, $payload));
            return $this->insert($agentId, $kind, $payload, $ttlSeconds, $userId, $login);
        });
    }

    private function insert(string $agentId, string $kind, object $payload, int $ttlSeconds, ?int $userId, ?string $login): string
    {
        $id = Crypto::uuid4();
        $now = time();
        $this->db->exec(
            'INSERT INTO commands (id, agent_id, kind, task_id, payload, created_by, created_by_login, created_at, expires_at, workspace_revision)
             VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
            [$id, $agentId, $kind, self::taskIdOf($kind, $payload), json_encode($payload, self::JSON_FLAGS),
             $userId, $login, Time::db($now), Time::db($now + $ttlSeconds), Workspace::ordinary($this->db, $agentId, $userId, true)]
        );
        return $id;
    }

    /**
     * Queues a command from the site with the lifetime of its kind and returns its id.
     *
     * - A repeated simple command (run, stop, enable…) for the same task that has not been delivered yet is not
     *   queued twice: the waiting one is returned.
     * - A new task.upsert replaces an undelivered task.upsert of the same task: the agent gets only the latest edit, and
     *   ordinary edits retain passwords entered earlier. Template confirmations always stand alone.
     * - A new update.install or sevenzip.update replaces an undelivered one of the same kind.
     *
     * @param array{id: int, login: string}|null $user
     */
    public function queue(string $agentId, string $kind, object|array $payload, ?array $user): string
    {
        if (!isset(self::TTL[$kind])) {
            throw new \InvalidArgumentException("Unknown command $kind");
        }
        $payload = json_decode(json_encode((object) $payload, self::JSON_FLAGS), false);
        $taskId = self::taskIdOf($kind, $payload);
        return $this->db->transaction(function () use ($agentId, $kind, $payload, $taskId, $user) {
            Workspace::ordinary($this->db, $agentId, $user['id'] ?? null, true);
            if (ApplicationTasks::bound($kind, $payload)) {
                return $this->queueApplication($agentId, $kind, $payload, $taskId, $user);
            }
            $this->checkUnbound($agentId, $kind, $payload, $taskId);
            $waiting = $this->db->all(
                "SELECT id, payload FROM commands
                 WHERE agent_id = ? AND kind = ? AND status = 'queued' AND expires_at > ?" . ($taskId === null ? '' : ' AND task_id = ?')
                . ' ORDER BY created_at FOR UPDATE',
                array_merge([$agentId, $kind, Time::now()], $taskId === null ? [] : [$taskId])
            );
            if (in_array($kind, self::IDEMPOTENT, true)) {
                foreach ($waiting as $row) {
                    $previous = json_decode($row['payload'], true);
                    if (($previous['base_revision'] ?? null) === ($payload->base_revision ?? null)
                        && $previous == json_decode(json_encode($payload), true)) {
                        return $row['id'];
                    }
                }
                $waiting = [];
            }
            // A blank field on a template confirmation keeps the password on the machine. Never
            // inherit a secret from a superseded distribution or turn it into an ordinary edit.
            if ($kind === 'task.upsert' && empty($payload->require_base_revision)) {
                foreach ($waiting as $row) {
                    $old = json_decode($row['payload'], false);
                    if (!empty($old->require_base_revision) || $this->db->value(
                        'SELECT 1 FROM template_links WHERE agent_id = ? AND task_id = ? AND command_id = ? FOR UPDATE',
                        [$agentId, $taskId, $row['id']]
                    )) {
                        throw new \DomainException('commands.error.task_sync');
                    }
                    if (isset($old->secrets) && is_object($old->secrets)) {
                        $payload->secrets = is_object($payload->secrets ?? null) ? $payload->secrets : new \stdClass();
                        foreach (get_object_vars($old->secrets) as $credentialId => $secret) {
                            if (!property_exists($payload->secrets, $credentialId)) {
                                $payload->secrets->$credentialId = $secret;
                            }
                        }
                    }
                }
            }
            $id = $this->insert($agentId, $kind, $payload, self::TTL[$kind], $user['id'] ?? null, $user['login'] ?? null);
            if (in_array($kind, ['task.upsert', 'update.install', 'sevenzip.update'], true)) {
                foreach ($waiting as $row) {
                    $this->db->exec(
                        "UPDATE commands SET status = 'cancelled', superseded_by = ?, result_at = ?, payload = ? WHERE id = ? AND status = 'queued'",
                        [$id, Time::now(), json_encode(self::withoutSecrets(json_decode($row['payload'], false)), self::JSON_FLAGS), $row['id']]
                    );
                }
            }
            return $id;
        });
    }

    private function checkUnbound(string $agentId, string $kind, object $payload, ?string $taskId): void
    {
        $task = $taskId === null ? null : $this->db->one('SELECT * FROM tasks WHERE agent_id = ? AND id = ? FOR UPDATE', [$agentId, $taskId]);
        if ($kind === 'task.test') {
            $agent = $this->db->one('SELECT * FROM agents WHERE id = ?', [$agentId]);
            if (TaskTests::payload($agent, $task) !== (array) $payload) {
                throw new \DomainException('task.test.changed');
            }
            return;
        }
        if (Workspace::databaseTask($task) || isset($payload->workspace_database)) {
            $agent = $this->db->one('SELECT * FROM agents WHERE id = ?', [$agentId]);
            if (!self::databaseControl($agent, $task, $kind, $payload)) {
                throw new \DomainException('workspace.denied');
            }
            return;
        }
        if (($kind === 'task.upsert' && (isset($payload->task->application) || Workspace::protectedDefinition((array) ($payload->task ?? []))))
            || ($taskId !== null && self::guarded($kind, $task))) {
            throw new \DomainException('application.local');
        }
        if (in_array($kind, self::REVISION_CONTROLS, true)) {
            // Internal callers can bind at enqueue time. Web forms already carry the revision the operator saw.
            if (!property_exists($payload, 'base_revision')) {
                $payload->base_revision = (int) ($task['revision'] ?? 0);
            }
            if (!self::matchesControl($task, $payload)) {
                throw new \DomainException('commands.error.task_changed');
            }
        }
    }

    private static function matchesControl(?array $task, object $payload): bool
    {
        return $task !== null && !$task['deleted'] && (int) $task['revision'] > 0
            && ($payload->task_id ?? null) === $task['id'] && ($payload->base_revision ?? null) === (int) $task['revision']
            && count((array) $payload) === 2;
    }

    /** Called after Workspace::ordinary (or its delivery-time equivalent) verified the owner.
     * An explicit database marker is mandatory for deletion, so an old queued delete cannot apply here. */
    private static function databaseControl(?array $agent, ?array $task, string $kind, object $payload): bool
    {
        if (!$agent || !$agent['workspace_managed'] || !$agent['allow_remote_edit'] || $agent['status'] !== 'approved'
            || !Agents::isLinux($agent) || empty(json_decode($agent['workspace'] ?? 'null', true)['database'])
            || !Workspace::databaseTask($task) || $task['deleted'] || ($payload->task_id ?? null) !== $task['id']) {
            return false;
        }
        if ($kind === 'task.delete') {
            return ($payload->workspace_database ?? null) === true && ($payload->task_revision ?? null) === (int) $task['revision']
                && count((array) $payload) === 3;
        }
        if (!Agents::canRemoteRestore($agent)) {
            return false;
        }
        $fields = match ($kind) {
            RemoteRestore::LIST => ['task_id'],
            RemoteRestore::START => ['task_id', 'set_run_id', 'destination_id'],
            RemoteRestore::STATUS, RemoteRestore::STOP => ['task_id', 'job_id'],
            default => [],
        };
        if (!$fields || count((array) $payload) !== count($fields)) {
            return false;
        }
        foreach ($fields as $field) {
            if (!is_string($payload->$field ?? null) || !preg_match(WorkspaceProtocol::UUID, $payload->$field)) {
                return false;
            }
        }
        return true;
    }

    private static function guarded(string $kind, ?array $task): bool
    {
        return in_array($kind, ['task.stop', 'task.pause', 'task.resume'], true)
            ? ApplicationTasks::localOnly($task) : ApplicationTasks::protectedTask($task);
    }

    /** Serialize requests across web sessions. Local approval and the binding must still match the page the operator saw. */
    private function queueApplication(string $agentId, string $kind, object $payload, ?string $taskId, ?array $user): string
    {
        $agent = $this->db->one('SELECT * FROM agents WHERE id = ? FOR UPDATE', [$agentId]);
        $task = $this->db->one('SELECT * FROM tasks WHERE agent_id = ? AND id = ? FOR UPDATE', [$agentId, $taskId]);
        $expected = $agent && $task ? ApplicationTasks::payload($agent, $task, $kind) : null;
        if (!isset($user['id'], $user['login']) || $expected === null || (array) $payload !== $expected) {
            throw new \DomainException('application.denied');
        }
        // One active analysis per machine, plus a cooldown even if a command completes or is cancelled immediately.
        if ($kind === ApplicationTasks::ANALYZE && $this->db->value(
            "SELECT id FROM commands WHERE agent_id = ? AND kind = ?
                AND (created_at > ? OR (status IN ('queued','delivered') AND expires_at > ?)) LIMIT 1 FOR UPDATE",
            [$agentId, $kind, Time::db(time() - 60), Time::now()]
        ) !== null) {
            throw new \DomainException('application.busy');
        }
        if ($kind === 'task.run') {
            $waiting = $this->db->one("SELECT id, payload FROM commands WHERE agent_id = ? AND task_id = ? AND kind = ?
                AND status IN ('queued','delivered') AND expires_at > ? LIMIT 1 FOR UPDATE", [$agentId, $taskId, $kind, Time::now()]);
            if ($waiting !== null) {
                if (json_decode($waiting['payload'], true) === $expected) {
                    return $waiting['id'];
                }
                throw new \DomainException('application.busy');
            }
        }
        return $this->insert($agentId, $kind, (object) $expected, self::TTL[ApplicationTasks::ANALYZE], $user['id'], $user['login']);
    }

    /** Withdraws a command that has not been delivered yet. Returns false when it is too late. */
    public function cancel(string $agentId, string $commandId): bool
    {
        return $this->db->transaction(function () use ($agentId, $commandId) {
            $row = $this->db->one(
                "SELECT payload FROM commands WHERE id = ? AND agent_id = ? AND status = 'queued' AND kind NOT LIKE 'workspace.%' FOR UPDATE",
                [strtolower($commandId), $agentId]
            );
            if ($row === null) {
                return false;
            }
            $this->db->exec(
                "UPDATE commands SET status = 'cancelled', result_at = ?, payload = ? WHERE id = ?",
                [Time::now(), json_encode(self::withoutSecrets(json_decode($row['payload'], false)), self::JSON_FLAGS), strtolower($commandId)]
            );
            return true;
        });
    }

    public function find(string $id): ?array
    {
        return $this->db->one('SELECT * FROM commands WHERE id = ?', [strtolower($id)]);
    }

    /** Latest commands of a machine, newest first, with the task names. */
    public function forAgent(string $agentId, int $limit = 20): array
    {
        return $this->db->all(
            'SELECT c.*, t.name AS task_name FROM commands c
             LEFT JOIN tasks t ON t.agent_id = c.agent_id AND t.id = c.task_id
             WHERE c.agent_id = ? AND c.kind NOT LIKE \'workspace.%\' ORDER BY c.created_at DESC, c.id LIMIT ?',
            [$agentId, $limit]
        );
    }

    public function forTask(string $agentId, string $taskId, int $limit = 10): array
    {
        return $this->db->all(
            "SELECT * FROM commands WHERE agent_id = ? AND task_id = ? AND kind NOT LIKE 'workspace.%' ORDER BY created_at DESC, id LIMIT ?",
            [$agentId, $taskId, $limit]
        );
    }

    /**
     * The latest edit of a task from the site that the agent has not confirmed yet (queued or delivered), or null.
     * Its payload still holds the task as it was saved; secrets are erased once delivered.
     */
    public function pendingUpsert(string $agentId, string $taskId): ?array
    {
        return $this->db->one(
            "SELECT * FROM commands WHERE agent_id = ? AND task_id = ? AND kind = 'task.upsert' AND status IN ('queued', 'delivered')
             AND expires_at > ? ORDER BY created_at DESC LIMIT 1",
            [$agentId, $taskId, Time::now()]
        );
    }

    /** Commands of one kind that wait for the agents (queued or delivered), by agent id. */
    public function waiting(string $kind): array
    {
        $result = [];
        foreach ($this->db->all(
            "SELECT agent_id, payload, status, created_at FROM commands WHERE kind = ? AND status IN ('queued', 'delivered') AND expires_at > ?
             ORDER BY created_at",
            [$kind, Time::now()]
        ) as $row) {
            $result[$row['agent_id']] = $row + ['data' => json_decode($row['payload'], true) ?: []];
        }
        return $result;
    }

    /** A local edit may have arrived after the template was queued. The caller holds the agent lock. */
    private function checkTemplateDelivery(string $agentId, array $row, object $payload, ?array $task, ?int $configRevision,
        ?array $heartbeat): bool
    {
        $link = $this->db->one(
            'SELECT l.id_namespace, l.base_revision, t.uuid, t.credentials
             FROM template_links l JOIN templates t ON t.id = l.template_id
             WHERE l.agent_id = ? AND l.task_id = ? AND l.command_id = ?',
            [$agentId, $row['task_id'], $row['id']]
        );
        if ($link === null && !isset($payload->require_base_revision)) {
            return true; // Ordinary task editor, still last-write-wins.
        }
        $agent = $this->db->one('SELECT status, allow_remote_edit, config_revision, credentials, edition, agent_version,
            cloud_destinations, IF(task_path_checks IS NULL, NULL, 1) AS task_path_checks FROM agents WHERE id = ?', [$agentId]);
        if ($agent['config_revision'] === null || (int) $agent['config_revision'] !== $configRevision) {
            return false; // The heartbeat requests a new snapshot. Keep the edit queued until it arrives.
        }
        $base = $payload->base_revision ?? null;
        if ($link === null || $link['id_namespace'] === null
            || Templates::machineId($link, $link['id_namespace'], $link['uuid']) !== $row['task_id']
            || ($payload->task->id ?? null) !== $row['task_id'] || !is_int($base)
            || ($link['base_revision'] !== null && (int) $link['base_revision'] !== $base)
            || ($task === null ? $base !== 0 : $task['deleted'] || (int) $task['revision'] !== $base
                || !str_starts_with((string) $task['updated_by'], 'server:'))
            || $agent['status'] !== 'approved' || TaskEdits::remoteEditOff($agent)) {
            $this->cancel($agentId, $row['id']);
            return false;
        }
        $queued = json_decode($row['payload'], true);
        if (!self::templateAccountsMatch($link, $queued, TaskEdits::credentials($agent))) {
            $this->cancel($agentId, $row['id']);
            return false;
        }
        // An upgrade or downgrade can change capabilities without a new configuration snapshot.
        // Check the requested revision against this heartbeat even if another one has since arrived.
        if (Templates::destinationError($queued['task'], $heartbeat ?? $agent) !== null) {
            return false; // Leave it queued for a compatible client, subject to the original expiry.
        }
        $payload->require_base_revision = true; // Also guard commands queued before migration 027.
        return true;
    }

    /** Reused accounts have no secret in the payload. Fail closed if their identity can no longer be verified. */
    private static function templateAccountsMatch(array $link, array $payload, array $accounts): bool
    {
        $expected = $payload['secrets'] ?? [];
        foreach (Templates::credentialMap($link['credentials']) as $ref => $account) {
            $expected[Templates::machineId($link, $link['id_namespace'], $ref)] ??= $account;
        }
        $cloud = [];
        foreach ($payload['task']['destinations'] ?? [] as $d) {
            if (in_array($d['kind'] ?? '', TaskForm::CLOUD_KINDS, true)) {
                $id = $d['credential_id'] ?? '';
                // Recheck the latest A.6. An older pending cloud distribution without a binding
                // must be reviewed again because we cannot tell which user was originally selected.
                if (!is_string($id) || isset($payload['secrets'][$id]) || !isset($payload['cloud_bindings'][$id])
                    || $payload['cloud_bindings'][$id] !== Templates::cloudBinding($accounts[$id] ?? null, $d['kind'])) {
                    return false;
                }
                $cloud[$id] = true;
            }
        }
        if (array_key_exists('cloud_bindings', $payload)
            && ($cloud === [] || !is_array($payload['cloud_bindings']) || count($cloud) !== count($payload['cloud_bindings']))) {
            return false;
        }
        $refs = TaskForm::credentialRefs($payload['task']);
        foreach ($refs as $id) {
            if (isset($cloud[$id])) {
                continue;
            }
            if (!isset($expected[$id]) || (isset($accounts[$id])
                ? !Templates::sameAccount($accounts[$id], $expected[$id]) : !isset($payload['secrets'][$id]))) {
                return false;
            }
        }
        return array_diff(array_keys($payload['secrets'] ?? []), $refs) === [];
    }

    /**
     * Takes the queued, unexpired commands of an agent for the heartbeat response and marks them delivered.
     * Encrypted secrets are erased from the stored payload once delivered (section 4).
     *
     * @return list<array{id: string, kind: string, payload: object, expires_at: string}>
     */
    public function deliver(string $agentId, bool $remoteRestore = false, bool $scheduleEdit = false, string $edition = '', int $applicationVersion = 0, ?array $workspace = null,
        ?string $restoreExport = null, ?int $configRevision = null, ?array $heartbeat = null): array
    {
        return $this->db->transaction(function () use ($agentId, $remoteRestore, $scheduleEdit, $edition, $applicationVersion, $workspace, $restoreExport, $configRevision, $heartbeat) {
            $authority = $this->db->one('SELECT workspace_managed, workspace, config_revision FROM agents WHERE id = ? FOR UPDATE', [$agentId]);
            $currentSnapshot = $authority['config_revision'] !== null && (int) $authority['config_revision'] === $configRevision;
            $managed = !empty($authority['workspace_managed']);
            $revision = $managed ? (json_decode($authority['workspace'] ?? 'null', true)['revision'] ?? null) : null;
            $workspaceCommands = $managed
                ? (new Workspace($this->db))->deliver($agentId, $edition === Agents::LINUX ? $workspace : null) : [];
            $rows = $this->db->all(
                "SELECT id, kind, task_id, payload, expires_at, created_by, workspace_revision, restore_export_epoch FROM commands
                 WHERE agent_id = ? AND status = 'queued' AND expires_at > ? AND restore_obsolete = 0 AND kind NOT LIKE 'workspace.%'"
                 . ($remoteRestore ? '' : " AND (kind NOT LIKE 'restore.%' OR kind = 'restore.export')")
                 . ($scheduleEdit ? " AND (schedule_after IS NULL OR EXISTS (SELECT 1 FROM commands previous
                        WHERE previous.id = commands.schedule_after AND previous.agent_id = commands.agent_id AND previous.status = 'done'))"
                     : " AND kind <> 'task.schedule'") . ' ORDER BY created_at, id FOR UPDATE',
                [$agentId, Time::now()]
            );
            $now = Time::now();
            $result = [];
            foreach ($rows as $row) {
                if ($row['workspace_revision'] !== $revision || ($managed && (!$revision || $edition !== Agents::LINUX
                    || $revision !== ($workspace['revision'] ?? null) || !$this->db->value(
                        'SELECT id FROM users WHERE id = ? AND disabled = 0 AND workspace_owner = 1 FOR UPDATE', [$row['created_by']])))) {
                    $this->cancel($agentId, $row['id']);
                    continue;
                }
                $payload = json_decode($row['payload'], false) ?? new \stdClass();
                if ($row['kind'] === 'settings.update') {
                    $agent ??= $this->db->one('SELECT * FROM agents WHERE id = ?', [$agentId]);
                    if (!$agent || !ServiceSettings::canDeliver($agent, $payload, $configRevision)) {
                        $this->cancel($agentId, $row['id']);
                        continue;
                    }
                }
                if ($row['kind'] === 'task.test') {
                    $agent ??= $this->db->one('SELECT * FROM agents WHERE id = ?', [$agentId]);
                    $saved = $this->db->one('SELECT * FROM tasks WHERE agent_id = ? AND id = ?', [$agentId, $row['task_id']]);
                    if (TaskTests::payload($agent, $saved) !== (array) $payload) {
                        $this->cancel($agentId, $row['id']);
                        continue;
                    }
                }
                if ($row['kind'] === 'log.fetch' && is_string($payload->run_id ?? null)
                    && ApplicationTasks::privateRun($this->db, $agentId, $payload->run_id)) {
                    $this->cancel($agentId, $row['id']);
                    continue;
                }
                // Recheck local approval, signed heartbeat capability and the entire binding at delivery.
                // This stops a queued ordinary edit when the same task has since become protected.
                $bound = ApplicationTasks::bound($row['kind'], $payload);
                if ($row['kind'] === RemoteRestore::EXPORT) {
                    $agent ??= $this->db->one('SELECT * FROM agents WHERE id = ?', [$agentId]);
                    if (!$remoteRestore || $edition !== Agents::LINUX || !$agent || $restoreExport === null
                        || $restoreExport !== $agent['restore_export'] || !(new RestoreExport($this->db))->authorized($agent, $row)) {
                        $this->cancel($agentId, $row['id']);
                        continue;
                    }
                } elseif ($bound || $row['task_id'] !== null || in_array($row['kind'], self::REVISION_CONTROLS, true)) {
                    $task = $this->db->one('SELECT * FROM tasks WHERE agent_id = ? AND id = ?', [$agentId, $row['task_id']]);
                    // A.6 confirms the old rows after re-registration and tells us about local deletions.
                    if ($row['kind'] === 'task.upsert' && (($task !== null && !$currentSnapshot)
                        || !$this->checkTemplateDelivery($agentId, $row, $payload, $task, $configRevision, $heartbeat))) {
                        continue;
                    }
                    if (Workspace::databaseTask($task) || isset($payload->workspace_database)) {
                        $agent ??= $this->db->one('SELECT * FROM agents WHERE id = ?', [$agentId]);
                        if (!$managed || !self::databaseControl($agent, $task, $row['kind'], $payload)) {
                            $this->cancel($agentId, $row['id']);
                            continue;
                        }
                    } elseif ($bound || self::guarded($row['kind'], $task)) {
                        $agent ??= $this->db->one('SELECT * FROM agents WHERE id = ?', [$agentId]);
                        if (!$bound || $applicationVersion !== 1 || $edition !== Agents::LINUX || !$agent || !$task
                            || (array) $payload !== ApplicationTasks::payload($agent, $task, $row['kind'])) {
                            $this->cancel($agentId, $row['id']);
                            continue;
                        }
                    } elseif (in_array($row['kind'], self::REVISION_CONTROLS, true)) {
                        // Never rebind an old command, including an unversioned one left by a previous Panel.
                        if (!self::matchesControl($task, $payload)) {
                            $this->cancel($agentId, $row['id']);
                            continue;
                        }
                        if (!$currentSnapshot) {
                            continue; // Wait for the snapshot requested by this heartbeat, also after re-registration.
                        }
                    }
                }
                // The client may have changed edition since this edit was queued. Never send part of a task.
                if ($row['kind'] === 'task.upsert' && TaskForm::editError((array) ($payload->task ?? []), $edition) !== null) {
                    continue;
                }
                $result[] = ['id' => $row['id'], 'kind' => $row['kind'], 'payload' => $payload, 'expires_at' => Time::iso($row['expires_at']),
                    ...($managed ? ['workspace_revision' => $revision] : [])];
                $this->db->exec(
                    "UPDATE commands SET status = 'delivered', delivered_at = ?, payload = ? WHERE id = ?",
                    [$now, json_encode(self::withoutSecrets($payload), self::JSON_FLAGS), $row['id']]
                );
            }
            return [...$result, ...$workspaceCommands];
        });
    }

    /** commands/{id}/result. A repeated result of a finished command changes nothing. */
    public function result(string $agentId, string $commandId, Input $in, bool $https = false): void
    {
        $status = $in->enum('status', self::RESULT_STATUSES);
        $command = $this->db->one('SELECT agent_id, kind, task_id, payload, status, delivered_at, restore_obsolete, restore_export_permitted_at FROM commands WHERE id = ?', [strtolower($commandId)]);
        if ($command === null || $command['agent_id'] !== $agentId) {
            throw new InvalidInput("command $commandId is not known for this agent");
        }
        if (str_starts_with($command['kind'], 'workspace.')) {
            if (!$https) {
                throw new InvalidInput('workspace requires HTTPS');
            }
            (new Workspace($this->db))->result($agentId, strtolower($commandId), $status, $in);
            return;
        }
        $restore = in_array($command['kind'], RemoteRestore::COMMANDS, true);
        if ($command['kind'] === RemoteRestore::EXPORT && (!$https || ($status === 'done' && !$command['restore_export_permitted_at']))) {
            throw new InvalidInput('restore export requires approval');
        }
        if ($restore && ($command['delivered_at'] === null || !empty($command['restore_obsolete']))) {
            throw new InvalidInput('restore command was not delivered to this registration');
        }
        if (in_array($command['status'], ['done', 'failed', 'rejected'], true)) {
            return;
        }
        $payload = json_decode($command['payload'], true);
        $data = $restore ? RemoteRestore::result($command['kind'], $command['kind'] === RemoteRestore::START
            ? strtolower($commandId) : ($payload['job_id'] ?? null), $status, $in) : null;
        $bound = ApplicationTasks::bound($command['kind'], (object) $payload);
        // Diagnostics belong to the machine. Only the next signed heartbeat can update readiness.
        $message = $restore || $bound || !empty($payload['workspace_database']) ? null : $in->string('message', 65535, true);
        $changed = $command['kind'] === 'task.upsert'
            ? $this->upsertResult($agentId, strtolower($commandId), $command['task_id'], $status, $message)
            : $this->db->exec(
                "UPDATE commands SET status = ?, result_message = ?, result_data = ?, result_at = ?
                 WHERE id = ? AND restore_obsolete = 0 AND status NOT IN ('done', 'failed', 'rejected')"
                 . ($bound ? " AND status = 'delivered' AND expires_at > ? AND agent_id = ?" : ''),
                [$status, $message, $data === null ? null : json_encode($data, self::JSON_FLAGS), Time::now(), strtolower($commandId),
                 ...($bound ? [Time::now(), $agentId] : [])]
            );
        if ($changed !== 0 && $status !== 'done') {
            if ($command['kind'] === 'task.schedule') {
                $this->db->exec("UPDATE commands SET status='cancelled', result_at=?
                    WHERE schedule_after=? AND agent_id=? AND status='queued'", [Time::now(), strtolower($commandId), $agentId]);
            }
            $taskId = $command['task_id'] ?? ($payload['task_id'] ?? null);
            $this->notices->add('command.failed', $agentId, is_string($taskId) ? $taskId : null,
                ['kind' => $command['kind'], 'status' => $status, 'message' => (string) $message]);
        }
    }

    /** Store the outcome on the exact link before command history can expire. Never revive a cancelled registration. */
    private function upsertResult(string $agentId, string $commandId, ?string $taskId, string $status, ?string $message): int
    {
        return $this->db->transaction(function () use ($agentId, $commandId, $taskId, $status, $message) {
            // Same order as Templates::apply and Agents::replace.
            $this->db->value('SELECT id FROM agents WHERE id = ? FOR UPDATE', [$agentId]);
            $changed = $this->db->exec(
                "UPDATE commands SET status = ?, result_message = ?, result_at = ?
                 WHERE id = ? AND agent_id = ? AND status IN ('delivered', 'expired') AND delivered_at IS NOT NULL",
                [$status, $message, Time::now(), $commandId, $agentId]
            );
            if ($changed !== 0) {
                $this->db->exec(
                    'UPDATE template_links SET command_done = ? WHERE agent_id = ? AND task_id = ? AND command_id = ?',
                    [$status === 'done', $agentId, $taskId, $commandId]
                );
            }
            return $changed;
        });
    }

    /**
     * Commands whose time is up become expired, and the secrets still in them are erased (section 11).
     * A delivered command that never reported back expires too. Application commands do not accept late results.
     */
    public function expire(int $now): int
    {
        $rows = $this->db->all(
            "SELECT id, payload FROM commands WHERE status IN ('queued', 'delivered') AND expires_at <= ?",
            [Time::db($now)]
        );
        foreach ($rows as $row) {
            $payload = json_decode($row['payload'], false) ?? new \stdClass();
            // Only a command that never left the queue is known not to have applied. Keep that fact
            // when history is purged, without guessing the outcome of a delivery that got no reply.
            $this->db->exec(
                "UPDATE commands c LEFT JOIN template_links l
                    ON l.command_id = c.id AND l.agent_id = c.agent_id AND l.task_id = c.task_id
                    AND c.kind = 'task.upsert' AND c.status = 'queued' AND c.delivered_at IS NULL
                 SET c.status = 'expired', c.payload = ?, l.command_done = 0
                 WHERE c.id = ? AND c.status IN ('queued', 'delivered')",
                [json_encode(self::withoutSecrets($payload), self::JSON_FLAGS), $row['id']]
            );
        }
        $this->db->exec("UPDATE commands SET payload = JSON_REMOVE(payload, '$.cloud.envelope'),
            result_data = JSON_REMOVE(result_data, '$.cloud.login') WHERE kind = 'workspace.cloud' AND expires_at <= ?
                AND (JSON_CONTAINS_PATH(payload, 'one', '$.cloud.envelope')
                    OR JSON_CONTAINS_PATH(result_data, 'one', '$.cloud.login'))", [Time::db($now)]);
        // Approval tokens and installation instructions are short-lived. Keep the operation metadata.
        $this->db->exec("UPDATE commands SET payload = JSON_REMOVE(payload, '$.helper.confirmation', '$.database.confirmation', '$.application.confirmation'),
            result_data = JSON_REMOVE(result_data, '$.helper.confirmation', '$.helper.install_block', '$.database.confirmation', '$.application.plan.confirmation')
            WHERE kind IN ('workspace.helper', 'workspace.database', 'workspace.application') AND expires_at <= ?
                AND (JSON_CONTAINS_PATH(payload, 'one', '$.helper.confirmation', '$.database.confirmation', '$.application.confirmation')
                    OR JSON_CONTAINS_PATH(result_data, 'one', '$.helper.confirmation', '$.helper.install_block', '$.database.confirmation', '$.application.plan.confirmation'))", [Time::db($now)]);
        return count($rows);
    }

    /** The task a command is about: payload.task_id, or the id of the task in task.upsert. */
    private static function taskIdOf(string $kind, object $payload): ?string
    {
        $id = $kind === 'task.upsert' ? ($payload->task->id ?? null) : ($payload->task_id ?? null);
        return is_string($id) && preg_match('/^[0-9a-f-]{36}$/i', $id) ? strtolower($id) : null;
    }

    private static function withoutSecrets(object $payload): object
    {
        $copy = json_decode(json_encode($payload), false);
        if (is_object($copy->cloud ?? null)) {
            unset($copy->cloud->envelope);
        }
        if (is_object($copy->settings ?? null)) {
            unset($copy->settings->program_password_hash);
        }
        if (isset($copy->secrets) && is_object($copy->secrets)) {
            foreach (get_object_vars($copy->secrets) as $secret) {
                if (is_object($secret) && property_exists($secret, 'secret_enc')) {
                    $secret->secret_enc = null;
                }
            }
        }
        return $copy;
    }
}
