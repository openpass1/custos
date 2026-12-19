<?php

declare(strict_types=1);

namespace Custos\Domain;

/** The agent obtains the host, path and account from the locally authorized saved task. */
final class WorkspaceSftp
{
    public const ACTIONS = ['sftplist', 'sftpcheck', 'sftpconfirm'];
    private const FAILURE = ['bad_request', 'stale_revision', 'expired', 'not_allowed', 'sftp_changed', 'sftp_scope',
        'sftp_credentials', 'sftp_access', 'sftp_unreachable'];

    private static function uuid(mixed $value): bool
    {
        return is_string($value) && preg_match(WorkspaceProtocol::UUID, $value)
            && $value !== '00000000-0000-0000-0000-000000000000';
    }

    public static function fingerprint(mixed $value): bool
    {
        return is_string($value) && preg_match('~\ASHA256:[a-zA-Z0-9+/]{43}\z~', $value) === 1;
    }

    private static function target(array $item): bool
    {
        return count($item) === 3 && self::uuid($item['task_id'] ?? null) && self::uuid($item['destination_id'] ?? null)
            && is_int($item['task_revision'] ?? null) && $item['task_revision'] >= 1 && $item['task_revision'] < 2147483647;
    }

    /** An expired or replaced task must never present the old key under a new server name. */
    public static function destination(?array $task, array $input): ?array
    {
        if (!$task || !empty($task['deleted']) || (int) $task['revision'] !== $input['task_revision']) {
            return null;
        }
        $definition = $task['def'] ?? json_decode($task['data'] ?? '{}', true);
        if (!is_array($definition) || isset($definition['application']) || Workspace::protectedDefinition($definition)
            || !is_array($definition['destinations'] ?? null)) {
            return null;
        }
        $found = null;
        foreach ($definition['destinations'] as $item) {
            if (($item['id'] ?? null) === $input['destination_id']) {
                if ($found || ($item['kind'] ?? '') !== 'sftp' || !WorkspaceProtocol::text($item['host'] ?? null, 253)
                    || !self::uuid($item['credential_id'] ?? null)
                    || (isset($item['server_fingerprint']) && !self::fingerprint($item['server_fingerprint']))
                    || (isset($item['port']) && (!is_int($item['port']) || $item['port'] < 1 || $item['port'] > 65535))
                    || !is_string($item['path'] ?? null)) {
                    return null;
                }
                $found = $item;
            }
        }
        return $found;
    }

    public static function request(string $action, array $form, ?array $parent): array
    {
        unset($form['revision'], $form['request_id']);
        if ($action === 'sftplist' && !$form && !$parent) {
            return ['action' => 'list'];
        }
        if ($action === 'sftpcheck' && !$parent && is_string($form['task_revision'] ?? null)
            && preg_match('/\A[1-9][0-9]{0,9}\z/', $form['task_revision'])) {
            $form['task_revision'] = (int) $form['task_revision'];
            if (self::target($form)) {
                return ['action' => 'check'] + $form;
            }
        }
        if ($action === 'sftpconfirm' && count($form) === 2 && self::uuid($form['parent'] ?? null)
            && $form['parent'] === ($parent['id'] ?? null) && ($parent['action'] ?? '') === 'sftpcheck'
            && ($parent['result']['sftp']['state'] ?? '') === 'new' && empty($parent['result']['sftp']['used'])) {
            $seen = $parent['result']['sftp']['fingerprint'] ?? null;
            if (!self::fingerprint($seen) || $seen !== ($form['fingerprint'] ?? null)) {
                throw new \DomainException('workspace.sftp_mismatch');
            }
            $target = $parent['payload']['sftp'];
            unset($target['action'], $target['operator_id']);
            if (self::target($target)) {
                return ['action' => 'confirm', 'probe_id' => $parent['id'], 'fingerprint' => $seen] + $target;
            }
        }
        throw new \DomainException('workspace.invalid');
    }

    public static function result(array $input, array $data, string $status, string $revision): array
    {
        if ($status !== 'done' && count($data) === 2 && ($data['ok'] ?? null) === false
            && in_array($data['code'] ?? null, self::FAILURE, true)) {
            return ['code' => $data['code']];
        }
        if ($status === 'done' && ($data['ok'] ?? null) === true && self::valid($input, $data)) {
            return ['revision' => $revision, 'sftp' => $data];
        }
        throw new InvalidInput('invalid workspace SFTP reply');
    }

    private static function valid(array $input, array $data): bool
    {
        if ($input['action'] === 'list') {
            $targets = $data['targets'] ?? null;
            if (count($data) !== 2 || !is_array($targets) || !array_is_list($targets) || count($targets) > 64) {
                return false;
            }
            $seen = [];
            foreach ($targets as $target) {
                if (!is_array($target) || !self::target($target) || isset($seen[$target['task_id']][$target['destination_id']])) {
                    return false;
                }
                $seen[$target['task_id']][$target['destination_id']] = true;
            }
            return count($seen) <= 8;
        }
        if (!self::fingerprint($data['fingerprint'] ?? null)) {
            return false;
        }
        if (($data['state'] ?? '') === 'new') {
            return $input['action'] === 'check' && count($data) === 3;
        }
        if (array_key_exists('free_bytes', $data)) {
            if (!is_int($data['free_bytes']) || $data['free_bytes'] < 0) {
                return false;
            }
            unset($data['free_bytes']);
        }
        return count($data) === 3 && match ($input['action']) {
            'check' => ($data['state'] ?? '') === 'checked',
            'confirm' => ($data['state'] ?? '') === 'confirmed' && $data['fingerprint'] === $input['fingerprint'],
            default => false,
        };
    }
}
