<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\Tests\TestEnv;
use PDOException;
use PHPUnit\Framework\Attributes\TestWith;
use PHPUnit\Framework\TestCase;

final class TransactionRetryTest extends TestCase
{
    public function testDeadlockRestartsTheWholeTransactionAfterTheServerRolledBack(): void
    {
        $db = TestEnv::emptyDatabase($this);
        $db->exec('CREATE TEMPORARY TABLE retry_probe (n INT PRIMARY KEY) ENGINE=InnoDB');
        $attempt = 0;
        $result = $db->transaction(function () use ($db, &$attempt): string {
            $db->exec('INSERT INTO retry_probe VALUES (?)', [++$attempt]);
            if ($attempt < 3) {
                // Emulate the server aborting an InnoDB deadlock victim before PDO reports the error.
                $db->pdo->rollBack();
                throw self::failure(1213);
            }
            return 'committed';
        }, retryDeadlock: true);
        $this->assertSame('committed', $result);
        $this->assertSame([3], $db->column('SELECT n FROM retry_probe'));
        $this->assertFalse($db->pdo->inTransaction());
    }

    #[TestWith([1213, true, 3], 'the third deadlock propagates')]
    #[TestWith([1213, false, 1], 'ordinary transactions run only once')]
    #[TestWith([1205, true, 1], 'a lock timeout is not a deadlock')]
    public function testRetryBudgetBelongsToTheOutermostTransaction(int $code, bool $retry, int $expected): void
    {
        $db = TestEnv::emptyDatabase($this);
        $attempts = $inner = 0;
        $failure = self::failure($code);
        try {
            $db->transaction(function () use ($db, &$attempts, &$inner, $failure): void {
                ++$attempts;
                $db->transaction(function () use (&$inner, $failure): void {
                    ++$inner;
                    throw $failure;
                }, retryDeadlock: true);
            }, retryDeadlock: $retry);
            $this->fail('Expected the original database error');
        } catch (PDOException $error) {
            $this->assertSame($failure, $error);
        }
        $this->assertSame([$expected, $expected], [$attempts, $inner]);
        $this->assertFalse($db->pdo->inTransaction());
    }

    private static function failure(int $code): PDOException
    {
        $error = new PDOException('Simulated storage conflict');
        $error->errorInfo = [$code === 1213 ? '40001' : 'HY000', $code, $error->getMessage()];
        return $error;
    }
}
