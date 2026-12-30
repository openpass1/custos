<?php

declare(strict_types=1);

namespace Custos\Http\Web;

use Custos\App;
use Custos\Http\Request;
use Custos\Http\Response;
use Custos\Http\Web\Controller\AgentsController;
use Custos\Http\Web\Controller\AuditController;
use Custos\Http\Web\Controller\AuthController;
use Custos\Http\Web\Controller\DashboardController;
use Custos\Http\Web\Controller\GroupsController;
use Custos\Http\Web\Controller\InstallController;
use Custos\Http\Web\Controller\IntegrationsController;
use Custos\Http\Web\Controller\NoticesController;
use Custos\Http\Web\Controller\NotificationsController;
use Custos\Http\Web\Controller\ProblemsController;
use Custos\Http\Web\Controller\RemoteRestoreController;
use Custos\Http\Web\Controller\ProfileController;
use Custos\Http\Web\Controller\RunsController;
use Custos\Http\Web\Controller\StorageAnalyticsController;
use Custos\Http\Web\Controller\StoragePlanningController;
use Custos\Http\Web\Controller\SearchController;
use Custos\Http\Web\Controller\SettingsController;
use Custos\Http\Web\Controller\TasksController;
use Custos\Http\Web\Controller\TemplatesController;
use Custos\Http\Web\Controller\UpdatesController;
use Custos\Http\Web\Controller\UsersController;
use Custos\Http\Web\Controller\WallController;
use Custos\Http\Web\Controller\WorkspaceController;
use Custos\Infra\Cidr;
use Custos\Infra\Log;

/**
 * The web site: IP allow-list, session, CSRF check, routing to controllers.
 */
final class Web
{
    private const ID = '([0-9a-fA-F-]{36})';

    /**
     * [method, path pattern, controller, action, access]: access is "public" (no login), "user", "live" or "token".
     * "live" pages are polled by the browser for fresh data: they need a login but do not count as activity, so the
     * inactivity timeout still works with a dashboard left open, and they answer 401 instead of redirecting. A "user"
     * page asked for again by itself (header X-Custos-Live, app.js) is handled the same way.
     * "token" pages (the wall screen, 7.9) need no login and no session: the wall token and the integrations allow-list
     * take the place of both, and the site allow-list does not apply.
     */
    private const ROUTES = [
        ['GET', '#^/$#', DashboardController::class, 'index', 'user'],
        ['GET', '#^/dashboard/live$#', DashboardController::class, 'live', 'live'],
        ['GET', '#^/login$#', AuthController::class, 'form', 'public'],
        ['POST', '#^/login$#', AuthController::class, 'login', 'public'],
        ['POST', '#^/logout$#', AuthController::class, 'logout', 'user'],
        ['GET', '#^/agents$#', AgentsController::class, 'index', 'user'],
        ['GET', '#^/install/files/([A-Za-z0-9_.-]{1,100})$#', InstallController::class, 'download', 'user'],
        ['GET', '#^/install$#', InstallController::class, 'index', 'user'],
        ['GET', '#^/tasks$#', TasksController::class, 'index', 'user'],
        ['GET', '#^/search$#', SearchController::class, 'index', 'user'],
        ['GET', '#^/search/suggest$#', SearchController::class, 'suggest', 'live'],
        ['GET', '#^/agents/' . self::ID . '$#', AgentsController::class, 'show', 'user'],
        ['POST', '#^/agents/' . self::ID . '/(approve|replace|disable|enable|delete|rename|group|inventory|update|sevenzip)$#', AgentsController::class, 'action', 'user'],
        ['POST', '#^/agents/' . self::ID . '/commands/' . self::ID . '/cancel$#', AgentsController::class, 'cancel', 'user'],
        ['GET', '#^/agents/' . self::ID . '/workspace$#', WorkspaceController::class, 'show', 'user'],
        ['POST', '#^/agents/' . self::ID . '/workspace/([a-z]+)$#', WorkspaceController::class, 'command', 'user'],
        ['GET', '#^/agents/' . self::ID . '/settings$#', AgentsController::class, 'settings', 'user'],
        ['POST', '#^/agents/' . self::ID . '/settings$#', AgentsController::class, 'saveSettings', 'user'],
        ['GET', '#^/agents/' . self::ID . '/tasks/new$#', TasksController::class, 'create', 'user'],
        ['POST', '#^/agents/' . self::ID . '/tasks/new$#', TasksController::class, 'store', 'user'],
        ['GET', '#^/agents/' . self::ID . '/tasks/' . self::ID . '$#', TasksController::class, 'show', 'user'],
        ['POST', '#^/agents/' . self::ID . '/tasks/' . self::ID . '/(run|stop|pause|resume|enable|disable|delete|analyze|test)$#', TasksController::class, 'command', 'user'],
        ['GET', '#^/agents/' . self::ID . '/tasks/' . self::ID . '/edit$#', TasksController::class, 'edit', 'user'],
        ['POST', '#^/agents/' . self::ID . '/tasks/' . self::ID . '/edit$#', TasksController::class, 'save', 'user'],
        ['GET', '#^/agents/' . self::ID . '/tasks/' . self::ID . '/versions$#', TasksController::class, 'versions', 'user'],
        ['POST', '#^/agents/' . self::ID . '/tasks/' . self::ID . '/versions/(\d{1,18})/restore$#', TasksController::class, 'restore', 'user'],
        ['GET', '#^/agents/' . self::ID . '/tasks/' . self::ID . '/backup-restore$#', RemoteRestoreController::class, 'show', 'user'],
        ['POST', '#^/agents/' . self::ID . '/tasks/' . self::ID . '/backup-restore/(list|start|status|stop|export)$#', RemoteRestoreController::class, 'command', 'user'],
        ['GET', '#^/templates$#', TemplatesController::class, 'index', 'user'],
        ['GET', '#^/templates/new$#', TemplatesController::class, 'create', 'user'],
        ['POST', '#^/templates/new$#', TemplatesController::class, 'store', 'user'],
        ['GET', '#^/templates/(\d{1,10})$#', TemplatesController::class, 'show', 'user'],
        ['GET', '#^/templates/(\d{1,10})/edit$#', TemplatesController::class, 'edit', 'user'],
        ['POST', '#^/templates/(\d{1,10})/edit$#', TemplatesController::class, 'update', 'user'],
        ['POST', '#^/templates/(\d{1,10})/delete$#', TemplatesController::class, 'delete', 'user'],
        ['POST', '#^/templates/(\d{1,10})/apply$#', TemplatesController::class, 'apply', 'user'],
        ['GET', '#^/updates$#', UpdatesController::class, 'index', 'user'],
        ['POST', '#^/updates/saved/delete$#', UpdatesController::class, 'deleteSavedFiles', 'user'],
        ['POST', '#^/updates/installers/(client|macos|legacy|desktop)$#', UpdatesController::class, 'installerDownload', 'user'],
        ['POST', '#^/updates/installers/delete$#', UpdatesController::class, 'installerDelete', 'user'],
        ['POST', '#^/updates/upload$#', UpdatesController::class, 'upload', 'user'],
        ['POST', '#^/updates/install$#', UpdatesController::class, 'install', 'user'],
        ['POST', '#^/updates/sevenzip/check$#', UpdatesController::class, 'sevenZipCheck', 'user'],
        ['POST', '#^/updates/sevenzip/download$#', UpdatesController::class, 'sevenZipDownload', 'user'],
        ['POST', '#^/updates/sevenzip/upload$#', UpdatesController::class, 'sevenZipUpload', 'user'],
        ['POST', '#^/updates/sevenzip/settings$#', UpdatesController::class, 'sevenZipSettings', 'user'],
        ['POST', '#^/updates/releases/check$#', UpdatesController::class, 'releasesCheck', 'user'],
        ['POST', '#^/updates/releases/settings$#', UpdatesController::class, 'releasesSettings', 'user'],
        ['POST', '#^/updates/releases/channel$#', UpdatesController::class, 'releasesChannel', 'user'],
        ['POST', '#^/updates/releases/(client|legacy|macos|linux)$#', UpdatesController::class, 'clientDownload', 'user'],
        ['POST', '#^/updates/site/install$#', UpdatesController::class, 'siteInstall', 'user'],
        ['POST', '#^/updates/site/upload$#', UpdatesController::class, 'siteUpload', 'user'],
        ['POST', '#^/updates/site/cancel$#', UpdatesController::class, 'siteCancel', 'user'],
        ['POST', '#^/updates/(agent|legacy|macos|linux)/([0-9A-Za-z.+-]{1,32})/current$#', UpdatesController::class, 'current', 'user'],
        ['POST', '#^/updates/(agent|legacy|macos|linux|7zip)/([0-9A-Za-z.+-]{1,32})/delete$#', UpdatesController::class, 'delete', 'user'],
        ['GET', '#^/groups$#', GroupsController::class, 'index', 'user'],
        ['POST', '#^/groups$#', GroupsController::class, 'create', 'user'],
        ['POST', '#^/groups/(\d+)/(rename|delete)$#', GroupsController::class, 'action', 'user'],
        ['POST', '#^/problems/([0-9]+)/delete$#', ProblemsController::class, 'delete', 'user'],
        ['GET', '#^/problems$#', ProblemsController::class, 'index', 'user'],
        ['GET', '#^/notices$#', NoticesController::class, 'index', 'user'],
        ['POST', '#^/notices/read$#', NoticesController::class, 'read', 'user'],
        ['GET', '#^/analytics$#', StorageAnalyticsController::class, 'index', 'user'],
        ['POST', '#^/analytics/settings$#', StorageAnalyticsController::class, 'settings', 'user'],
        ['POST', '#^/analytics/plan/preview$#', StoragePlanningController::class, 'preview', 'user'],
        ['POST', '#^/analytics/plan/apply$#', StoragePlanningController::class, 'apply', 'user'],
        ['POST', '#^/analytics/plan/restore$#', StoragePlanningController::class, 'restore', 'user'],
        ['POST', '#^/analytics/plan/undo$#', StoragePlanningController::class, 'undo', 'user'],
        ['GET', '#^/analytics/plan/status$#', StoragePlanningController::class, 'status', 'live'],
        ['GET', '#^/runs$#', RunsController::class, 'index', 'user'],
        ['GET', '#^/runs/export$#', RunsController::class, 'export', 'user'],
        ['GET', '#^/runs/' . self::ID . '$#', RunsController::class, 'show', 'user'],
        ['GET', '#^/runs/' . self::ID . '/log$#', RunsController::class, 'log', 'user'],
        ['GET', '#^/runs/' . self::ID . '/log/download$#', RunsController::class, 'download', 'user'],
        ['POST', '#^/runs/' . self::ID . '/fetch-log$#', RunsController::class, 'fetchLog', 'user'],
        ['GET', '#^/users$#', UsersController::class, 'index', 'user'],
        ['POST', '#^/users$#', UsersController::class, 'create', 'user'],
        ['POST', '#^/users/(\d+)/(password|disable|enable)$#', UsersController::class, 'action', 'user'],
        ['GET', '#^/audit$#', AuditController::class, 'index', 'user'],
        ['GET', '#^/settings$#', SettingsController::class, 'index', 'user'],
        ['POST', '#^/settings$#', SettingsController::class, 'save', 'user'],
        ['POST', '#^/settings/registration-key$#', SettingsController::class, 'regenerateKey', 'user'],
        ['GET', '#^/settings/notifications$#', NotificationsController::class, 'index', 'user'],
        ['POST', '#^/settings/notifications$#', NotificationsController::class, 'save', 'user'],
        ['GET', '#^/settings/integrations/wall$#', IntegrationsController::class, 'openWall', 'user'],
        ['GET', '#^/settings/integrations$#', IntegrationsController::class, 'index', 'user'],
        ['POST', '#^/settings/integrations$#', IntegrationsController::class, 'save', 'user'],
        ['POST', '#^/settings/integrations/wall-display$#', IntegrationsController::class, 'saveWallDisplay', 'user'],
        ['POST', '#^/settings/integrations/(zabbix|wall)-token$#', IntegrationsController::class, 'regenerate', 'user'],
        ['GET', '#^/settings/integrations/zabbix-template$#', IntegrationsController::class, 'template', 'user'],
        ['GET', '#^/profile$#', ProfileController::class, 'index', 'user'],
        ['POST', '#^/profile$#', ProfileController::class, 'save', 'user'],
        ['POST', '#^/profile/password$#', ProfileController::class, 'password', 'user'],
        ['GET', '#^/wall$#', WallController::class, 'index', 'token'],
        ['GET', '#^/wall/live$#', WallController::class, 'live', 'token'],
    ];

    public function __construct(private readonly App $app)
    {
    }

    public function handle(Request $request): Response
    {
        try {
            $response = $this->dispatch($request);
        } catch (\Throwable $e) {
            Log::error('Web: ' . Log::diagnostic($e));
            $response = Response::text($this->app->lang()->get('error.internal'), 500);
        }
        // Pages in the language of the request (the user's choice), the headers set before anything else.
        $response->headers += [
            'Content-Language' => $this->app->lang()->code,
            'X-Frame-Options' => 'DENY',
            'X-Content-Type-Options' => 'nosniff',
            'Referrer-Policy' => 'no-referrer',
            'Content-Security-Policy' => "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; form-action 'self'",
            'Cache-Control' => 'no-store',
        ];
        return $response;
    }

    private function dispatch(Request $request): Response
    {
        $path = $request->path();
        $route = null;
        $methodMismatch = false;
        foreach (self::ROUTES as [$method, $pattern, $class, $action, $access]) {
            if (preg_match($pattern, $path, $m)) {
                if ($method === $request->method || ($method === 'GET' && $request->method === 'HEAD')) {
                    $route = [$class, $action, $access, array_slice($m, 1)];
                    break;
                }
                $methodMismatch = true;
            }
        }
        $lang = $this->app->lang();
        if ($route !== null && $route[2] === 'token') {
            return $this->tokenRoute($request, ...$route);
        }
        if (!Cidr::allows($request->ip, Cidr::fromStored($this->app->settings()->get('ip_allow_site')))) {
            return Response::text($lang->get('error.ip_not_allowed', ['ip' => $request->ip]), 403);
        }
        if ($route === null) {
            return Response::text($lang->get($methodMismatch ? 'error.method' : 'error.not_found'), $methodMismatch ? 405 : 404);
        }
        [$class, $action, $access, $params] = $route;
        // A page that refreshes its live parts asks for itself again: such a request is treated like a live route.
        if ($access === 'user' && $request->isLive()) {
            $access = 'live';
        }

        $session = Session::start($this->app, $request, $access !== 'live');
        $this->app->useLanguage($session->user()['language'] ?? null);
        $lang = $this->app->lang();
        if ($request->method === 'POST' && !$session->checkCsrf((string) ($request->post['_csrf'] ?? ''))) {
            return Response::text($lang->get('error.csrf'), 400);
        }
        if ($access !== 'public' && $session->user() === null) {
            return $access === 'live'
                ? Response::json(401, ['error' => 'login'])
                : Response::redirect($request->basePath . '/login');
        }

        $view = new View($this->app, $request, $session);
        /** @var Controller $controller */
        $controller = new $class($this->app, $request, $session, $view);
        $user = $session->user();
        if ($user !== null && $class !== WorkspaceController::class) {
            $secure = Session::secureCookie($request, $this->app->config->url());
            $locked = empty($user['workspace_owner']) || !$secure;
            $shared = in_array($class, [InstallController::class, SettingsController::class, IntegrationsController::class], true)
                || ($class === UpdatesController::class && $request->method === 'POST')
                || (!$secure && in_array($class, [TemplatesController::class, StoragePlanningController::class], true)
                    && in_array($action, ['apply', 'restore', 'undo'], true));
            if ($shared && !$session->canManageSharedSettings($request)) {
                return $view->render('agents/workspace-limited', ['section' => 'agents'], $this->app->lang()->get('workspace.title'), 403);
            }
            if ($locked && $class === GroupsController::class && $action === 'action'
                && $this->app->db()->value('SELECT id FROM agents WHERE workspace_managed = 1 AND group_id = ? LIMIT 1', [(int) $params[0]])) {
                return Response::text($lang->get('workspace.denied'), 403);
            }
            if ($locked && in_array($class, [AgentsController::class, RemoteRestoreController::class, TasksController::class], true)
                && isset($params[0]) && ($request->method === 'POST' || $class === RemoteRestoreController::class || in_array($action, ['settings', 'create', 'edit', 'versions'], true))) {
                $agent = $this->app->agents()->find($params[0]);
                $previous = ($params[1] ?? '') === 'replace' && isset($agent['reregistration_of'])
                    ? $this->app->agents()->find($agent['reregistration_of']) : null;
                if (!empty($agent['workspace_managed']) || !empty($previous['workspace_managed'])) {
                    return $view->render('agents/workspace-limited', ['section' => 'agents'], $this->app->lang()->get('workspace.title'), 403);
                }
            }
        }
        try {
            return $controller->$action(...$params);
        } catch (\DomainException $e) {
            if ($e->getMessage() !== 'workspace.denied') {
                throw $e;
            }
            return Response::text($lang->get('workspace.denied'), 403);
        }
    }

    /** The wall screen: the wall token and the integrations allow-list instead of a login, no session cookie. */
    private function tokenRoute(Request $request, string $class, string $action, string $access, array $params): Response
    {
        $lang = $this->app->lang();
        if (!Cidr::allows($request->ip, Cidr::fromStored($this->app->settings()->get('ip_allow_integrations')))) {
            return Response::text($lang->get('error.ip_not_allowed', ['ip' => $request->ip]), 403);
        }
        // New displays poll without a token in the URL. Keep existing bookmarked and live links working.
        $token = $action === 'live' ? $request->header('x-custos-token') : null;
        $token ??= is_string($request->query['token'] ?? null) ? $request->query['token'] : '';
        if (!$this->app->integrations()->tokenMatches('wall_token', $token)) {
            return Response::text($lang->get('wall.error.token'), 403);
        }
        $view = new View($this->app, $request, null);
        /** @var Controller $controller */
        $controller = new $class($this->app, $request, null, $view);
        return $controller->$action(...$params);
    }
}
