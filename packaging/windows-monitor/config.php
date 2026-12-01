<?php
declare(strict_types=1);

$state = dirname(__DIR__, 2) . '/data';
$settings = json_decode(file_get_contents($state . '/settings.json'), true, flags: JSON_THROW_ON_ERROR);
return [
    'db' => ['host' => '127.0.0.1', 'port' => $settings['dbPort'], 'name' => 'custos',
        'user' => 'custos_monitor', 'password' => $settings['dbPassword']],
    'url' => $settings['url'],
    'var_dir' => $state . '/var',
    'keys_dir' => $state . '/keys',
    'timezone' => $settings['timezone'],
    'installer_managed' => true,
];
