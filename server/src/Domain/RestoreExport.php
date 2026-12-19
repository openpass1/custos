<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Crypto;
use Custos\Infra\Db;
use Custos\Infra\Time;

/** The owner approves one completed restore and one locally granted pickup directory. */
final class RestoreExport
{
    public function __construct(private readonly Db $db)
    {
    }

    public static function approval(mixed $value): ?string
    {
        return is_string($value) && preg_match('/\A[a-f0-9]{64}\z/', $value) ? $value : null;
    }

    public static function payload(array $agent, array $task, array $current, int $userId): ?array
    {
        $start = $current['start'];
        $job = $current['job'];
        $caps = WorkspaceProtocol::capabilities(json_decode($agent['workspace'] ?? 'null', true));
        $approval = self::approval($agent['restore_export'] ?? null);
        if (!Agents::canRemoteRestore($agent) || !$agent['allow_remote_edit'] || $approval === null
            || ($agent['workspace_managed'] && !$caps) || $agent['workspace_revoked'] || $task['deleted']
            || (Workspace::databaseTask($task) ? empty($caps['database']) : ApplicationTasks::protectedTask($task))
            || !$start || $start['status'] !== 'done' || $start['workspace_revision'] !== ($caps['revision'] ?? null)
            || (int) $start['created_by'] !== $userId || $current['missing'] || $current['active']
            || ($job['state'] ?? null) !== 'success' || $job['job_id'] !== $start['id']
            || ($job['export_task_revision'] ?? null) !== (int) $task['revision']
            || ($job['files_restored'] ?? 0) <= 0 || ($job['files_skipped'] ?? null) !== 0
            || ($job['files_failed'] ?? null) !== 0 || ($job['warnings'] ?? null) !== 0) {
            return null;
        }
        return ['task_id' => $task['id'], 'job_id' => $start['id'], 'task_revision' => (int) $task['revision'], 'approval' => $approval];
    }

    public function latest(string $agentId, string $taskId, string $jobId): ?array
    {
        return $this->db->one("SELECT * FROM commands WHERE agent_id = ? AND task_id = ? AND kind = 'restore.export'
            AND restore_obsolete = 0 AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.job_id')) = ? ORDER BY queue_sequence DESC LIMIT 1",
            [$agentId, $taskId, $jobId]);
    }

    public static function pending(?array $row): bool
    {
        return $row && in_array($row['status'], ['queued', 'delivered'], true) && $row['expires_at'] > Time::now();
    }

    /** Called under the agent lock after verifying HTTPS, CSRF and the current password. */
    public function queue(array $agent, array $task, array $owner, string $jobId, string $approval): bool
    {
        $id = $agent['id'];
        $user = (int) $owner['id'];
        $current = (new RemoteRestore($this->db))->currentJob($id, $task['id']);
        $payload = self::payload($agent, $task, $current, $user);
        if (!$payload || $payload['job_id'] !== $jobId || $payload['approval'] !== $approval
            || !$this->owner($user, (int) $owner['auth_epoch'])) {
            return false;
        }
        $last = $this->latest($id, $task['id'], $jobId);
        if (self::pending($last) || ($last['status'] ?? null) === 'done') {
            return false;
        }
        $this->db->exec('INSERT INTO commands (id,agent_id,kind,task_id,payload,created_by,created_by_login,created_at,
            expires_at,workspace_revision,restore_export_epoch) VALUES (?,?,?,?,?,?,?,?,?,?,?)',
            [Crypto::uuid4(), $id, RemoteRestore::EXPORT, $task['id'], json_encode($payload, JSON_THROW_ON_ERROR), $user,
                $owner['login'], Time::now(), Time::db(time() + 600), Workspace::ordinary($this->db, $id, $user, true), $owner['auth_epoch']]);
        return true;
    }

    private function owner(int $user, int $epoch): bool
    {
        return (bool) $this->db->value('SELECT id FROM users WHERE id = ? AND auth_epoch = ?
            AND disabled = 0 AND workspace_owner = 1 FOR UPDATE', [$user, $epoch]);
    }

    public function authorized(array $agent, array $command): bool
    {
        $id = $agent['id'];
        $taskId = $command['task_id'];
        $user = (int) $command['created_by'];
        $task = $this->db->one('SELECT * FROM tasks WHERE agent_id = ? AND id = ? FOR UPDATE', [$id, $taskId]);
        if (!$task || !$user || $command['restore_export_epoch'] === null || !$this->owner($user, (int) $command['restore_export_epoch'])) {
            return false;
        }
        $current = (new RemoteRestore($this->db))->currentJob($id, $taskId);
        $payload = self::payload($agent, $task, $current, $user);
        return $payload && json_decode($command['payload'], true) === $payload
            && $current['start']['workspace_revision'] === $command['workspace_revision']
            && $command['expires_at'] > Time::now();
    }

    /** One final signed round trip immediately before publishing. Revocation during archive preparation wins. */
    public function permit(string $agentId, string $commandId, string $body): bool
    {
        return $this->db->transaction(function () use ($agentId, $commandId, $body) {
            $agent = $this->db->one('SELECT * FROM agents WHERE id = ? FOR UPDATE', [$agentId]);
            $command = $this->db->one("SELECT * FROM commands WHERE agent_id = ? AND id = ? AND kind = 'restore.export'
                AND status = 'delivered' AND restore_obsolete = 0 AND restore_export_permitted_at IS NULL FOR UPDATE", [$agentId, $commandId]);
            if (!$agent || !$command || json_decode($command['payload'], true) !== json_decode($body, true)
                || !$this->authorized($agent, $command)) {
                return false;
            }
            return $this->db->exec('UPDATE commands SET restore_export_permitted_at = ? WHERE id = ? AND expires_at > ?',
                [Time::now(), $commandId, Time::now()]) === 1;
        });
    }
}
