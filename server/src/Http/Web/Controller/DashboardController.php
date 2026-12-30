<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\DashboardFleet;
use Custos\Domain\Packages;
use Custos\Domain\StorageAnalytics;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use Custos\Infra\Time;

/** The dashboard polls for changes every 15 seconds. */
final class DashboardController extends Controller
{
    public const REFRESH_S = 15;
    /** The dashboard warns when cron has not run for this long (it would stop the checks for missed runs). */
    public const CRON_LATE_S = 300;
    /** Parts of the page that are refreshed, in templates/dashboard/_{name}.php */
    private const PARTS = ['summary', 'attention', 'running', 'notices', 'versions'];

    public function index(): Response
    {
        $now = time();
        $conflict = (new StorageAnalytics($this->app->db(), $now))->nextConflict($now + 86400);
        if ($conflict !== null) {
            $local = (new \DateTimeImmutable('@' . $conflict['time']))->setTimezone(new \DateTimeZone($this->app->config->timezone()));
            [$from] = StoragePlanningController::window($this->app);
            $conflict['date'] = ($local->format('H:i') < $from ? $local->modify('-1 day') : $local)->format('Y-m-d');
        }
        $user = $this->user();
        return $this->render('dashboard/index', [
            'section' => 'dashboard',
            // localStorage already separates origins. Also separate mounts and accounts across sign-ins.
            'historyScope' => substr(hash('sha256', $this->request->basePath . "\0" . $user['id'] . "\0" . $user['created_at']), 0, 24),
            'parts' => $this->parts(),
            'refresh' => self::REFRESH_S,
            'storageConflict' => $conflict,
        ], $this->t('dashboard.title'));
    }

    public function live(): Response
    {
        $bell = $this->app->notices()->bell();
        return Response::json(200, [
            'version' => \Custos\App::VERSION,
            'parts' => $this->parts($this->request->header('X-Custos-Fleet'), $bell['count']),
            'bell' => $bell['count'], 'bellError' => $bell['error'],
            'counts' => $this->app->navCounts((int) $this->user()['id']),
        ]);
    }

    /** @return array<string, string> rendered blocks */
    private function parts(?string $seen = null, ?int $unread = null): array
    {
        $app = $this->app;
        $db = $app->db();
        $now = time();
        $board = $app->board(null, $now);
        $cronLast = $app->settings()->get('cron_last_run');
        $vars = [
            'summary' => $board->summary(),
            'running' => $board->running($db),
            'cronLate' => $cronLast === '' || Time::unix($cronLast) < $now - self::CRON_LATE_S,
            'cronLast' => $cronLast === '' ? null : $cronLast,
            'written' => (int) $db->value(
                'SELECT COALESCE(SUM(bytes_written), 0) FROM runs WHERE finished_at >= ?',
                [Time::db($now - 86400)]
            ),
            'storage' => $app->storage()->summary(),
            'notices' => $app->notices()->latest(5, 0, true),
            // Each edition of the program is compared with its own current version; 7-Zip only on the standard one,
            // the only one the site updates it on.
            'versions' => self::distribution($db->all(
                "SELECT agent_version AS version, edition, linux_client, COUNT(*) AS n FROM agents
                 WHERE status = 'approved' GROUP BY agent_version, edition, linux_client"
            )),
            'sevenZipVersions' => self::distribution($db->all(
                "SELECT sevenzip_version AS version, COUNT(*) AS n FROM agents
                 WHERE status = 'approved' AND sevenzip_version IS NOT NULL AND edition = ''
                 GROUP BY sevenzip_version"
            )),
            'currentPackages' => array_combine(Packages::PROGRAM_KINDS, array_map($app->packages()->current(...), Packages::PROGRAM_KINDS)),
            'latestSevenZip' => $app->updateWatch()->latestSevenZip()['version'] ?? null,
            'unread' => $unread ?? $app->notices()->unreadCount(),
        ];
        $fleet = new DashboardFleet($board);
        $vars['issues'] = $fleet->urgent();
        $zone = $app->config->timezone();
        // Keep the 30-day scan off the normal poll path. Backfilled history and retention changes
        // get a fresh scan within five minutes even if the latest run of each task stays the same.
        $revision = hash('sha256', serialize([
            $fleet->machines, $app->lang()->code, $zone, intdiv($now, 300),
            $vars['cronLate'] ? $vars['cronLast'] ?? 'never' : null,
        ]));
        $parts = [];
        foreach (self::PARTS as $name) {
            if ($name === 'attention') {
                if ($seen === $revision) {
                    continue;
                }
                $vars['fleet'] = $fleet;
                $vars['revision'] = $revision;
                $vars['heatmap'] = $app->analytics()->heatmap($now, $zone);
                $vars['groupTotals'] = $fleet->totals($vars['heatmap']);
            }
            $parts[$name] = $this->view->partial('dashboard/_' . $name, $vars);
        }
        return $parts;
    }

    /** Versions with their number of machines, newest first. */
    private static function distribution(array $rows): array
    {
        usort($rows, fn($a, $b) => version_compare((string) $b['version'], (string) $a['version'])
            ?: strcmp($a['edition'] ?? '', $b['edition'] ?? '')
            ?: strcmp($a['linux_client'] ?? '', $b['linux_client'] ?? ''));
        return $rows;
    }
}
