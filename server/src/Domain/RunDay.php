<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;

/** Recorded expectations for the same local day and machines as the run list. A run status never filters slots. */
final readonly class RunDay
{
    public int $total;
    public int $missed;
    public int $page;
    public int $pages;
    /** @var list<array> */
    public array $slots;

    /** Same selection for the machine picker, actual runs, CSV and expected starts. Alias a always denotes agents.
     * @return array{string, list<int>}
     */
    public static function machineScope(array $filter): array
    {
        if ($filter['fleet'] !== '1') {
            return ['', []];
        }
        $approved = "a.status = 'approved'";
        return match ($filter['fleet_group']) {
            '' => [$approved, []],
            'none' => ["$approved AND a.group_id IS NULL", []],
            default => ["$approved AND a.group_id = ?", [(int) $filter['fleet_group']]],
        };
    }

    public function __construct(Db $db, string $from, string $to, array $filter, int $page, int $limit)
    {
        $where = 's.slot_at >= ? AND s.slot_at < ?';
        $params = [$from, $to];
        [$scope, $groups] = self::machineScope($filter);
        if ($scope !== '') {
            $where .= ' AND ' . $scope;
            array_push($params, ...$groups);
        }
        if ($filter['agent'] !== '') {
            $where .= ' AND s.agent_id = ?';
            $params[] = strtolower($filter['agent']);
        }
        if ($filter['task'] !== '') {
            $where .= ' AND s.task_id = ?';
            $params[] = strtolower($filter['task']);
        }
        $counts = $db->one(
            "SELECT COUNT(*) AS total, SUM(s.result IN ('missed', 'missed_offline')) AS missed
             FROM expected_slots s JOIN agents a ON a.id = s.agent_id WHERE $where",
            $params
        );
        $this->total = (int) $counts['total'];
        $this->missed = (int) $counts['missed'];
        $this->pages = max(1, (int) ceil($this->total / $limit));
        $this->page = min($this->pages, max(1, $page));
        // A linked run may predate the slot, close it on another day or have expired under retention.
        $this->slots = $this->total === 0 ? [] : $db->all(
            "SELECT s.agent_id, s.task_id, s.slot_at, s.kind, s.result, s.closed_at, s.closed_by,
                    a.hostname, a.display_name, t.name AS task_name, r.id AS linked_run, r.status AS linked_status
             FROM expected_slots s JOIN agents a ON a.id = s.agent_id
             LEFT JOIN tasks t ON t.agent_id = s.agent_id AND t.id = s.task_id
             LEFT JOIN runs r ON r.agent_id = s.agent_id AND r.task_id = s.task_id
                AND r.id = CASE WHEN s.result = 'ok' THEN s.run_id ELSE s.closed_run_id END
             WHERE $where
             ORDER BY s.slot_at DESC, s.agent_id, s.task_id
             LIMIT ? OFFSET ?",
            [...$params, $limit, ($this->page - 1) * $limit]
        );
    }
}
