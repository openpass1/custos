<?php

declare(strict_types=1);

namespace Custos\Domain;

/** Identity of a configured destination and its default contention group. No network lookups. */
final class StorageLocation
{
    /** These records are already scoped to a machine. Its ID can change during re-registration. */
    public static function inventoryKey(array $dest): string
    {
        return self::identify($dest, '', '')['key'];
    }

    /** Older agents report the configured path for local and UNC, but a display label for other stores. */
    public static function matchesReport(array $dest, string $kind, ?string $path): bool
    {
        if (isset($dest['kind']) && $dest['kind'] !== $kind) {
            return false;
        }
        if ($path === null || !isset($dest['path']) || !in_array($kind, ['local', 'unc'], true)) {
            return true;
        }
        return self::inventoryKey($dest) === self::inventoryKey(array_replace($dest, ['path' => $path]));
    }

    /** A run can write to the same folder name on several servers or removable disks. */
    public static function runCaption(array $dest): string
    {
        $kind = (string) ($dest['kind'] ?? '');
        $device = match (true) {
            $kind === 's3' => self::identify($dest, '', '')['label'],
            $kind === 'usb' => (string) ($dest['usb_label'] ?? ''),
            in_array($kind, TaskForm::HOST_KINDS, true) => self::host((string) ($dest['host'] ?? ''))
                . (empty($dest['port']) ? '' : ':' . $dest['port']),
            default => '',
        };
        return trim($kind . ' ' . ($device === '' ? '' : $device . ' ') . ($dest['path'] ?? ''));
    }

    public static function identify(array $dest, string $agent, string $machine): array
    {
        $kind = (string) ($dest['kind'] ?? 'local');
        $path = rtrim(str_replace('\\', '/', trim((string) ($dest['path'] ?? ''))), '/');
        $scope = $agent;
        $device = $path;
        $label = $machine . ' · ' . ($path ?: '/');
        $addressPath = '';
        if (preg_match('~^//([^/]+)(/.*)?$~', $path, $match)) {
            $scope = 'host';
            $device = self::host($match[1]);
            $path = mb_strtolower($match[2] ?? '');
            $label = $device;
        } elseif (in_array($kind, TaskForm::HOST_KINDS, true)) {
            $scope = 'host';
            $address = (string) ($dest['host'] ?? '');
            $device = self::host($address);
            $addressPath = self::addressPath($address);
            $label = $device;
        } elseif ($kind === 's3') {
            $scope = 's3';
            $addressPath = self::addressPath((string) ($dest['endpoint'] ?? ''));
            $device = (self::host((string) ($dest['endpoint'] ?? '')) ?: 's3.amazonaws.com') . '/' . ($dest['bucket'] ?? '');
            $label = $device;
        } elseif (in_array($kind, TaskForm::CLOUD_KINDS, true)) {
            $device = $kind . '/' . ($dest['credential_id'] ?? $dest['id'] ?? '');
            $label = $machine . ' · ' . $kind;
        } elseif ($kind === 'usb') {
            $device = 'usb/' . ($dest['usb_label'] ?? '');
            $label = $machine . ' · ' . ($dest['usb_label'] ?? 'USB');
        } elseif (preg_match('~^[a-z]:~i', $path)) {
            $path = mb_strtolower($path);
            $device = substr($path, 0, 2);
            $label = $machine . ' · ' . strtoupper($device);
        }
        if ($scope === 'host' && $device === '') {
            $scope = $agent;
            $device = $dest['id'] ?? $path;
            $label = $machine . ' · ' . $kind;
        }
        $group = hash('sha256', $scope . "\0" . $device);
        $location = hash('sha256', implode("\0", [$group, $kind, (string) ($dest['port'] ?? ''), $addressPath, $path]));
        // A mount's path alone cannot identify the remote host. Keep it machine-scoped until grouped explicitly.
        $mount = $kind === 'local' && preg_match('~^/(?:mnt|net)/[^/]+(?:/|$)~', $path, $parts);
        if ($mount) {
            $root = rtrim($parts[0], '/');
            $group = hash('sha256', $agent . "\0" . $root);
            $label = $machine . ' · ' . $root;
        }
        $folder = $scope === 'host' || $kind === 'unc' || $mount;
        return ['key' => $location, 'group' => $group, 'label' => $label, 'path' => $path,
            'folder' => $folder, 'shared' => $folder || $kind === 's3' || in_array($kind, TaskForm::CLOUD_KINDS, true)];
    }

    public static function aliasGroup(string $name): string
    {
        return hash('sha256', 'alias/' . mb_strtolower($name));
    }

    /** Credentials and URL queries never enter the location caption. */
    private static function addressPath(string $address): string
    {
        $url = str_contains($address, '://') ? $address : '//' . $address;
        return (string) parse_url($url, PHP_URL_PORT) . '/' . (string) parse_url($url, PHP_URL_PATH);
    }

    private static function host(string $address): string
    {
        $url = str_contains($address, '://') ? $address : '//' . $address;
        return strtolower(rtrim((string) parse_url($url, PHP_URL_HOST), '.'));
    }
}
