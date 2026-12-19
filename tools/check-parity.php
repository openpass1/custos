<?php

declare(strict_types=1);

// Run from a checkout with PHP CLI. No credentials, Composer, database or running agent are needed.
use Custos\Domain\Agents;
use Custos\Domain\ApplicationTasks;
use Custos\Domain\Commands;
use Custos\Domain\RemoteRestore;
use Custos\Domain\ServiceSettings;
use Custos\Domain\TaskForm;
use Custos\Domain\TaskTests;
use Custos\Domain\Workspace;
use Custos\Domain\WorkspaceCloud;
use Custos\Domain\WorkspaceProtocol;

const ROOT = __DIR__ . '/..';
const CLIENT = ROOT . '/client/src/';
const COLUMNS = ['CLI', 'Desktop', 'Windows', 'macOS', 'Legacy', 'Панель', 'Helper'];

spl_autoload_register(static function (string $class): void {
    if (str_starts_with($class, 'Custos\\Domain\\')) {
        require ROOT . '/server/src/Domain/' . substr($class, strlen('Custos\\Domain\\')) . '.php';
    }
});

function check(bool $valid, string $reason): void
{
    if (!$valid) {
        throw new RuntimeException($reason);
    }
}

/** Compare as sets, but reject duplicate declarations in the documentation. */
function compare(string $name, array $expected, array $documented): void
{
    $missing = array_diff($expected, $documented);
    $extra = array_diff($documented, $expected);
    $duplicates = array_keys(array_filter(array_count_values($documented), fn($count) => $count > 1));
    check(!$missing && !$extra && !$duplicates, "$name missing [" . implode(', ', $missing)
        . '], unknown [' . implode(', ', $extra) . '], repeated [' . implode(', ', $duplicates) . ']');
}

function extractNames(string $pattern, string $text): array
{
    check(preg_match_all($pattern, $text, $matches) > 0, "No declarations found for $pattern");
    return array_values(array_unique($matches[1]));
}

/** Only read the specified C# static class, not adjacent constants such as event names. */
function constantsOf(string $file, string $class): array
{
    $source = file_get_contents(CLIENT . $file);
    check(preg_match('/^([ \t]*)public static class ' . $class . '\s*\{(.*?)^\1\}/ms', $source, $block) === 1,
        "Missing class $class in $file");
    check(preg_match_all('/^\s*public const string (\w+)\s*=\s*"([^"]+)";/m', $block[2], $constants) > 0,
        "Missing constants for $class");
    return array_combine($constants[1], $constants[2]);
}

$doc = file_get_contents(ROOT . '/docs/parity.ru.md');
$matrix = $index = [];
$operations = [[], [], [], []];
foreach (preg_split('/\R/u', $doc) as $line) {
    if (!str_starts_with($line, '|')) {
        continue;
    }
    $cells = array_map('trim', explode('|', trim($line, '|')));
    $first = array_shift($cells);
    if ($first === 'Сценарий') {
        check($cells === COLUMNS, 'Unexpected platform columns');
    } elseif (str_starts_with($first, '[')) {
        check(preg_match('~^\[([A-Z]\d+)\]\(\.\./((?:client|server)/tests/[\w./-]+\.(?:cs|php)) "(\w+)"\) .+~u', $first, $link) === 1,
            "Expected a linked test method in $first");
        [, $id, $file, $method] = $link;
        check(!isset($matrix[$id]) && count($cells) === count(COLUMNS)
            && !array_diff($cells, ['да', 'нет', 'часть', 'запрет', '—']), "Invalid or duplicate row $id");
        $matrix[$id] = array_combine(COLUMNS, $cells);
        check(!str_contains($file, '..') && is_file(ROOT . '/' . $file)
            && preg_match('/\b(?:void|Task|function)\s+' . $method . '\s*\(/', file_get_contents(ROOT . '/' . $file)) === 1,
            "$id missing test $file $method");
    } elseif (preg_match('/^[A-Z]\d+/', $first)) {
        check(count($cells) === count($operations), "Invalid command list for $first");
        array_push($index, ...explode(' ', $first));
        foreach ($cells as $column => $values) {
            if ($values !== '—') {
                check(preg_match('/^`[a-z_.0-9 -]+`$/D', $values) === 1, "Invalid command names for $first");
                array_push($operations[$column], ...explode(' ', trim($values, '`')));
            }
        }
    }
}
[$cli, $ipc, $panel, $actions] = $operations;
compare('Scenario references', array_keys($matrix), $index);
check($matrix !== [], 'Empty matrix');

$entry = file_get_contents(CLIENT . 'Custos.Linux/Cli/Commands.cs');
check(preg_match('/return command switch\s*\{(.*?)\};/s', $entry, $cliDispatch) === 1, 'Missing CLI dispatcher');
$verbs = extractNames('/^\s*"([^"]+)"[^\n]*=>/m', $cliDispatch[1]);
compare('Linux CLI', $verbs, $cli);

$methods = constantsOf('Custos.Core/Ipc/PipeProtocol.cs', 'Methods');
$server = file_get_contents(CLIENT . 'Custos.Service/Ipc/PipeServer.cs');
compare('IPC handlers', array_keys($methods), extractNames('/PipeProtocol\.Methods\.(\w+)/', $server));
$other = [];
foreach (['Custos.Core/Ipc', 'Custos.Linux/Analysis', 'Custos.Linux/Profiles', 'Custos.Linux/Agent'] as $directory) {
    foreach (glob(CLIENT . "$directory/*.cs") as $path) {
        if (preg_match('/const string (?:ServiceSettings)?Method = "([^"]+)";/', file_get_contents($path), $match)) {
            $other[] = $match[1];
        }
    }
}
compare('Local IPC', [...array_values($methods), ...$other], $ipc);

$kinds = constantsOf('Custos.Core/Monitor/MonitorModels.cs', 'CommandKinds');
compare('Panel commands', array_values($kinds), $panel);
$monitor = file_get_contents(CLIENT . 'Custos.Service/Agent/AgentService.Monitor.cs');
check(preg_match('/IMonitorHost\.ExecuteAsync\b.*?switch\s*\{(.*?)\};/s', $monitor, $dispatch) === 1, 'Missing command dispatcher');
compare('Agent handlers', array_keys($kinds), extractNames('/CommandKinds\.(\w+)/', $dispatch[1]));
$workspace = file_get_contents(CLIENT . 'Custos.Core/Monitor/MonitorWorkspace.cs');
$capabilities = extractNames('/CommandKinds\.(Workspace\w+)\s*=>/', $workspace);
compare('Panel queue and workspace permissions', $panel,
    [...array_keys(Commands::TTL), RemoteRestore::EXPORT, ...array_map(fn($name) => $kinds[$name], $capabilities)]);
compare('Workspace actions', WorkspaceProtocol::ACTIONS, $actions);

// Only the SSH wire commands count here. Setup and recovery on the source are separate local operations.
$wire = file_get_contents(CLIENT . 'Custos.Helper/Program.cs')
    . file_get_contents(CLIENT . 'Custos.Core/Remote/SnapshotWire.cs')
    . file_get_contents(CLIENT . 'Custos.Core/Remote/SnapshotApplications.cs');
$helper = extractNames('/"(snapshot-[a-z0-9:-]+)"/', $wire);
compare('SSH Helper', $helper, extractNames('/`(snapshot-[a-z0-9:-]+)(?:<id>)?`/', $doc));

// Check the actual domain rules for a fresh grant, an older agent and each combination of delegated rights.
$legacy = ['version' => 1, 'revision' => str_repeat('a', 64), 'browse' => true, 'check' => false, 'helper' => false];
check(WorkspaceProtocol::capabilities(null) === null && WorkspaceProtocol::capabilities($legacy) === $legacy,
    'An older grant gained new privileges');
foreach (['database', 'application', 'cloud', 'sftp'] as $key) {
    $grant = $legacy + [$key => true];
    check(WorkspaceProtocol::capabilities($grant) === $grant && WorkspaceProtocol::capabilities($legacy + [$key => 1]) === null,
        "Unexpected capability negotiation for $key");
}
$required = [
    'browse' => 'list', 'check' => 'check', 'helper' => 'connections prepare probe confirm test inspect revoke',
    'run' => 'run', 'helper run' => 'review approve', 'helper check' => 'plan save',
    'database' => 'dbdiscover dbinspect', 'database run_database' => 'dbtrial dbrun dbstop', 'database check' => 'dbplan dbsave',
    'application' => 'appdiscover appplan appsave', 'cloud' => 'cloudlist cloudbegin cloudfinish cloudcheck cloudremove',
    'sftp' => 'sftplist sftpcheck sftpconfirm',
];
compare('Actions with an explicit permission test', $actions, explode(' ', implode(' ', $required)));
$rights = array_values(array_unique(explode(' ', implode(' ', array_keys($required)))));
for ($mask = 0; $mask < (1 << count($rights)); ++$mask) {
    $given = [];
    foreach ($rights as $bit => $right) {
        $given[$right] = (bool) ($mask & (1 << $bit));
    }
    foreach ($required as $needs => $verbs) {
        $allowed = !array_diff(explode(' ', $needs), array_keys(array_filter($given)));
        foreach (explode(' ', $verbs) as $action) {
            check(Workspace::allowed($given, $action) === $allowed, "Unexpected permissions for $action ($mask)");
        }
    }
    check(!Workspace::allowed($given, 'unknown'), 'Unknown action accepted');
}

// Guard claims about public UI actions. Shared Helper dialogs are compiled into the macOS project.
foreach (['CLI' => 'Custos.Linux/Cli', 'Desktop' => 'Custos.Desktop', 'Windows' => 'Custos.Desktop',
    'macOS' => 'Custos.Mac/Gui', 'Legacy' => 'Custos.Gui'] as $column => $directory) {
    $files = glob(CLIENT . "$directory/*.cs");
    if ($column === 'macOS') {
        $project = file_get_contents(CLIENT . 'Custos.Mac/Custos.Mac.csproj');
        foreach (extractNames('~Custos\.Desktop\\\\(\w+\.cs)~', $project) as $shared) {
            $files[] = CLIENT . 'Custos.Desktop/' . $shared;
        }
    }
    $sources = implode("\n", array_map('file_get_contents', $files));
    $used = extractNames('/PipeProtocol\.Methods\.(\w+)/', $sources);
    foreach (['F1' => 'TasksEnable', 'F4' => 'TaskTest', 'F6' => 'TaskRun', 'F7' => 'RunPause',
        'D1' => 'DatabasesTest', 'H1' => 'RemoteCreateKey', 'H2' => 'HelperWorkspace', 'R1' => 'RestoreStart',
        'R4' => 'RestoreStop', 'O2' => 'RunLog', 'O5' => 'TasksExport'] as $id => $method) {
        check(in_array($method, $used, true) === ($matrix[$id][$column] === 'да'), "$id $column IPC mismatch for $method");
    }
    check(in_array('RunResume', $used, true) && str_contains($sources, 'IpcJsonContext.Default.RestoreStopRequest')
        && preg_match('/new RestoreStopRequest\s*\{\s*JobId\s*=/', $sources), "F7/R4 $column missing resume or job-specific restore stop");
}

// Compare the client's vocabulary with the task editor and its actual edition restrictions.
$values = 'Custos.Core/Model/TaskValues.cs';
foreach (['DestinationKinds' => TaskForm::DESTINATION_KINDS, 'BackupTypes' => TaskForm::BACKUP_TYPES,
    'ArchiveFormats' => TaskForm::ARCHIVE_FORMATS, 'RetentionModes' => TaskForm::RETENTION_MODES,
    'ScheduleTypes' => TaskForm::SCHEDULE_TYPES, 'TaskEventKinds' => TaskForm::EVENT_KINDS] as $class => $list) {
    compare($class, array_values(constantsOf($values, $class)), $list);
}
compare('Cloud providers', TaskForm::CLOUD_KINDS, WorkspaceCloud::PROVIDERS);
$accounts = ['id' => 'list', 'action' => 'cloudlist', 'result' => ['cloud' => [
    'ok' => true, 'accounts' => [], 'providers' => array_fill_keys(WorkspaceCloud::PROVIDERS, true), 'config_revision' => 1,
]]];
foreach (WorkspaceCloud::PROVIDERS as $provider) {
    try {
        WorkspaceCloud::request('cloudbegin', ['parent' => 'list', 'provider' => $provider, 'account' => ''], $accounts);
        $accepted = true;
    } catch (DomainException) {
        $accepted = false;
    }
    $id = $provider === 'gdrive' ? 'S5' : 'S4';
    check($accepted === ($matrix[$id]['Панель'] === 'да'), "$id unexpected panel sign-in for $provider");
}
$databases = constantsOf($values, 'DbEngines');
$sql = ['mysql', 'mariadb', 'postgresql'];
compare('D1 D2', [...$sql, 'mssql', 'sqlite', 'firebird', 'oracle', 'mongodb'], array_values($databases));
foreach (['', ...Agents::EDITIONS] as $edition) {
    $agent = ['status' => 'approved', 'edition' => $edition];
    check(!Agents::canRemoteRestore($agent) && Agents::canRemoteRestore($agent + ['remote_restore' => 1]) === ($edition === Agents::LINUX),
        "R1 unsupported remote restore for $edition");
    $reports = $agent + ['id' => 'agent', 'allow_remote_edit' => 1, 'task_tests' => '[]', 'task_path_checks' => '[]'];
    $task = ['id' => 'task', 'agent_id' => 'agent', 'revision' => 2];
    check(!TaskTests::supported($agent)
        && TaskTests::payload($reports, $task) === ($edition === Agents::LEGACY ? null : ['task_id' => 'task', 'task_revision' => 2]),
        "F4 unsupported remote task test for $edition");
    foreach ([['workspace_database' => true], ['workspace_helper' => true], ['application' => []], ['sources' => [['kind' => 'ssh']]]] as $definition) {
        check(TaskTests::payload($reports, $task + ['def' => $definition]) === null, 'F4 protected source accepted');
    }
    $settings = $agent + ['program_password_set' => 0, 'linux_client' => 'desktop',
        'settings' => '{"theme":"light","tray_mode":"status","debug_logging":true,"allow_all_users_edit":false}'];
    $fields = ServiceSettings::values($settings);
    check(!isset($fields['debug_logging']) && isset($fields['theme']) === ($edition !== Agents::LEGACY)
        && isset($fields['tray_mode']) === !in_array($edition, [Agents::LINUX, Agents::MACOS], true)
        && ServiceSettings::canChangePassword($settings) === ($edition !== Agents::LINUX), "O3 O4 unexpected options for $edition");
    foreach ($databases as $engine) {
        $error = TaskForm::databaseError(['db_servers' => [['engine' => $engine]]], $edition);
        check(($error !== null) === ($edition === Agents::LEGACY && !in_array($engine, $sql, true)),
            "D1 D2 unexpected $engine support for $edition");
    }
    foreach ([false, true] as $reported) {
        $destinations = TaskForm::destinationKinds(Agents::withoutCloud($agent + ['cloud_destinations' => $reported]));
        $allowed = $edition !== Agents::LEGACY && ($edition !== Agents::LINUX || $reported);
        check(count(array_intersect($destinations, TaskForm::CLOUD_KINDS)) === ($allowed ? 3 : 0), "S4–S6 unexpected cloud support for $edition");
    }
}
foreach (['wordpress' => 1, 'dovecot' => 1, 'carbonio' => 1, 'nextcloud' => 2, 'custom' => 2] as $kind => $version) {
    $task = ['application' => ['kind' => $kind, 'version' => $version]];
    check(ApplicationTasks::localOnly(['def' => $task]) === !in_array($kind, ['wordpress', 'dovecot'], true)
        && TaskForm::editError($task, Agents::LINUX) !== null, "P3 P4 unexpected remote control of $kind");
}
check($matrix['P4']['Панель'] === 'запрет' && $matrix['D2']['Legacy'] === 'запрет' && $matrix['O4']['Панель'] === 'запрет'
    && $matrix['S5']['Панель'] === 'нет' && $matrix['R3']['Панель'] === 'запрет', 'Unexpected platform restrictions');

printf("Parity OK. %d scenarios, %d CLI verbs, %d local methods, %d panel commands, %d workspace actions, %d SSH commands, %d permission combinations.\n",
    count($matrix), count($cli), count($ipc), count($panel), count($actions), count($helper), 1 << count($rights));
