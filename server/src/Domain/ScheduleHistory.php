<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Db;
use Custos\Infra\Time;

final class ScheduleHistory
{
    public function __construct(private readonly Db $db)
    {
    }

    /** Serialize changes to the three versions in this scope, even on its first use. */
    public function lock(string $scope): array
    {
        $this->db->exec("INSERT INTO schedule_change_history (scope_id,batches) VALUES (?,'[]')
            ON DUPLICATE KEY UPDATE scope_id=scope_id", [$scope]);
        return $this->batches($scope, true);
    }

    public function batches(string $scope, bool $lock = false): array
    {
        $json = $this->db->value('SELECT batches FROM schedule_change_history WHERE scope_id=?' . ($lock ? ' FOR UPDATE' : ''), [$scope]);
        return json_decode($json ?? '[]', true, flags: JSON_THROW_ON_ERROR);
    }

    public function save(string $scope, array $batches): void
    {
        $this->db->exec('UPDATE schedule_change_history SET batches=? WHERE scope_id=?', [
            json_encode(array_slice($batches, 0, 3, true), JSON_THROW_ON_ERROR | JSON_UNESCAPED_UNICODE), $scope,
        ]);
    }

    public function recent(): array
    {
        $recent = [];
        foreach ($this->db->column('SELECT batches FROM schedule_change_history') as $json) {
            array_push($recent, ...array_values(json_decode($json, true, flags: JSON_THROW_ON_ERROR)));
        }
        $ids = [];
        foreach ($recent as $batch) {
            foreach ($batch['entries'] as $entry) {
                $ids[] = $entry['undo'] ?? $entry['id'];
            }
        }
        $commands = [];
        foreach (array_chunk($ids, 500) as $chunk) {
            $marks = implode(',', array_fill(0, count($chunk), '?'));
            $commands += array_column($this->db->all("SELECT id,status,expires_at FROM commands WHERE id IN ($marks)", $chunk), null, 'id');
        }
        $now = Time::now();
        foreach ($recent as &$batch) {
            foreach ($batch['entries'] as &$entry) {
                $command = $commands[$entry['undo'] ?? $entry['id']] ?? null;
                $state = $command['status'] ?? null;
                if (in_array($state, ['queued', 'delivered'], true) && $command['expires_at'] <= $now) {
                    $state = 'expired';
                }
                $entry['state'] = !empty($entry['unchanged']) || ($state === 'done' && isset($entry['undo'])) ? 'undo_done' : $state;
            }
            unset($entry);
        }
        unset($batch);
        usort($recent, fn($a, $b) => $b['created'] <=> $a['created']);
        return $recent;
    }

    public static function revisionToken(array $revisions): string
    {
        ksort($revisions);
        return hash('sha256', json_encode($revisions, JSON_THROW_ON_ERROR));
    }
}
