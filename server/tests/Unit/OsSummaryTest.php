<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use PHPUnit\Framework\TestCase;

final class OsSummaryTest extends TestCase
{
    public function testSummaryKeepsTheReportedSystemAndDoesNotGuessAnUbuntuVariant(): void
    {
        foreach ([
            'Windows 7 Professional (7601)' => 'Windows 7',
            'Windows 8.1 Pro (9600)' => 'Windows 8.1',
            'Windows 10 Enterprise LTSC 21H2 (19044.1288)' => 'Windows 10',
            'Windows 11 Pro 24H2 (26100.2033)' => 'Windows 11',
            'Microsoft Windows Server 2012 R2 Standard (9600)' => 'Windows Server 2012 R2',
            'Windows Server 2022 Datacenter 21H2 (20348.2031)' => 'Windows Server 2022',
            'Linux: Ubuntu 24.04.3 LTS (x64)' => 'Ubuntu 24.04',
            'Linux: Ubuntu Desktop 26.04 LTS (arm64)' => 'Ubuntu Desktop 26.04',
            'Linux: Ubuntu Server 24.04.2 LTS (x64)' => 'Ubuntu Server 24.04',
            'Debian GNU/Linux 13 (trixie) (x64)' => 'Debian 13',
            'AlmaLinux 9.5 (x64)' => 'AlmaLinux 9.5',
            'macOS 15.4.1 (24E263)' => 'macOS 15.4.1',
            'Other OS' => 'Other OS',
            '' => '—',
        ] as $full => $short) {
            $this->assertSame($short, os_summary($full));
        }
    }
}
