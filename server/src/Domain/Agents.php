<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Crypto;
use Custos\Infra\Db;
use Custos\Infra\Time;
use OpenSSLAsymmetricKey;

/**
 * Agents: registration (A.3), heartbeat state (A.4) and what administrators do with them (section 8).
 */
final class Agents
{
    public const MIN_KEY_BITS = 3072;
    /** The edition of the program for Windows 7 and 8.1 (A.3, A.4); the standard edition sends none (''). */
    public const LEGACY = 'legacy';
    /** CUSTOS for macOS (A.3, A.4). */
    public const MACOS = 'macos';
    /** CUSTOS for Linux, the agent of servers without a window (A.3, A.4). */
    public const LINUX = 'linux';
    /** The editions the site knows besides the standard one; each has its own update packages (kind = edition). */
    public const EDITIONS = [self::LEGACY, self::MACOS, self::LINUX];

    public function __construct(private readonly Db $db, private readonly Monitor $monitor, private readonly Notices $notices)
    {
    }

    public function find(string $id): ?array
    {
        return $this->db->one('SELECT * FROM agents WHERE id = ?', [strtolower($id)]);
    }

    /** All agents with their task counts and group names, pending ones first. */
    public function all(): array
    {
        return $this->db->all(
            "SELECT a.*, g.name AS group_name,
                    (SELECT COUNT(*) FROM tasks t WHERE t.agent_id = a.id AND t.deleted = 0) AS task_count
             FROM agents a LEFT JOIN agent_groups g ON g.id = a.group_id
             ORDER BY a.status = 'pending' DESC, COALESCE(a.display_name, a.hostname), a.first_seen_at"
        );
    }

    /**
     * Registers an agent and returns ['id' => ..., 'status' => ...].
     * The same public key always maps to the same agent, so a repeated registration does not create duplicates.
     * A new key on a machine that is already known becomes a pending re-registration of that machine.
     *
     * @param array{hostname: string, machine_guid: string, os: string, agent_version: string, edition?: string, linux_client?: ?string, cloud_destinations?: bool, remote_restore?: bool, schedule_edit?: bool, workspace_managed?: bool, application_version?: int, time_zone: string} $info
     */
    public function register(array $info, OpenSSLAsymmetricKey $publicKey, string $ip): array
    {
        $sha = hash('sha256', Crypto::publicDer($publicKey));
        return $this->db->transaction(function () use ($info, $publicKey, $sha, $ip) {
            $cloudDestinations = self::isLinux($info) && ($info['cloud_destinations'] ?? false);
            $remoteRestore = self::isLinux($info) && ($info['remote_restore'] ?? false);
            // Registration can restrict access, never grant it. Wait for a signed, approved A.4.
            $managed = self::isLinux($info) && ($info['workspace_managed'] ?? false);
            $existing = $this->db->one('SELECT id, status FROM agents WHERE key_sha256 = ? FOR UPDATE', [$sha]);
            if ($existing !== null) {
                $this->db->exec(
                    'UPDATE agents SET hostname = ?, machine_guid = ?, os = ?, agent_version = ?, edition = ?, linux_client = ?,
                                       cloud_destinations = ?, remote_restore = ?, schedule_edit = ?, time_zone = ?, last_ip = ?,
                                       application_version = ?, application_checks = NULL, workspace_managed = IF(?, 1, workspace_managed), workspace = NULL, workspace_revoked = 0, restore_export = NULL, task_tests = NULL
                     WHERE id = ?',
                    [$info['hostname'], $info['machine_guid'], $info['os'], $info['agent_version'], $info['edition'] ?? '', self::linuxClient($info),
                     $cloudDestinations, $remoteRestore, (bool) ($info['schedule_edit'] ?? false), $info['time_zone'], $ip, ApplicationTasks::version($info), $managed, $existing['id']]
                );
                $this->cancelSensitiveCommands($existing['id']);
                Workspace::invalidate($this->db, $existing['id']);
                return $existing;
            }
            $previous = $this->db->one(
                "SELECT id, hostname, display_name FROM agents WHERE machine_guid = ? AND status <> 'pending' ORDER BY first_seen_at DESC LIMIT 1",
                [$info['machine_guid']]
            );
            $id = Crypto::uuid4();
            $this->db->exec(
                'INSERT INTO agents (id, status, hostname, machine_guid, public_key, key_sha256, key_fingerprint, reregistration_of,
                                     os, agent_version, edition, linux_client, cloud_destinations, remote_restore, schedule_edit, time_zone, last_ip, first_seen_at, application_version, workspace_managed)
                 VALUES (?, \'pending\', ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
                [
                    $id, $info['hostname'], $info['machine_guid'], Crypto::publicPem($publicKey), $sha,
                    Crypto::fingerprint($publicKey), $previous['id'] ?? null, $info['os'], $info['agent_version'], $info['edition'] ?? '', self::linuxClient($info),
                    $cloudDestinations, $remoteRestore, (bool) ($info['schedule_edit'] ?? false), $info['time_zone'], $ip, Time::now(), ApplicationTasks::version($info), $managed,
                ]
            );
            if ($previous === null) {
                $this->notices->add('agent.pending', $id, null, ['name' => $info['hostname']]);
            } else {
                $this->notices->add('agent.reregistered', $id, null, ['name' => $info['hostname'], 'old_name' => self::name($previous)]);
            }
            return ['id' => $id, 'status' => 'pending'];
        });
    }

    /**
     * Stores what the heartbeat says (A.4).
     *
     * @param array{agent_version: string, os?: ?string, edition?: string, linux_client?: ?string, cloud_destinations?: bool, remote_restore?: bool, schedule_edit?: bool, application_version?: int, application_checks?: ?array, task_path_checks?: ?list<array>, time_zone: string, service_started_at: ?string, state: string, running: ?array, queue: list<string>, sevenzip_version?: ?string} $hb
     */
    public function heartbeat(string $id, array $hb, string $ip, string $status): void
    {
        $this->monitor->presence($id, $status, time());
        $version = ApplicationTasks::version($hb);
        $caps = self::isLinux($hb) ? WorkspaceProtocol::capabilities($hb['workspace'] ?? null) : null;
        $this->db->exec(
            'UPDATE agents SET last_heartbeat_at = ?, last_ip = ?, os = COALESCE(?, os), agent_version = ?, edition = ?, linux_client = ?, cloud_destinations = ?, remote_restore = ?,
                               schedule_edit = ?, sevenzip_version = ?, time_zone = ?, service_started_at = ?, state = ?, running = ?, queue = ?, task_path_checks = ?, task_tests = ?,
                               application_version = ?, application_checks = CASE WHEN config_revision = ? THEN ? ELSE NULL END, workspace = ?,
                               workspace_managed = IF(?, 1, workspace_managed), workspace_revoked = ?, restore_export = ?
             WHERE id = ?',
            [
                Time::now(), $ip, trim($hb['os'] ?? '') ?: null, $hb['agent_version'], $hb['edition'] ?? '', self::linuxClient($hb),
                self::isLinux($hb) && ($hb['cloud_destinations'] ?? false),
                self::isLinux($hb) && ($hb['remote_restore'] ?? false),
                (bool) ($hb['schedule_edit'] ?? false), $hb['sevenzip_version'] ?? null, $hb['time_zone'],
                $hb['service_started_at'], $hb['state'],
                $hb['running'] === null ? null : json_encode($hb['running'], JSON_UNESCAPED_SLASHES),
                json_encode($hb['queue'], JSON_UNESCAPED_SLASHES),
                isset($hb['task_path_checks']) ? json_encode($hb['task_path_checks'], JSON_THROW_ON_ERROR) : null,
                isset($hb['task_tests'], $hb['task_path_checks']) && $status === 'approved' && !self::isLegacy($hb)
                    ? json_encode($hb['task_tests'], JSON_THROW_ON_ERROR) : null,
                $version, $hb['config_revision'] ?? null,
                $version === 1 && $status === 'approved' && isset($hb['application_checks'])
                    ? json_encode($hb['application_checks'], JSON_THROW_ON_ERROR) : null,
                $caps && $status === 'approved' ? json_encode($caps, JSON_THROW_ON_ERROR) : null,
                $caps !== null, $caps === null && $status === 'approved' && self::isLinux($hb) && ($hb['workspace_revoked'] ?? false),
                $status === 'approved' && self::isLinux($hb) && !empty($hb['remote_restore'])
                    ? RestoreExport::approval($hb['restore_export'] ?? null) : null,
                $id,
            ]
        );
        if ($hb['state'] === 'idle') {
            $this->db->exec('DELETE FROM run_progress WHERE agent_id = ?', [$id]);
        }
    }

    /** A.4 sends a whole snapshot each time. Only these summary fields belong on the server. */
    public static function readPathChecks(Input $in): ?array
    {
        if (!$in->has('task_path_checks')) {
            return null;
        }
        $reports = [];
        foreach ($in->objects('task_path_checks') as $i => $item) {
            $report = self::pathSummary($item);
            $id = $report['task_id'];
            if (isset($reports[$id])) {
                throw new InvalidInput("task_path_checks[$i].task_id is listed twice");
            }
            $report['checked_at'] = Time::iso($report['checked_at']);
            $reports[$id] = $report;
        }
        return array_values($reports);
    }

    /** Returns the result for this machine and current task revision, with checked_at in UTC database time. */
    public static function pathCheck(array $agent, array $task): ?array
    {
        if (!isset($agent['id'], $task['agent_id'], $task['id'], $task['revision'])
            || $agent['id'] !== $task['agent_id'] || !is_string($agent['task_path_checks'] ?? null)) {
            return null;
        }
        $reports = json_decode($agent['task_path_checks'], false, 8);
        if (!is_array($reports)) {
            return null;
        }
        $match = null;
        foreach ($reports as $row) {
            if (!is_object($row) || ($row->task_id ?? null) !== $task['id']) {
                continue;
            }
            if ($match !== null) {
                return null;
            }
            try {
                $match = self::pathSummary(new Input((array) $row));
            } catch (InvalidInput) {
                return null;
            }
        }
        return $match !== null && (string) $match['task_revision'] === (string) $task['revision'] ? $match : null;
    }

    private static function pathSummary(Input $item): array
    {
        $issues = $item->int('issues');
        $unresolved = $item->int('unresolved_issues');
        if ($unresolved > $issues) {
            throw new InvalidInput('task_path_checks.unresolved_issues must not exceed issues');
        }
        return [
            'task_id' => $item->uuid('task_id'),
            'task_revision' => $item->int('task_revision', min: 1),
            'checked_at' => $item->time('checked_at'),
            'issues' => $issues,
            'unresolved_issues' => $unresolved,
            'incomplete' => $item->bool('incomplete'),
            'check_failed' => $item->bool('check_failed'),
        ];
    }

    /** Whether the machine runs the edition for Windows 7 and 8.1: no cloud drives, no 7-Zip update from the site. */
    public static function isLegacy(array $agent): bool
    {
        return ($agent['edition'] ?? '') === self::LEGACY;
    }

    /** Whether the machine runs CUSTOS for macOS: 7-Zip comes inside the program, never from the site. */
    public static function isMac(array $agent): bool
    {
        return ($agent['edition'] ?? '') === self::MACOS;
    }

    /**
     * Whether the machine runs CUSTOS for Linux: snapshots of LVM, btrfs or ZFS instead of VSS, and 7-Zip inside the program.
     */
    public static function isLinux(array $agent): bool
    {
        return ($agent['edition'] ?? '') === self::LINUX;
    }

    public static function canRemoteRestore(array $agent): bool
    {
        return $agent['status'] === 'approved' && self::isLinux($agent) && !empty($agent['remote_restore']);
    }

    /**
     * The edition of a machine without cloud drives, or null when tasks may use them.
     * Linux agents must advertise support. The edition for Windows 7 and 8.1 never supports cloud drives.
     */
    public static function withoutCloud(array $agent): ?string
    {
        return self::isLegacy($agent) || (self::isLinux($agent) && empty($agent['cloud_destinations']))
            ? (string) $agent['edition'] : null;
    }

    /** A native desktop install needs a descriptor inside the common Linux update ZIP. */
    private static function linuxClient(array $info): ?string
    {
        $client = $info['linux_client'] ?? null;
        return self::isLinux($info) && in_array($client, ['cli', 'desktop', 'cli_gui'], true) ? $client : null;
    }

    /** The edition as stored: what the agent sent when the site knows it, otherwise the standard one (''). */
    public static function edition(?string $sent): string
    {
        return in_array($sent, self::EDITIONS, true) ? $sent : '';
    }

    public function approve(string $id): void
    {
        $this->db->exec(
            "UPDATE agents SET status = 'approved', approved_at = ?, reregistration_of = NULL WHERE id = ? AND status = 'pending'",
            [Time::now(), $id]
        );
        $this->monitor->watchFrom($id, null, time());
        // "A new machine waits for approval" has done its job: the bell and the dashboard stop repeating it.
        $this->notices->settle($id, ['agent.pending', 'agent.reregistered']);
    }

    /**
     * Approves a pending re-registration by replacing the machine it re-registers (A.3 p.5).
     * The old agent keeps its name, tasks and history but takes the new agent_id and key: the agent already
     * stores the new id, and every table cascades on agents.id. Returns the id of the replaced agent.
     */
    public function replace(string $newId): string
    {
        return $this->db->transaction(function () use ($newId) {
            $new = $this->db->one("SELECT * FROM agents WHERE id = ? AND status = 'pending' FOR UPDATE", [$newId]);
            $oldId = $new['reregistration_of'] ?? null;
            if ($oldId === null || $this->db->one('SELECT id FROM agents WHERE id = ? FOR UPDATE', [$oldId]) === null) {
                throw new \InvalidArgumentException('agents.error.nothing_to_replace');
            }
            $this->db->exec('DELETE FROM agents WHERE id = ?', [$newId]);
            $this->cancelSensitiveCommands($oldId);
            Workspace::invalidate($this->db, $oldId);
            $this->db->exec('DELETE FROM workspace_access WHERE agent_id = ?', [$oldId]);
            // A template link and encrypted secrets belong to the previous registration. Carry an ordinary
            // edit across only if it has a known base to compare with the replacement's first snapshot.
            $this->db->exec("UPDATE commands c LEFT JOIN template_links l
                    ON l.agent_id = c.agent_id AND l.task_id = c.task_id AND l.command_id = c.id
                LEFT JOIN tasks t ON t.agent_id = c.agent_id AND t.id = c.task_id
                SET c.status = 'cancelled', c.result_at = ?, c.payload = JSON_REMOVE(c.payload, '$.secrets')
                WHERE c.agent_id = ? AND c.kind = 'task.upsert' AND c.status IN ('queued', 'delivered')
                    AND (l.command_id IS NOT NULL OR JSON_EXTRACT(c.payload, '$.require_base_revision') = TRUE
                        OR JSON_LENGTH(c.payload, '$.secrets') > 0 OR t.id IS NULL OR t.deleted = 1 OR t.revision < 1
                        OR JSON_TYPE(JSON_EXTRACT(c.payload, '$.base_revision')) <> 'INTEGER'
                        OR COALESCE(JSON_UNQUOTE(JSON_EXTRACT(c.payload, '$.base_revision')), '') <> CAST(t.revision AS CHAR))", [Time::now(), $oldId]);
            // Restore and guarded schedule commands belong to the previous registration, even though task history moves across.
            $this->db->exec("UPDATE commands SET status = 'cancelled', result_at = ?
                WHERE agent_id = ? AND (kind LIKE 'restore.%' OR kind IN ('task.schedule','task.test')) AND status IN ('queued', 'delivered')", [Time::now(), $oldId]);
            $this->db->exec("UPDATE commands SET restore_obsolete = 1 WHERE agent_id = ? AND kind LIKE 'restore.%'", [$oldId]);
            $this->db->exec(
                "UPDATE agents SET id = ?, status = 'approved', approved_at = ?, reregistration_of = NULL,
                        hostname = ?, machine_guid = ?, public_key = ?, key_sha256 = ?, key_fingerprint = ?, os = ?,
                        agent_version = ?, edition = ?, linux_client = ?, cloud_destinations = ?, remote_restore = ?, schedule_edit = ?, time_zone = ?, last_ip = ?, last_heartbeat_at = ?,
                        service_started_at = ?, state = ?, running = ?, queue = ?, task_path_checks = ?, config_revision = NULL,
                        application_version = ?, application_checks = NULL, workspace_managed = IF(?, 1, workspace_managed), workspace = NULL, workspace_revoked = 0, restore_export = NULL, task_tests = NULL
                 WHERE id = ?",
                [
                    $newId, Time::now(), $new['hostname'], $new['machine_guid'], $new['public_key'], $new['key_sha256'],
                    $new['key_fingerprint'], $new['os'], $new['agent_version'], $new['edition'], $new['linux_client'], $new['cloud_destinations'], $new['remote_restore'], $new['schedule_edit'],
                    $new['time_zone'], $new['last_ip'],
                    $new['last_heartbeat_at'], $new['service_started_at'], $new['state'], $new['running'], $new['queue'], $new['task_path_checks'], $new['application_version'], $new['workspace_managed'],
                    $oldId,
                ]
            );
            $this->db->exec('UPDATE agents SET reregistration_of = ? WHERE reregistration_of = ?', [$newId, $oldId]);
            $this->monitor->watchFrom($newId, null, time());
            return $oldId;
        });
    }

    private function cancelSensitiveCommands(string $id): void
    {
        $this->db->exec("UPDATE commands SET status = 'cancelled', result_at = ?
            WHERE agent_id = ? AND status IN ('queued','delivered')
              AND (kind IN ('application.analyze', 'restore.export', 'task.test') OR (kind = 'task.run' AND JSON_EXTRACT(payload, '$.plan_id') IS NOT NULL))", [Time::now(), $id]);
    }

    public function setDisabled(string $id, bool $disabled): void
    {
        if ($disabled) {
            // Problems of a disabled machine close (6.7), and nothing is expected from it any more.
            $this->db->exec("UPDATE agents SET status = 'disabled', application_checks = NULL, workspace = NULL, workspace_revoked = 0, restore_export = NULL, task_tests = NULL WHERE id = ? AND status = 'approved'", [$id]);
            $this->cancelSensitiveCommands($id);
            Workspace::invalidate($this->db, $id);
            $this->monitor->sweep($id, time());
        } elseif ($this->db->exec("UPDATE agents SET status = 'approved' WHERE id = ? AND status = 'disabled'", [$id]) > 0) {
            $this->monitor->watchFrom($id, null, time());
        }
    }

    /** Deletes the agent with all its tasks and history. */
    public function delete(string $id): void
    {
        $this->db->transaction(function () use ($id) {
            $this->db->exec('UPDATE agents SET reregistration_of = NULL WHERE reregistration_of = ?', [$id]);
            $this->db->exec('DELETE FROM agents WHERE id = ?', [$id]);
            $this->db->exec('DELETE FROM nonces WHERE scope = ?', [$id]);
        });
    }

    public function rename(string $id, ?string $displayName): void
    {
        $this->db->exec('UPDATE agents SET display_name = ? WHERE id = ?', [$displayName, $id]);
    }

    public function setGroup(string $id, ?int $groupId): void
    {
        $this->db->exec('UPDATE agents SET group_id = ? WHERE id = ?', [$groupId, $id]);
    }

    public static function name(array $agent): string
    {
        return ($agent['display_name'] ?? '') !== '' ? $agent['display_name'] : $agent['hostname'];
    }

    public static function isOnline(array $agent, int $offlineAfterMin): bool
    {
        return $agent['last_heartbeat_at'] !== null
            && Time::unix($agent['last_heartbeat_at']) >= time() - $offlineAfterMin * 60;
    }
}
