<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\InvalidInput;
use Custos\Domain\Workspace;
use Custos\Domain\WorkspaceCloud;
use Custos\Domain\WorkspaceProtocol;
use Custos\Infra\Crypto;
use PHPUnit\Framework\TestCase;

final class WorkspaceCloudTest extends TestCase
{
    public function testCloudRequestsRequireTheCorrectOperationAndImmutableSelection(): void
    {
        $revision = hash('sha256', 'agent');
        $old = ['version' => 1, 'revision' => $revision, 'browse' => true, 'check' => true, 'helper' => true];
        $this->assertSame($old, WorkspaceProtocol::capabilities($old));
        $this->assertNull(WorkspaceProtocol::capabilities($old + ['cloud' => 1]));
        $this->assertFalse(Workspace::allowed(array_fill_keys(Workspace::RIGHTS, true), 'cloudlist'));
        foreach (WorkspaceCloud::ACTIONS as $action) {
            $this->assertTrue(Workspace::allowed(['cloud' => true], $action));
            $this->assertContains($action, WorkspaceProtocol::ACTIONS);
            $this->assertSame($action !== 'cloudlist', in_array($action, WorkspaceProtocol::CONFIRM, true));
        }

        $id = Crypto::uuid4();
        $row = ['id' => $id, 'provider' => 'dropbox', 'used' => false, 'renewable' => true];
        $list = ['id' => Crypto::uuid4(), 'action' => 'cloudlist', 'result' => ['cloud' => [
            'ok' => true, 'config_revision' => 6, 'accounts' => [$row], 'providers' => ['dropbox' => true, 'yadisk' => false, 'gdrive' => true],
        ]]];
        $form = ['parent' => $list['id'], 'revision' => $revision, 'account' => $id, 'provider' => 'dropbox'];
        $request = WorkspaceProtocol::request('cloudbegin', $form, $list);
        $this->assertSame(['revision' => $revision, 'cloud' => [
            'action' => 'begin', 'provider' => 'dropbox', 'account' => $id, 'config_revision' => 6,
        ]], $request);
        $this->assertSame('cloudbegin', WorkspaceProtocol::action('workspace.cloud', $request));

        $used = $list;
        $used['result']['cloud']['accounts'][0] = ['used' => true, 'renewable' => false] + $row;
        $this->assertSame($id, WorkspaceCloud::request('cloudcheck', $form, $used)['account']);
        foreach ([
            ['cloudbegin', ['provider' => 'yadisk', 'account' => ''] + $form, $list],
            ['cloudbegin', ['provider' => 'gdrive', 'account' => ''] + $form, $list],
            ['cloudbegin', ['provider' => 'gdrive'] + $form, $list],
            ['cloudbegin', ['redirect_uri' => 'https://other.invalid'] + $form, $list],
            ['cloudbegin', $form, $used],
            ['cloudremove', $form, $used],
            ['cloudremove', ['account' => ''] + $form, $list],
            ['cloudremove', ['account' => Crypto::uuid4()] + $form, $list],
            ['cloudcheck', ['operator_id' => $revision] + $form, $list],
            ['cloudcheck', ['parent' => Crypto::uuid4()] + $form, $list],
            ['cloudfinish', ['parent' => $list['id'], 'envelope' => str_repeat('x', 512)], $list],
            ['cloudfinish', ['parent' => $list['id'], 'code' => 'provider-code'], $list],
        ] as [$action, $bad, $parent]) {
            try {
                WorkspaceCloud::request($action, $bad, $parent);
                $this->fail($action . ' accepted unverified input');
            } catch (\DomainException $e) {
                $this->assertContains($e->getMessage(), ['workspace.invalid', 'workspace.stale']);
            }
        }
    }

    public function testCloudResponsesCannotSupplyCredentialsDiagnosticsOrUrls(): void
    {
        $row = ['id' => Crypto::uuid4(), 'provider' => 'dropbox', 'used' => false, 'renewable' => true];
        $list = ['ok' => true, 'config_revision' => 1, 'accounts' => [$row], 'providers' => ['dropbox' => true, 'yadisk' => true, 'gdrive' => false]];
        $this->assertSame($list, WorkspaceCloud::result(['action' => 'list'], $list, 'done', 'v')['cloud']);
        $login = ['client_id' => 'fixture', 'state' => str_repeat('a', 32), 'challenge' => str_repeat('b', 43),
            'public_key' => str_repeat('c', 563) . '='];
        foreach ([
            ['list', $list + ['app_secret' => 'leak']],
            ['list', ['accounts' => [$row, $row]] + $list],
            ['list', ['accounts' => [['used' => true] + $row]] + $list],
            ['list', ['accounts' => [$row + ['refresh_token' => 'leak']]] + $list],
            ['begin', ['ok' => true, 'login' => $login]],
            ['begin', ['ok' => true, 'login' => $login + ['url' => 'https://other.invalid']]],
            ['finish', ['ok' => true, 'id' => Crypto::uuid4()]],
            ['check', ['ok' => true, 'access_token' => 'leak']],
            ['remove', ['ok' => false, 'code' => 'cloud_failed', 'diagnostic' => 'leak']],
        ] as [$action, $body]) {
            try {
                WorkspaceCloud::result(['action' => $action, 'provider' => 'dropbox', 'account' => $row['id']],
                    $body, $body['ok'] ? 'done' : 'failed', 'v');
                $this->fail('Invalid cloud reply accepted');
            } catch (InvalidInput $e) {
                $this->assertStringNotContainsString('leak', $e->getMessage());
            }
        }
    }
}
