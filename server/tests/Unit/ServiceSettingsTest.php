<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\ServiceSettings;
use Custos\Domain\TaskRetention;
use PHPUnit\Framework\TestCase;

final class ServiceSettingsTest extends TestCase
{
    public function testTheFormUsesReportedValuesAndPlatformCapabilities(): void
    {
        $agent = [
            'config_revision' => 3, 'status' => 'approved', 'allow_remote_edit' => 1, 'program_password_set' => 0,
            'settings' => json_encode([
                'allow_remote_edit' => true, 'debug_logging' => true, 'tray_mode' => 'status', 'allow_all_users_edit' => false,
                'log_retention_days' => 40, 'language' => 'ru', 'process_priority' => 'future_priority',
                'default_log_level' => ['files'], 'extension' => 'future',
            ]),
        ];
        foreach (['desktop', 'cli_gui', 'cli', null] as $client) {
            $linux = $agent + ['edition' => 'linux', 'linux_client' => $client];
            $this->assertSame(['language' => 'ru', 'log_retention_days' => 40], ServiceSettings::values($linux));
            $this->assertFalse(ServiceSettings::canChangePassword($linux));
        }
        foreach (['', 'macos', 'legacy'] as $edition) {
            $machine = $agent + ['edition' => $edition];
            $this->assertNull(ServiceSettings::refusal($machine));
            $this->assertTrue(ServiceSettings::canChangePassword($machine));
            $this->assertSame($edition !== 'macos', isset(ServiceSettings::values($machine)['tray_mode']));
            $this->assertFalse(ServiceSettings::values($machine)['allow_all_users_edit']);
        }
        foreach ([['allow_remote_edit' => null], ['allow_remote_edit' => 0], ['config_revision' => null],
                  ['settings' => null], ['settings' => '{"log_retention_days":33}'], ['status' => 'disabled'],
                  ['workspace_managed' => 1, 'workspace' => null]] as $override) {
            $this->assertNotNull(ServiceSettings::refusal($override + $agent));
        }
    }

    public function testOnlyTheEffectiveBackupRetentionRuleIsShown(): void
    {
        $shared = ['layout' => ['separate_folders' => false], 'retention' => ['mode' => 'age', 'max_age_days' => 42]];
        $this->assertSame(['task.rotation.shared', []], TaskRetention::describe($shared));
        foreach ([['sources' => [['kind' => 'ssh']]], ['archive' => ['format' => '7z']]] as $sets) {
            $this->assertSame(['task.rotation.age', ['days' => 42]], TaskRetention::describe($sets + $shared));
        }
        $this->assertSame(['task.rotation.count', ['n' => 8]], TaskRetention::describe(['retention' => ['mode' => 'count', 'keep_full' => 8]]));
        $gfs = ['daily' => 3, 'weekly' => 2, 'monthly' => 1];
        $this->assertSame(['task.rotation.gfs', $gfs], TaskRetention::describe(['retention' => ['mode' => 'gfs', 'gfs' => $gfs + ['unknown' => 'private']]]));
        $mirror = ['backup_type' => 'mirror', 'mirror_mode' => 'safe'];
        $this->assertSame(['task.rotation.safe', ['days' => 10]], TaskRetention::describe($mirror + ['retention' => ['safe_mirror_days' => 10]]));
        $this->assertSame(['task.rotation.safe_all', []], TaskRetention::describe($mirror + ['retention' => ['safe_mirror_days' => 0]]));
        $this->assertSame(['task.rotation.exact', []], TaskRetention::describe(['mirror_mode' => 'exact'] + $mirror));
        $this->assertSame(['task.rotation.none', []], TaskRetention::describe(['retention' => ['mode' => 'none']]));
        $this->assertSame(['task.rotation.unknown', []], TaskRetention::describe(['retention' => ['mode' => 'future']]));
    }

    public function testAThemeRequiresAReportedDesktopAndReportedSetting(): void
    {
        foreach (['' => true, 'macos' => true, 'legacy' => false, 'linux' => false] as $edition => $supported) {
            $machine = ['edition' => $edition, 'settings' => '{"theme":"light"}'];
            $this->assertSame($supported, isset(ServiceSettings::values($machine)['theme']));
        }
        foreach (['desktop' => true, 'cli_gui' => true, 'cli' => false] as $client => $supported) {
            $machine = ['edition' => 'linux', 'linux_client' => $client];
            $this->assertSame([], ServiceSettings::values($machine));
            $this->assertSame($supported, isset(ServiceSettings::values($machine + ['settings' => '{"theme":"dark"}'])['theme']));
        }
    }
}
