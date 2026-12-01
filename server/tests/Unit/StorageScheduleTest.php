<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\StorageLocation;
use Custos\Domain\StorageSchedule;
use Custos\Infra\Time;
use PHPUnit\Framework\TestCase;

final class StorageScheduleTest extends TestCase
{
    public function testFullSlotAcrossDstUsesTheAgentDayAndKeepsTheNextSlotIncremental(): void
    {
        $task = ['key' => 'desk', 'zone' => 'Europe/Berlin', 'type' => 'incremental', 'force' => ['weekday' => 7],
            'schedule' => ['type' => 'weekly', 'days_of_week' => [7], 'times' => ['02:30','09:00']]];
        $samples = ['full' => ['duration' => 3600,'count' => 5], 'incremental' => ['duration' => 120,'count' => 2]];
        $slots = StorageSchedule::slots($task, $samples, Time::unix('2026-03-29 00:00:00'), Time::unix('2026-03-29 20:00:00'));
        $this->assertCount(2, $slots);
        $this->assertSame(Time::unix('2026-03-29 01:00:00'), $slots[0]['start']);
        $this->assertSame(3600, $slots[0]['end'] - $slots[0]['start']);
        $this->assertSame(Time::unix('2026-03-29 07:00:00'), $slots[1]['start']);
        $this->assertSame(120, $slots[1]['end'] - $slots[1]['start']);
    }

    public function testWholeRunOverlapAndExactTenMinuteBoundary(): void
    {
        $outer = ['task' => 'A','start' => 0,'end' => 7200];
        $events = [$outer, ['task' => 'B','start' => 30,'end' => 80], ['task' => 'C','start' => 7800,'end' => 7810]];
        $pairs = StorageSchedule::conflicts($events, 0, 9000);
        $this->assertSame([50,-600], array_column($pairs, 'seconds'));
        $this->assertSame([], StorageSchedule::conflicts([$outer,['task' => 'B','start' => 7801,'end' => 8000]], 0, 9000));
    }

    public function testLocalPathsAreMachineScopedAndRemoteCredentialsStayOutOfCaptions(): void
    {
        $dest = ['kind' => 'local','path' => '/mnt/backup'];
        $this->assertNotSame(StorageLocation::identify($dest, 'one', 'A')['group'], StorageLocation::identify($dest, 'two', 'B')['group']);
        $dest = ['kind' => 'webdav','host' => 'https://user:password@NAS:8443/dav/?token=secret','path' => 'data'];
        $location = StorageLocation::identify($dest, 'one', 'A');
        $this->assertSame('nas', $location['label']);
        $this->assertSame('data', $location['path']);
        $dest['host'] = 'https://nas:8443/other';
        $this->assertNotSame($location['key'], StorageLocation::identify($dest, 'one', 'A')['key']);
    }
}
