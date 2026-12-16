<?php

// Recover or transfer ownership locally, never via another web administrator.
declare(strict_types=1);

if (PHP_SAPI !== 'cli') {
    exit("Run this script from the command line.\n");
}
require dirname(__DIR__) . '/vendor/autoload.php';

use Custos\Cli;
use Custos\Domain\Workspace;

if ($argc !== 2) {
    Cli::fail('Usage: php bin/workspace-owner.php <login>');
}
$app = Cli::boot();
$db = $app->db();
try {
    $id = $db->transaction(function () use ($db, $argv) {
        $user = $db->one('SELECT id FROM users WHERE BINARY login = ? AND disabled = 0 FOR UPDATE', [$argv[1]]);
        if (!$user) {
            throw new InvalidArgumentException('No active user with this exact login.');
        }
        foreach ($db->column('SELECT id FROM users WHERE workspace_owner = 1 OR id = ? FOR UPDATE', [$user['id']]) as $id) {
            Workspace::revokeUser($db, (int) $id);
        }
        $db->exec('UPDATE users SET workspace_owner = (id = ?), auth_epoch = auth_epoch + 1 WHERE workspace_owner = 1 OR id = ?', [$user['id'], $user['id']]);
        return $user['id'];
    });
    $app->audit()->log(null, '127.0.0.1', 'workspace.owner', 'user', (string) $id);
    Cli::ok('Owner assigned. Sign in again.');
} catch (Throwable $e) {
    Cli::fail($e->getMessage());
}
