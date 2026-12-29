<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Domain\Agents;
use Custos\Domain\ApplicationTasks;
use Custos\Domain\Reports;
use Custos\Domain\RunDay;
use Custos\Domain\ServiceSettings;
use Custos\Domain\StorageLocation;
use Custos\Http\Response;
use Custos\Http\Web\Controller;
use Custos\Http\Web\Session;
use Custos\Infra\Time;

/** Run history, run page and run logs (section 7.4). */
final class RunsController extends Controller
{
    public const PER_PAGE = 50;
    /** The CSV export stops at this many runs (newest first); a narrower filter gives the rest. */
    public const EXPORT_MAX = 100000;
    /** The log page shows at most this much unpacked text; the full log can be downloaded. */
    public const LOG_VIEW_BYTES = 16 * 1024 * 1024;
    /** The run list and a run page that can still change refresh their live parts this often (seconds). */
    public const REFRESH_S = 15;
    /** The "last N hours" filter goes back at most a year. */
    public const MAX_HOURS = 8760;

    public function index(): Response
    {
        [$filter, $where, $params, $from, $to] = $this->filter();
        $sqlWhere = $where === [] ? '' : 'WHERE ' . implode(' AND ', $where);
        $db = $this->app->db();
        $sums = $db->one("SELECT COUNT(*) AS n, COALESCE(SUM(r.bytes_written), 0) AS written FROM runs r $sqlWhere", $params);
        $total = (int) $sums['n'];
        $page = $this->page();
        $runs = $db->all(
            "SELECT r.*, t.name AS task_name, a.hostname, a.display_name, a.running, a.last_heartbeat_at
             FROM runs r
             JOIN agents a ON a.id = r.agent_id
             LEFT JOIN tasks t ON t.agent_id = r.agent_id AND t.id = r.task_id
             $sqlWhere
             ORDER BY r.started_at DESC, r.id
             LIMIT ? OFFSET ?",
            [...$params, self::PER_PAGE, ($page - 1) * self::PER_PAGE]
        );
        $day = null;
        if ($from !== null && $to !== null && $filter['from'] === $filter['to'] && $filter['hours'] === '') {
            $day = new RunDay($db, $from, $to, $filter, (int) $this->query('slots_page'), self::PER_PAGE);
        }
        $task = $filter['agent'] !== '' && $filter['task'] !== ''
            ? $this->app->tasks()->find(strtolower($filter['agent']), strtolower($filter['task']))
            : null;
        [$scope, $groups] = RunDay::machineScope($filter);
        $groupName = match ($filter['fleet_group']) {
            '' => null,
            'none' => $this->t('groups.none'),
            default => $this->app->groups()->find((int) $filter['fleet_group'])['name'] ?? '#' . $filter['fleet_group'],
        };
        return $this->render('runs/index', [
            'section' => 'runs',
            'runs' => $this->withStatus($runs),
            'day' => $day,
            'zone' => $this->app->config->timezone(),
            'filter' => $filter,
            'task' => $task,
            'groupName' => $groupName,
            'agents' => $db->all('SELECT id, hostname, display_name FROM agents a'
                . ($scope === '' ? '' : ' WHERE ' . $scope) . ' ORDER BY COALESCE(display_name, hostname)', $groups),
            'page' => $page,
            'pages' => max(1, (int) ceil($total / self::PER_PAGE)),
            'total' => $total,
            'written' => (int) $sums['written'],
            'live' => self::REFRESH_S,
        ], $this->t('runs.title'));
    }

    /** A.4 can explain an unfinished A.5 start. Keep its missing report visible and never infer an abort from silence. */
    private function withStatus(array $runs): array
    {
        $now = time();
        $unfinished = [];
        foreach ($runs as $i => $run) {
            $status = $this->app->monitor()->runStatus($run, $run, $now);
            $runs[$i]['display_status'] = $status;
            if ($status === 'no_finish') {
                $unfinished[$run['id']] = $i;
            }
        }
        if ($unfinished === []) {
            return $runs;
        }
        $ids = implode(',', array_fill(0, count($unfinished), '?'));
        // Fetch only this task's check. A full heartbeat can contain up to 128 tasks, each with 32 destinations.
        foreach ($this->app->db()->all(
            "SELECT r.id AS run_id, t.agent_id, t.id, t.revision, t.data, a.status, a.edition, a.application_version,
                    JSON_EXTRACT(a.application_checks, CONCAT('$.\"', t.id, '\"')) AS task_check
             FROM runs r JOIN tasks t ON t.agent_id = r.agent_id AND t.id = r.task_id AND t.revision = r.task_revision
             JOIN agents a ON a.id = r.agent_id
             WHERE r.id IN ($ids) AND r.status = 'running' AND t.deleted = 0 AND a.application_version = 1
                AND a.application_checks IS NOT NULL",
            array_keys($unfinished)
        ) as $row) {
            $agent = ['id' => $row['agent_id'], 'application_checks' => [$row['id'] => json_decode((string) $row['task_check'], true)]] + $row;
            $attempt = ApplicationTasks::check($agent, $row)['last_attempt'] ?? null;
            if (($attempt['status'] ?? null) === 'aborted' && ($attempt['run_id'] ?? null) === $row['run_id']) {
                $runs[$unfinished[$row['run_id']]]['interrupted'] = true;
            }
        }
        return $runs;
    }

    /**
     * The run history with the filters of the page as CSV (section 11): UTF-8 with a BOM and ";" between fields, so
     * that Excel with Russian settings opens it as it is. Times are in the site time zone.
     */
    public function export(): Response
    {
        [$filter, $where, $params] = $this->filter();
        $sqlWhere = $where === [] ? '' : 'WHERE ' . implode(' AND ', $where);
        $rows = $this->app->db()->all(
            "SELECT r.*, t.name AS task_name, a.hostname, a.display_name, a.running, a.last_heartbeat_at
             FROM runs r
             JOIN agents a ON a.id = r.agent_id
             LEFT JOIN tasks t ON t.agent_id = r.agent_id AND t.id = r.task_id
             $sqlWhere
             ORDER BY r.started_at DESC, r.id
             LIMIT " . self::EXPORT_MAX,
            $params
        );
        // anomaly_text() and the other helpers speak through the current view.
        \Custos\Http\Web\View::$current = $this->view;
        $columns = ['machine', 'task', 'started', 'finished', 'duration_s', 'status', 'type', 'trigger', 'scheduled_for',
                    'source_files', 'source_bytes', 'files_processed', 'bytes_written', 'errors', 'warnings', 'anomaly', 'error_message', 'run_id'];
        $out = fopen('php://temp', 'w+');
        fwrite($out, "\xEF\xBB\xBF");
        self::csvLine($out, array_map(fn($c) => $this->t('csv.' . $c), $columns));
        $local = fn(?string $utc) => $utc === null ? '' : (new \DateTimeImmutable($utc, new \DateTimeZone('UTC')))
            ->setTimezone(new \DateTimeZone($this->app->config->timezone()))->format('Y-m-d H:i:s');
        $now = time();
        foreach ($rows as $r) {
            self::csvLine($out, [
                self::csvText(Agents::name($r)),
                self::csvText((string) ($r['task_name'] ?? '')),
                $local($r['started_at']),
                $local($r['finished_at']),
                (string) ($r['duration_s'] ?? ''),
                self::csvText($this->t('status.' . $this->app->monitor()->runStatus($r, $r, $now))),
                $r['backup_type'] === null ? '' : self::csvText($this->t('backup.' . $r['backup_type'])),
                $r['trigger_type'] === null ? '' : self::csvText($this->t('trigger.' . $r['trigger_type'])),
                $local($r['scheduled_for']),
                (string) ($r['source_files'] ?? ''),
                (string) ($r['source_bytes'] ?? ''),
                (string) ($r['files_processed'] ?? ''),
                (string) ($r['bytes_written'] ?? ''),
                (string) ($r['errors'] ?? ''),
                (string) ($r['warnings'] ?? ''),
                $r['anomaly'] === null ? '' : self::csvText(anomaly_text($r['anomaly'])),
                self::csvText(run_message((string) ($r['error_message'] ?? ''))),
                $r['id'],
            ]);
        }
        rewind($out);
        $csv = (string) stream_get_contents($out);
        fclose($out);
        $name = 'custos-runs-' . (new \DateTimeImmutable('now', new \DateTimeZone($this->app->config->timezone())))->format('Y-m-d') . '.csv';
        return new Response(200, $csv, [
            'Content-Type' => 'text/csv; charset=utf-8',
            'Content-Disposition' => 'attachment; filename="' . $name . '"',
        ]);
    }

    /** One CSV line with ";" between fields and CRLF at the end, as Excel writes it. */
    private static function csvLine($out, array $fields): void
    {
        fputcsv($out, $fields, ';', '"', '', "\r\n");
    }

    /**
     * Text that came from agents or users: a leading = + - @ would make a spreadsheet run it as a formula, so it gets
     * a leading apostrophe, which Excel hides.
     */
    public static function csvText(string $value): string
    {
        return $value !== '' && in_array($value[0], ['=', '+', '-', '@', "\t", "\r"], true) ? "'" . $value : $value;
    }

    /**
     * Filters of the run history from the query string.
     *
     * @return array{array<string, string>, list<string>, list<mixed>, ?string, ?string} filter, conditions, parameters, UTC bounds
     */
    private function filter(): array
    {
        $filter = [
            'agent' => $this->query('agent'),
            'task' => $this->query('task'),
            'status' => $this->query('status'),
            'from' => $this->query('from'),
            'to' => $this->query('to'),
            'hours' => $this->query('hours'),
            'fleet' => $this->query('fleet') === '1' ? '1' : '',
        ];
        $group = $filter['fleet'] === '1' ? $this->query('fleet_group') : '';
        $filter['fleet_group'] = $group === '' || $group === 'none' || ctype_digit($group) ? $group : '0';
        $where = [];
        [$scope, $params] = RunDay::machineScope($filter);
        if ($scope !== '') {
            $where[] = "EXISTS (SELECT 1 FROM agents a WHERE a.id = r.agent_id AND $scope)";
        }
        if ($filter['agent'] !== '') {
            $where[] = 'r.agent_id = ?';
            $params[] = strtolower($filter['agent']);
        }
        if ($filter['task'] !== '') {
            $where[] = 'r.task_id = ?';
            $params[] = strtolower($filter['task']);
        }
        if (in_array($filter['status'], ['running', 'no_finish'], true)) {
            // The totals query has no agent join. Use the same heartbeat and run identity as Monitor::runStatus.
            $negate = $filter['status'] === 'no_finish' ? 'NOT ' : '';
            $where[] = "r.status = 'running' AND $negate EXISTS (
                SELECT 1 FROM agents live WHERE live.id = r.agent_id AND live.last_heartbeat_at >= ?
                    AND JSON_UNQUOTE(JSON_EXTRACT(live.running, '$.task_id')) = r.task_id
                    AND JSON_UNQUOTE(JSON_EXTRACT(live.running, '$.run_id')) = r.id)";
            $params[] = Time::db(time() - $this->app->monitor()->freshSeconds());
        } elseif (in_array($filter['status'], Reports::FINAL_STATUSES, true)) {
            $where[] = 'r.status = ?';
            $params[] = $filter['status'];
        }
        if (($from = $this->dateToUtc($filter['from'])) !== null) {
            $where[] = 'r.started_at >= ?';
            $params[] = $from;
        }
        if (($to = $this->dateToUtc($filter['to'], true)) !== null) {
            $where[] = 'r.started_at < ?';
            $params[] = $to;
        }
        // The last N hours (the dashboard tile "Written in a day" opens ?hours=24): runs that finished in that time,
        // the same ones the tile sums up, and runs that started in it and still go on.
        $hours = ctype_digit($filter['hours']) ? (int) $filter['hours'] : 0;
        if ($hours >= 1 && $hours <= self::MAX_HOURS) {
            $since = Time::db(time() - $hours * 3600);
            $where[] = '(r.finished_at >= ? OR (r.finished_at IS NULL AND r.started_at >= ?))';
            array_push($params, $since, $since);
        } else {
            $filter['hours'] = '';
        }
        return [$filter, $where, $params, $from, $to];
    }

    public function show(string $id): Response
    {
        $run = $this->find($id);
        if ($run === null) {
            return $this->notFound();
        }
        $db = $this->app->db();
        $definition = json_decode((string) $run['task_data'], true) ?? [];
        [$run] = $this->withStatus([$run]);
        $destinations = $db->all('SELECT * FROM run_destinations WHERE run_id = ? ORDER BY set_name', [$run['id']]);
        // Legacy agents can omit the result of a destination. Compare only to this run's known revision.
        if ($run['finished_at'] !== null && !$run['private_log']) {
            $reported = array_column($destinations, 'destination_id');
            foreach (array_column($definition['destinations'] ?? [], 'id') as $destination) {
                if (is_string($destination) && !in_array(strtolower($destination), $reported, true)) {
                    $destinations[] = ['destination_id' => strtolower($destination), 'status' => null, 'bytes' => null];
                }
            }
        }
        $log = $db->one('SELECT LENGTH(log_gz) AS size, source, received_at FROM run_logs WHERE run_id = ?', [$run['id']]);
        return $this->render('runs/show', [
            'section' => 'runs',
            'run' => $run,
            'destinations' => $destinations,
            'destinationInfo' => $this->destinationInfo($definition),
            'localRestore' => $run['current_task'] && ApplicationTasks::hasLocalRestoreGuide($definition),
            'log' => $log,
            'logDays' => ServiceSettings::values($run)['log_retention_days'] ?? null,
            'panelDays' => $this->app->settings()->int('log_days'),
            'verify' => json_decode((string) $run['verify'], true),
            'retention' => json_decode((string) $run['retention'], true),
            'dumps' => array_values(array_filter((array) json_decode((string) $run['db_dumps'], true), 'is_array')),
            'logRequest' => $db->one(
                "SELECT status, created_at, result_message FROM commands WHERE agent_id = ? AND kind = 'log.fetch' AND payload LIKE ?
                 ORDER BY created_at DESC LIMIT 1",
                [$run['agent_id'], '%' . $run['id'] . '%']
            ),
            // A finished run with its log does not change any more.
            'live' => $run['finished_at'] === null || (!$run['private_log'] && $log === null) ? self::REFRESH_S : 0,
        ], $this->runTitle($run));
    }

    public function log(string $id): Response
    {
        $run = $this->find($id);
        $gz = $run === null || $run['private_log'] ? null : $this->app->db()->value('SELECT log_gz FROM run_logs WHERE run_id = ?', [$run['id']]);
        if ($gz === null) {
            return $this->notFound();
        }
        [$text, $truncated] = self::inflate($gz, self::LOG_VIEW_BYTES);
        return $this->render('runs/log', [
            'section' => 'runs',
            'run' => $run,
            'text' => $text,
            'truncated' => $truncated,
        ], $this->t('runs.log.title') . ' · ' . $this->runTitle($run));
    }

    public function download(string $id): Response
    {
        $run = $this->find($id);
        $gz = $run === null || $run['private_log'] ? null : $this->app->db()->value('SELECT log_gz FROM run_logs WHERE run_id = ?', [$run['id']]);
        if ($gz === null) {
            return $this->notFound();
        }
        return new Response(200, $gz, [
            'Content-Type' => 'application/gzip',
            'Content-Disposition' => 'attachment; filename="custos-run-' . $run['id'] . '.log.gz"',
        ]);
    }

    /** "Ask the agent for the log" (7.4): log.fetch for a run whose full log the server does not have. */
    public function fetchLog(string $id): Response
    {
        $run = $this->find($id);
        if ($run === null) {
            return $this->notFound();
        }
        if ($run['restricted_log']) {
            return Response::text($this->t('workspace.denied'), 403);
        }
        $agent = $this->app->agents()->find($run['agent_id']);
        if ($run['private_log']) {
            $this->session->flash('error', $this->t('run.log.local'));
        } elseif ($run['finished_at'] === null) {
            $this->session->flash('error', $this->t('agent_settings.log.running'));
        } elseif ($agent['status'] !== 'approved') {
            $this->session->flash('error', $this->t('commands.error.not_approved'));
        } else {
            $this->app->commands()->queue($agent['id'], 'log.fetch', ['run_id' => $run['id']], $this->user());
            $this->audit('command', 'agent', $agent['id'], ['name' => Agents::name($agent), 'command' => 'log.fetch', 'task' => $run['task_name']]);
            $this->session->flash('info', $this->t('run.log.requested'));
        }
        return $this->redirect('/runs/' . $run['id']);
    }

    private function find(string $id): ?array
    {
        $run = $this->app->db()->one(
            'SELECT r.*, t.name AS task_name,
                    (r.task_revision = t.revision AND t.deleted = 0) AS current_task,
                    CASE WHEN r.task_revision = t.revision THEN t.data ELSE v.data END AS task_data,
                    a.hostname, a.display_name, a.edition, a.settings, a.workspace_managed, a.workspace, a.status AS agent_status,
                    a.running, a.last_heartbeat_at
             FROM runs r
             JOIN agents a ON a.id = r.agent_id
             LEFT JOIN tasks t ON t.agent_id = r.agent_id AND t.id = r.task_id
             LEFT JOIN task_versions v ON v.agent_id = r.agent_id AND v.task_id = r.task_id AND v.revision = r.task_revision
             WHERE r.id = ?',
            [strtolower($id)]
        );
        if ($run !== null) {
            $run['restricted_log'] = $run['workspace_managed'] && (empty($this->user()['workspace_owner'])
                || !Session::secureCookie($this->request, $this->app->config->url()));
            $run['private_log'] = $run['restricted_log'] || ($run['task_data'] === null
                ? ApplicationTasks::privateRun($this->app->db(), $run['agent_id'], $run['id'])
                : ApplicationTasks::protectedTask(['data' => $run['task_data']]));
        }
        return $run;
    }

    private function runTitle(array $run): string
    {
        return ($run['task_name'] ?? $this->t('runs.unknown_task')) . ' · ' . Agents::name($run);
    }

    /** Destination paths from the task definition, by destination id. */
    private function destinationInfo(array $task): array
    {
        $info = [];
        foreach ((array) ($task['destinations'] ?? []) as $d) {
            // Protected application destinations carry only the ID shown on the task page.
            if (is_array($d) && isset($d['id']) && ($caption = StorageLocation::runCaption($d)) !== '') {
                $info[strtolower((string) $d['id'])] = $caption;
            }
        }
        return $info;
    }

    /** @return array{0: string, 1: bool} text and whether it was cut at $limit bytes */
    private static function inflate(string $gz, int $limit): array
    {
        $context = inflate_init(ZLIB_ENCODING_GZIP);
        $text = '';
        foreach (str_split($gz, 65536) as $chunk) {
            $part = @inflate_add($context, $chunk, ZLIB_SYNC_FLUSH);
            if ($part === false) {
                break;
            }
            $text .= $part;
            if (strlen($text) > $limit) {
                return [mb_strcut($text, 0, $limit), true];
            }
        }
        return [$text, false];
    }
}
