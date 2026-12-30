<?php

declare(strict_types=1);

namespace Custos\Infra;

/** Only fixed messages may be used here. These are safe for the local administrator log. */
final class ServerKeyError extends \RuntimeException
{
    private function __construct(string $message)
    {
        parent::__construct($message);
    }

    public static function reading(bool $exists, bool $read): self
    {
        return new self(match (true) {
            $read => 'Server key is damaged. Restore the original key from backup. See RECOVERY.md.',
            $exists => 'Server key cannot be read. Check the site user and permissions on server.key.',
            default => 'Server key is missing. Restore the original key from backup. See RECOVERY.md.',
        });
    }
}
