<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Crypto;
use Custos\Infra\Db;
use Custos\Infra\Time;

/**
 * Machine-specific rights intersect the agent's local grant on every dispatch, acknowledgement and read.
 * A command ID identifies one operation across repeated heartbeats, page refreshes and delivery failures.
 */
final class Workspace
{
    private const JSON = JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES | JSON_THROW_ON_ERROR;
    private const TTL = 300;
    public const RIGHTS = ['browse', 'check', 'helper', 'run', 'database', 'run_database', 'application'];

    public function __construct(private readonly Db $db)
    {
    }

    /** Older commands can alter tasks, scripts and destinations. Their entry points remain owner-only
     * after opt-in, even during disconnects, a downgrade, or a temporarily missing heartbeat field. */
    public static function ordinary(Db $db, string $agentId, ?int $userId, bool $lock = false): ?string
    {
        $agent = $db->one('SELECT workspace_managed, workspace FROM agents WHERE id = ?' . ($lock ? ' FOR UPDATE' : ''), [$agentId]);
        if (empty($agent['workspace_managed'])) {
            return null;
        }
        if (!$userId || !$db->value('SELECT id FROM users WHERE id = ? AND disabled = 0 AND workspace_owner = 1', [$userId])) {
            throw new \DomainException('workspace.denied');
        }
        return json_decode($agent['workspace'] ?? 'null', true)['revision'] ?? throw new \DomainException('workspace.denied');
    }

    /** A workspace grant ID is local to the executor. Never let the general editor carry or clone it. */
    public static function protectedDefinition(array $task): bool
    {
        if (isset($task['workspace_helper']) || self::databaseReference($task)) {
            return true;
        }
        foreach ((array) ($task['sources'] ?? []) as $source) {
            if (isset(((array) $source)['snapshot_grant_id'])) {
                return true;
            }
        }
        return false;
    }

    /** Match all protected markers recognised by the client, including partial imports. */
    public static function databaseReference(array $task): bool
    {
        $keys = ['workspace_database', 'workspace_database_id', 'workspace_instance_id', 'workspacedatabaseid', 'workspaceinstanceid'];
        // Check the original keys separately. Folding an entire object first can let one alias hide another.
        foreach ($task as $key => $value) {
            $key = strtolower((string) $key);
            if ($value !== null && in_array($key, $keys, true)) {
                return true;
            }
            if ($key === 'db_servers' || $key === 'dbservers') {
                foreach ((array) $value as $server) {
                    if (array_intersect($keys, array_map('strtolower', array_keys((array) $server)))) {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    public static function protectedTask(?array $task): bool
    {
        return self::protectedDefinition($task['def'] ?? json_decode($task['data'] ?? '{}', true) ?? []);
    }

    /** Only an explicit, unambiguous projection can opt in to file restore and dedicated run controls. */
    public static function databaseTask(?array $task): bool
    {
        $definition = $task['def'] ?? json_decode($task['data'] ?? '{}', true) ?? [];
        return ($definition['workspace_database'] ?? null) === true
            && !isset($definition['workspace_helper']) && !isset($definition['application']);
    }

    public static function capability(string $ability): string
    {
        return match ($ability) {
            'run' => 'helper',
            'run_database' => 'database',
            default => $ability,
        };
    }

    public static function revokeUser(Db $db, int $userId): void
    {
        $db->exec('DELETE FROM workspace_access WHERE user_id = ?', [$userId]);
        self::invalidate($db, null, $userId);
    }

    public static function invalidate(Db $db, ?string $agentId, ?int $userId = null): void
    {
        if ($agentId === null && $userId === null) {
            throw new \LogicException('Missing workspace scope');
        }
        $db->exec("UPDATE commands SET
            result_at = COALESCE(result_at, ?), status = IF(status IN ('queued','delivered'), 'cancelled', status),
            payload = '{}', result_data = NULL, restore_obsolete = 1
            WHERE kind LIKE 'workspace.%' AND restore_obsolete = 0"
            . ($agentId === null ? '' : ' AND agent_id = ?') . ($userId === null ? '' : ' AND created_by = ?'),
            [Time::now(), ...array_values(array_filter([$agentId, $userId], fn($v) => $v !== null))]);
    }

    public function access(array $agent, int $userId, bool $lock = false): ?array
    {
        if ($agent['status'] !== 'approved' || !Agents::isLinux($agent)) {
            return null;
        }
        $row = $this->db->one('SELECT u.workspace_owner, u.auth_epoch, a.browse, a.check_store, a.helper, a.run_helper,
            a.manage_database, a.run_database, a.manage_application, a.revision, a.lease
            FROM users u LEFT JOIN workspace_access a ON a.user_id = u.id AND a.agent_id = ?
            WHERE u.id = ? AND u.disabled = 0' . ($lock ? ' FOR UPDATE' : ''), [$agent['id'], $userId]);
        if (!$row) {
            return null;
        }
        $caps = (int) $agent['allow_remote_edit'] === 1
            ? WorkspaceProtocol::capabilities(json_decode($agent['workspace'] ?? 'null', true)) : null;
        $owner = (bool) $row['workspace_owner'];
        if (!$owner && ($caps === null || $row['revision'] !== $caps['revision'])) {
            return null;
        }
        $rights = [];
        foreach (['browse' => 'browse', 'check' => 'check_store', 'helper' => 'helper', 'run' => 'run_helper',
            'database' => 'manage_database', 'run_database' => 'run_database', 'application' => 'manage_application'] as $ability => $field) {
            $rights[$ability] = ($caps[self::capability($ability)] ?? false) && ($owner || $row[$field]);
        }
        if (!$owner && !in_array(true, $rights, true)) {
            return null;
        }
        // The general task editor and its credentials are restricted to the workspace owner.
        // These capabilities deliberately have no columns in the delegation table.
        foreach (['cloud', 'sftp'] as $feature) {
            $rights[$feature] = $owner && ($caps[$feature] ?? false);
        }
        $rights['cloud'] = $rights['cloud'] && !empty($agent['cloud_destinations']);
        return ['owner' => $owner, 'rights' => $rights, 'revision' => $caps['revision'] ?? '', 'caps' => $caps, 'epoch' => (int) $row['auth_epoch'], 'lease' => $row['lease'] ?? ''];
    }

    public static function allowed(array $rights, string $action): bool
    {
        if (in_array($action, WorkspaceCloud::ACTIONS, true)) {
            return !empty($rights['cloud']);
        }
        if (in_array($action, WorkspaceSftp::ACTIONS, true)) {
            return !empty($rights['sftp']);
        }
        return match ($action) {
            'list' => $rights['browse'],
            'check' => $rights['check'],
            'connections', 'prepare', 'probe', 'confirm', 'test', 'inspect', 'revoke' => $rights['helper'],
            'plan', 'save' => $rights['helper'] && $rights['check'],
            'review', 'approve' => $rights['helper'] && $rights['run'],
            'run' => $rights['run'],
            'appdiscover', 'appplan', 'appsave' => $rights['application'],
            'dbdiscover', 'dbinspect' => $rights['database'],
            'dbtrial', 'dbrun', 'dbstop' => $rights['database'] && $rights['run_database'],
            'dbplan', 'dbsave' => $rights['database'] && $rights['check'],
            default => false,
        };
    }

    private function agent(string $id): array
    {
        return $this->db->one('SELECT * FROM agents WHERE id = ? FOR UPDATE', [$id])
            ?? throw new \DomainException('workspace.denied');
    }

    private function authorize(string $agentId, array $actor, string $revision): array
    {
        $access = $this->access($this->agent($agentId), (int) $actor['id'], true);
        if (!$access || (int) $actor['auth_epoch'] !== $access['epoch']) {
            throw new \DomainException('workspace.denied');
        }
        if ($access['revision'] === '' || $revision !== $access['revision']) {
            throw new \DomainException('workspace.stale');
        }
        return $access;
    }

    public function release(string $agentId, array $actor): void
    {
        $this->db->transaction(function () use ($agentId, $actor) {
            $agent = $this->agent($agentId);
            $access = $this->access($agent, (int) $actor['id'], true);
            if (empty($access['owner']) || $access['epoch'] !== (int) $actor['auth_epoch']
                || !$agent['workspace_managed'] || !$agent['workspace_revoked'] || $agent['workspace'] !== null
                || !Agents::isOnline($agent, 2)) {
                throw new \DomainException('workspace.denied');
            }
            $this->db->exec('UPDATE agents SET workspace_managed = 0, workspace_revoked = 0 WHERE id = ?', [$agentId]);
            $this->db->exec('DELETE FROM workspace_access WHERE agent_id = ?', [$agentId]);
            self::invalidate($this->db, $agentId);
        });
    }

    public function delegates(string $agentId, string $revision): array
    {
        return $this->db->all('SELECT u.id, u.login, a.browse, a.check_store AS `check`, a.helper, a.run_helper AS run,
            a.manage_database AS `database`, a.run_database, a.manage_application AS application
            FROM users u LEFT JOIN workspace_access a ON a.user_id = u.id AND a.agent_id = ? AND a.revision = ?
            WHERE u.disabled = 0 AND u.workspace_owner = 0 ORDER BY u.login', [$agentId, $revision]);
    }

    public function grant(string $agentId, array $actor, string $revision, int $userId, array $rights): void
    {
        $this->db->transaction(function () use ($agentId, $actor, $revision, $userId, $rights) {
            $access = $this->authorize($agentId, $actor, $revision);
            if (!$access['owner'] || array_diff($rights, self::RIGHTS) || array_diff($rights, array_keys(array_filter($access['rights'])))
                || (in_array('run_database', $rights, true) && !in_array('database', $rights, true))
                || !$this->db->value('SELECT id FROM users WHERE id = ? AND disabled = 0 AND workspace_owner = 0 FOR UPDATE', [$userId])) {
                throw new \DomainException('workspace.denied');
            }
            $previous = $this->db->one('SELECT revision, browse, check_store AS `check`, helper, run_helper AS run,
                manage_database AS `database`, run_database, manage_application AS application
                FROM workspace_access WHERE agent_id = ? AND user_id = ? FOR UPDATE', [$agentId, $userId]);
            if ($previous && $previous['revision'] === $revision
                && array_values(array_filter(self::RIGHTS, fn($k) => $previous[$k])) === array_values($rights)) {
                return;
            }
            $this->db->exec('DELETE FROM workspace_access WHERE agent_id = ? AND user_id = ?', [$agentId, $userId]);
            self::invalidate($this->db, $agentId, $userId);
            if ($rights !== []) {
                $this->db->exec('INSERT INTO workspace_access (agent_id, user_id, revision, lease, browse, check_store,
                    helper, run_helper, manage_database, run_database, manage_application)
                    VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
                    [$agentId, $userId, $revision, bin2hex(random_bytes(16)), ...array_map(fn($k) => in_array($k, $rights, true), self::RIGHTS)]);
            }
        });
    }

    private function matchesTask(string $agentId, array $payload, bool $redelivery = false): bool
    {
        if (isset($payload['sftp']['task_id'])) {
            $input = $payload['sftp'];
            $task = $this->db->one('SELECT revision, data FROM tasks WHERE agent_id = ? AND id = ? AND deleted = 0',
                [$agentId, $input['task_id']]);
            $destination = WorkspaceSftp::destination($task, $input);
            if ($destination) {
                return $input['action'] !== 'confirm' || !isset($destination['server_fingerprint']);
            }
            // The signed task snapshot can arrive before a lost confirmation reply is replayed.
            if ($redelivery && $input['action'] === 'confirm') {
                $input['task_revision']++;
                $updated = WorkspaceSftp::destination($task, $input);
                return ($updated['server_fingerprint'] ?? null) === $input['fingerprint'];
            }
            return false;
        }
        $id = $payload['helper']['task_id'] ?? $payload['database']['task_id'] ?? null;
        if ($id === null) {
            return true;
        }
        $task = $this->db->one('SELECT data FROM tasks WHERE agent_id = ? AND id = ? AND deleted = 0', [$agentId, $id]);
        return isset($payload['database']) ? self::databaseTask($task)
            : $task !== null && (json_decode($task['data'], true)['workspace_helper'] ?? null) === true;
    }

    public function queue(string $agentId, array $actor, string $action, array $form): string
    {
        return $this->db->transaction(function () use ($agentId, $actor, $action, $form) {
            $userId = (int) $actor['id'];
            $access = $this->authorize($agentId, $actor, $form['revision'] ?? '');
            if (!self::allowed($access['rights'], $action)) {
                throw new \DomainException('workspace.denied');
            }
            if (!preg_match(WorkspaceProtocol::UUID, $form['request_id'] ?? '')) {
                throw new \DomainException('workspace.invalid');
            }
            // User-supplied request keys are never agent command IDs.
            $request = hash('sha256', "$agentId:$userId:" . $form['request_id']);
            ksort($form);
            $digest = hash('sha256', $action . "\0" . json_encode($form, self::JSON));
            $old = $this->db->one('SELECT id, workspace_digest, restore_obsolete FROM commands WHERE workspace_request = ? FOR UPDATE', [$request]);
            if ($old !== null) {
                if ($old['restore_obsolete'] || $old['workspace_digest'] !== $digest) {
                    throw new \DomainException('workspace.stale');
                }
                return $old['id'];
            }
            $parent = null;
            if (isset($form['parent'])) {
                $parent = $this->readOperation($agentId, $userId, $access, $form['parent']);
                if (!$parent || $parent['status'] !== 'done' || $parent['expires_at'] <= Time::now()) {
                    throw new \DomainException('workspace.stale');
                }
            }
            $payload = WorkspaceProtocol::request($action, $form, $parent);
            $scope = self::scope($payload);
            if ($action === 'plan' && $payload['helper']['hour'] >= 0 && !$access['rights']['run']) {
                throw new \DomainException('workspace.denied');
            }
            if (($action === 'dbplan' && $payload['database']['hour'] >= 0
                || $action === 'dbsave' && $parent['payload']['database']['hour'] >= 0) && !$access['rights']['run_database']) {
                throw new \DomainException('workspace.denied');
            }
            if (isset($payload[$scope])) {
                $payload[$scope]['operator_id'] = self::operator($agentId, $userId, $access);
            }
            if (!$this->matchesTask($agentId, $payload)) {
                throw new \DomainException('workspace.denied');
            }
            if ($this->db->value("SELECT id FROM commands WHERE agent_id = ? AND created_by = ? AND kind LIKE 'workspace.%'
                AND status IN ('queued','delivered') AND expires_at > ? LIMIT 1 FOR UPDATE", [$agentId, $userId, Time::now()])) {
                throw new \DomainException('workspace.busy');
            }
            if ($action === 'cloudbegin') {
                // Starting over invalidates the operator's previous form and public key.
                $this->db->exec("UPDATE commands SET result_data = JSON_REMOVE(result_data, '$.cloud.login')
                    WHERE agent_id = ? AND created_by = ? AND kind = 'workspace.cloud' AND status = 'done'
                        AND restore_obsolete = 0 AND JSON_CONTAINS_PATH(result_data, 'one', '$.cloud.login')",
                    [$agentId, $userId]);
            }
            if ($action === 'appplan') {
                // The executor keeps just the latest preview for this operator. A stale browser tab
                // must not be able to consume the new confirmation or display an obsolete Save button.
                $this->db->exec("UPDATE commands SET result_data = JSON_REMOVE(result_data, '$.application.plan.confirmation')
                    WHERE agent_id = ? AND created_by = ? AND kind = 'workspace.application' AND status = 'done'
                        AND expires_at > ? AND restore_obsolete = 0 AND JSON_CONTAINS_PATH(result_data, 'one', '$.application.plan.confirmation')",
                    [$agentId, $userId, Time::now()]);
            }
            $kind = 'workspace.' . (isset($payload[$scope]) ? $scope : $action);
            $id = Crypto::uuid4();
            $this->db->exec('INSERT INTO commands
                (id, agent_id, kind, payload, created_by, created_by_login, created_at, expires_at, workspace_request, workspace_digest, workspace_parent)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)', [$id, $agentId, $kind, json_encode($payload, self::JSON),
                    $userId, $actor['login'], Time::now(), Time::db(time() + self::TTL), $request, $digest, $parent['id'] ?? null]);
            if ($parent && ($parent['payload'][$scope]['operator_id'] ?? null) !== $payload[$scope]['operator_id']) {
                throw new \DomainException('workspace.stale');
            }
            if ($parent && $action === 'sftpconfirm') {
                $parent['result']['sftp']['used'] = true;
                $this->db->exec('UPDATE commands SET result_data = ? WHERE id = ?', [json_encode($parent['result'], self::JSON), $parent['id']]);
            }
            if ($parent && ($scope === 'helper' || $action === 'dbsave' || $action === 'appsave' || $action === 'cloudfinish')) {
                // A browser cannot provide or reuse a service-side approval token.
                unset($parent['result'][$scope]['confirmation'], $parent['result']['helper']['host_key_sha256'],
                    $parent['result']['application']['plan']['confirmation'], $parent['result']['cloud']['login']);
                $this->db->exec('UPDATE commands SET result_data = ? WHERE id = ?', [json_encode($parent['result'], self::JSON), $parent['id']]);
            }
            return $id;
        });
    }

    private static function scope(array $payload): string
    {
        return match (true) {
            isset($payload['application']) => 'application',
            isset($payload['database']) => 'database',
            isset($payload['cloud']) => 'cloud',
            isset($payload['sftp']) => 'sftp',
            default => 'helper',
        };
    }

    private static function operator(string $agentId, int $userId, array $access): string
    {
        $rights = $access['rights'];
        foreach (['cloud', 'sftp'] as $feature) {
            if (empty($rights[$feature])) {
                unset($rights[$feature]);
            }
        }
        if (!$rights['application']) {
            unset($rights['application']);
        }
        if (!$rights['database'] && !$rights['run_database']) {
            // Existing Helper confirmations must survive a panel-only upgrade.
            unset($rights['database'], $rights['run_database']);
        }
        return hash('sha256', json_encode([$agentId, $userId, $access['epoch'], $access['revision'], $rights, $access['lease']], self::JSON));
    }

    private function permitted(array $agent, array $row, array $payload): bool
    {
        $access = $this->access($agent, (int) $row['created_by'], true);
        $scope = self::scope($payload);
        return $access && $access['revision'] !== '' && $access['revision'] === ($payload['revision'] ?? null)
            && self::allowed($access['rights'], WorkspaceProtocol::action($row['kind'], $payload))
            && (!isset($payload[$scope]) || $payload[$scope]['operator_id'] === self::operator($agent['id'], (int) $row['created_by'], $access));
    }

    /** Called under the same transaction as the ordinary queue. A lost response only replays the original UUID. */
    public function deliver(string $agentId, ?array $heartbeat): array
    {
        $agent = $this->agent($agentId);
        $rows = $this->db->all("SELECT * FROM commands WHERE agent_id = ? AND kind LIKE 'workspace.%'
            AND status IN ('queued','delivered') AND expires_at > ? AND restore_obsolete = 0 ORDER BY queue_sequence FOR UPDATE", [$agentId, Time::now()]);
        $commands = [];
        foreach ($rows as $row) {
            $payload = json_decode($row['payload'], true);
            if (!$heartbeat || $heartbeat !== json_decode($agent['workspace'] ?? 'null', true)
                || !$this->permitted($agent, $row, $payload) || !$this->matchesTask($agentId, $payload, $row['status'] === 'delivered')) {
                $this->db->exec("UPDATE commands SET status = 'cancelled', payload = '{}', result_at = ? WHERE id = ?", [Time::now(), $row['id']]);
                continue;
            }
            $commands[] = ['id' => $row['id'], 'kind' => $row['kind'], 'payload' => (object) $payload, 'expires_at' => Time::iso($row['expires_at'])];
            if ($row['status'] === 'queued') {
                $this->db->exec("UPDATE commands SET status = 'delivered', delivered_at = ? WHERE id = ?", [Time::now(), $row['id']]);
            }
        }
        return $commands;
    }

    public function result(string $agentId, string $id, string $status, Input $input): void
    {
        $this->db->transaction(function () use ($agentId, $id, $status, $input) {
            $agent = $this->agent($agentId);
            $row = $this->db->one('SELECT * FROM commands WHERE agent_id = ? AND id = ? FOR UPDATE', [$agentId, $id]);
            if (!$row || $row['restore_obsolete'] || !$row['delivered_at'] || $row['expires_at'] <= Time::now()) {
                throw new InvalidInput('workspace command is not active');
            }
            if (in_array($row['status'], Commands::RESULT_STATUSES, true)) {
                return;
            }
            $payload = json_decode($row['payload'], true);
            if ($row['status'] !== 'delivered' || !$this->permitted($agent, $row, $payload)) {
                throw new InvalidInput('workspace approval was withdrawn');
            }
            $data = WorkspaceProtocol::result($row['kind'], $payload, $status, $input->raw('workspace'));
            if (isset($data['database']['instance'])) {
                $prior = $this->db->value("SELECT result_data FROM commands WHERE id = ? AND agent_id = ?
                    AND created_by = ? AND restore_obsolete = 0 AND kind = 'workspace.database' AND status = 'done'",
                    [$row['workspace_parent'], $agentId, $row['created_by']]);
                WorkspaceDatabase::verifySelection($data['database'], json_decode($prior ?? 'null', true)['database'] ?? []);
            }
            if (isset($data['application']) && $row['workspace_parent'] !== null) {
                $prior = $this->db->one("SELECT payload, result_data FROM commands WHERE id = ? AND agent_id = ?
                    AND created_by = ? AND restore_obsolete = 0 AND kind = 'workspace.application' AND status = 'done'",
                    [$row['workspace_parent'], $agentId, $row['created_by']]);
                WorkspaceApplication::verifySelection($data['application'], json_decode($prior['payload'] ?? 'null', true)['application'] ?? [],
                    json_decode($prior['result_data'] ?? 'null', true)['application'] ?? [], $payload['application']['replace_id'] ?? null);
            }
            unset($payload['helper']['confirmation'], $payload['database']['confirmation'], $payload['application']['confirmation'], $payload['cloud']['envelope']);
            $this->db->exec('UPDATE commands SET status = ?, result_data = ?, result_at = ?, payload = ?, task_id = ? WHERE id = ?',
                [$status, json_encode($data, self::JSON), Time::now(), json_encode($payload, self::JSON),
                    $data['database']['task_id'] ?? $data['application']['task_id'] ?? null, $id]);
        });
    }

    /** A task detail may link to the original operator's plan. Never expose it to other viewers of the same run. */
    public function databasePlan(string $agentId, string $taskId, int $userId, ?array $access): ?string
    {
        return $this->taskPlan($agentId, $taskId, $userId, $access, 'workspace.database', 'dbplan');
    }

    public function applicationPlan(string $agentId, string $taskId, int $userId, ?array $access): ?string
    {
        return $this->taskPlan($agentId, $taskId, $userId, $access, 'workspace.application', 'appplan');
    }

    private function taskPlan(string $agentId, string $taskId, int $userId, ?array $access, string $kind, string $action): ?string
    {
        if (!$access || !self::allowed($access['rights'], $action)) {
            return null;
        }
        $id = $this->db->value("SELECT workspace_parent FROM commands WHERE agent_id = ? AND task_id = ?
            AND created_by = ? AND kind = ? AND status = 'done' AND restore_obsolete = 0
            ORDER BY queue_sequence DESC LIMIT 1", [$agentId, $taskId, $userId, $kind]);
        $plan = $id ? $this->operation($agentId, $userId, $access, $id) : null;
        return ($plan['action'] ?? '') === $action ? $id : null;
    }

    private function visible(array $row, array $access): ?array
    {
        $payload = json_decode($row['payload'], true);
        $action = WorkspaceProtocol::action($row['kind'], $payload);
        if (($payload['revision'] ?? null) !== $access['revision'] || !self::allowed($access['rights'], $action)
            || (in_array($row['kind'], ['workspace.application', 'workspace.cloud', 'workspace.sftp'], true)
                && ($payload[self::scope($payload)]['operator_id'] ?? null) !== self::operator($row['agent_id'], (int) $row['created_by'], $access))) {
            return null;
        }
        if (!in_array($row['status'], Commands::FINAL, true) && $row['expires_at'] <= Time::now()) {
            $row['status'] = 'expired';
        }
        $row['action'] = $action;
        unset($payload['helper']['confirmation'], $payload['database']['confirmation'], $payload['application']['confirmation']);
        unset($payload['cloud']['envelope']);
        $row['payload'] = $payload;
        $row['result'] = json_decode($row['result_data'] ?? 'null', true);
        if ($row['expires_at'] <= Time::now()) {
            unset($row['result']['cloud']['login']);
        }
        unset($row['result_data']);
        return $row;
    }

    public function operation(string $agentId, int $userId, array $access, string $id): ?array
    {
        $row = $this->readOperation($agentId, $userId, $access, $id);
        // The view needs to know whether the plan can still be accepted, never the token itself.
        if (isset($row['result']['application']['plan']['confirmation'])) {
            if ($row['expires_at'] <= Time::now()) {
                unset($row['result']['application']['plan']['confirmation']);
            } else {
                $row['result']['application']['plan']['confirmation'] = true;
            }
        }
        return $row;
    }

    private function readOperation(string $agentId, int $userId, array $access, string $id): ?array
    {
        if (!preg_match(WorkspaceProtocol::UUID, $id)) {
            return null;
        }
        $row = $this->db->one("SELECT * FROM commands WHERE agent_id = ? AND created_by = ? AND id = ?
            AND kind LIKE 'workspace.%' AND restore_obsolete = 0", [$agentId, $userId, $id]);
        return $row ? $this->visible($row, $access) : null;
    }

    public function history(string $agentId, int $userId, array $access): array
    {
        $rows = $this->db->all("SELECT id, agent_id, created_by, kind, created_at, delivered_at, expires_at, result_at, status, payload,
            JSON_UNQUOTE(JSON_EXTRACT(result_data, '$.code')) AS result_code,
            JSON_UNQUOTE(JSON_EXTRACT(result_data, '$.application.plan.blocked')) AS app_blocked FROM commands
            WHERE agent_id = ? AND created_by = ? AND kind LIKE 'workspace.%' AND restore_obsolete = 0
            ORDER BY queue_sequence DESC LIMIT 20", [$agentId, $userId]);
        return array_values(array_filter(array_map(fn($row) => $this->visible($row, $access), $rows)));
    }
}
