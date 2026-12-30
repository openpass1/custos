<?php

declare(strict_types=1);

namespace Custos\Tests\Integration;

use Custos\App;
use Custos\Cron;
use Custos\Http\Request;
use Custos\Http\Response;
use Custos\Infra\Time;
use Custos\Tests\TestEnv;
use PHPUnit\Framework\Attributes\RunTestsInSeparateProcesses;
use PHPUnit\Framework\TestCase;

/** Exercise real controllers and local storage. All credentials are temporary, and both transports are fakes. */
#[RunTestsInSeparateProcesses]
final class PanelPrivacyTest extends TestCase
{
    private App $app;

    protected function setUp(): void
    {
        $this->app = TestEnv::app($this);
        $this->app->integrations()->ensureTokens();
    }

    private function log(): string
    {
        $files = glob($this->app->config->varDir() . '/log/custos-*.log') ?: [];
        return implode("\n", array_map('file_get_contents', $files));
    }

    private function post(string $path, array $fields): Response
    {
        return $this->app->handle(new Request('POST', $path, post: $fields + ['_csrf' => $_SESSION['csrf']]));
    }

    private function login(): void
    {
        $login = 'owner';
        $password = 'CanaryPanelPassword';
        $this->app->users()->create($login, $password);
        $this->assertSame(200, $this->app->handle(new Request('GET', '/login'))->status);
        $this->assertSame(200, $this->post('/login', ['login' => $login, 'password' => 'CanaryWrongPassword'])->status);
        $this->assertSame(303, $this->post('/login', compact('login', 'password'))->status);
    }

    public function testRotatingWallTokenRevokesPageAndPollEvenWithCachedSettings(): void
    {
        $this->login();
        $reader = new App($this->app->config);
        $old = $reader->settings()->get('wall_token');
        $check = function (string $token, int $status) use ($reader): void {
            foreach ([
                new Request('GET', '/wall?token=' . $token, query: ['token' => $token]),
                new Request('GET', '/wall/live?token=' . $token, query: ['token' => $token]),
                new Request('GET', '/wall/live', ['x-custos-token' => $token]),
            ] as $request) {
                $response = $reader->handle($request);
                $this->assertSame($status, $response->status);
                $this->assertSame('no-store', $response->header('Cache-Control'));
                $this->assertSame('no-referrer', $response->header('Referrer-Policy'));
                $this->assertStringNotContainsString($token, $response->content());
            }
        };
        $check($old, 200);
        $this->assertSame(303, $this->post('/settings/integrations/wall-token', [])->status);
        $new = $this->app->settings()->get('wall_token');
        $this->assertNotSame($old, $new);
        $check($old, 403);
        $check($new, 200);
        $check($reader->settings()->get('zabbix_token'), 403);
        $audit = json_encode($this->app->db()->all('SELECT * FROM audit_log'));
        $this->assertStringContainsString('settings.token', $audit);
        foreach ([$old, $new, 'Canary'] as $secret) {
            $this->assertStringNotContainsString($secret, $audit . $this->log());
        }
    }

    public function testFailedRequestsNeverLogUrlTokensOrArbitraryAgentHeaders(): void
    {
        $wall = $this->app->settings()->get('wall_token');
        $zabbix = $this->app->settings()->get('zabbix_token');
        $install = $this->app->install()->currentToken();
        // Mask two tables for this connection only, forcing a database exception after authentication.
        $this->app->db()->exec('CREATE TEMPORARY TABLE agents (missing_columns INT)');
        $this->app->db()->exec('CREATE TEMPORARY TABLE agent_updates (missing_columns INT)');
        foreach (['/wall' => $wall, '/wall/live' => $wall, '/api/zabbix/status' => $zabbix] as $path => $token) {
            $request = new Request('GET', "$path?token=$token&other=CanaryQuery", query: ['token' => $token]);
            $this->assertSame(500, $this->app->handle($request)->status);
        }
        $this->assertSame(500, $this->app->handle(new Request('GET', "/install/linux/$install"))->status);
        $agent = new Request('POST', '/api/v1/agent/heartbeat?token=CanaryAgent', ['x-custos-agent' => 'CanaryHeader']);
        $this->assertSame(400, $this->app->handle($agent)->status);
        $log = $this->log();
        foreach (['PDOException', 'bad_request'] as $detail) {
            $this->assertStringContainsString($detail, $log);
        }
        foreach ([$wall, $zabbix, $install, 'Canary', 'Stack trace', 'SELECT '] as $secret) {
            $this->assertStringNotContainsString($secret, $log);
        }
    }

    public function testLostServerKeyDoesNotExposeRegistrationSecretOrSignAnError(): void
    {
        $key = $this->app->config->keysDir() . '/server.key';
        $original = file_get_contents($key);
        $secret = 'CanaryRegistrationSecret';
        $this->app->settings()->set('registration_key', $secret);
        $request = new Request('POST', '/api/v1/agent/register');
        try {
            foreach (['missing', 'damaged'] as $fault) {
                if ($fault === 'missing') {
                    unlink($key);
                } else {
                    file_put_contents($key, 'CanaryBadKey');
                }
                $response = (new App($this->app->config))->handle($request);
                $this->assertSame(503, $response->status);
                $this->assertSame('no-store', $response->header('Cache-Control'));
                foreach (['X-Custos-Time', 'X-Custos-Signature', 'X-Custos-Registration-Mac'] as $header) {
                    $this->assertNull($response->header($header));
                }
                $this->assertStringContainsString('Server key is ' . $fault, $this->log());
                $this->assertStringNotContainsString('Canary', $this->log() . $response->content());
                $this->assertStringNotContainsString($key, $this->log() . $response->content());
            }
        } finally {
            file_put_contents($key, $original);
        }
        // With the original key restored, even a malformed registration request gets a signed error again.
        $reply = (new App($this->app->config))->handle($request);
        $this->assertSame(400, $reply->status);
        $this->assertNotEmpty($reply->header('X-Custos-Signature'));
        $this->assertNotEmpty($reply->header('X-Custos-Registration-Mac'));
    }

    public function testNotificationSecretsDoNotEnterTheFormAuditOrDeliveryDiagnostics(): void
    {
        $this->login();
        $path = '/settings/notifications';
        $form = ['telegram_token' => '123456789:CanaryBotToken0123456789', 'telegram_chat_ids' => '12345',
            'telegram_proxy' => 'socks5h://CanaryProxy:CanarySecret@proxy.example.test:1080',
            'smtp_password' => 'CanarySmtpPassword', 'smtp_port' => '587', 'smtp_host' => 'mail.example.test',
            'mail_from' => 'from@example.test', 'mail_to' => 'to@example.test'];
        $this->app->notifier()->sender = static function (): void {};
        $invalid = $this->post($path, ['smtp_port' => 'invalid'] + $form);
        $this->assertSame(422, $invalid->status);
        $this->assertStringNotContainsString('Canary', $invalid->content());
        $this->assertSame(303, $this->post($path, ['test' => 'telegram'] + $form)->status);
        $this->assertSame('sent', $this->app->notifier()->latest(1)[0]['status']);
        $page = $this->app->handle(new Request('GET', $path))->content();
        $this->assertStringNotContainsString('Canary', $page);
        $this->assertStringContainsString('type="password" name="telegram_proxy" value=""', $page);
        $this->assertStringContainsString('name="clear_telegram_proxy"', $page);

        $message = 'Telegram answered HTTP 403 ' . $form['telegram_proxy'] . ' ' . $form['smtp_password']
            . ' https://example.test/bot' . $form['telegram_token'] . '/sendMessage?token=CanaryQuery';
        $this->app->notifier()->sender = static fn() => throw new \RuntimeException($message);
        $blank = ['telegram_proxy' => '', 'smtp_password' => '', 'telegram_token' => ''] + $form;
        $this->assertSame(303, $this->post($path, ['test' => 'email'] + $blank)->status);
        foreach (['telegram_proxy', 'smtp_password', 'telegram_token'] as $field) {
            $this->assertSame($form[$field], $this->app->settings()->fresh($field));
        }
        $db = $this->app->db();
        $db->exec("INSERT INTO notifications (channel, target, created_at, subject, body) VALUES ('telegram','12345',?,'test','test')",
            [Time::now()]);
        $this->assertSame(1, $this->app->notifier()->sendQueued(time())['failed']);
        $this->assertStringContainsString('HTTP 403', $this->log());
        $audit = json_encode($db->all('SELECT * FROM audit_log'));
        $this->assertStringContainsString('settings.notifications', $audit);
        $this->assertStringNotContainsString('Canary', $audit . $this->log() . json_encode($db->all('SELECT * FROM notifications')));

        // A pre-upgrade row may still hold raw proxy credentials or service responses.
        $db->exec("UPDATE audit_log SET details = ? WHERE action = 'settings.notifications'", [json_encode($form)]);
        $db->exec("UPDATE notifications SET last_error = ? WHERE status = 'failed'", [$message]);
        foreach ([$path, '/audit'] as $page) {
            $response = $this->app->handle(new Request('GET', $page));
            $this->assertSame(200, $response->status);
            $this->assertStringNotContainsString('Canary', $response->content());
        }
        $this->assertSame(303, $this->post($path, ['clear_telegram_proxy' => '1'] + $blank)->status);
        $this->assertSame('', $this->app->settings()->fresh('telegram_proxy'));
    }

    public function testUpdateChecksRetainTheErrorCodeWithoutEchoingTheConnectionString(): void
    {
        $this->login();
        $message = 'TLS error: https://CanaryUser:CanaryPassword@example.test?token=CanaryUrl';
        $this->app->setHttp(static fn() => [0, '', $message, 60]);
        $this->assertFalse($this->app->releases()->check(time()));
        $saved = $this->app->settings()->fresh('releases_check_error');
        $this->assertStringContainsString('cURL 60', $saved);
        $this->assertStringNotContainsString('Canary', $saved);
        $this->app->settings()->set('releases_check_error', 'cURL 60: ' . $message);
        $page = $this->app->handle(new Request('GET', '/updates'));
        $this->assertSame(200, $page->status);
        $this->assertStringContainsString('cURL 60', $page->content());
        $this->assertStringNotContainsString('Canary', $page->content());
    }

    public function testCronDoesNotCopyRemoteExceptionTextIntoTheLogOrCliDiagnostics(): void
    {
        $this->app->settings()->set('releases_check', '1');
        $this->app->setHttp(static fn() => throw new \RuntimeException('https://CanaryUser:CanaryPassword@example.test?token=CanaryUrl'));
        $result = (new Cron($this->app))->run();
        $this->assertNotEmpty($result['errors']);
        foreach ([implode("\n", $result['errors']), $this->log()] as $diagnostic) {
            $this->assertStringContainsString('RuntimeException', $diagnostic);
            $this->assertStringNotContainsString('Canary', $diagnostic);
        }
    }
}
