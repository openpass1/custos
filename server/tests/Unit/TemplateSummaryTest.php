<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\App;
use Custos\Domain\TaskForm;
use Custos\Http\Request;
use Custos\Http\Web\View;
use Custos\Infra\Config;
use PHPUnit\Framework\TestCase;

final class TemplateSummaryTest extends TestCase
{
    public function testTheAgentsExplicitDefaultsDoNotChangeAnUneditedTemplate(): void
    {
        $template = TaskForm::defaults();
        $template['sources'] = [['kind' => 'folder', 'path' => '/files']];
        $template['destinations'] = [['kind' => 'local', 'path' => '/disk1'], ['kind' => 'local', 'path' => '/disk2']];
        // A.6 after ConfigStore.UpsertFromServer and BuildSnapshot on the desktop agent.
        $snapshot = $template;
        $snapshot['revision'] = 1;
        $snapshot['db_servers'] = [];
        foreach ($template['destinations'] as $i => $destination) {
            $snapshot['destinations'][$i] = [
                'object_lock_days' => 0, 'object_lock_mode' => null, 'worm_days' => 0, 'worm_lock_hours' => 0,
                'part_mb' => 0, 'server_fingerprint' => null,
            ] + $destination;
        }
        $this->assertStringContainsString('Параметры задания совпадают', $this->preview($snapshot, $template));
        foreach (['path' => '/other', 'object_lock_days' => 1, 'object_lock_mode' => 'governance', 'worm_days' => 2,
                  'worm_lock_hours' => 3, 'part_mb' => 10, 'server_fingerprint' => 'private-marker', 'future_field' => 1] as $key => $value) {
            $changed = $snapshot;
            $changed['destinations'][1][$key] = $value;
            $html = $this->preview($changed, $template);
            $this->assertStringContainsString('Изменения · Назначения', strip_tags($html), $key);
            $this->assertStringNotContainsString('private-marker', $html);
        }
        $snapshot['db_servers'][] = ['engine' => 'mysql'];
        $this->assertStringContainsString('Изменения · Источники', strip_tags($this->preview($snapshot, $template)));
    }

    public function testCloudLabelKeepsAccentsAndApostrophesWithoutShowingUnrelatedData(): void
    {
        $task = TaskForm::defaults();
        $task['destinations'] = [['kind' => 'gdrive', 'credential_id' => 'drive']];
        $account = ['id' => 'drive', 'kind' => 'gdrive', 'user' => "Cafe\u{0301} O'Neil@example.org"];
        $unused = ['id' => 'other', 'kind' => 'gdrive', 'user' => 'unused@example.org'];
        $html = $this->preview($task, $task, [$account, $unused]);
        $this->assertStringContainsString("Cafe\u{0301} O&#039;Neil@example.org", $html);
        $this->assertStringNotContainsString($unused['user'], $html);
        $account['user'] = 'https://example.test/?token=private-marker';
        $this->assertStringNotContainsString('private-marker', $this->preview($task, $task, [$account]));
    }

    private function preview(array $before, array $after, array $credentials = []): string
    {
        $app = new App(Config::fromArray([], dirname(__DIR__, 2)));
        $app->useLanguage('ru');
        $view = new View($app, new Request('GET', '/templates/1'), null);
        $agent = ['id' => 'one', 'hostname' => 'PC', 'display_name' => '', 'credentials' => json_encode($credentials)];
        $previous = View::$current;
        try {
            return $view->partial('templates/preview', [
                'tpl' => ['id' => 1, 'revision' => 1, 'name' => 'Copy', 'task' => $after],
                'rows' => [compact('before', 'after', 'agent') + ['error' => null, 'required' => []]],
                'accounts' => [], 'token' => null,
            ]);
        } finally {
            View::$current = $previous;
        }
    }
}
