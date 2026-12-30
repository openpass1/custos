<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use PHPUnit\Framework\TestCase;

final class TaskSummaryPrivacyTest extends TestCase
{
    public function testSummariesHideUriSecretsBeforeJoiningTheRoute(): void
    {
        $task = [
            'sources' => [
                ['path' => 'sftp://CanaryUser:CanaryPass@files.test:22/home?token=CanaryQuery'],
                ['path' => '//nas.test/share?token=CanaryQuery'],
            ],
            'destinations' => [
                ['kind' => 'webdav', 'host' => 'https://CanaryUser:CanaryPass@dav.test/share#CanaryFragment'],
                ['kind' => 'ftp', 'host' => 'CanaryName:CanarySecret@ftp.test'],
                ['kind' => 'local', 'path' => 'https://panel.test/install/linux/CanaryToken'],
            ],
            'db_servers' => [
                ['engine' => 'sqlite', 'database_path' => 'https://db.test/db?key=CanaryDb'],
                ['engine' => 'mysql', 'host' => 'db.test?password=CanaryPass'],
            ],
        ];
        $summary = task_summary($task);
        $this->assertStringNotContainsString('Canary', $summary);
        $this->assertStringNotContainsString('Canary', db_servers_label($task));
        foreach (['files.test:22', 'dav.test', 'ftp.test', 'panel.test', 'nas.test'] as $host) {
            $this->assertStringContainsString($host, $summary);
        }
    }

    public function testLocalPathsAndOrdinaryRemoteFoldersStayReadable(): void
    {
        $this->assertSame('gdrive:///office', destination_label(['kind' => 'gdrive', 'path' => '/office']));
        foreach (['D:\Team #2\name@example.org', '\\\\nas\Share\#2026', '/srv/backups/@daily', '//nas/Copy #1',
                  'https://files.test/team/report@2026', 'sftp://[2001:db8::1]:22/data'] as $path) {
            $this->assertStringContainsString($path, task_summary(['sources' => [['path' => $path]]]));
            $this->assertSame($path, destination_label(['kind' => 'local', 'path' => $path]));
        }
    }
}
