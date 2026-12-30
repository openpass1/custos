<?php

declare(strict_types=1);

namespace Custos\Infra;

use PDO;

/**
 * A copy of some tables taken before a site update runs its migrations, so that a failed update can put the
 * database back. Only the tables the new migrations touch are copied (most updates have no migrations at all and
 * copy nothing); a migration whose statements are not understood makes it copy every table.
 *
 * File format (gzip): records "<length>\n<SQL statement>\n", which keeps any byte of the data intact. The statements
 * are DROP TABLE IF EXISTS, CREATE TABLE as SHOW CREATE TABLE prints it, and INSERT with the rows. The list of tables
 * that existed before goes into the update's backup.json: tables created later are dropped on restore.
 * New copies add zero-length begin/end markers and bind the original table list to the compressed file.
 * Old copies have no checksum and cannot detect the loss of a whole record followed by recompression.
 */
final class DbSnapshot
{
    /** INSERT statements are cut at about this size, far below max_allowed_packet. */
    private const INSERT_BYTES = 512 * 1024;
    private const ROWS_AT_ONCE = 1000;
    private const BEGIN = '0 BEGIN ';
    private const END = '0 END';

    public function __construct(private readonly PDO $pdo)
    {
    }

    /** @return list<string> */
    public function tables(): array
    {
        return $this->pdo->query('SHOW TABLES')->fetchAll(PDO::FETCH_COLUMN);
    }

    /**
     * Tables that these SQL statements change or create; null when a statement is not understood (copy everything).
     *
     * @param list<string> $statements
     * @return list<string>|null
     */
    public static function touchedTables(array $statements): ?array
    {
        $name = '`?([A-Za-z0-9_$]+)`?';
        $tables = [];
        foreach ($statements as $sql) {
            $sql = trim((string) preg_replace('/\s+/', ' ', $sql));
            $found = [];
            if (preg_match("/^CREATE TABLE (?:IF NOT EXISTS )?$name/i", $sql, $m)
                || preg_match("/^ALTER (?:IGNORE )?TABLE $name/i", $sql, $m)
                || preg_match("/^(?:INSERT|REPLACE) (?:LOW_PRIORITY |DELAYED |HIGH_PRIORITY )?(?:IGNORE )?(?:INTO )?$name/i", $sql, $m)
                || preg_match("/^DELETE (?:LOW_PRIORITY |QUICK |IGNORE )*FROM $name/i", $sql, $m)
                || preg_match("/^TRUNCATE (?:TABLE )?$name/i", $sql, $m)
                || preg_match("/^(?:CREATE (?:UNIQUE |FULLTEXT |SPATIAL )?|DROP )INDEX $name ON $name/i", $sql, $m)) {
                $found[] = end($m);
            } elseif (preg_match("/^UPDATE (?:LOW_PRIORITY )?(?:IGNORE )?$name/i", $sql, $m)) {
                // A multi-table UPDATE may change every table it joins.
                $found[] = $m[1];
                preg_match_all("/\bJOIN $name/i", $sql, $joins);
                array_push($found, ...$joins[1]);
            } elseif (preg_match('/^DROP TABLE (?:IF EXISTS )?(.+)$/i', $sql, $m)) {
                foreach (explode(',', $m[1]) as $part) {
                    if (!preg_match("/^\s*$name\s*$/", $part, $t)) {
                        return null;
                    }
                    $found[] = $t[1];
                }
            } elseif (preg_match('/^RENAME TABLE (.+)$/i', $sql, $m)) {
                foreach (explode(',', $m[1]) as $pair) {
                    if (!preg_match("/^\s*$name TO $name\s*$/i", $pair, $t)) {
                        return null;
                    }
                    $found[] = $t[1];
                    $found[] = $t[2];
                }
            } else {
                return null;
            }
            foreach ($found as $table) {
                $tables[strtolower($table)] = $table;
            }
        }
        return array_values($tables);
    }

    /** @param list<string> $tables @return list<string> the tables written */
    public function dump(array $tables, string $file): array
    {
        return $this->backup($tables, $file)['tables'];
    }

    /**
     * @param list<string> $tables
     * @return array{file: string, tables_before: list<string>, tables: list<string>, sha256: string}
     */
    public function backup(array $tables, string $file): array
    {
        $before = $this->tables();
        $existing = [];
        foreach ($before as $table) {
            $existing[strtolower($table)] = $table;
        }
        $out = @gzopen($file, 'wb6');
        if ($out === false) {
            throw new \RuntimeException('Cannot open the database copy for writing.');
        }
        $written = [];
        try {
            // Previous readers skip zero-length lines. Mark both ends so that even a freshly
            // compressed prefix ending exactly between two records is recognisable as incomplete.
            self::write($out, self::header($before));
            foreach ($tables as $wanted) {
                $table = $existing[strtolower($wanted)] ?? null;
                if ($table === null) {
                    continue;
                }
                $create = (string) $this->pdo->query('SHOW CREATE TABLE ' . self::quoteName($table))->fetch(PDO::FETCH_NUM)[1];
                self::write($out, 'DROP TABLE IF EXISTS ' . self::quoteName($table));
                self::write($out, $create);
                $this->dumpRows($out, $table);
                $written[] = $table;
            }
            self::write($out, self::END);
        } finally {
            if (!@gzclose($out)) {
                throw new \RuntimeException('Cannot close the database copy.');
            }
        }

        // Re-read the closed gzip before publishing a checksum. A buffered write can fail at close.
        $in = self::open($file);
        try {
            $sha256 = self::check($in, $before, $written, null, true);
        } finally {
            fclose($in);
        }
        return ['file' => basename($file), 'tables_before' => $before, 'tables' => $written, 'sha256' => $sha256];
    }

    /** @param list<string> $tablesBefore every table of the database at the time of the copy */
    public function restore(string $file, array $tablesBefore): void
    {
        $this->prepareRestore($file, $tablesBefore)();
    }

    /**
     * Check the entire file before touching site files or tables. Keep the same open file for replay
     * so that a different file cannot be substituted by renaming it between the two passes.
     *
     * @param list<string> $tablesBefore
     * @param list<string>|null $tables the exact set saved by the updater, in record order
     */
    public function prepareRestore(string $file, array $tablesBefore, ?array $tables = null, ?string $sha256 = null): \Closure
    {
        $before = array_flip(array_map('strtolower', $tablesBefore));
        $in = self::open($file);
        $digest = self::check($in, $tablesBefore, $tables, $sha256);
        if (!rewind($in)) {
            throw new \RuntimeException('Cannot rewind the database copy.');
        }
        return function () use ($in, $tablesBefore, $before, $digest): void {
            $this->pdo->exec('SET FOREIGN_KEY_CHECKS = 0');
            try {
                foreach ($this->tables() as $table) {
                    if (!isset($before[strtolower($table)])) {
                        $this->pdo->exec('DROP TABLE ' . self::quoteName($table));
                    }
                }
                $records = self::records($in, $tablesBefore);
                foreach ($records as $sql) {
                    $this->restoreStatement($sql);
                }
                if (!hash_equals($digest, $records->getReturn())) {
                    throw new \RuntimeException('The database copy changed during restore.');
                }
            } finally {
                fclose($in);
                $this->pdo->exec('SET FOREIGN_KEY_CHECKS = 1');
            }
        };
    }

    private static function header(array $tables): string
    {
        return self::BEGIN . hash('sha256', json_encode($tables, JSON_THROW_ON_ERROR));
    }

    /** @return resource */
    private static function open(string $file)
    {
        if (!is_file($file) || ($in = @fopen($file, 'rb')) === false) {
            throw new \RuntimeException('Cannot read the database copy.');
        }
        return $in;
    }

    /** @param resource $in */
    private static function check($in, array $before, ?array $expected, ?string $sha256, bool $writing = false): string
    {
        $tables = [];
        $quoted = null;
        $needsCreate = false;
        // The updater always records a digest for marked snapshots. Absence of both identifies legacy files.
        $records = self::records($in, $before, $expected === null ? null : $writing || $sha256 !== null);
        foreach ($records as $sql) {
            if ($needsCreate) {
                if (!str_starts_with($sql, "CREATE TABLE $quoted (")) {
                    throw new \RuntimeException('Missing table definition in the database copy.');
                }
                $needsCreate = false;
            } elseif (preg_match('/^DROP TABLE IF EXISTS (`(?:[^`]|``)+`)$/D', $sql, $m)) {
                $quoted = $m[1];
                $name = str_replace('``', '`', substr($quoted, 1, -1));
                if (!in_array($name, $before, true) || in_array($name, $tables, true)) {
                    throw new \RuntimeException('Unexpected table in the database copy.');
                }
                $tables[] = $name;
                $needsCreate = true;
            } elseif ($quoted === null || !str_starts_with($sql, "INSERT INTO $quoted (")) {
                throw new \RuntimeException('Unexpected statement in the database copy.');
            }
        }
        if ($needsCreate || ($expected !== null && $tables !== $expected)) {
            throw new \RuntimeException('Incomplete table list in the database copy.');
        }
        $actual = $records->getReturn();
        if ($sha256 !== null && !hash_equals($sha256, $actual)) {
            throw new \RuntimeException('Database copy checksum mismatch.');
        }
        return $actual;
    }

    /**
     * gzread() can report EOF on a truncated stream. Require zlib to verify the gzip footer and
     * consume the whole file. Keep memory proportional to one statement, not the database size.
     *
     * @param resource $in
     * @return \Generator<int, string, void, string> records, returning the SHA-256 of the compressed bytes
     */
    private static function records($in, array $before, ?bool $requireMarkers = null): \Generator
    {
        $inflate = inflate_init(ZLIB_ENCODING_GZIP);
        $hash = hash_init('sha256');
        $bytes = 0;
        $buffer = '';
        $length = null;
        $first = true;
        $marked = false;
        $ended = false;
        while (!feof($in)) {
            $chunk = fread($in, 4096);
            if ($chunk === false || ($chunk === '' && !feof($in))) {
                throw new \RuntimeException('Cannot read the database copy.');
            }
            if ($chunk === '') {
                break;
            }
            hash_update($hash, $chunk);
            $bytes += strlen($chunk);
            $decoded = @inflate_add($inflate, $chunk, ZLIB_NO_FLUSH);
            if ($decoded === false || inflate_get_read_len($inflate) !== $bytes) {
                throw new \RuntimeException('Damaged gzip stream in the database copy.');
            }
            $buffer .= $decoded;
            $offset = 0;
            while ($offset < strlen($buffer)) {
                if ($ended) {
                    throw new \RuntimeException('Extra data after the database copy.');
                }
                if ($length === null) {
                    $newline = strpos($buffer, "\n", $offset);
                    if ($newline === false) {
                        if (strlen($buffer) - $offset > strlen(self::BEGIN) + 64) {
                            throw new \RuntimeException('Invalid record length in the database copy.');
                        }
                        break;
                    }
                    $line = substr($buffer, $offset, $newline - $offset);
                    $offset = $newline + 1;
                    if ($first && $line === self::header($before)) {
                        $first = false;
                        $marked = true;
                        continue;
                    }
                    $first = false;
                    if ($marked && $line === self::END) {
                        $ended = true;
                        continue;
                    }
                    if (!preg_match('/^[1-9][0-9]{0,9}$/D', $line)) {
                        throw new \RuntimeException('Invalid record length in the database copy.');
                    }
                    $length = (int) $line;
                }
                if (strlen($buffer) - $offset <= $length) {
                    break;
                }
                if ($buffer[$offset + $length] !== "\n") {
                    throw new \RuntimeException('Missing record separator in the database copy.');
                }
                yield substr($buffer, $offset, $length);
                $offset += $length + 1;
                $length = null;
            }
            $buffer = substr($buffer, $offset);
        }
        if (inflate_get_status($inflate) !== ZLIB_STREAM_END || $length !== null || $buffer !== ''
            || $marked !== $ended || ($requireMarkers !== null && $requireMarkers !== $marked)) {
            throw new \RuntimeException('Incomplete database copy.');
        }
        return hash_final($hash);
    }

    /** MariaDB reports NULL for an ordinary column, MySQL an empty generation expression. */
    private function writableColumns(string $table): string
    {
        $columns = $this->pdo->prepare(
            "SELECT COLUMN_NAME FROM information_schema.COLUMNS
             WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = ? AND COALESCE(GENERATION_EXPRESSION, '') = ''
             ORDER BY ORDINAL_POSITION"
        );
        $columns->execute([$table]);
        return implode(', ', array_map(self::quoteName(...), $columns->fetchAll(PDO::FETCH_COLUMN)));
    }

    private function restoreStatement(string $sql): void
    {
        try {
            $this->pdo->exec($sql);
        } catch (\PDOException $e) {
            // Older snapshots explicitly set generated columns (problems.open_flag). Only handle that
            // exact error. Let the database parse the old values, including quoted strings and binary data.
            if (!in_array($e->errorInfo[1] ?? null, [1906, 3105], true)
                || !preg_match('/^INSERT INTO `([a-z0-9_]+)` \(/i', $sql, $m)) {
                throw $e;
            }
            $table = self::quoteName($m[1]);
            $columns = $this->writableColumns($m[1]);
            $stage = self::quoteName('custos_restore_' . bin2hex(random_bytes(8)));
            // CREATE ... SELECT copies generated columns as ordinary columns.
            $this->pdo->exec("CREATE TEMPORARY TABLE $stage AS SELECT * FROM $table LIMIT 0");
            try {
                $this->pdo->exec("INSERT INTO $stage " . substr($sql, strlen("INSERT INTO $table ")));
                $this->pdo->exec("INSERT INTO $table ($columns) SELECT $columns FROM $stage");
            } finally {
                $this->pdo->exec("DROP TEMPORARY TABLE $stage");
            }
        }
    }

    /** @param resource $out */
    private function dumpRows($out, string $table): void
    {
        $columns = $this->writableColumns($table);
        $values = [];
        $bytes = 0;
        $flush = function () use ($out, $table, $columns, &$values, &$bytes): void {
            if ($values !== []) {
                self::write($out, 'INSERT INTO ' . self::quoteName($table) . ' (' . $columns . ') VALUES ' . implode(',', $values));
            }
            $values = [];
            $bytes = 0;
        };
        // Unbuffered reading would block other queries on this connection; pages by offset keep memory flat.
        for ($offset = 0; ; $offset += self::ROWS_AT_ONCE) {
            $rows = $this->pdo->query("SELECT $columns FROM " . self::quoteName($table) . ' LIMIT ' . self::ROWS_AT_ONCE . ' OFFSET ' . $offset)
                ->fetchAll(PDO::FETCH_ASSOC);
            foreach ($rows as $row) {
                $tuple = '(' . implode(', ', array_map($this->literal(...), $row)) . ')';
                $values[] = $tuple;
                $bytes += strlen($tuple);
                if ($bytes >= self::INSERT_BYTES) {
                    $flush();
                }
            }
            if (count($rows) < self::ROWS_AT_ONCE) {
                break;
            }
        }
        $flush();
    }

    private function literal(mixed $value): string
    {
        return match (true) {
            $value === null => 'NULL',
            is_int($value) => (string) $value,
            is_float($value) => var_export($value, true),
            is_bool($value) => $value ? '1' : '0',
            // Bytes that are not UTF-8 (compressed logs) go as a hex literal, which MySQL never re-encodes.
            !mb_check_encoding((string) $value, 'UTF-8') => $value === '' ? "''" : "X'" . bin2hex((string) $value) . "'",
            default => (string) $this->pdo->quote((string) $value),
        };
    }

    /** @param resource $out */
    private static function write($out, string $sql): void
    {
        $record = $sql === self::END || str_starts_with($sql, self::BEGIN)
            ? $sql . "\n"
            : strlen($sql) . "\n" . $sql . "\n";
        if (@gzwrite($out, $record) !== strlen($record)) {
            throw new \RuntimeException('cannot write the database copy');
        }
    }

    private static function quoteName(string $name): string
    {
        return '`' . str_replace('`', '``', $name) . '`';
    }
}
