<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Integrations;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use Custos\Infra\Cidr;

/** Settings of Zabbix (section 10) and the wall screen (7.9): their tokens, addresses and allow-list. */
final class IntegrationsController extends Controller
{
    public const ZABBIX_TEMPLATE = 'zabbix/custos_template.yaml';

    public function index(): Response
    {
        return $this->form();
    }

    /** Keep the wall token out of every authenticated page. The wall still enforces its own address list. */
    public function openWall(): Response
    {
        $this->app->integrations()->ensureTokens();
        return $this->redirect('/wall', ['token' => $this->app->settings()->get('wall_token')]);
    }

    public function save(): Response
    {
        try {
            $list = implode("\n", Cidr::parseList($this->post('ip_allow_integrations')));
        } catch (\InvalidArgumentException $e) {
            return $this->form($this->post('ip_allow_integrations'), $this->t('settings.error.cidr', ['entries' => $e->getMessage()]), 422);
        }
        $settings = $this->app->settings();
        if ($settings->get('ip_allow_integrations') !== $list) {
            $settings->set('ip_allow_integrations', $list);
            $this->audit('settings.update', 'settings', null, ['ip_allow_integrations' => $list]);
        }
        $this->session->flash('info', $this->t('settings.flash.saved'));
        return $this->redirect('/settings/integrations');
    }

    public function saveWallDisplay(): Response
    {
        $mode = $this->post('wall_display_mode');
        $interval = trim($this->post('wall_interval_seconds'));
        $shared = isset($this->request->post['wall_shared']) ? $this->post('wall_shared') : null;
        $errors = [];
        if ($shared !== null && !in_array($shared, ['0', '1'], true)) {
            $errors['shared'] = $this->t('integrations.wall.shared.error');
            $shared = null;
        }
        if (!in_array($mode, ['overview', 'overview_fleet'], true)) {
            $errors['mode'] = $this->t('integrations.wall.mode.error');
        }
        if (!ctype_digit($interval) || (int) $interval < 5 || (int) $interval > 300) {
            $errors['interval'] = $this->t('settings.error.range', ['min' => 5, 'max' => 300]);
        }
        if ($errors !== []) {
            return $this->form(status: 422, mode: $mode, interval: $interval, wallErrors: $errors, shared: $shared);
        }
        $this->app->db()->transaction(function () use ($mode, $interval, $shared) {
            $settings = $this->app->settings();
            $values = ['wall_display_mode' => $mode, 'wall_interval_seconds' => (string) (int) $interval];
            if ($shared !== null) {
                $values['wall_shared'] = $shared;
            }
            if (array_filter($values, fn(string $value, string $key) => $settings->get($key) !== $value, ARRAY_FILTER_USE_BOTH) === []) {
                return;
            }
            foreach ($values as $name => $value) {
                $settings->set($name, $value);
            }
            $this->audit('settings.update', 'settings', null, $values);
        });
        $this->session->flash('info', $this->t('settings.flash.saved'));
        return $this->redirect('/settings/integrations');
    }

    /** A new Zabbix or wall token: the old one stops working at once. */
    public function regenerate(string $which): Response
    {
        $name = $which . '_token';
        $this->app->settings()->set($name, Integrations::newToken());
        // Tokens never go into the audit log, only the fact.
        $this->audit('settings.token', 'settings', $name);
        $this->session->flash('info', $this->t('integrations.flash.token.' . $which));
        return $this->redirect('/settings/integrations');
    }

    /** The Zabbix template file, so that it can be imported without unpacking the server package. */
    public function template(): Response
    {
        $file = $this->app->root() . '/' . self::ZABBIX_TEMPLATE;
        if (!is_file($file)) {
            return $this->notFound();
        }
        return Response::file($file, 'application/yaml; charset=utf-8', 'custos_template.yaml');
    }

    private function form(?string $list = null, ?string $error = null, int $status = 200,
                          ?string $mode = null, ?string $interval = null, array $wallErrors = [], ?string $shared = null): Response
    {
        $settings = $this->app->settings();
        $this->app->integrations()->ensureTokens();
        $base = $this->app->config->url();
        if ($base === '') {
            $base = ($this->request->https ? 'https://' : 'http://') . ($this->request->headers['host'] ?? 'localhost') . $this->request->basePath;
        }
        return $this->render('settings/integrations', [
            'section' => 'settings',
            'list' => $list ?? $settings->get('ip_allow_integrations'),
            'error' => $error,
            'base' => rtrim($base, '/'),
            'zabbixToken' => $settings->get('zabbix_token'),
            'wallToken' => $settings->get('wall_token'),
            'wallMode' => $mode ?? $settings->get('wall_display_mode'),
            'wallInterval' => $interval ?? $settings->get('wall_interval_seconds'),
            'wallShared' => $shared ?? $settings->get('wall_shared'),
            'wallMachines' => $settings->int('wall_shared') === 1 ? $this->app->db()->all(
                "SELECT id, hostname, display_name FROM agents WHERE status = 'approved' ORDER BY COALESCE(display_name, hostname), id"
            ) : [],
            'wallErrors' => $wallErrors,
            'myIp' => $this->request->ip,
            'cronLast' => $settings->get('cron_last_run'),
        ], $this->t('integrations.title'), $status);
    }
}
