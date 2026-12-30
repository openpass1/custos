<?php

declare(strict_types=1);

namespace Custos\Infra;

/**
 * Application log: var/log/custos-YYYY-MM.log. Falls back to the PHP error log when the directory is not writable.
 */
final class Log
{
    private static ?string $dir = null;

    public static function setDir(string $dir): void
    {
        self::$dir = $dir;
    }

    public static function info(string $message): void
    {
        self::write('info', $message);
    }

    public static function warning(string $message): void
    {
        self::write('warning', $message);
    }

    public static function error(string $message): void
    {
        self::write('error', $message);
    }

    /** Messages, previous exceptions and trace arguments may contain credentials, SQL or a complete request URL. */
    public static function diagnostic(\Throwable $error): string
    {
        if ($error instanceof ServerKeyError) {
            return $error->getMessage();
        }
        $type = get_debug_type($error);
        if ($error instanceof \PDOException && preg_match('/^[0-9A-Z]{5}$/D', (string) $error->getCode())) {
            $type .= ' SQLSTATE[' . $error->getCode() . ']';
            if ($error->getCode() === '42000') {
                $type .= ' (syntax error or access rule violation)';
            }
        }
        return $type . ' at ' . basename($error->getFile()) . ':' . $error->getLine();
    }

    private static function write(string $level, string $message): void
    {
        $line = gmdate('Y-m-d\TH:i:s\Z') . ' ' . strtoupper($level) . ' ' . str_replace(["\r", "\n"], ['', "\n    "], $message) . "\n";
        if (self::$dir !== null) {
            if (!is_dir(self::$dir)) {
                @mkdir(self::$dir, 0750, true);
            }
            if (@file_put_contents(self::$dir . '/custos-' . gmdate('Y-m') . '.log', $line, FILE_APPEND | LOCK_EX) !== false) {
                return;
            }
        }
        error_log('CUSTOS ' . rtrim($line));
    }
}
