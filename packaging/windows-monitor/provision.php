<?php
// Installer-only database provisioning. The website has a dedicated database user.
declare(strict_types=1);
$config = require __DIR__ . '/site/config/config.php';
$options = $config['db'];
$db = new PDO('mysql:host=127.0.0.1;port=' . $options['port'], 'root', trim(file_get_contents(__DIR__ . '/data/root.txt')),
    [PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION]);
$db->exec('CREATE DATABASE IF NOT EXISTS custos CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci');
$db->exec("CREATE USER IF NOT EXISTS 'custos_monitor'@'127.0.0.1' IDENTIFIED BY " . $db->quote($options['password']));
$db->exec("GRANT ALL ON custos.* TO 'custos_monitor'@'127.0.0.1'");
