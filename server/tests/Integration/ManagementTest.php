<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Domain\Installers;
use Custos\Domain\Packages;
use Custos\Domain\RegistrationKey;
use Custos\Domain\TaskDiff;
use Custos\Domain\TaskEdits;
use Custos\Domain\TaskForm;
use Custos\Domain\Templates;
use Custos\Domain\UpdateWatch;
use Custos\Http\Request;
use Custos\Infra\Crypto;
use Custos\Tests\TestEnv;
use Custos\Tests\Unit\TaskFormTest;
use Custos\Tools\AgentClient;
use Custos\Tools\FakeAgent;
use PHPUnit\Framework\Attributes\RunInSeparateProcess;
use PHPUnit\Framework\TestCase;

/**
 * Stage 3 (7.3–7.5, section 8, A.4, A.10): commands from the site carried out by the fake agent through the real API,
 * task edits and their versions, templates, agent updates and 7-Zip.
 */
final class ManagementTest extends TestCase
{
    private const USER = ['id' => 1, 'login' => 'admin'];

    /** State of a fake agent that has not registered yet: its key is made once for all tests. */
    private static ?string $blank = null;

    private App $app;
    private string $stateFile;

    protected function setUp(): void
    {
        $this->app = TestEnv::app($this);
        $this->stateFile = TestEnv::dir() . '/fake-' . uniqid() . '.json';
        if (self::$blank === null) {
            self::$blank = TestEnv::dir() . '/fake-blank.json';
            $this->agent();
            rename($this->stateFile, self::$blank);
        }
        copy(self::$blank, $this->stateFile);
    }

    public function testEditsVersionsAndReturningAVersion(): void
    {
        $agent = $this->approvedAgent();
        [$task, $credentialId] = $this->taskWithAccount($agent);
        $edits = $this->app->taskEdits();
        $base = $edits->baseRevision($agent, $task['id']);
        $this->assertSame((int) $task['revision'], $base);

        $post = TaskFormTest::formFor($task);
        $post['name'] = 'Renamed once';
        $post['replace_secret'] = [$credentialId => 'new-password'];
        $form = TaskForm::parse($task, $post, TaskEdits::credentials($agent));
        $this->assertSame([], $form->errors);
        $first = $edits->save($agent, $form, $base, self::USER);
        $this->assertArrayNotHasKey('require_base_revision', json_decode($this->command($first)['payload'], true));

        $post['name'] = 'Renamed twice';
        unset($post['replace_secret']);
        $second = $edits->save($agent, TaskForm::parse($task, $post, TaskEdits::credentials($agent)), $edits->baseRevision($agent, $task['id']), self::USER);
        $old = $this->command($first);
        $this->assertSame('cancelled', $old['status'], 'an undelivered edit is replaced by the newer one');
        $this->assertSame($second, $old['superseded_by']);
        $this->assertNull(json_decode($old['payload'], true)['secrets'][$credentialId]['secret_enc'], 'the replaced edit keeps no secrets');
        $payload = json_decode($this->command($second)['payload'], true);
        $this->assertSame($base, $payload['base_revision'], 'a queued edit is replaced, so the next one has the same base');
        $this->assertArrayHasKey($credentialId, $payload['secrets'], 'the password of the replaced edit goes along');
        $this->assertNotSame('new-password', $payload['secrets'][$credentialId]['secret_enc']);
        $this->assertSame('Renamed twice', $edits->current($agent, $task['id'])['task']['name'], 'the editor starts from the edit on its way');

        $this->agentPass();
        $this->assertSame('done', $this->command($second)['status']);
        $agent = $this->app->agents()->find($agent['id']);
        $stored = $this->app->tasks()->find($agent['id'], $task['id']);
        $this->assertSame('Renamed twice', $stored['name']);
        $this->assertSame($base + 1, (int) $stored['revision']);
        $this->assertSame('server:admin', $stored['updated_by']);
        $this->assertNull($edits->pending($agent, $task['id']), 'the edit is in the configuration now');

        $version = $edits->version($agent['id'], $task['id'], $base + 1);
        $this->assertSame($base, $version['previous_revision']);
        $this->assertContains('name', array_column(TaskDiff::compare($version['previous'], $version['task']), 'path'));

        $restored = $edits->restore($agent, $task['id'], $base, self::USER);
        $this->assertSame([], $restored['missing']);
        $this->assertSame($base + 1, json_decode($this->command($restored['command'])['payload'], true)['base_revision']);
        $this->agentPass();
        $stored = $this->app->tasks()->find($agent['id'], $task['id']);
        $this->assertSame($task['name'], $stored['name'], 'the old version is back');
        $this->assertSame($base + 2, (int) $stored['revision'], 'as a new revision, not as a conflict');
        $this->assertSame([$base + 2, $base + 1, $base], array_map('intval', array_column($edits->versions($agent['id'], $task['id']), 'revision')));
        $this->assertSame('0', (string) $this->app->db()->value(
            'SELECT COUNT(*) FROM task_versions WHERE agent_id = ? AND overwritten = 1', [$agent['id']]));

        $this->expectExceptionMessage('task_versions.error.unknown');
        $edits->restore($agent, $task['id'], 999, self::USER);
    }

    public function testCommandsSettingsAndCancel(): void
    {
        $agent = $this->approvedAgent();
        $commands = $this->app->commands();
        $tasks = $this->tasks($agent);
        [$first, $second] = [$tasks[0]['id'], $tasks[1]['id']];

        $run = $commands->queue($agent['id'], 'task.run', ['task_id' => $first], self::USER);
        $this->assertSame($run, $commands->queue($agent['id'], 'task.run', ['task_id' => $first], self::USER), 'the same simple command is not queued twice');
        $this->assertNotSame($run, $commands->queue($agent['id'], 'task.run', ['task_id' => $second], self::USER));
        $this->assertTrue($commands->cancel($agent['id'], $run));
        $this->assertFalse($commands->cancel($agent['id'], $run), 'a command can be withdrawn once');
        $this->assertSame('cancelled', $this->command($run)['status']);
        $this->assertEqualsWithDelta(3600, strtotime($this->command($run)['expires_at']) - strtotime($this->command($run)['created_at']), 1, 'runs wait an hour');

        $disable = $commands->queue($agent['id'], 'task.disable', ['task_id' => $first], self::USER);
        $this->assertEqualsWithDelta(7 * 86400, strtotime($this->command($disable)['expires_at']) - strtotime($this->command($disable)['created_at']), 1, 'changes wait a week');
        $settings = $this->app->taskEdits()->updateSettings($agent, ['log_retention_days' => 45, 'tray_mode' => 'hidden'], self::USER);
        $this->agentPass();

        $this->assertSame('done', $this->command($disable)['status']);
        $this->assertSame('done', $this->command($settings)['status']);
        $this->assertFalse($commands->cancel($agent['id'], $disable), 'too late: the agent has it');
        $this->assertSame(0, (int) $this->app->tasks()->find($agent['id'], $first)['enabled']);
        $stored = json_decode((string) $this->app->agents()->find($agent['id'])['settings'], true);
        $this->assertSame(45, $stored['log_retention_days']);
        $this->assertSame('hidden', $stored['tray_mode']);
        $this->assertContains($disable, array_column($commands->forTask($agent['id'], $first), 'id'), 'the task page lists its commands');

        $expiring = $commands->create($agent['id'], 'task.run', ['task_id' => $second], -1);
        $this->assertGreaterThanOrEqual(1, $commands->expire(time()));
        $this->assertSame('expired', $this->command($expiring)['status']);
    }

    public function testTemplatesGiveEveryMachineItsOwnTask(): void
    {
        $agent = $this->approvedAgent();
        [$task] = $this->taskWithAccount($agent);
        $templates = $this->app->templates();

        $made = $templates->fromTask($agent, $task);
        $this->assertNotSame($task['id'], $made['task']['id']);
        $this->assertCount(1, $made['credentials'], 'the account is copied without its password');
        $templateCredential = array_key_first($made['credentials']);
        $this->assertContains($templateCredential, TaskForm::credentialRefs($made['task']));
        $made['task']['name'] = 'Shared folders';
        $id = $templates->save(null, $made['task'], $made['credentials'], 'admin');
        try {
            $templates->save(null, $made['task'], $made['credentials'], 'admin');
            $this->fail('two templates with one name');
        } catch (\InvalidArgumentException $e) {
            $this->assertSame('templates.error.exists', $e->getMessage());
        }

        $template = $templates->find($id);
        $result = $templates->apply($template, [$agent], [], self::USER);
        $this->assertSame('templates.apply.no_password', $result[0]['error']['key'], 'a new account needs its password');
        $result = $templates->apply($template, [$agent], [$templateCredential => 'share-password'], self::USER);
        $this->assertNull($result[0]['error']);
        $this->agentPass();

        $machineTaskId = Templates::machineId($template, $agent['id'], $template['uuid']);
        $this->assertSame($machineTaskId, Templates::machineTask($template, $agent['id'])['id'], 'ids are the same every time');
        $this->assertNotSame($machineTaskId, Templates::machineTask($template, '00000000-0000-4000-8000-000000000000')['id'], 'and differ between machines');
        $this->assertSame('done', $this->command($result[0]['command'])['status']);
        $created = $this->app->tasks()->find($agent['id'], $machineTaskId);
        $this->assertSame('Shared folders', $created['name']);
        $agent = $this->app->agents()->find($agent['id']);
        $machineCredential = Templates::machineId($template, $agent['id'], $templateCredential);
        $this->assertTrue(TaskEdits::credentials($agent)[$machineCredential]['has_secret'], 'the agent made the account');

        $made['task']['comment'] = 'Second revision';
        $templates->save($id, $made['task'], $made['credentials'], 'admin', (int) $template['revision']);
        $this->assertSame(1, (int) $templates->all()[0]['outdated'], 'the machine has an older revision of the template');
        $template = $templates->find($id);
        $result = $templates->apply($template, [$agent], [], self::USER);
        $this->assertNull($result[0]['error'], 'the account made the first time is reused without a password');
        $this->assertSame([], (array) json_decode($this->command($result[0]['command'])['payload'], true)['secrets']);
        $this->agentPass();
        $this->assertSame('Second revision', json_decode($this->app->tasks()->find($agent['id'], $machineTaskId)['data'], true)['comment']);
        $this->assertSame(0, (int) $templates->all()[0]['outdated']);
        $this->assertSame(['id' => $id, 'name' => 'Shared folders', 'revision' => 2, 'template_revision' => 2, 'command_status' => 'done'],
            array_map(fn($v) => is_numeric($v) ? (int) $v : $v, $templates->linkOf($agent['id'], $machineTaskId)));

        // A cloud drive in a template takes the account of that service connected on each machine; this one has none.
        $cloud = $made['task'];
        $cloud['name'] = 'To the cloud';
        $cloud['destinations'][] = ['id' => 'cccccccc-0000-4000-8000-000000000001', 'kind' => 'gdrive', 'path' => 'office',
                                    'credential_id' => null, 'part_mb' => 0, 'speed_limit_kbps' => 0];
        $cloudTemplate = $templates->find($templates->save(null, $cloud, $made['credentials'], 'admin'));
        $result = $templates->apply($cloudTemplate, [$agent], [], self::USER);
        $this->assertSame('templates.apply.cloud_account', $result[0]['error']['key']);
        $this->assertNull($result[0]['command']);
    }

    #[RunInSeparateProcess]
    public function testTemplatePagesTrackTheLastRequestedRevisionAfterCommandCleanup(): void
    {
        $agent = $this->approvedAgent();
        $templates = $this->app->templates();
        [$original] = $this->taskWithAccount($agent);
        ['task' => $task, 'credentials' => $accounts] = $templates->fromTask($agent, $original);
        $task['name'] = 'Shared folders';
        $id = $templates->save(null, $task, $accounts, 'admin');
        $login = 'admin';
        $password = 'test-panel-password';
        $this->app->users()->create($login, $password);
        $this->app->handle(new Request('GET', '/login', https: true));
        $this->assertSame(303, $this->app->handle(new Request('POST', '/login', https: true, post:
            compact('login', 'password') + ['_csrf' => $_SESSION['csrf']]))->status);

        $get = function (string $path): \DOMXPath {
            $response = $this->app->handle(new Request('GET', $path, https: true));
            $this->assertSame(200, $response->status, $path);
            $doc = new \DOMDocument();
            @$doc->loadHTML('<?xml encoding="UTF-8">' . $response->content());
            return new \DOMXPath($doc);
        };
        $first = $templates->apply($templates->find($id), [$agent], [array_key_first($accounts) => 'share-password'], self::USER)[0];
        $this->assertNull($first['error']);
        $taskId = $this->command($first['command'])['task_id'];
        $taskPath = "/agents/{$agent['id']}/tasks/$taskId";
        $check = function (int $revision, string $status, ?int $newer = null) use ($get, $id, $taskPath, $task) {
            $lang = $this->app->lang();
            $template = $get("/templates/$id");
            $card = $get($taskPath);
            $row = "//*[@data-part='machines']//tbody/tr[td/a[@href='$taskPath']]";
            $note = "//p[a[@href='/templates/$id']]";
            $this->assertSame((string) $revision, $template->evaluate("normalize-space($row/td[2]/text()[1])"));
            $this->assertStringContainsString($lang->get('templates.linked', ['n' => $revision]),
                $template->evaluate("string(//*[@class='machine-list'])"));
            $this->assertStringContainsString($lang->get('task.template', ['name' => $task['name'], 'revision' => $revision]),
                $card->evaluate("string($note)"));
            // A previous result in the command history or the pending edit banner must not satisfy this check.
            foreach ([[$template, "$row/td[3]"], [$card, $note]] as [$page, $scope]) {
                $badges = $page->query("$scope//span[starts-with(@class,'badge ')]");
                $expected = [$lang->get("status.$status")];
                if ($page === $card && $newer !== null) {
                    $expected[] = $lang->get('task.template.outdated', ['revision' => $newer]);
                }
                $this->assertEqualsCanonicalizing($expected, array_map(fn($b) => trim($b->textContent), iterator_to_array($badges)));
            }
            foreach ([$template, $get('/templates')] as $page) {
                $text = $page->evaluate('string(//body)');
                $this->assertSame($status !== 'done', str_contains($text, $lang->get('templates.unconfirmed', ['n' => 1])));
                $this->assertSame($newer !== null, str_contains($text, $lang->get('templates.outdated', ['n' => 1])));
            }
        };

        $db = $this->app->db();
        $this->assertNull($this->app->tasks()->find($agent['id'], $taskId));
        $check(1, 'queued');
        $this->app->commands()->deliver($agent['id'], configRevision: (int) $agent['config_revision']);
        $rejected = $this->client()->call('POST', "agent/commands/{$first['command']}/result", ['status' => 'rejected']);
        $this->assertTrue($rejected->ok(), $rejected->describe());
        $this->assertNull($this->app->tasks()->find($agent['id'], $taskId));
        $machine = "/agents/{$agent['id']}";
        $row = "//*[@data-part='machines']//tbody/tr/td[1]";
        $this->assertSame($machine, $get("/templates/$id")->evaluate("string($row/a/@href)"));
        $get($machine);
        $twin = $this->app->agents()->register(['hostname' => $agent['hostname'], 'machine_guid' => Crypto::uuid4(),
            'os' => 'Windows 11', 'agent_version' => '2.0.1', 'time_zone' => 'UTC'], TestEnv::agentKey(2), '192.0.2.2');
        $this->app->agents()->approve($twin['id']);
        $this->assertStringContainsString('ID ' . substr($agent['id'], -8), $get("/templates/$id")->evaluate("string($row)"));
        $first = $templates->apply($templates->find($id), [$agent], [array_key_first($accounts) => 'share-password'], self::USER)[0];
        $this->assertNull($first['error']);
        $check(1, 'queued');
        $this->agentPass();
        $check(1, 'done');
        $db->exec('DELETE FROM commands WHERE id = ?', [$first['command']]);
        $check(1, 'done');

        $task['comment'] = 'Second revision';
        $templates->save($id, $task, $accounts, 'admin', 1);
        $check(1, 'done', newer: 2); // Editing the template does not send its new revision.
        $agent = $this->app->agents()->find($agent['id']);
        foreach (['failed', 'rejected'] as $status) {
            $sent = $templates->apply($templates->find($id), [$agent], [], self::USER)[0];
            $this->assertNull($sent['error']);
            $check(2, 'queued');
            $this->app->commands()->deliver($agent['id'], configRevision: (int) $agent['config_revision']);
            $check(2, 'delivered');
            $result = $this->client()->call('POST', "agent/commands/{$sent['command']}/result", ['status' => $status]);
            $this->assertTrue($result->ok(), $result->describe());
            $this->assertSame(1, (int) $this->app->tasks()->find($agent['id'], $taskId)['revision']);
            $check(2, $status);
            $db->exec('DELETE FROM commands WHERE id = ?', [$sent['command']]);
            $check(2, 'failed'); // The retained flag no longer distinguishes failure from rejection.
        }
        $db->exec('UPDATE template_links SET command_done = NULL WHERE template_id = ?', [$id]);
        $check(2, 'unconfirmed');
        session_destroy();
    }

    #[RunInSeparateProcess]
    public function testStaleTemplateCannotOverwriteApplyOrDeleteANewerRevision(): void
    {
        $agent = $this->approvedAgent();
        $templates = $this->app->templates();
        [$original] = $this->taskWithAccount($agent);
        ['task' => $task, 'credentials' => $accounts] = $templates->fromTask($agent, $original);
        $id = $templates->save(null, $task, $accounts, 'admin');
        $reviewed = $templates->find($id);
        $path = '/templates/' . $id;
        $get = fn($url) => $this->app->handle(new Request('GET', $url, https: true))->content();
        $post = fn($url, $data) => $this->app->handle(new Request('POST', $url, https: true, post: $data + ['_csrf' => $_SESSION['csrf']]));
        $login = function ($login) use ($get, $post) {
            $password = 'test-panel-password';
            $this->app->users()->create($login, $password);
            $get('/login');
            $this->assertSame(303, $post('/login', compact('login', 'password'))->status);
        };
        $login('admin');
        $this->assertSame(2, substr_count($get($path), 'name="template_revision" value="1"'));
        $this->assertStringContainsString('name="template_revision" value="1"', $get("$path/edit"));
        $session = session_id();
        session_write_close();
        session_id('');
        $_SESSION = [];
        $login('operator');
        $form = TaskFormTest::formFor($task);
        $changed = ['name' => 'Changed by another operator', 'template_revision' => '1'] + $form;
        $this->assertSame(303, $post("$path/edit", $changed)->status);
        $this->assertSame('operator', $templates->find($id)['updated_by']);
        session_write_close();
        session_id($session);
        $_SESSION = [];
        $this->assertStringContainsString('name="template_revision" value="2"', $get($path));
        $apply = ['agent_ids' => [$agent['id']], 'passwords' => [array_key_first($accounts) => 'share-password']];
        foreach (['edit' => $form, 'apply' => $apply, 'delete' => []] as $action => $data) {
            $this->assertSame(409, $post("$path/$action", $data + ['template_revision' => '1'])->status);
            $this->assertSame(409, $post("$path/$action", $data)->status);
        }
        // A concurrent edit between the controller's checks and the write must also be caught.
        foreach ([
            fn() => $templates->apply($reviewed, [$agent], [], self::USER),
            fn() => $templates->save($id, $task, $accounts, 'admin', 1),
            fn() => $templates->save($id, $task, $accounts, 'admin'),
        ] as $write) {
            try {
                $write();
                $this->fail('an old or missing template revision was accepted');
            } catch (\InvalidArgumentException $e) {
                $this->assertSame(Templates::STALE, $e->getMessage());
            }
        }
        $this->assertFalse($templates->delete($id, 1));
        $this->assertSame(2, (int) $templates->find($id)['revision']);
        $this->assertSame($changed['name'], $templates->find($id)['name']);
        $this->assertSame([], $templates->links($id));
        $this->assertSame(0, (int) $this->app->db()->value("SELECT COUNT(*) FROM commands WHERE kind = 'task.upsert'"));
        $form = $apply + ['target' => 'selected', 'template_revision' => '2'];
        $preview = $post("$path/apply", $form);
        $this->assertSame(200, $preview->status);
        $this->assertSame([], $templates->links($id));
        $this->assertSame(1, preg_match('/name="review_token" value="([a-f0-9]+)"/', $preview->content(), $match));
        $confirm = ['template_revision' => '2', 'review_token' => $match[1], 'passwords' => $apply['passwords']];
        $this->assertSame(303, $post("$path/apply", $confirm)->status);
        $this->assertSame('admin', $templates->links($id)[0]['applied_by']);
        $this->assertSame(409, $post("$path/apply", $confirm)->status);
        $this->assertSame(1, (int) $this->app->db()->value("SELECT COUNT(*) FROM commands WHERE kind = 'task.upsert'"));
        session_destroy();
    }

    #[RunInSeparateProcess]
    public function testTemplateReviewKeepsPasswordsOutOfTheSessionAndBindsTheRecipients(): void
    {
        $agent = $this->approvedAgent();
        $templates = $this->app->templates();
        [$original] = $this->taskWithAccount($agent);
        ['task' => $task, 'credentials' => $accounts] = $templates->fromTask($agent, $original);
        $task['name'] = 'Shared <example>';
        $id = $templates->save(null, $task, $accounts, 'admin');
        $other = $templates->save(null, ['name' => 'Second'] + $task, $accounts, 'admin');
        $path = '/templates/' . $id;
        $get = fn($url) => $this->app->handle(new Request('GET', $url, https: true))->content();
        $post = fn($url, $data) => $this->app->handle(new Request('POST', $url, https: true, post: $data + ['_csrf' => $_SESSION['csrf']]));
        $password = 'test-panel-password';
        $this->app->users()->create('admin', $password);
        $get('/login');
        $this->assertSame(303, $post('/login', ['login' => 'admin', 'password' => $password])->status);
        $this->assertStringNotContainsString('name="passwords[', $get($path));
        $review = ['template_revision' => '1', 'target' => 'selected', 'agent_ids' => [$agent['id']]];
        $secret = 'only-in-the-confirmation-request';
        $secrets = ['passwords' => [array_key_first($accounts) => $secret]];
        $read = function ($response, int $status = 200) use ($secret) {
            $this->assertSame($status, $response->status);
            $html = $response->content();
            $this->assertStringContainsString('data-template-action="create"', $html);
            $this->assertStringContainsString('Shared &lt;example&gt;', $html);
            $this->assertStringNotContainsString($secret, $html);
            $this->assertStringNotContainsString($secret, serialize($_SESSION));
            $this->assertStringNotContainsString('name="agent_ids[]', $html);
            $this->assertStringContainsString('name="passwords[', $html);
            $this->assertSame(1, preg_match('/name="review_token" value="([a-f0-9]+)"/', $html, $match));
            return ['template_revision' => '1', 'review_token' => $match[1]];
        };
        // Even old forms posting a password immediately cannot bypass the review.
        $first = $read($post("$path/apply", $review + $secrets));
        $second = $read($post("$path/apply", $review));
        $this->assertNotSame($first, $second);
        $this->assertSame(409, $post("/templates/$other/apply", $first + $secrets)->status);
        $this->assertSame(409, $post("$path/apply", ['review_token' => 'invalid'] + $second + $secrets)->status);
        $this->assertSame(400, $post("$path/apply", ['_csrf' => 'invalid'] + $second + $secrets)->status);
        $retry = $read($post("$path/apply", $second), 422);
        $this->assertNotSame($second, $retry);
        $this->assertSame(409, $post("$path/apply", $second + $secrets)->status);
        $this->assertSame([], $templates->links($id));
        $this->assertSame([], $templates->links($other));
        $this->assertSame(0, (int) $this->app->db()->value("SELECT COUNT(*) FROM commands WHERE kind = 'task.upsert'"));
        $this->assertSame(303, $post("$path/apply", $retry + $secrets)->status);
        $this->assertSame('admin', $templates->links($id)[0]['applied_by']);
        $this->assertStringNotContainsString($secret, serialize($_SESSION));
        $this->assertSame(409, $post("$path/apply", $retry + $secrets)->status);
        session_destroy();
    }

    #[RunInSeparateProcess]
    public function testTemplateConfirmationRejectsChangedGroupExpiredReviewAndEditedRecipients(): void
    {
        $agent = $this->approvedAgent();
        $templates = $this->app->templates();
        [$original] = $this->taskWithAccount($agent);
        ['task' => $task, 'credentials' => $accounts] = $templates->fromTask($agent, $original);
        $id = $templates->save(null, $task, $accounts, 'admin');
        $url = "/templates/$id/apply";
        $post = fn($data) => $this->app->handle(new Request('POST', $url, https: true, post: $data + ['_csrf' => $_SESSION['csrf']]));
        $login = 'admin';
        $password = 'test-panel-password';
        $this->app->users()->create($login, $password);
        $this->app->handle(new Request('GET', '/login', https: true));
        $this->assertSame(303, $this->app->handle(new Request('POST', '/login', https: true, post:
            compact('login', 'password') + ['_csrf' => $_SESSION['csrf']]))->status);
        $group = $this->app->groups()->create('Office');
        $this->app->agents()->setGroup($agent['id'], $group);
        $selection = ['template_revision' => '1', 'target' => 'group', 'group_id' => (string) $group];
        $secrets = ['passwords' => [array_key_first($accounts) => 'share-password']];
        $review = function () use ($post, $selection, $secrets) {
            $response = $post($selection);
            $this->assertSame(200, $response->status);
            $this->assertSame(1, preg_match('/name="review_token" value="([a-f0-9]+)"/', $response->content(), $match));
            return ['template_revision' => '1', 'review_token' => $match[1]] + $secrets;
        };
        $expired = $review();
        $_SESSION['template_reviews'][$expired['review_token']]['expires'] = time() - 1;
        $this->assertSame(409, $post($expired)->status);
        $edited = $review();
        $this->assertSame(409, $post($edited + ['target' => 'linked'])->status);
        $this->assertSame(409, $post($edited)->status);
        $old = $review();
        $this->app->agents()->setGroup($agent['id'], null);
        $this->assertSame(409, $post($old)->status);
        $this->assertSame(303, $post($selection)->status);
        $this->assertSame(303, $post(['target' => 'selected', 'agent_ids' => [[]], 'template_revision' => '1'])->status);
        $this->assertSame(0, (int) $this->app->db()->value("SELECT COUNT(*) FROM commands WHERE kind = 'task.upsert'"));
        $this->assertSame([], $templates->links($id));
        $this->app->agents()->setGroup($agent['id'], $group);
        $this->assertSame(303, $post($review())->status);
        $this->assertSame(1, (int) $this->app->db()->value("SELECT COUNT(*) FROM commands WHERE kind = 'task.upsert'"));
        session_destroy();
    }

    public function testTemplateKeepsIdsAndAccountAcrossAgentReplacement(): void
    {
        $agent = $this->approvedAgent();
        [$task] = $this->taskWithAccount($agent);
        $templates = $this->app->templates();
        $made = $templates->fromTask($agent, $task);
        $made['task']['name'] = 'Shared after replacement';
        $ref = array_key_first($made['credentials']);
        $id = $templates->save(null, $made['task'], $made['credentials'], 'admin');
        $template = $templates->find($id);
        $first = $templates->apply($template, [$agent], [$ref => 'share-password'], self::USER)[0];
        $this->assertNull($first['error']);
        $expected = json_decode($this->command($first['command'])['payload'], true)['task'];
        $this->agentPass();

        // A new key and registration for the same machine, preserving the local tasks and accounts.
        $old = json_decode(file_get_contents($this->stateFile), true);
        $this->stateFile = TestEnv::dir() . '/replacement-' . uniqid() . '.json';
        $this->agent();
        $fresh = json_decode(file_get_contents($this->stateFile), true);
        foreach (['machine_guid', 'config_revision', 'tasks', 'credentials', 'settings'] as $field) {
            $fresh[$field] = $old[$field];
        }
        file_put_contents($this->stateFile, json_encode($fresh));
        $this->agentPass();
        $newId = $this->agent()->agentId();
        $this->assertNotSame($agent['id'], $newId);
        $this->assertSame($agent['id'], $this->app->agents()->replace($newId));
        $newAgent = $this->app->agents()->find($newId);
        $this->assertSame('templates.apply.await_snapshot', $templates->apply($template, [$newAgent], [], self::USER)[0]['error']['key']);
        $this->agentPass();

        $made['task']['comment'] = 'Updated after replacement';
        $templates->save($id, $made['task'], $made['credentials'], 'operator', 1);
        $template = $templates->find($id);
        $second = $templates->apply($template, [$newAgent], [], self::USER)[0];
        $this->assertNull($second['error']);
        $payload = json_decode($this->command($second['command'])['payload'], true);
        $this->assertSame([], $payload['secrets']);
        $this->assertSame(1, $payload['base_revision']);
        foreach (['id', 'sources', 'destinations'] as $field) {
            $this->assertSame($expected[$field], $payload['task'][$field]);
        }
        $this->assertSame(TaskForm::credentialRefs($expected), TaskForm::credentialRefs($payload['task']));
        $this->agentPass();
        $this->assertSame('done', $this->command($second['command'])['status']);
        $this->assertSame($agent['id'], $templates->links($id)[0]['id_namespace']);
        $this->assertSame($expected['id'], $templates->links($id)[0]['task_id']);
        $tasks = array_values(array_filter($this->tasks($newAgent), fn($t) => $t['name'] === $made['task']['name']));
        $this->assertCount(1, $tasks);
        $this->assertSame('Updated after replacement', $tasks[0]['comment']);

        // Model a link already moved before migration 027. Guessing by name would duplicate the task.
        $this->app->db()->exec('UPDATE template_links SET id_namespace = agent_id WHERE template_id = ?', [$id]);
        $refused = $templates->apply($template, [$newAgent], [$ref => 'new-password'], self::USER)[0];
        $this->assertSame('templates.apply.link_conflict', $refused['error']['key']);
        $this->assertNull($refused['command']);
        $this->assertSame($second['command'], $templates->links($id)[0]['command_id']);
    }

    public function testTemplateRetryRequiresTheSameRevisionBeforeChangingAnyAccount(): void
    {
        $agent = $this->approvedAgent();
        [$task] = $this->taskWithAccount($agent);
        $templates = $this->app->templates();
        $made = $templates->fromTask($agent, $task);
        $ref = array_key_first($made['credentials']);
        $id = $templates->save(null, $made['task'], $made['credentials'], 'admin');
        $template = $templates->find($id);
        $apply = fn() => $templates->apply($template, [$agent], [$ref => 'share-password'], self::USER)[0]['command'];
        $first = $apply();
        $retry = $apply();
        $this->assertSame('cancelled', $this->command($first)['status']);
        $payload = json_decode($this->command($retry)['payload'], true);
        $this->assertTrue($payload['require_base_revision']);
        $this->assertSame(0, $payload['base_revision']);
        $this->assertNotEmpty($payload['secrets']);
        try {
            $this->app->taskEdits()->upsert($agent, $payload['task'], 0, [], self::USER);
            $this->fail('an ordinary editor replaced a reviewed distribution before delivery');
        } catch (\DomainException $e) {
            $this->assertSame('commands.error.task_sync', $e->getMessage());
        }
        $this->assertSame('queued', $this->command($retry)['status']);

        // Simulate a change between heartbeat and execution: same reported config revision,
        // but the local task now exists. Neither the task nor credentials must be overwritten.
        $state = json_decode(file_get_contents($this->stateFile), true);
        $state['tasks'][] = array_replace($payload['task'], ['name' => 'Local change', 'revision' => 1, 'updated_by' => 'local:user']);
        file_put_contents($this->stateFile, json_encode($state));
        $this->agentPass();
        $this->assertSame('rejected', $this->command($retry)['status']);
        $after = json_decode(file_get_contents($this->stateFile), true);
        $this->assertSame($state['credentials'], $after['credentials']);
        $this->assertSame($state['tasks'], $after['tasks']);
    }

    public function testTemplateRefusesAccountAndTaskConflicts(): void
    {
        $agent = $this->approvedAgent();
        [$task] = $this->taskWithAccount($agent);
        $templates = $this->app->templates();
        $made = $templates->fromTask($agent, $task);
        $ref = array_key_first($made['credentials']);
        $id = $templates->save(null, $made['task'], $made['credentials'], 'admin');
        $template = $templates->find($id);
        $apply = fn() => $templates->apply($template, [$agent], [$ref => 'share-password'], self::USER)[0];
        $first = $apply();
        $this->agentPass();
        $db = $this->app->db();
        $taskId = $templates->links($id)[0]['task_id'];
        $stored = $this->app->agents()->find($agent['id']);
        $credentials = TaskEdits::credentials($stored);
        $credentials[Templates::machineId($template, $agent['id'], $ref)]['user'] = 'local-user';
        $db->exec('UPDATE agents SET credentials = ? WHERE id = ?', [json_encode(array_values($credentials)), $agent['id']]);
        $this->assertSame('templates.apply.account_conflict', $apply()['error']['key']);
        $db->exec('UPDATE agents SET credentials = ? WHERE id = ?', [$stored['credentials'], $agent['id']]);
        $foreign = $this->app->commands()->queue($agent['id'], 'task.disable', ['task_id' => $taskId], self::USER);
        $this->assertSame('templates.apply.task_conflict', $apply()['error']['key']);
        $db->exec('UPDATE template_links SET command_id = ? WHERE template_id = ?', [$foreign, $id]);
        $db->exec("UPDATE commands SET result_message = 'Unrelated command' WHERE id = ?", [$foreign]);
        $this->assertNull($templates->links($id)[0]['command_status']);
        $this->assertNull($templates->links($id)[0]['result_message']);
        $this->assertNull($templates->linkOf($agent['id'], $taskId)['command_status']);
        $this->assertSame(1, (int) $templates->all()[0]['unconfirmed']);
        $this->assertSame('templates.apply.link_conflict', $apply()['error']['key']);
        $db->exec('UPDATE template_links SET command_id = ? WHERE template_id = ?', [$first['command'], $id]);
        $this->app->commands()->cancel($agent['id'], $foreign);
        $edit = TaskEdits::decode($this->app->tasks()->find($agent['id'], $taskId)['data']);
        $edit['comment'] = 'Manual edit awaiting a snapshot';
        $manual = $this->app->taskEdits()->upsert($agent, $edit, 1, [], self::USER);
        $this->app->commands()->deliver($agent['id'], configRevision: (int) $stored['config_revision']);
        $this->assertSame('delivered', $this->command($manual)['status']);
        $this->assertSame('templates.apply.task_conflict', $apply()['error']['key']);
        $db->exec("UPDATE commands SET status = 'done' WHERE id = ?", [$manual]);
        $this->assertSame('templates.apply.task_conflict', $apply()['error']['key']);
        $db->exec('DELETE FROM commands WHERE id = ?', [$manual]);
        $this->assertSame(1, (int) $templates->links($id)[0]['command_done']);
        $db->exec('DELETE FROM commands WHERE id = ?', [$first['command']]);
        $db->exec('UPDATE tasks SET revision = revision + 1 WHERE agent_id = ? AND id = ?', [$agent['id'], $taskId]);
        $this->assertSame('templates.apply.task_conflict', $apply()['error']['key'], 'a manual edit survives command retention');
        $db->exec('UPDATE template_links SET command_done = 0 WHERE template_id = ?', [$id]);
        $db->exec('UPDATE tasks SET revision = revision - 1 WHERE agent_id = ? AND id = ?', [$agent['id'], $taskId]);
        $this->assertSame('templates.apply.task_conflict', $apply()['error']['key'], 'a rejected command does not prove a task was created');
        $db->exec('UPDATE template_links SET base_revision = NULL, command_done = NULL WHERE template_id = ?', [$id]);
        $db->exec('UPDATE tasks SET data = ? WHERE agent_id = ? AND id = ?', [json_encode($edit), $agent['id'], $taskId]);
        $this->assertSame('templates.apply.link_conflict', $apply()['error']['key'], 'an ambiguous legacy link cannot overwrite a manual edit');
        $db->exec("UPDATE tasks SET updated_by = 'local:user' WHERE agent_id = ? AND id = ?", [$agent['id'], $taskId]);
        $this->assertSame('templates.apply.task_conflict', $apply()['error']['key']);
        $this->assertSame($first['command'], $templates->links($id)[0]['command_id']);
        $this->assertSame(0, (int) $db->value("SELECT COUNT(*) FROM commands WHERE kind = 'task.upsert'"));
    }

    public function testDatabaseTemplateKeepsProviderSettingsAndSecretsAndSkipsLegacy(): void
    {
        $agent = $this->approvedAgent();
        $regular = $this->stateFile;
        $this->stateFile = TestEnv::dir() . '/legacy-' . uniqid() . '.json';
        $legacy = $this->approvedAgent(['legacy' => true]);
        $this->stateFile = $regular;
        $task = TaskForm::defaults();
        $task['name'] = 'Database sources';
        $account = 'aaaaaaaa-1111-4111-8111-111111111111';
        $task['db_servers'] = [
            ['id' => 'bbbbbbbb-1111-4111-8111-111111111111', 'engine' => 'oracle', 'credential_id' => $account,
             'service_name' => 'TESTPDB', 'backup_directory' => '/srv/exports', 'directory_object' => 'EXPORTS', 'include' => ['SHOP']],
            ['id' => 'cccccccc-1111-4111-8111-111111111111', 'engine' => 'sqlite', 'database_path' => '/srv/web/notes.db'],
        ];
        $task['destinations'] = [['kind' => 'local', 'path' => '/srv/copies', 'credential_id' => null, 'speed_limit_kbps' => 0,
                                 'usb_label' => null, 'host' => null, 'port' => null, 'endpoint' => null, 'bucket' => null, 'region' => null]];
        $templates = $this->app->templates();
        $incomplete = $templates->fromTask($agent, $task);
        $this->assertNotNull($incomplete['task']['db_servers'][0]['credential_id'], 'losing a login must never select implicit authentication');
        $form = TaskForm::parse($incomplete['task'], TaskFormTest::formFor($incomplete['task']), $incomplete['credentials'], template: true);
        $this->assertContains('task_form.error.credential_missing', array_column($form->errors, 'key'));
        $template = $templates->find($templates->save(null, $task, [$account => ['kind' => 'db', 'user' => 'backup']], 'admin'));
        $missing = $templates->apply($template, [$agent], [], self::USER)[0];
        $this->assertSame('templates.apply.no_password', $missing['error']['key']);
        $this->assertNull($missing['command']);
        [$refused, $sent] = $templates->apply($template, [$legacy, $agent], [$account => 'database-secret'], self::USER);
        $this->assertNull($refused['command']);
        $this->assertSame('db.unsupported_legacy', $refused['error']['key']);
        $this->assertNull($sent['error']);
        $payload = $this->command($sent['command'])['payload'];
        $this->assertStringNotContainsString('database-secret', $payload);
        $data = json_decode($payload, true);
        [$oracle, $sqlite] = $data['task']['db_servers'];
        $this->assertSame('EXPORTS', $oracle['directory_object']);
        $this->assertSame('TESTPDB', $oracle['service_name']);
        $this->assertSame('/srv/web/notes.db', $sqlite['database_path']);
        $this->assertNotSame($account, $oracle['credential_id']);
        $this->assertNotEmpty($data['secrets'][$oracle['credential_id']]['secret_enc']);

        // A replacement running Legacy must not receive an edit queued while the machine used the standard client.
        $revision = (int) $agent['config_revision'];
        $this->assertSame([], $this->app->commands()->deliver($agent['id'], edition: 'legacy', configRevision: $revision));
        $this->agentPass();
        $this->assertSame('done', $this->command($sent['command'])['status']);
        $this->assertSame('backup', TaskEdits::credentials($this->app->agents()->find($agent['id']))[$oracle['credential_id']]['user']);
        $reused = $templates->apply($template, [$agent], [], self::USER)[0];
        $this->assertNull($reused['error']);
        $this->assertSame([], json_decode($this->command($reused['command'])['payload'], true)['secrets']);
        $this->expectExceptionMessage('db.unsupported_legacy');
        $this->app->taskEdits()->upsert($legacy, $task, 0, [], self::USER);
    }

    public function testOriginalDatabaseTemplateStillWorksOnLegacyWithAnEmptyPassword(): void
    {
        $legacy = $this->approvedAgent(['legacy' => true]);
        $account = 'aaaaaaaa-1111-4111-8111-111111111111';
        $task = TaskForm::defaults();
        $task['name'] = 'Legacy database';
        $task['db_servers'] = [
            ['id' => 'bbbbbbbb-1111-4111-8111-111111111111', 'engine' => 'mysql', 'credential_id' => $account, 'all_databases' => true],
        ];
        $task['destinations'] = [['kind' => 'local', 'path' => 'D:\\Backup']];
        $templates = $this->app->templates();
        $template = $templates->find($templates->save(null, $task, [$account => ['kind' => 'db', 'user' => 'backup']], 'admin'));
        $applied = $templates->apply($template, [$legacy], [], self::USER)[0];
        $this->assertNull($applied['error']);
        $delivered = $this->app->commands()->deliver($legacy['id'], edition: 'legacy', configRevision: (int) $legacy['config_revision']);
        $this->assertSame([$applied['command']], array_column($delivered, 'id'));
        $this->assertSame('mysql', $delivered[0]['payload']->task->db_servers[0]->engine);
    }

    public function testTemplateWithShorteningRequiresASupportedAgentAndKeepsTheSettingInTheCommand(): void
    {
        $agent = $this->approvedAgent();
        $task = TaskForm::defaults();
        $task['name'] = 'File copies with path shortening';
        $task['sources'] = [['kind' => 'folder', 'path' => 'D:\\Data']];
        $task['destinations'] = [['kind' => 'local', 'path' => 'E:\\Backup']];
        $task['layout']['shorten_incompatible_paths'] = true;
        $templates = $this->app->templates();
        $template = $templates->find($templates->save(null, $task, [], 'admin'));
        $this->app->db()->exec("UPDATE agents SET agent_version = '1.7.1', task_path_checks = NULL WHERE id = ?", [$agent['id']]);
        $refused = $templates->apply($template, [$agent], [], self::USER)[0];
        $this->assertSame('templates.apply.path_shortening_unsupported', $refused['error']['key']);
        $this->assertNull($refused['command']);

        $this->app->db()->exec("UPDATE agents SET agent_version = '1.7.2' WHERE id = ?", [$agent['id']]);
        $applied = $templates->apply($template, [$agent], [], self::USER)[0];
        $this->assertNull($applied['error']);
        $payload = json_decode($this->command($applied['command'])['payload'], true);
        $this->assertTrue($payload['task']['layout']['shorten_incompatible_paths']);
    }

    public function testAgentAndSevenZipUpdates(): void
    {
        $agent = $this->approvedAgent(['sevenzip' => '23.01']);
        $this->assertSame('23.01', $agent['sevenzip_version'], 'the heartbeat brings the 7z.dll version');
        $packages = $this->app->packages();

        $file = $this->package('1.0.1');
        $row = $packages->addAgent($file, 'admin');
        $this->assertSame(hash_file('sha256', $file), $row['sha256']);
        $this->assertSame('custos-1.0.1.zip', $row['file_name']);
        foreach ([[$file, 'updates.error.exists'], [$this->package('1.0.2', 2), 'updates.error.protocol_new'], [__FILE__, 'updates.error.zip']] as [$bad, $error]) {
            try {
                $packages->addAgent($bad, 'admin');
                $this->fail("$error expected");
            } catch (\InvalidArgumentException $e) {
                $this->assertSame($error, $e->getMessage());
            }
        }
        $packages->setCurrent('1.0.1');
        $this->assertSame([$agent['id']], array_column(Packages::outdated([$agent], '1.0.1'), 'id'));

        $installer = TestEnv::dir() . '/7z-' . uniqid() . '.exe';
        file_put_contents($installer, "MZ fake 7-Zip installer\n" . random_bytes(4096));
        foreach ([[str_repeat('0', 64), 'sevenzip.error.checksum'], [null, null]] as [$sha, $error]) {
            try {
                $packages->addSevenZip($installer, '24.09', $sha, 'upload', 'admin');
                $this->assertNull($error);
            } catch (\InvalidArgumentException $e) {
                $this->assertSame($error, $e->getMessage());
            }
        }
        try {
            $packages->addSevenZip($file, '24.10', null, 'upload', 'admin');
            $this->fail('a zip is not an installer');
        } catch (\InvalidArgumentException $e) {
            $this->assertSame('sevenzip.error.not_exe', $e->getMessage());
        }

        $this->assertCount(1, $packages->install('agent', '1.0.1', [$agent], self::USER)['queued']);
        $this->assertCount(1, $packages->install('7zip', '24.09', [$agent], self::USER)['queued']);
        $this->agentPass();
        $agent = $this->app->agents()->find($agent['id']);
        $this->assertSame('1.0.1', $agent['agent_version']);
        $this->assertSame('24.09', $agent['sevenzip_version']);
        $done = $this->app->db()->all("SELECT kind, status, result_message FROM commands WHERE kind IN ('update.install', 'sevenzip.update') ORDER BY kind");
        $this->assertSame(['done', 'done'], array_column($done, 'status'), (string) json_encode($done));
        $this->assertStringContainsString('7-Zip 24.09 installed', $done[0]['result_message']);
        $this->assertSame(['queued' => [], 'skipped' => [$agent]], $packages->install('agent', '1.0.1', [$agent], self::USER), 'already up to date');

        $client = $this->client();
        $this->assertSame((string) file_get_contents($installer), $client->download('agent/sevenzip/24.09')['body']);
        $missing = $client->download('agent/updates/9.9.9');
        $this->assertFalse($missing['ok']);
        $this->assertStringContainsString('bad_request', $missing['reason'], 'a missing package is a signed error');

        $packages->addAgent($this->package('1.0.3'), 'admin');
        $agent['agent_version'] = '1.0.1';
        $queued = $packages->install('agent', '1.0.3', [$agent], self::USER)['queued'];
        $this->assertCount(1, $queued);
        $packages->delete('agent', '1.0.3');
        $this->assertNull($packages->file('agent', '1.0.3'));
        $this->assertSame('cancelled', $this->app->db()->value(
            "SELECT status FROM commands WHERE kind = 'update.install' AND payload LIKE '%\"1.0.3\"%'"), 'the command for a deleted package is withdrawn');
    }

    public function testEditionForWindows7TakesOnlyItsOwnPackages(): void
    {
        $agent = $this->approvedAgent(['legacy' => true]);
        $this->assertSame('legacy', $agent['edition'], 'the registration and the heartbeat bring the edition');
        $packages = $this->app->packages();

        // The same version for both editions: two packages, each with its own file, signature and current mark.
        $standard = $packages->addAgent($this->package('1.0.1'), 'admin');
        $legacy = $packages->addAgent($this->package('1.0.1', 1, 'legacy'), 'admin');
        $this->assertSame(['agent', 'custos-1.0.1.zip'], [$standard['kind'], $standard['file_name']]);
        $this->assertSame(['legacy', 'custos-legacy-1.0.1.zip'], [$legacy['kind'], $legacy['file_name']]);
        $this->assertNotSame($standard['signature'], $legacy['signature']);
        try {
            $packages->addAgent($this->package('1.0.2', 1, 'future'), 'admin');
            $this->fail('an unknown edition is refused');
        } catch (\InvalidArgumentException $e) {
            $this->assertSame('updates.error.edition', $e->getMessage());
        }
        $packages->setCurrent('1.0.1');
        $this->assertNull($packages->current('legacy'), 'each edition has its own current version');
        $packages->setCurrent('1.0.1', 'legacy');
        $this->assertSame('1.0.1', $packages->current('agent')['version']);
        $this->assertTrue($packages->inUse('legacy'));
        $this->assertFalse($packages->inUse('macos'));

        $this->assertSame(['queued' => [], 'skipped' => [$agent]], $packages->install('agent', '1.0.1', [$agent], self::USER), 'not the standard package');
        $installer = TestEnv::dir() . '/7z-' . uniqid() . '.exe';
        file_put_contents($installer, "MZ fake 7-Zip installer\n" . random_bytes(1024));
        $packages->addSevenZip($installer, '24.09', null, 'upload', 'admin');
        $this->assertSame([], $packages->install('7zip', '24.09', [$agent], self::USER)['queued'], 'no 7-Zip from the site');
        $this->assertCount(1, $packages->install('legacy', '1.0.1', [$agent], self::USER)['queued']);

        // The agent checks the "legacy" signature and downloads the legacy file by the same address.
        $this->agentPass(['legacy' => true]);
        $agent = $this->app->agents()->find($agent['id']);
        $this->assertSame('1.0.1', $agent['agent_version']);
        $this->assertSame('done', $this->app->db()->value("SELECT status FROM commands WHERE kind = 'update.install'"));
        $this->assertSame((string) file_get_contents($this->app->packages()->file('legacy', '1.0.1')),
            $this->client()->download('agent/updates/1.0.1')['body']);

        // Deleting the standard package leaves the legacy machine's queued update alone.
        $packages->addAgent($this->package('1.0.3', 1, 'legacy'), 'admin');
        $packages->addAgent($this->package('1.0.3'), 'admin');
        $this->assertCount(1, $packages->install('legacy', '1.0.3', [$agent], self::USER)['queued']);
        $packages->delete('agent', '1.0.3');
        $this->assertSame('queued', $this->app->db()->value(
            "SELECT status FROM commands WHERE kind = 'update.install' AND payload LIKE '%\"1.0.3\"%'"));

        // A template with a cloud drive is not applied to this machine (the task editor refuses it too: TaskFormTest).
        $task = ['name' => 'Cloud', 'destinations' => [['kind' => 'gdrive', 'path' => 'office']]];
        $template = $this->app->templates()->find($this->app->templates()->save(null, $task, [], 'admin'));
        $result = $this->app->templates()->apply($template, [$agent], [], self::USER);
        $this->assertSame('templates.apply.cloud_legacy', $result[0]['error']['key'] ?? null);
    }

    public function testCustosForMacTakesOnlyItsOwnPackages(): void
    {
        $agent = $this->approvedAgent(['mac' => true]);
        $this->assertSame('macos', $agent['edition'], 'the registration and the heartbeat bring the edition');
        $this->assertStringStartsWith('macOS', $agent['os']);
        $packages = $this->app->packages();
        $this->assertTrue($packages->inUse('macos'), 'a Mac is enough for the section of its edition');

        // The same version for Windows and for macOS: two packages, each with its own file, signature and current mark.
        $standard = $packages->addAgent($this->package('1.0.1'), 'admin');
        $mac = $packages->addAgent($this->package('1.0.1', 1, 'macos'), 'admin');
        $this->assertSame(['macos', 'custos-macos-1.0.1.zip'], [$mac['kind'], $mac['file_name']]);
        $this->assertNotSame($standard['signature'], $mac['signature']);
        try {
            $packages->addAgent($this->package('1.0.1', 1, 'macos'), 'admin');
            $this->fail('the same Mac version twice is refused');
        } catch (\InvalidArgumentException $e) {
            $this->assertSame('updates.error.exists_macos', $e->getMessage());
        }
        $packages->setCurrent('1.0.1');
        $this->assertNull($packages->current('macos'), 'each edition has its own current version');
        $packages->setCurrent('1.0.1', 'macos');

        $this->assertSame([], $packages->install('agent', '1.0.1', [$agent], self::USER)['queued'], 'not the package for Windows');
        $installer = TestEnv::dir() . '/7z-' . uniqid() . '.exe';
        file_put_contents($installer, "MZ fake 7-Zip installer\n" . random_bytes(1024));
        $packages->addSevenZip($installer, '24.09', null, 'upload', 'admin');
        $this->assertSame([], $packages->install('7zip', '24.09', [$agent], self::USER)['queued'], 'no 7-Zip from the site');
        $this->assertCount(1, $packages->install('macos', '1.0.1', [$agent], self::USER)['queued']);

        // The agent checks the "macos" signature and downloads the Mac file by the same address.
        $this->agentPass(['mac' => true]);
        $agent = $this->app->agents()->find($agent['id']);
        $this->assertSame('1.0.1', $agent['agent_version']);
        $this->assertSame('done', $this->app->db()->value("SELECT status FROM commands WHERE kind = 'update.install'"));
        $this->assertSame((string) file_get_contents($packages->file('macos', '1.0.1')), $this->client()->download('agent/updates/1.0.1')['body']);

        // The outdated notice counts Macs against the current Mac version only.
        $packages->addAgent($this->package('1.0.2', 1, 'macos'), 'admin');
        $packages->setCurrent('1.0.2', 'macos');
        $stats = $this->app->updateWatch()->pass(time());
        $this->assertSame([0, 1], [$stats['agents_outdated'], $stats['macos_outdated']]);
        $this->assertSame(1, (int) $this->app->db()->value("SELECT COUNT(*) FROM notices WHERE kind = 'macos.outdated'"));
    }

    public function testCustosForLinuxPackagesSnapshotsAndProblems(): void
    {
        $agent = $this->approvedAgent(['linux' => true]);
        $this->assertSame('linux', $agent['edition']);
        $this->assertStringStartsWith('Ubuntu', $agent['os']);
        $this->assertNull($agent['sevenzip_version'], '7-Zip is inside the program');

        // A package for Linux must hold the archive of the program; the test tool makes both.
        $packages = $this->app->packages();
        $bad = TestEnv::dir() . '/custos-linux-bad-' . uniqid() . '.zip';
        \Custos\Tests\ZipWriter::write($bad, [
            'manifest.json' => json_encode(['version' => '1.0.1', 'edition' => 'linux', 'min_protocol' => 1, 'files' => [['path' => 'custos', 'sha256' => str_repeat('0', 64)]]]),
            'custos' => 'not an archive',
        ]);
        try {
            $packages->addAgent($bad, 'admin');
            $this->fail('a package for Linux without the archive is refused');
        } catch (\InvalidArgumentException $e) {
            $this->assertSame('updates.error.linux_archive', $e->getMessage());
        }
        $linux = $packages->addAgent($this->package('1.0.1', 1, 'linux'), 'admin');
        $this->assertSame(['linux', 'custos-linux-1.0.1.zip'], [$linux['kind'], $linux['file_name']]);
        $install = $this->app->install();
        $this->assertSame('1.0.1', $install->package()['version'], 'the newest one before any is current');
        $this->assertSame(['x64', 'arm64'], array_keys(\Custos\Domain\Install::archiveSums($linux)));
        [$zip, $name, $size] = $install->archive('arm64');
        $this->assertSame(['custos-linux-arm64.tar.gz', $zip->size($name)], [$name, $size]);
        $this->assertNull($install->archive('x86'));
        $packages->setCurrent('1.0.1', 'linux');
        $this->assertSame([], $packages->install('linux', '1.0.1', [['edition' => 'macos'] + $agent], self::USER)['queued'], 'only Linux machines');
        $this->assertCount(1, $packages->install('linux', '1.0.1', [$agent], self::USER)['queued']);

        // A pass with a run: the update is installed, and the inventory after the run says / has no room for a snapshot.
        $this->agentPass(['linux' => true, 'once_run' => true]);
        $agent = $this->app->agents()->find($agent['id']);
        $this->assertSame('1.0.1', $agent['agent_version']);
        $volumes = \Custos\Domain\Snapshots::of($agent);
        $this->assertSame(['/', 'no_space', 'ubuntu-vg'], [$volumes[0]['mount'], $volumes[0]['state'], $volumes[0]['volume_group']]);
        $problems = fn() => $this->app->db()->all(
            "SELECT p.*, a.hostname, a.display_name, a.time_zone, t.name AS task_name FROM problems p
             JOIN agents a ON a.id = p.agent_id LEFT JOIN tasks t ON t.agent_id = p.agent_id AND t.id = p.task_id
             WHERE p.agent_id = ? AND p.kind = 'snapshot' AND p.closed_at IS NULL ORDER BY t.name", [$agent['id']]);
        $open = $problems();
        $this->assertCount(4, $open, 'one for each task on the volume');
        [, $body] = $this->app->notifier()->compose($open);
        $this->assertStringContainsString('pvcreate /dev/sdX && vgextend ubuntu-vg /dev/sdX', $body, 'the message says how to fix it');
        $this->assertStringContainsString('Accounting', $body);

        // The next inventory keeps the problems open (no new rows); an overflowed snapshot changes their message.
        $this->agentPass(['linux' => true, 'once_run' => true, 'snapshot' => 'overflowed']);
        $again = $problems();
        $this->assertSame(array_column($open, 'id'), array_column($again, 'id'));
        $this->assertSame('overflowed', \Custos\Domain\Snapshots::problem($again[0]['message'])['state']);
        $this->agentPass(['linux' => true, 'once_run' => true, 'snapshot' => 'low_space']);
        $this->assertSame([], $problems(), 'little room is only shown on the machine page');
        $this->assertSame(4, (int) $this->app->db()->value("SELECT COUNT(*) FROM problems WHERE agent_id = ? AND closed_by = 'snapshot_ok'", [$agent['id']]));
    }

    public function testLinuxDesktopPackagesForQueueDownloadAndNotices(): void
    {
        $agent = $this->approvedAgent(['linux' => true]);
        $this->app->settings()->set('sevenzip_check', '0');
        $packages = $this->app->packages();
        $packages->addAgent($this->package('1.8.0', 1, 'linux'), 'admin');
        $packages->setCurrent('1.8.0', 'linux');
        $client = $this->client();
        $this->assertTrue($client->download('agent/updates/1.8.0')['ok'], 'old agents can still download the CLI archive');
        $this->app->db()->exec("UPDATE agents SET linux_client = 'desktop' WHERE id = ?", [$agent['id']]);
        $agent = $this->app->agents()->find($agent['id']);
        $this->assertNull($packages->currentFor($agent));
        $this->assertSame(['queued' => [], 'skipped' => [$agent]], $packages->install('linux', '1.8.0', [$agent], self::USER));
        $this->assertFalse($client->download('agent/updates/1.8.0')['ok'], 'a previously queued download is also checked');
        $this->assertSame(0, $this->app->updateWatch()->pass(time())['linux_outdated']);

        $assets = [];
        foreach (Installers::PARTS['desktop'] as $variant) {
            $assets[sprintf(Installers::FILES[$variant], '1.8.1')] = ['size' => 42, 'sha256' => hash('sha256', $variant)];
        }
        $descriptor = json_encode(['version' => '1.8.1', 'packages' => $assets]);
        $zip = TestEnv::dir() . '/linux-desktop-' . uniqid() . '.zip';
        $write = static function (string $contents, string $hash) use ($zip): void {
            \Custos\Tests\ZipWriter::write($zip, [
                'manifest.json' => json_encode(['edition' => 'linux', 'version' => '1.8.1', 'min_protocol' => 1, 'files' => [
                    ['path' => 'custos-linux-x64.tar.gz', 'sha256' => hash('sha256', 'archive')],
                    ['path' => 'linux-desktop-packages.json', 'sha256' => $hash],
                ]]),
                'custos-linux-x64.tar.gz' => 'archive', 'linux-desktop-packages.json' => $contents,
            ]);
        };
        $incomplete = json_encode(['version' => '1.8.1', 'packages' => array_slice($assets, 0, 3)]);
        foreach ([[$descriptor, str_repeat('0', 64)], [$incomplete, hash('sha256', $incomplete)]] as [$contents, $hash]) {
            $write($contents, $hash);
            try {
                $packages->addAgent($zip, 'admin');
                $this->fail('an invalid desktop descriptor must not be signed');
            } catch (\InvalidArgumentException $e) {
                $this->assertSame('updates.error.manifest', $e->getMessage());
            }
        }
        $write($descriptor, hash('sha256', $descriptor));
        $packages->addAgent($zip, 'admin');
        $packages->setCurrent('1.8.1', 'linux');
        $this->assertSame('1.8.1', $packages->currentFor($agent)['version']);
        $this->assertSame(1, $this->app->updateWatch()->pass(time())['linux_outdated']);
        $this->assertCount(1, $packages->install('linux', '1.8.1', [$agent], self::USER)['queued']);
        $this->assertSame(file_get_contents($zip), $client->download('agent/updates/1.8.1')['body']);
    }

    public function testSevenZipReleasesOnGitHub(): void
    {
        $agent = $this->approvedAgent(['sevenzip' => '23.01']);
        $installer = "MZ 7-Zip 24.09 for x64\n" . random_bytes(1024);
        $digest = hash('sha256', $installer);
        $asset = fn(string $version, ?string $sha) => [
            'name' => '7z' . str_replace('.', '', $version) . '-x64.exe',
            'browser_download_url' => "https://example.org/7z$version.exe",
        ] + ($sha === null ? [] : ['digest' => "sha256:$sha"]);
        $releases = [
            ['tag_name' => '25.00', 'prerelease' => true, 'assets' => [$asset('25.00', $digest)]],
            ['tag_name' => '26.00', 'draft' => true, 'assets' => []],
            ['tag_name' => '24.08', 'assets' => [$asset('24.08', $digest)]],
            ['tag_name' => '24.09', 'published_at' => '2024-11-29T12:00:00Z', 'assets' => [
                ['name' => '7z2409-arm64.exe', 'browser_download_url' => 'https://example.org/arm.exe'], $asset('24.09', $digest)]],
            ['tag_name' => 'v-test', 'assets' => []],
        ];
        $body = $installer;
        $status = 200;
        $requests = [];
        $http = function (string $url, int $limit) use (&$releases, &$body, &$status, &$requests): array {
            $requests[] = $url;
            return str_contains($url, '/releases') ? [$status, (string) json_encode($releases), ''] : [200, $body, ''];
        };
        $settings = $this->app->settings();
        $watch = new UpdateWatch($this->app->db(), $settings, $this->app->packages(), $this->app->notices(), 'https://api.test', 'CUSTOS-test', $http);

        $settings->set('sevenzip_check', '1');
        $stats = $watch->pass(time());
        $this->assertSame('ok', $stats['sevenzip_check']);
        $this->assertSame(['https://api.test/repos/ip7z/7zip/releases?per_page=30'], $requests);
        $latest = $watch->latestSevenZip();
        $this->assertSame(['24.09', 'https://example.org/7z24.09.exe', $digest], [$latest['version'], $latest['url'], $latest['sha256']],
            'the highest stable version, not a prerelease or a draft');
        $this->assertSame(1, $stats['sevenzip_outdated']);
        $watch->pass(time());
        $this->assertCount(1, $requests, 'GitHub is asked once a day');
        $this->assertSame(1, (int) $this->app->db()->value("SELECT COUNT(*) FROM notices WHERE kind = 'sevenzip.outdated'"), 'one notice per version');

        $body = "MZ something else\n";
        try {
            $watch->download('admin');
            $this->fail('a file with another checksum is refused');
        } catch (\InvalidArgumentException $e) {
            $this->assertSame('sevenzip.error.checksum', $e->getMessage());
        }
        $body = $installer;
        $package = $watch->download('admin');
        $this->assertSame(['24.09', 'github', $digest], [$package['version'], $package['source'], $package['sha256']]);
        $this->assertSame($package, $watch->download('admin'), 'downloaded once');

        $releases[3]['assets'] = [$asset('24.09', null)];
        $releases[] = ['tag_name' => '24.10', 'assets' => [$asset('24.10', null)]];
        $this->assertSame('24.10', $watch->check(time())['version']);
        try {
            $watch->download('admin');
            $this->fail('without a published checksum nothing is downloaded');
        } catch (\InvalidArgumentException $e) {
            $this->assertSame('sevenzip.error.no_digest', $e->getMessage());
        }

        $status = 403;
        $this->assertNull($watch->check(time()));
        $this->assertSame('HTTP 403', $settings->get('sevenzip_check_error'));
        $this->assertSame('24.10', $watch->latestSevenZip()['version'], 'a failed check keeps what was known');

        $this->app->packages()->addAgent($this->package('2.0.0'), 'admin');
        $this->app->packages()->setCurrent('2.0.0');
        $watch->pass(time());
        $notice = $this->app->db()->one("SELECT agent_id, params FROM notices WHERE kind = 'agent.outdated'");
        $this->assertSame($agent['id'], $notice['agent_id']);
        $this->assertSame(['version' => '2.0.0', 'n' => 1, 'name' => 'PC-01'], json_decode($notice['params'], true));
    }

    // ---- helpers ----

    private function agent(array $options = []): FakeAgent
    {
        $code = RegistrationKey::code($this->app->settings()->get('registration_key'), $this->app->keys()->fingerprint());
        return new FakeAgent($this->stateFile, $options + [
            'url' => 'http://custos.test', 'code' => $code, 'hostname' => 'PC-01', 'time_zone' => 'UTC', 'run_seconds' => 1,
            'skip_schedule' => true, 'offline_min' => null, 'pause_s' => null, 'result' => 'success', 'once_run' => false,
        ], fn(string $line) => null, TestEnv::transport($this->app));
    }

    /** One pass of the fake agent: heartbeat with commands, their results, the configuration, a last heartbeat. */
    private function agentPass(array $options = []): void
    {
        $this->assertTrue($this->agent($options)->once(60), 'the fake agent pass went well');
    }

    /** Registers the fake agent, approves the machine and lets the agent send its configuration. */
    private function approvedAgent(array $options = []): array
    {
        $this->agentPass($options);
        $id = $this->agent($options)->agentId();
        $this->app->agents()->approve($id);
        $this->agentPass($options);
        return $this->app->agents()->find($id);
    }

    /** Tasks of the machine as the server stores them, decoded. */
    private function tasks(array $agent): array
    {
        $rows = $this->app->db()->all('SELECT data FROM tasks WHERE agent_id = ? AND deleted = 0 ORDER BY name', [$agent['id']]);
        return array_map(fn($row) => TaskEdits::decode($row['data']), $rows);
    }

    /** A task of the machine with a network share account, and that account's id. */
    private function taskWithAccount(array $agent): array
    {
        foreach ($this->tasks($agent) as $task) {
            $refs = TaskForm::credentialRefs($task);
            if ($refs !== []) {
                return [$task, $refs[0]];
            }
        }
        $this->fail('the fake agent has no task with an account');
    }

    private function command(string $id): array
    {
        return $this->app->commands()->find($id) ?? $this->fail("no command $id");
    }

    /** A test update package made by tools/make-update-package.php. */
    private function package(string $version, int $protocol = 1, ?string $edition = null): string
    {
        $file = TestEnv::dir() . "/custos-$version-" . uniqid() . '.zip';
        exec(escapeshellarg(PHP_BINARY) . ' ' . escapeshellarg(dirname(__DIR__, 2) . '/tools/make-update-package.php')
            . " --version=$version --min-protocol=$protocol" . ($edition === null ? '' : " --edition=$edition")
            . ' --out=' . escapeshellarg($file), $output, $code);
        $this->assertSame(0, $code, implode("\n", $output));
        return $file;
    }

    /** An agent client with the fake agent's key, for requests the fake agent does not make by itself. */
    private function client(): AgentClient
    {
        $state = json_decode((string) file_get_contents($this->stateFile), true);
        return new AgentClient('http://custos.test', openssl_pkey_get_private($state['private_key']), $state['agent_id'],
            $state['server_public_key'], TestEnv::transport($this->app));
    }
}
