<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\InvalidInput;
use Custos\Domain\WorkspaceApplication;
use Custos\Domain\WorkspaceProtocol;
use Custos\Infra\Crypto;
use PHPUnit\Framework\TestCase;

final class WorkspaceApplicationTest extends TestCase
{
    private function reject(array $input, array $response, string $status = 'done'): void
    {
        try {
            WorkspaceProtocol::result('workspace.application', ['revision' => 'v', 'application' => $input],
                $status, $response + ['revision' => 'v']);
            $this->fail('Unexpected application reply accepted');
        } catch (InvalidInput $e) {
            $this->assertNotSame('', $e->getMessage());
        }
    }

    public function testDiscoveryIsClosedBoundedAndConfinedToTheReportedRoots(): void
    {
        $revision = hash('sha256', 'grant');
        $caps = ['version' => 1, 'revision' => $revision, 'browse' => false, 'check' => false,
            'helper' => false, 'application' => true];
        $this->assertSame($caps, WorkspaceProtocol::capabilities($caps + ['roots' => ['/etc']]));
        $this->assertNull(WorkspaceProtocol::capabilities(['application' => 1] + $caps));
        $payload = WorkspaceProtocol::request('appdiscover', ['revision' => $revision], null);
        $this->assertSame(['revision' => $revision, 'application' => ['action' => 'discover']], $payload);
        $template = ['id' => Crypto::uuid4(), 'revision' => 0, 'name' => 'Local copies'];
        $site = ['kind' => 'wordpress', 'root' => '/srv/site', 'profile_revision' => 1, 'external' => false, 'ready' => true];
        $task = ['id' => Crypto::uuid4(), 'revision' => 2, 'name' => 'Previous', 'kind' => 'dovecot',
            'root' => '/srv/removed', 'template_id' => $template['id']];
        $scan = ['partial' => true, 'roots' => ['/srv'], 'templates' => [$template], 'sites' => [$site], 'tasks' => [$task]];
        $valid = ['revision' => $revision, 'application' => ['ok' => true, 'discovery' => $scan]];
        $this->assertSame($valid, WorkspaceProtocol::result('workspace.application', $payload, 'done', $valid));
        foreach ([
            ['partial' => 0], ['roots' => ['/']], ['roots' => ['/srv/../srv']], ['roots' => ['/srv', '/srv']],
            ['roots' => array_map(fn($i) => '/srv' . $i, range(1, 9))], ['sites' => [$site, $site]],
            ['sites' => [['root' => '/srv-extra'] + $site]], ['sites' => [['kind' => '../../other'] + $site]],
            ['sites' => [['profile_revision' => 0] + $site]], ['sites' => [['ready' => 'true'] + $site]],
            ['sites' => [['script' => 'x'] + $site]], ['sites' => array_fill(0, 65, $site)],
            ['templates' => [$template, $template]], ['templates' => [['revision' => 2147483648] + $template]],
            ['templates' => [['name' => str_repeat('н', 81)] + $template]], ['templates' => [['destinations' => ['/x']] + $template]],
            ['tasks' => [['template_id' => Crypto::uuid4()] + $task]], ['tasks' => [['template_id' => []] + $task]],
            ['tasks' => [['id' => $template['id']] + $task]], ['tasks' => [['root' => '/other'] + $task]],
            ['secret' => 'x'],
        ] as $invalid) {
            $this->reject($payload['application'], ['application' => ['ok' => true, 'discovery' => $invalid + $scan]]);
        }
        $this->reject($payload['application'], ['code' => 'expired', 'diagnostic' => 'private'], 'failed');
        $this->reject($payload['application'], ['code' => 'expired', 'revision' => 'other'], 'failed');
        $this->reject($payload['application'], ['application' => $valid['application'], 'helper' => []]);
        $this->reject($payload['application'], ['application' => $valid['application'], 'revision' => 'old']);
        $this->reject($payload['application'], ['application' => ['ok' => false, 'code' => 'storage', 'detail' => 'x']], 'failed');
        $this->assertSame(['code' => 'internal_error'], WorkspaceProtocol::result('workspace.application', $payload,
            'failed', ['revision' => $revision, 'application' => ['ok' => false, 'code' => 'secret-diagnostic']]));
    }

    public function testPlanComparisonIsBoundToTheSelectionAndNeverApprovesBlockedResults(): void
    {
        $input = ['action' => 'plan', 'kind' => 'nextcloud', 'root' => '/sites/office', 'name' => 'Files',
            'template_id' => Crypto::uuid4(), 'template_revision' => 1, 'replace_id' => Crypto::uuid4(), 'replace_revision' => 2];
        $plan = ['kind' => $input['kind'], 'root' => $input['root'], 'name' => $input['name'], 'profile_revision' => 2,
            'external' => true, 'profile_sha256' => str_repeat('A', 64), 'manual' => true, 'enabled' => true,
            'schedule' => 'manual', 'sources' => ['/sites/office', '/srv/data'], 'destinations' => ['/mnt/copies'],
            'changes' => ['sources', 'database', 'profile'], 'engine' => 'postgresql', 'database' => 'files',
            'previous_sources' => ['/sites/office'], 'previous_database' => 'old', 'previous_engine' => 'mariadb',
            'previous_profile_revision' => 1, 'previous_profile_sha256' => str_repeat('C', 64)];
        $token = hash('sha256', 'one-time');
        $confirmed = $plan + ['confirmation' => $token];
        $blocked = ['blocked' => 'unavailable', 'sources' => [], 'changes' => ['missing']] + $plan;
        foreach ([$confirmed, $blocked] as $valid) {
            $response = ['ok' => true, 'plan' => $valid];
            $this->assertSame(['revision' => 'v', 'application' => $response],
                WorkspaceApplication::result($input, $response, 'done', 'v'));
        }
        foreach ([
            ['kind' => 'wordpress'], ['root' => '/other'], ['name' => 'Another task'], ['profile_revision' => -1],
            ['script' => 'bad'], ['external' => 1], ['profile_sha256' => str_repeat('a', 64)], ['manual' => false],
            ['schedule' => 'scheduled'], ['changes' => []], ['changes' => ['arbitrary']], ['changes' => [['profile']]],
            ['sources' => []], ['sources' => ['/sites/./office']], ['destinations' => ['/sites']], ['destinations' => ['/srv/data/out']],
            ['destinations' => ['/mnt/{task}']], ['destinations' => ['/mnt/%ROOT%']], ['sources' => ['/etc/{date}']],
            ['destinations' => []], ['destinations' => [['path' => '/srv']]], ['destinations' => ['s3://unapproved']],
            ['engine' => 'other'], ['database' => "text\n"], ['previous_database' => str_repeat('x', 161)],
            ['previous_sources' => ['/../x']], ['previous_engine' => null], ['previous_profile_sha256' => null],
            ['blocked' => 'storage'], ['confirmation' => strtoupper($token)], ['confirmation' => null],
        ] as $invalid) {
            $this->reject($input, ['application' => ['ok' => true, 'plan' => $invalid + $confirmed]]);
        }
        $this->reject($input, ['application' => ['ok' => true, 'plan' => $plan]]);
        $this->reject($input, ['application' => ['ok' => true, 'plan' => ['blocked' => 'unexpected'] + $blocked]]);
        unset($input['replace_id'], $input['replace_revision']);
        $this->reject($input, ['application' => ['ok' => true, 'plan' => $confirmed]]);
        $this->reject(['action' => 'save'], ['application' => ['ok' => true, 'task_id' => '00000000-0000-0000-0000-000000000000']]);
        $this->reject(['action' => 'save'], ['application' => ['ok' => true, 'task_id' => Crypto::uuid4(), 'plan' => $confirmed]]);
    }

    public function testPartialDiscoveryMayOmitAnExistingApprovedSiteButCannotChangeItsBinding(): void
    {
        $site = ['kind' => 'wordpress', 'root' => '/srv/site', 'external' => false, 'profile_revision' => 1];
        $id = Crypto::uuid4();
        $result = ['plan' => ['sources' => ['/srv/site']] + $site];
        $input = ['action' => 'discover'];
        $scan = ['partial' => true, 'sites' => [], 'roots' => ['/srv'], 'tasks' => [['id' => $id] + $site]];
        WorkspaceApplication::verifySelection($result, $input, ['discovery' => $scan], $id);
        foreach ([
            [null, []], [Crypto::uuid4(), []], [$id, ['partial' => false]], [$id, ['roots' => ['/srv-other']]],
            [$id, ['sites' => [['profile_revision' => 2] + $site]]], [$id, ['tasks' => [['root' => '/srv/new', 'id' => $id] + $site]]],
        ] as [$replacement, $change]) {
            try {
                WorkspaceApplication::verifySelection($result, $input, ['discovery' => $change + $scan], $replacement);
                $this->fail('Unrelated or stale site was accepted');
            } catch (InvalidInput $e) {
                $this->assertNotSame('', $e->getMessage());
            }
        }
    }

    public function testNoStepAcceptsOperatorChosenPathsOrCapabilities(): void
    {
        foreach (WorkspaceApplication::ACTIONS as $action) {
            $base = match ($action) {
                'appdiscover' => [],
                'appplan' => ['parent' => Crypto::uuid4(), 'site' => '0', 'template_id' => Crypto::uuid4(), 'name' => 'Daily'],
                'appsave' => ['parent' => Crypto::uuid4()],
            };
            foreach (['roots', 'root', 'kind', 'template_revision', 'operator_id', 'sources', 'database', 'confirmation',
                'secret', 'schedule', 'destination', 'destinations', 'profile', 'script', 'task'] as $field) {
                try {
                    WorkspaceApplication::request($action, $base + [$field => '/forged'], null);
                    $this->fail("Unexpected $field in $action");
                } catch (\DomainException $e) {
                    $this->assertSame('workspace.app_invalid', $e->getMessage());
                }
            }
        }
    }
}
