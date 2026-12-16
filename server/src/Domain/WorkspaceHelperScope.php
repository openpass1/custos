<?php

declare(strict_types=1);

namespace Custos\Domain;

/** Source-only Helper permissions. Keep the binary representation in sync with SnapshotScope.Encode. */
final class WorkspaceHelperScope
{
    public const FORM_FIELDS = ['excludes', 'database_engine', 'database_port', 'databases'];

    /** Text areas arrive with CRLF. Preserve every character of each path, pattern and database name. */
    private static function lines(string $text): array
    {
        if (strlen($text) > 16384) {
            throw new \DomainException('workspace.scope_size');
        }
        $text = rtrim(str_replace("\r\n", "\n", $text), "\n");
        return $text === '' ? [] : explode("\n", $text);
    }

    /** Convert the browser's scalar fields to the single, closed wire shape. */
    public static function prepare(array $args): array
    {
        $roots = self::lines($args['root'] ?? '');
        $excludes = self::lines($args['excludes'] ?? '');
        $names = self::lines($args['databases'] ?? '');
        $engine = $args['database_engine'] ?? '';
        $port = $args['database_port'] ?? '';
        if ($engine === '' ? $port !== '' : !ctype_digit($port)) {
            throw new \DomainException('workspace.scope_database_invalid');
        }
        $args = array_diff_key($args, array_flip(self::FORM_FIELDS));
        $args['root'] = $roots[0] ?? '';
        if (count($roots) === 1 && !$excludes && !$names && $engine === '' && $port === '') {
            return $args; // Original, single-root Helper protocol. No scope or extra null properties.
        }
        $args['scope'] = ['roots' => $roots, 'excludes' => $excludes, 'engine' => $engine,
            'port' => $port === '' ? 0 : filter_var($port, FILTER_VALIDATE_INT), 'databases' => $names];
        self::encode($args['scope'], $args['root']);
        return $args;
    }

    private static function entries(mixed $items, int $min, int $max): bool
    {
        return is_array($items) && array_is_list($items) && count($items) >= $min && count($items) <= $max
            && array_filter($items, 'is_string') === $items && count(array_unique($items)) === count($items);
    }

    private static function path(string $path): bool
    {
        if (!WorkspaceProtocol::path($path) || strpbrk($path, '[]') !== false || str_contains($path, "\u{FFFD}")) {
            return false;
        }
        foreach (explode('/', substr($path, 1)) as $part) {
            if (strlen($part) > 255 || preg_match('/\A\s|\s\z/u', $part)) {
                return false;
            }
        }
        return true;
    }

    private static function database(mixed $engine, mixed $port, mixed $names): bool
    {
        if ($engine === '') {
            return $port === 0 && $names === [];
        }
        $postgres = $engine === 'postgresql';
        if ((!$postgres && !in_array($engine, ['mysql', 'mariadb'], true)) || !is_int($port)
            || ($postgres ? ($port < 1 || $port > 65535) : $port !== 3306) || !self::entries($names, 1, 64)) {
            return false;
        }
        $reserved = $postgres ? ['template0', 'template1', 'postgres'] : ['information_schema', 'performance_schema', 'sys', 'mysql'];
        foreach ($names as $name) {
            if ($name === '' || $name !== trim($name) || $name[0] === '-' || $name === '.' || $name === '..'
                || !preg_match('/\A[\p{L}\p{Nd} _.-]+\z/u', $name) || preg_match('/[\x{10000}-\x{10ffff}]/u', $name)
                || in_array(strtolower($name), $reserved, true)
                || ($postgres ? strlen($name) > 63 : (str_contains($name, '.') || mb_strlen($name, 'UTF-8') > 64))) {
                return false;
            }
        }
        return true;
    }

    /** Return the only accepted base64 argument. Object key order is irrelevant, list order is significant. */
    public static function encode(mixed $scope, string $first): string
    {
        $keys = ['roots', 'excludes', 'engine', 'port', 'databases'];
        if (!is_array($scope) || count($scope) !== count($keys) || array_diff($keys, array_keys($scope))
            || !self::entries($scope['roots'], 1, 16) || $scope['roots'][0] !== $first) {
            throw new \DomainException('workspace.scope_roots_invalid');
        }
        $roots = $scope['roots'];
        $excludes = $scope['excludes'];
        foreach ($roots as $index => $root) {
            if (!self::path($root) || strpbrk($root, '*?') !== false) {
                throw new \DomainException('workspace.scope_roots_invalid');
            }
            foreach (array_slice($roots, 0, $index) as $other) {
                if (str_starts_with($root, $other . '/') || str_starts_with($other, $root . '/')) {
                    throw new \DomainException('workspace.scope_roots_invalid');
                }
            }
        }
        if (!self::entries($excludes, 0, 64)) {
            throw new \DomainException('workspace.scope_excludes_invalid');
        }
        foreach ($excludes as $pattern) {
            if (!self::path($pattern) || str_contains($pattern, '**')
                || !array_filter($roots, fn($root) => str_starts_with($pattern, $root . '/'))) {
                throw new \DomainException('workspace.scope_excludes_invalid');
            }
        }
        if (!self::database($scope['engine'], $scope['port'], $scope['databases'])) {
            throw new \DomainException('workspace.scope_database_invalid');
        }
        if (count($roots) === 1 && !$excludes && !$scope['databases']) {
            throw new \DomainException('workspace.scope_roots_invalid');
        }
        $text = implode("\n", ['CUSTOS-SCOPE-2', count($roots), ...$roots, count($excludes), ...$excludes,
            $scope['engine'], $scope['port'], ...$scope['databases']]);
        if (strlen($text) > 8192) {
            throw new \DomainException('workspace.scope_size');
        }
        return base64_encode($text);
    }

    public static function valid(array $connection): bool
    {
        if (!array_key_exists('scope', $connection)) {
            return true;
        }
        try {
            self::encode($connection['scope'], $connection['root']);
            $mount = $connection['mount'] ?? '';
            if ($mount !== '' && $mount !== '/') {
                if (!WorkspaceProtocol::path($mount)) {
                    return false;
                }
                foreach ($connection['scope']['roots'] as $root) {
                    if (!str_starts_with($root, $mount . '/')) {
                        return false;
                    }
                }
            }
            return true;
        } catch (\DomainException) {
            return false;
        }
    }
}
