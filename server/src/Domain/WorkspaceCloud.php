<?php

declare(strict_types=1);

namespace Custos\Domain;

/** Only public OAuth parameters and an opaque envelope for a single agent sign-in cross the panel. */
final class WorkspaceCloud
{
    public const ACTIONS = ['cloudlist', 'cloudbegin', 'cloudfinish', 'cloudcheck', 'cloudremove'];
    public const CONFIRM = ['cloudbegin', 'cloudfinish', 'cloudcheck', 'cloudremove'];
    public const PROVIDERS = ['gdrive', 'yadisk', 'dropbox'];
    private const CODE_PROVIDERS = ['yadisk', 'dropbox'];

    private static function keys(array $object, array $keys): bool
    {
        return !array_diff(array_keys($object), $keys) && !array_diff($keys, array_keys($object));
    }

    /** The panel only accepts selectors from the same operator's fresh account list. */
    public static function request(string $action, array $form, ?array $parent): array
    {
        $fields = match ($action) {
            'cloudlist' => [],
            'cloudbegin', 'cloudcheck', 'cloudremove' => ['parent', 'provider', 'account'],
            'cloudfinish' => ['parent', 'envelope'],
            default => throw new \DomainException('workspace.invalid'),
        };
        unset($form['revision'], $form['request_id']);
        if (!self::keys($form, $fields) || array_filter($form, 'is_string') !== $form) {
            throw new \DomainException('workspace.invalid');
        }
        $request = ['action' => substr($action, 5)];
        if ($action === 'cloudlist') {
            return $request;
        }
        $prior = $parent['result']['cloud'] ?? [];
        if (($prior['ok'] ?? null) !== true || $form['parent'] !== $parent['id']
            || $parent['action'] !== ($action === 'cloudfinish' ? 'cloudbegin' : 'cloudlist')) {
            throw new \DomainException('workspace.stale');
        }
        if ($action === 'cloudfinish') {
            if (!isset($prior['login']) || preg_match('~\A[A-Za-z0-9+/]{512}\z~', $form['envelope']) !== 1) {
                throw new \DomainException('workspace.stale');
            }
            $source = $parent['payload']['cloud'];
            return $request + ['begin_id' => $parent['id'], 'provider' => $source['provider'], 'account' => $source['account'],
                'envelope' => $form['envelope']];
        }
        $kind = $form['provider'];
        $id = $form['account'];
        $account = array_column($prior['accounts'], null, 'id')[$id] ?? null;
        if (!in_array($kind, self::PROVIDERS, true)
            || ($id === '' ? $action !== 'cloudbegin' : ($account['provider'] ?? null) !== $kind)
            || ($action === 'cloudremove' && $account['used'])
            || ($action === 'cloudbegin' && (!in_array($kind, self::CODE_PROVIDERS, true) || !$prior['providers'][$kind]
                || ($id !== '' && !$account['renewable'])))) {
            throw new \DomainException('workspace.stale');
        }
        return $request + ['provider' => $kind, 'account' => $id, 'config_revision' => $prior['config_revision']];
    }

    private static function listing(array $part): bool
    {
        if (!self::keys($part, ['ok', 'config_revision', 'providers', 'accounts'])
            || !is_int($part['config_revision']) || $part['config_revision'] < 0
            || !is_array($part['providers']) || !self::keys($part['providers'], self::PROVIDERS)
            || array_filter($part['providers'], 'is_bool') !== $part['providers']
            || !is_array($part['accounts']) || !array_is_list($part['accounts']) || count($part['accounts']) > 128) {
            return false;
        }
        $seen = [];
        foreach ($part['accounts'] as $row) {
            if (!is_array($row) || !self::keys($row, ['id', 'provider', 'used', 'renewable'])
                || !is_string($row['id']) || !preg_match(WorkspaceProtocol::UUID, $row['id']) || isset($seen[$row['id']])
                || !in_array($row['provider'], self::PROVIDERS, true)
                || !is_bool($row['used']) || !is_bool($row['renewable'])
                || ($row['renewable'] && ($row['used'] || !$part['providers'][$row['provider']]
                    || !in_array($row['provider'], self::CODE_PROVIDERS, true)))) {
                return false;
            }
            $seen[$row['id']] = true;
        }
        return true;
    }

    private static function login(mixed $value): bool
    {
        if (!is_array($value) || !self::keys($value, ['client_id', 'state', 'challenge', 'public_key'])) {
            return false;
        }
        foreach (['client_id' => '{1,128}', 'state' => '{32}', 'challenge' => '{43}'] as $field => $length) {
            if (!is_string($value[$field]) || !preg_match('/\A[A-Za-z0-9_-]' . $length . '\z/', $value[$field])) {
                return false;
            }
        }
        $key = $value['public_key'];
        if (!is_string($key) || !preg_match('~\A[A-Za-z0-9+/]{563}=\z~', $key)) {
            return false;
        }
        $public = @openssl_pkey_get_public("-----BEGIN PUBLIC KEY-----\n$key\n-----END PUBLIC KEY-----");
        $info = $public ? openssl_pkey_get_details($public) : false;
        return $info && $info['type'] === OPENSSL_KEYTYPE_RSA && $info['bits'] === 3072
            && implode('', array_slice(explode("\n", trim($info['key'])), 1, -1)) === $key;
    }

    public static function result(array $input, array $part, string $status, string $revision): array
    {
        if ($status !== 'done' && self::keys($part, ['ok', 'code']) && $part['ok'] === false
            && in_array($part['code'], ['bad_request', 'stale_revision', 'expired', 'not_allowed', 'cloud_many',
                'cloud_busy', 'cloud_app', 'cloud_failed', 'cloud_revoked', 'cloud_identity', 'cloud_expired'], true)) {
            return ['code' => $part['code']];
        }
        if ($status === 'done' && ($part['ok'] ?? null) === true && match ($input['action']) {
            'list' => self::listing($part),
            'begin' => in_array($input['provider'], self::CODE_PROVIDERS, true)
                && self::keys($part, ['ok', 'login']) && self::login($part['login']),
            'finish' => self::keys($part, ['ok', 'id']) && is_string($part['id']) && preg_match(WorkspaceProtocol::UUID, $part['id'])
                && ($input['account'] === '' || $part['id'] === $input['account']),
            'check', 'remove' => self::keys($part, ['ok']),
            default => false,
        }) {
            return ['revision' => $revision, 'cloud' => $part];
        }
        throw new InvalidInput('invalid cloud reply');
    }

    /** Build the link here. Never display an agent-supplied URL, redirect or requested permission. */
    public static function authorize(string $provider, array $login): string
    {
        [$url, $extra] = match ($provider) {
            'yadisk' => ['https://oauth.yandex.ru/authorize',
                ['redirect_uri' => 'https://oauth.yandex.ru/verification_code', 'force_confirm' => 'yes']],
            'dropbox' => ['https://www.dropbox.com/oauth2/authorize',
                ['scope' => 'account_info.read files.metadata.read files.metadata.write files.content.read files.content.write',
                    'token_access_type' => 'offline', 'force_reapprove' => 'true']],
            default => throw new InvalidInput('unsupported cloud flow'),
        };
        return $url . '?' . http_build_query(['response_type' => 'code', 'client_id' => $login['client_id'],
            'state' => $login['state'], 'code_challenge' => $login['challenge'], 'code_challenge_method' => 'S256'] + $extra,
            '', '&', PHP_QUERY_RFC3986);
    }
}
