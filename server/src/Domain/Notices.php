<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;

/**
 * Quiet notices on the site, the bell (7.7). They are marked read by any user (all users are administrators) and are
 * never sent to Telegram or by e-mail.
 *
 * Kinds and their params:
 *   agent.pending      {name}               a new machine waits for approval
 *   agent.reregistered {name, old_name}     a known machine registered again with a new key
 *   task.created       {name, by}           a task was created on the machine
 *   task.changed       {name, by, revision} a task was changed on the machine (updated_by = local:…)
 *   task.deleted       {name}               a task was deleted on the machine
 *   task.conflict      {name, revision, by} an edit from the site overwrote this version on the machine (A.4)
 *   command.failed     {kind, status, message} a command was rejected or failed
 *   agent.outdated, sevenzip.outdated        older CUSTOS or 7z.dll on machines (UpdateWatch)
 *   legacy.outdated, macos.outdated, linux.outdated   the same for CUSTOS for Windows 7 and 8.1, macOS and Linux
 *   site.update        {version, current}   a newer site release on GitHub (Releases)
 *   client.release     {version}            a program release newer than every agent package on the server
 *   legacy.release     {version}            the same for the edition for Windows 7 and 8.1, while the site has any of it
 *   macos.release      {version}            the same for CUSTOS for macOS, while the site has any of it
 *   linux.release      {version}            the same for CUSTOS for Linux, while the site has any of it
 *   site.updated       {from, to}           the site updated itself (Infra\Updater)
 *   site.update_failed {to}                 a site update failed and was taken back
 */
final class Notices
{
    public function __construct(private readonly Db $db)
    {
    }

    public function add(string $kind, ?string $agentId, ?string $taskId, array $params = []): void
    {
        $this->db->exec(
            'INSERT INTO notices (created_at, kind, agent_id, task_id, params) VALUES (?, ?, ?, ?, ?)',
            [Time::now(), $kind, $agentId, $taskId, json_encode($params, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES)]
        );
    }

    /** Count the whole unread set, including failures older than the five dashboard previews.
     * @return array{count: int, error: bool}
     */
    public function bell(): array
    {
        $row = $this->db->one(
            "SELECT COUNT(*) AS n, MAX(kind IN ('command.failed', 'site.update_failed')) AS failed
             FROM notices WHERE read_at IS NULL"
        );
        return ['count' => (int) $row['n'], 'error' => (bool) $row['failed']];
    }

    public function unreadCount(): int
    {
        return (int) $this->db->value('SELECT COUNT(*) FROM notices WHERE read_at IS NULL');
    }

    /**
     * @return list<array> newest first, with the agent name (hostname, display_name) when the agent still exists
     */
    public function latest(int $limit, int $offset = 0, bool $unreadOnly = false): array
    {
        return $this->db->all(
            'SELECT n.*, a.hostname, a.display_name FROM notices n LEFT JOIN agents a ON a.id = n.agent_id'
            . ($unreadOnly ? ' WHERE n.read_at IS NULL' : '')
            . ' ORDER BY n.created_at DESC, n.id DESC LIMIT ? OFFSET ?',
            [$limit, $offset]
        );
    }

    public function count(): int
    {
        return (int) $this->db->value('SELECT COUNT(*) FROM notices');
    }

    /** Marks the unread notices of these kinds about a machine as read: what they asked for is done (an approval). */
    public function settle(string $agentId, array $kinds): void
    {
        $marks = implode(', ', array_fill(0, count($kinds), '?'));
        $this->db->exec(
            "UPDATE notices SET read_at = ? WHERE agent_id = ? AND kind IN ($marks) AND read_at IS NULL",
            [Time::now(), $agentId, ...$kinds]
        );
    }

    /** Marks every unread notice of these kinds as read (a new program version once it is downloaded). */
    public function settleKinds(array $kinds): void
    {
        $marks = implode(', ', array_fill(0, count($kinds), '?'));
        $this->db->exec("UPDATE notices SET read_at = ? WHERE kind IN ($marks) AND read_at IS NULL", [Time::now(), ...$kinds]);
    }

    /** Retires unread GitHub pre-release notices when the stable channel is selected. */
    public function settlePreviewReleases(): void
    {
        $this->db->exec("UPDATE notices SET read_at = ? WHERE read_at IS NULL
            AND kind IN ('site.update', 'client.release', 'legacy.release', 'macos.release', 'linux.release')
            AND JSON_UNQUOTE(JSON_EXTRACT(params, '$.prerelease')) = 'true'", [Time::now()]);
    }

    public function markRead(?int $id, int $userId): void
    {
        if ($id === null) {
            $this->db->exec('UPDATE notices SET read_at = ?, read_by = ? WHERE read_at IS NULL', [Time::now(), $userId]);
        } else {
            $this->db->exec('UPDATE notices SET read_at = ?, read_by = ? WHERE id = ? AND read_at IS NULL', [Time::now(), $userId, $id]);
        }
    }
}
