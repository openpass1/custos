<?php

declare(strict_types=1);

namespace Custos\Domain;

/** A.9 is an open document on disk. A panel command can only patch supported, reported fields. */
final class ServiceSettings
{
    public const CHOICES = [
        'language' => ['auto', 'ru', 'en'],
        'theme' => ['auto', 'light', 'dark'],
        'default_log_level' => ['summary', 'files'],
        'process_priority' => ['low', 'normal'],
        'tray_mode' => ['full', 'status', 'hidden'],
    ];
    public const PERIODS = ['log_retention_days', 'history_retention_days'];

    /** An absent option or a future enum value must not become a default on a save of another field. */
    public static function values(array $agent): array
    {
        $reported = json_decode((string) ($agent['settings'] ?? ''), true);
        $values = [];
        foreach (self::CHOICES as $name => $choices) {
            if ($name === 'tray_mode' && (Agents::isLinux($agent) || Agents::isMac($agent))) {
                continue;
            }
            if ($name === 'theme' && (Agents::isLegacy($agent) || (Agents::isLinux($agent)
                && !in_array($agent['linux_client'] ?? null, ['desktop', 'cli_gui'], true)))) {
                continue;
            }
            if (in_array($reported[$name] ?? null, $choices, true)) {
                $values[$name] = $reported[$name];
            }
        }
        foreach (self::PERIODS as $name) {
            if (is_int($reported[$name] ?? null) && $reported[$name] >= 1 && $reported[$name] <= 3650) {
                $values[$name] = $reported[$name];
            }
        }
        if (!Agents::isLinux($agent) && is_bool($reported['allow_all_users_edit'] ?? null)) {
            $values['allow_all_users_edit'] = $reported['allow_all_users_edit'];
        }
        return $values;
    }

    public static function canChangePassword(array $agent): bool
    {
        return !Agents::isLinux($agent) && isset($agent['program_password_set'])
            && isset(self::values($agent)['allow_all_users_edit']);
    }

    /** Recheck a queued edit even for an older agent that does not compare base_revision itself. */
    public static function canDeliver(array $agent, object $payload, ?int $configRevision): bool
    {
        if (self::refusal($agent) !== null || !is_object($payload->settings ?? null)
            || $configRevision !== (int) $agent['config_revision']
            || ($payload->base_revision ?? null) !== $configRevision) {
            return false;
        }
        $allowed = self::values($agent);
        if (self::canChangePassword($agent)) {
            $allowed['program_password_hash'] = true;
        }
        $changes = (array) $payload->settings;
        return $changes !== [] && array_diff_key($changes, $allowed) === [];
    }

    public static function refusal(array $agent): ?string
    {
        $reported = json_decode((string) ($agent['settings'] ?? ''), true);
        return match (true) {
            $agent['status'] !== 'approved' => 'commands.error.not_approved',
            TaskEdits::remoteEditOff($agent) => 'commands.error.remote_edit_off',
            !empty($agent['workspace_managed']) && empty($agent['workspace']) => 'workspace.denied',
            !isset($agent['config_revision']) || empty($agent['allow_remote_edit'])
                || ($reported['allow_remote_edit'] ?? null) !== true || self::values($agent) === [] => 'agent_settings.unknown',
            default => null,
        };
    }
}
