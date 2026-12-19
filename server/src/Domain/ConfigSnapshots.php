<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;

/**
 * Configuration snapshots (A.6): the full list of tasks, credentials without secrets and agent settings.
 */
final class ConfigSnapshots
{
    private const JSON_FLAGS = JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES;
    /** Credential fields kept on the server; anything else an agent might send is dropped. */
    private const CREDENTIAL_FIELDS = ['id', 'kind', 'user', 'domain', 'has_secret'];

    public function __construct(
        private readonly Db $db,
        private readonly Tasks $tasks,
        private readonly Monitor $monitor,
        private readonly Notices $notices
    ) {
    }

    /**
     * @param string $body the raw request body: task objects are stored exactly as sent, unknown fields
     *                     and empty objects included (A.9)
     */
    public function apply(string $agentId, Input $in, string $body): void
    {
        $raw = json_decode($body, false, 64, JSON_BIGINT_AS_STRING);
        $revision = $in->int('config_revision');
        $settings = $in->object('settings', true);
        $settingsJson = null;
        $allowRemoteEdit = null;
        $passwordSet = null;
        if ($settings !== null) {
            $allowRemoteEdit = $settings->bool('allow_remote_edit', true);
            // Current agents send only the flag. Older agents sent the verifier or null.
            $passwordSet = $settings->bool('program_password_set', true) ?? $settings->has('program_password_hash');
            // Older clients sent the entire file. Keep unknown extensions and connection details on the machine.
            $known = [...array_keys(ServiceSettings::CHOICES), ...ServiceSettings::PERIODS,
                'allow_all_users_edit', 'allow_remote_edit', 'debug_logging'];
            $stored = array_intersect_key($settings->toArray(), array_flip($known));
            $settingsJson = json_encode((object) $stored, self::JSON_FLAGS);
        }

        $credentials = [];
        foreach ($in->objects('credentials') as $c) {
            $c->uuid('id');
            $c->code('kind');
            $c->string('user', 255, true);
            $c->string('domain', 255, true);
            $c->bool('has_secret', true);
            $credentials[] = array_intersect_key($c->toArray(), array_flip(self::CREDENTIAL_FIELDS));
        }

        $tasks = [];
        foreach ($in->objects('tasks') as $i => $task) {
            $parsed = self::task($task, $raw->tasks[$i]);
            if (isset($tasks[$parsed['id']])) {
                throw new InvalidInput("tasks[$i].id {$parsed['id']} is listed twice");
            }
            $tasks[$parsed['id']] = $parsed;
        }
        $overwritten = [];
        foreach ($in->objects('overwritten') as $i => $task) {
            $overwritten[] = self::task($task, $raw->overwritten[$i]);
        }
        $deletedIds = $in->uuids('deleted_task_ids');
        foreach ($in->objects('changed') as $change) {
            $change->uuid('task_id');
        }

        $now = Time::now();
        $this->db->transaction(function () use ($agentId, $revision, $settingsJson, $allowRemoteEdit, $passwordSet, $credentials, $tasks, $overwritten, $deletedIds, $now) {
            // Local changes are worth a notice only once the server knows the earlier configuration.
            $hadConfig = $this->db->value('SELECT config_revision FROM agents WHERE id = ? FOR UPDATE', [$agentId]) !== null;
            $known = [];
            foreach ($this->db->all('SELECT id, revision, name, enabled, deleted, data FROM tasks WHERE agent_id = ? FOR UPDATE', [$agentId]) as $row) {
                $known[$row['id']] = $row;
            }
            $watch = [];
            foreach ($tasks as $id => $task) {
                $local = str_starts_with((string) $task['updated_by'], 'local:');
                $by = substr((string) $task['updated_by'], 6);
                if (isset($known[$id])) {
                    $old = $known[$id];
                    $task = self::retainProtection($old, $task);
                    $this->db->exec(
                        'UPDATE tasks SET revision = ?, name = ?, enabled = ?, data = ?, updated_at = ?, updated_by = ?, deleted = 0, deleted_at = NULL
                         WHERE agent_id = ? AND id = ?',
                        [$task['revision'], $task['name'], (int) $task['enabled'], $task['data'], $task['updated_at'], $task['updated_by'], $agentId, $id]
                    );
                    // A changed schedule, an enabled or restored task: expected runs count from now on (6.2).
                    if ($old['deleted'] || (!$old['enabled'] && $task['enabled'])
                        || json_encode(Monitor::schedule($old['data'])) !== json_encode(Monitor::schedule($task['data']))) {
                        $watch[] = $id;
                    }
                    if ($hadConfig && $local && (int) $old['revision'] !== $task['revision'] && !$old['deleted']) {
                        $this->notices->add('task.changed', $agentId, $id, ['name' => $task['name'], 'by' => $by, 'revision' => $task['revision']]);
                    }
                } else {
                    $this->db->exec(
                        'INSERT INTO tasks (agent_id, id, revision, name, enabled, data, updated_at, updated_by, first_seen_at, watch_from, slots_until)
                         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
                        [$agentId, $id, $task['revision'], $task['name'], (int) $task['enabled'], $task['data'], $task['updated_at'], $task['updated_by'], $now, $now, $now]
                    );
                    $this->tasks->refreshRunCache($agentId, $id);
                    if ($hadConfig && $local) {
                        $this->notices->add('task.created', $agentId, $id, ['name' => $task['name'], 'by' => $by]);
                    }
                }
                $this->addVersion($agentId, $task, false, $now);
            }
            // The snapshot is complete: a task the agent no longer lists has been deleted there.
            foreach ($known as $id => $row) {
                if (!isset($tasks[$id]) && !$row['deleted']) {
                    $deletedIds[] = $id;
                }
            }
            foreach (array_unique($deletedIds) as $id) {
                if (!isset($tasks[$id])) {
                    $deleted = $this->db->exec(
                        'UPDATE tasks SET deleted = 1, deleted_at = ? WHERE agent_id = ? AND id = ? AND deleted = 0',
                        [$now, $agentId, $id]
                    );
                    if ($deleted > 0 && $hadConfig) {
                        $this->notices->add('task.deleted', $agentId, $id, ['name' => $known[$id]['name'] ?? $id]);
                    }
                }
            }
            foreach ($overwritten as $task) {
                // A first snapshot can already contain an overwritten revision without the profile reference.
                $old = $known[$task['id']] ?? null;
                $task = self::retainProtection(ApplicationTasks::protectedTask($old) ? $old : ($tasks[$task['id']] ?? null), $task);
                $this->addVersion($agentId, $task, true, $now);
                $this->notices->add('task.conflict', $agentId, $task['id'], [
                    'name' => $task['name'], 'revision' => $task['revision'], 'by' => (string) $task['updated_by'],
                ]);
            }
            // An older agent may send a full snapshot without settings after a downgrade.
            // Keep a previous refusal in force, but never carry editable fields to a new revision.
            $this->db->exec(
                'UPDATE agents SET config_revision = ?, config_received_at = ?, settings = ?,
                                   allow_remote_edit = COALESCE(?, allow_remote_edit), program_password_set = ?,
                                   credentials = ?
                 WHERE id = ?',
                [
                    $revision, $now, $settingsJson,
                    $allowRemoteEdit === null ? null : (int) $allowRemoteEdit,
                    $passwordSet === null ? null : (int) $passwordSet,
                    json_encode($credentials, self::JSON_FLAGS), $agentId,
                ]
            );
            $unix = Time::unix($now);
            foreach ($watch as $id) {
                $this->monitor->watchFrom($agentId, $id, $unix);
            }
            $this->monitor->sweep($agentId, $unix);
        });
    }

    /** @return array{id: string, revision: int, name: string, enabled: bool, updated_at: ?string, updated_by: ?string, data: string} */
    private static function task(Input $task, object $raw): array
    {
        $definition = Workspace::protectedDefinition((array) $raw)
            ? ['id' => $task->uuid('id'), 'name' => $task->string('name'), 'enabled' => $task->bool('enabled'),
                'revision' => $task->int('revision'),
                ...(Workspace::databaseReference((array) $raw)
                    ? ['workspace_database' => !$task->has('workspace_helper') && !$task->has('application')
                        && $task->bool('workspace_database', true) === true]
                    : ['workspace_helper' => $task->bool('workspace_helper', true) === true]),
                'schedule' => $task->has('schedule') ? ApplicationTasks::schedule($task->object('schedule')) : null]
            : ($task->has('application') ? ApplicationTasks::snapshot($task) : $raw);
        return [
            'id' => $task->uuid('id'),
            'revision' => $task->int('revision'),
            'name' => $task->string('name'),
            'enabled' => $task->bool('enabled'),
            'updated_at' => $task->time('updated_at', true),
            'updated_by' => $task->string('updated_by', 255, true),
            'data' => json_encode($definition, self::JSON_FLAGS),
        ];
    }

    /** Older clients can drop unknown fields. Losing the reference must not turn a protected ID into an editable task. */
    private static function retainProtection(?array $known, array $task): array
    {
        if (ApplicationTasks::protectedTask($known) && !ApplicationTasks::protectedTask($task)) {
            $safe = array_intersect_key($task, array_flip(['id', 'revision', 'name', 'enabled']));
            $safe['application'] = ['version' => 0];
            $task['data'] = json_encode($safe, self::JSON_FLAGS);
        }
        return $task;
    }

    private function addVersion(string $agentId, array $task, bool $overwritten, string $now): void
    {
        $source = str_starts_with((string) $task['updated_by'], 'server:') ? 'server' : 'local';
        $this->db->exec(
            'INSERT INTO task_versions (agent_id, task_id, revision, data, updated_at, updated_by, source, overwritten, received_at)
             VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
             ON DUPLICATE KEY UPDATE overwritten = GREATEST(overwritten, ?)',
            [$agentId, $task['id'], $task['revision'], $task['data'], $task['updated_at'], $task['updated_by'], $source,
             (int) $overwritten, $now, (int) $overwritten]
        );
    }
}
