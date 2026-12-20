<?php

// Inspect the installed panel on a clean Windows runner. The actual x86 service
// must register, see its approval and report through the normal signed API.
declare(strict_types=1);

use Custos\App;
use Custos\Domain\Agents;
use Custos\Domain\ApplicationTasks;
use Custos\Domain\Packages;
use Custos\Domain\TaskTests;

require $argv[1] . '/vendor/autoload.php';
$app = App::boot($argv[1]);
if (App::VERSION !== getenv('VERSION') || !$app->siteUpdate()->installerManaged) {
    throw new RuntimeException('Unexpected Control Panel installation');
}

$deadline = time() + 150;
$id = null;
do {
    $agent = $app->db()->one('SELECT * FROM agents WHERE hostname = ?', [getenv('COMPUTERNAME')]);
    if ($agent !== null) {
        if ($agent['agent_version'] !== '1.1.4' || !Agents::isLegacy($agent)) {
            throw new RuntimeException('The client was not identified as Windows Legacy 1.1.4');
        }
        if ($id === null) {
            if ($agent['status'] !== 'pending') {
                throw new RuntimeException('A new agent must wait for approval');
            }
            $id = $agent['id'];
            $app->agents()->approve($id);
            echo "Registered and approved the Windows Legacy service.\n";
        } elseif ($agent['id'] === $id && $agent['status'] === 'approved'
            && $agent['last_heartbeat_at'] !== null && $agent['config_revision'] !== null) {
            // Only an approved agent can report its configuration. Check the same
            // rules used by the task editor, machine page and update assignment.
            if (Agents::withoutCloud($agent) !== Agents::LEGACY || Agents::canRemoteRestore($agent)
                || ApplicationTasks::version($agent) !== 0 || TaskTests::supported($agent)
                || $agent['workspace'] !== null || $agent['workspace_managed'] || $agent['restore_export'] !== null
                || !Packages::fits(Agents::LEGACY, $agent) || Packages::fits('agent', $agent) || Packages::fits('7zip', $agent)) {
                throw new RuntimeException('The panel exposed unsupported capabilities or the wrong update edition');
            }
            echo "Received a heartbeat and configuration. Legacy capability and update restrictions passed.\n";
            exit(0);
        }
    }
    sleep(2);
} while (time() < $deadline);
throw new RuntimeException($id === null ? 'No Legacy registration' : 'Missing Legacy heartbeat or configuration');
