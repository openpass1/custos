<?php

// Template helpers. They work with the view being rendered (Custos\Http\Web\View::$current).

declare(strict_types=1);

use Custos\Domain\ApplicationTasks;
use Custos\Domain\Commands;
use Custos\Http\Web\View;

function e(mixed $value): string
{
    return htmlspecialchars((string) $value, ENT_QUOTES | ENT_SUBSTITUTE, 'UTF-8');
}

function t(string $key, array $params = []): string
{
    return View::$current === null ? $key : View::$current->app->lang()->get($key, $params);
}

function url(string $path, array $query = []): string
{
    return View::$current->url($path, $query);
}

function asset(string $file): string
{
    return View::$current->asset($file);
}

/** A restricted Linux executor accepts its ordinary controls only from the panel owner. */
function ordinary_controls(array $agent): bool
{
    $view = View::$current;
    return empty($agent['workspace_managed']) || ($agent['workspace'] !== null && $view !== null
        && !empty($view->session?->user()['workspace_owner'])
        && \Custos\Http\Web\Session::secureCookie($view->request, $view->app->config->url()));
}

function csrf_field(): string
{
    return '<input type="hidden" name="_csrf" value="' . e(View::$current->session->csrf()) . '">';
}

/** Bind application actions to the exact task snapshot displayed, including on a stale browser tab. */
function application_fields(?array $check): string
{
    return $check === null ? '' : '<input type="hidden" name="task_revision" value="' . (int) $check['task_revision'] . '">'
        . '<input type="hidden" name="plan_id" value="' . e($check['plan_id']) . '">';
}

function task_control_fields(string $action, array $task, ?array $check): string
{
    if ($action === 'run' && $check !== null) {
        return application_fields($check);
    }
    return in_array('task.' . $action, Commands::REVISION_CONTROLS, true)
        ? '<input type="hidden" name="base_revision" value="' . (int) $task['revision'] . '">' : '';
}

/** A known attempt can precede the first finish report. Leave the monitoring category unchanged. */
function task_status_label(array $task): string
{
    if ($task['status'] === 'never' && !empty($task['waiting_for_slot']) && empty($task['application_check']['last_attempt'])
        && empty($task['unreported']) && empty($task['last_run_id']) && empty($task['queued'])) {
        return t('schedule.await_first');
    }
    return t($task['status'] === 'never' && isset($task['application_check']['last_attempt'])
        ? 'application.no_report' : 'status.' . $task['status']);
}

/** The cached result outlives the report. Keep the rendered label when history expires. */
function last_run_link(array $task, string $labelHtml): string
{
    return empty($task['last_run_available']) ? $labelHtml
        : '<a href="' . e(url('/runs/' . $task['last_run_id'])) . '">' . $labelHtml . '</a>';
}

/** A heartbeat alone can identify the last attempt. Link to its details even if no run report was received. */
function application_attempt_link(array $task, array $attempt): string
{
    $status = $attempt['status'];
    $time = e(fmt_time($attempt['started_at']));
    $label = $task['last_run_id'] === $attempt['run_id'] && $task['last_run_status'] === $status
        ? last_run_link($task, $time)
        : '<a href="' . e(url('/agents/' . $task['agent_id'] . '/tasks/' . $task['id'])) . '#application">' . $time . '</a>';
    return $label . ' ' . badge($status === 'aborted' ? 'warning' : $status, t('status.' . $status));
}

/** A UTC time from the database shown in the site time zone. */
function fmt_time(?string $utc, bool $seconds = false): string
{
    if ($utc === null || $utc === '') {
        return '—';
    }
    $time = new DateTimeImmutable($utc, new DateTimeZone('UTC'));
    $zone = new DateTimeZone(View::$current->app->config->timezone());
    return $time->setTimezone($zone)->format(t($seconds ? 'format.datetime_seconds' : 'format.datetime'));
}

/** A day "Y-m-d" as the language writes a short date: "12.11", "11-12". */
function fmt_day(string $day): string
{
    return (new DateTimeImmutable($day))->format(t('format.day'));
}

function fmt_ago(?string $utc): string
{
    if ($utc === null || $utc === '') {
        return t('time.never');
    }
    $seconds = max(0, time() - (new DateTimeImmutable($utc, new DateTimeZone('UTC')))->getTimestamp());
    return match (true) {
        $seconds < 60 => t('time.just_now'),
        $seconds < 3600 => t('time.minutes_ago', ['n' => intdiv($seconds, 60)]),
        $seconds < 86400 => t('time.hours_ago', ['n' => intdiv($seconds, 3600)]),
        default => t('time.days_ago', ['n' => intdiv($seconds, 86400)]),
    };
}

function fmt_bytes(int|string|null $bytes): string
{
    if ($bytes === null || $bytes === '') {
        return '—';
    }
    $value = (float) $bytes;
    $units = ['unit.b', 'unit.kb', 'unit.mb', 'unit.gb', 'unit.tb'];
    $i = 0;
    while ($value >= 1024 && $i < count($units) - 1) {
        $value /= 1024;
        $i++;
    }
    $number = $i === 0 ? (string) (int) $value : number_format($value, $value < 10 ? 1 : 0, t('format.decimal'), '');
    return $number . ' ' . t($units[$i]);
}

function fmt_number(int|string|null $value): string
{
    return $value === null || $value === '' ? '—' : number_format((float) $value, 0, t('format.decimal'), t('format.thousands'));
}

function fmt_duration(int|string|null $seconds): string
{
    if ($seconds === null || $seconds === '') {
        return '—';
    }
    $seconds = (int) $seconds;
    if ($seconds < 60) {
        return t('duration.seconds', ['s' => $seconds]);
    }
    if ($seconds < 3600) {
        return t('duration.minutes', ['m' => intdiv($seconds, 60), 's' => $seconds % 60]);
    }
    return t('duration.hours', ['h' => intdiv($seconds, 3600), 'm' => intdiv($seconds % 3600, 60)]);
}

/** Colour of a status (6.6): red only for error and missed, yellow for warning and anomaly, blue while running. */
function status_class(string $status): string
{
    return match ($status) {
        'success', 'online', 'ok', 'done', 'sent' => 'ok',
        'warning', 'anomaly', 'space', 'snapshot' => 'warn',
        'error', 'failed', 'missed' => 'bad',
        'running', 'paused', 'pending', 'queued', 'delivered' => 'info',
        default => 'muted',
    };
}

/** Keep the release in the list and the original agent report in the disclosure and machine details. */
function os_summary(string $description): string
{
    $os = trim($description);
    if ($os === '') {
        return '—';
    }
    if (preg_match('/^(?:Microsoft )?(Windows (?:Server \d{4}(?: R2)?|11|10|8\.1|8|7))(?=\s|$)/i', $os, $m)) {
        return $m[1];
    }
    if (preg_match('/^(macOS \d+(?:\.\d+)*)(?=\s|$)/i', $os, $m)) {
        return $m[1];
    }
    $name = preg_replace('/^Linux:\s+|\s+\((?:x64|x86|arm64|arm)\)$/i', '', $os);
    if (preg_match('/^(Ubuntu(?: Server| Desktop)? \d+\.\d+)\b/i', $name, $m)) {
        return $m[1];
    }
    if (preg_match('/^Debian(?: GNU\/Linux)? (\d+)\b/i', $name, $m)) {
        return 'Debian ' . $m[1];
    }
    return mb_strlen($name) > 28 ? mb_substr($name, 0, 27) . '…' : $name;
}

/** The installed client, independent of the host OS. Standard Windows clients send an empty edition. */
function edition_label(array $agent): string
{
    $edition = \Custos\Domain\Agents::edition($agent['edition'] ?? null) ?: 'windows';
    if ($edition === 'linux' && isset($agent['linux_client'])) {
        $edition .= '_' . $agent['linux_client'];
    }
    return t('agent.edition.' . $edition);
}

function edition_badge(array $agent): string
{
    return badge('muted', edition_label($agent));
}

/** A coloured status label. Colours follow section 6.6. */
function badge(string $status, ?string $label = null): string
{
    $class = status_class($status);
    $lang = View::$current?->app->lang();
    $label ??= $lang !== null && $lang->has('status.' . $status) ? $lang->get('status.' . $status) : $status;
    // An icon says the state before the word is read; a run in progress gets a turning one (app.css), so a page that
    // shows one says it is alive.
    $iconName = match ($status) {
        'running' => 'running',
        'paused' => 'pause',
        'missed' => 'event-busy',
        'space' => 'hdd',
        'snapshot' => 'snapshot',
        'offline' => 'cloud-off',
        'disabled' => 'power-off',
        'queued', 'delivered' => 'pending',
        default => match ($class) {
            'ok' => 'ok-fill',
            'warn' => 'alert-fill',
            'bad' => 'error-fill',
            'info' => 'pending',
            default => null,
        },
    };
    $live = $status === 'running' ? ' badge-live' : '';
    return '<span class="badge badge-' . $class . $live . '">' . ($iconName === null ? '' : icon($iconName)) . e($label) . '</span>';
}

/**
 * A small ring that shows how far a run has got (the task list of a machine): the done part, a gap, the rest. The
 * parts are dashes of two circles with pathLength 100; app.js draws them with the same numbers (ringDashes) when the
 * value glides to a new one.
 */
function ring(float $percent): string
{
    $p = max(0.0, min(100.0, $percent));
    [$valueLength, $valueStart, $trackLength, $trackStart] = ring_dashes($p);
    $circle = fn(string $class, float $length, float $start, bool $shown): string => '<circle class="' . $class . '" cx="12" cy="12" r="9.5" pathLength="100"'
        . ' stroke-dasharray="' . round($length, 2) . ' 100" stroke-dashoffset="' . round(-$start, 2) . '"' . ($shown ? '' : ' visibility="hidden"') . '/>';
    return '<span class="ring" data-ring="' . round($p, 1) . '" aria-hidden="true"><svg viewBox="0 0 24 24">'
        . '<g transform="rotate(-90 12 12)" fill="none" stroke-width="3" stroke-linecap="round">'
        . $circle('ring-track', $trackLength, $trackStart, $trackLength > 0.5)
        . $circle('ring-value', $valueLength, $valueStart, $p > 0)
        . '</g></svg></span>';
}

/**
 * Dashes of ring(): [value length, value start, rest length, rest start] in hundredths of the circle. A round cap
 * adds half the stroke at each end of a dash, so a dash is shorter than the part it draws by one stroke width.
 *
 * @return array{float, float, float, float}
 */
function ring_dashes(float $p): array
{
    $circumference = 2 * M_PI * 9.5;
    $cap = 1.5 / $circumference * 100;   // half of the 3 px stroke
    $gap = 2.5 / $circumference * 100;   // the gap between the done part and the rest
    return [max(0.01, $p - 2 * $cap), $cap, 100 - $p - 2 * $gap - 2 * $cap, $p + $gap + $cap];
}

/** Short schedule text: "ежедневно 00:00", "еженедельно: вс 01:00", "каждые 15 мин". */
function schedule_label(mixed $schedule): string
{
    if (!is_array($schedule)) {
        return '—';
    }
    $times = implode(', ', array_map('strval', (array) ($schedule['times'] ?? [])));
    $weekdays = array_values(array_unique(array_filter((array) ($schedule['days_of_week'] ?? []),
        fn($d) => is_int($d) && $d >= 1 && $d <= 7)));
    sort($weekdays);
    $days = implode(', ', array_map(fn(int $d) => t('weekday.' . $d), $weekdays));
    $daysSuffix = $weekdays === [] || count($weekdays) === 7 ? '' : ' (' . $days . ')';
    switch ($schedule['type'] ?? '') {
        case 'daily':
            return t('schedule.daily', ['times' => $times]) . $daysSuffix;
        case 'weekly':
            return t('schedule.weekly', ['days' => $days, 'times' => $times]);
        case 'monthly':
            // The 31st is the last day of every month (a month without the chosen day runs on its last day).
            $monthDays = array_values(array_unique(array_map(
                fn($d) => $d === -1 || $d === 31 ? t('schedule.last_day') : (string) $d,
                (array) ($schedule['days_of_month'] ?? [])
            )));
            return t('schedule.monthly', ['days' => implode(', ', $monthDays), 'times' => $times]);
        case 'interval':
            return t('schedule.interval', ['minutes' => (int) ($schedule['interval_minutes'] ?? 0)]) . $daysSuffix;
        case 'manual':
            return t('schedule.manual');
        default:
            return (string) ($schedule['type'] ?? '—');
    }
}

/** Page links for lists: « 1 2 3 ». */
function pager(int $page, int $pages, string $path, array $query): string
{
    if ($pages <= 1) {
        return '';
    }
    $html = '<nav class="pager">';
    for ($i = max(1, $page - 5); $i <= min($pages, $page + 5); $i++) {
        $html .= $i === $page
            ? '<span class="current">' . $i . '</span>'
            : '<a href="' . e(url($path, ['page' => $i] + $query)) . '">' . $i . '</a>';
    }
    return $html . '</nav>';
}

/** A UTC time from the database in the agent's time zone: schedule slots read the same as the schedule. */
function fmt_local(?string $utc, string $timeZone): string
{
    return $utc === null || $utc === '' ? '—' : \Custos\Domain\Notifier::localTime($utc, $timeZone);
}

/** A unix time in the site time zone. */
function fmt_unix(?int $time): string
{
    return $time === null ? '—' : fmt_time(gmdate('Y-m-d H:i:s', $time));
}

/** Translate only the closed list of database run reasons, keeping ordinary client messages intact. */
function run_message(string $message): string
{
    $key = \Custos\Domain\WorkspaceDatabase::messageKey($message);
    return $key === null ? $message : t($key);
}

/** What a problem is about, in one line for the site. */
function problem_text(array $p): string
{
    if ($p['kind'] === 'space') {
        $days = (int) ($p['days_left'] ?? 0);
        return t($days === 0 ? 'problem.space.full' : 'problem.space', ['path' => (string) $p['message'], 'n' => $days]);
    }
    if ($p['kind'] === 'snapshot') {
        $s = \Custos\Domain\Snapshots::problem($p['message']);
        return t($s['state'] === 'overflowed' ? 'problem.snapshot.overflowed' : 'problem.snapshot.no_space',
            ['mount' => $s['mount'], 'group' => $s['group'] ?? '?']);
    }
    if ($p['kind'] === 'error') {
        $text = $p['message'] === null ? t('problem.error') : t('problem.error.message', ['message' => run_message($p['message'])]);
    } else {
        $time = fmt_local($p['first_slot_at'], (string) ($p['time_zone'] ?? 'UTC'));
        $text = t($p['slot_kind'] === 'interval' ? 'problem.missed.interval' : 'problem.missed', ['time' => $time]);
    }
    if ((int) $p['occurrences'] > 1) {
        $text .= ' ' . t($p['kind'] === 'error' ? 'problem.more.error' : 'problem.more.missed', ['n' => (int) $p['occurrences']]);
    }
    return $text;
}

/** What changed in an anomalous run: "files −60 %, size −58 %". */
function anomaly_text(?string $json): string
{
    $data = json_decode((string) $json, true);
    if (!is_array($data)) {
        return '';
    }
    $parts = [];
    foreach (['source_files' => 'anomaly.files', 'source_bytes' => 'anomaly.bytes'] as $field => $key) {
        if (isset($data[$field]['change_pct'])) {
            $pct = (int) $data[$field]['change_pct'];
            $parts[] = t($key, ['change' => ($pct > 0 ? '+' : '−') . abs($pct) . ' %']);
        }
    }
    return implode(', ', $parts);
}

/** Keep ordinary file paths intact. A legacy host or path may instead hold a URI with a secret. */
function summary_location(string $value, bool $host = false): string
{
    $uri = trim($value);
    if (strpbrk($uri, '@/?#') === false) {
        return $value;
    }
    $absolute = preg_match('~^[a-z][a-z0-9+.-]+://~i', $uri);
    if (!$absolute && !$host && !preg_match('~^//(?:[^/]*@|.*\?)~s', $uri)) {
        return $value;
    }
    $parts = parse_url($absolute ? $uri : '//' . ltrim($uri, '/'));
    if ($parts === false) {
        return '…';
    }
    if (!isset($parts['user']) && !isset($parts['query']) && !isset($parts['fragment'])
        && !preg_match('~/(?:install/linux/|bot\d+:)~i', $parts['path'] ?? '')) {
        return $value;
    }
    if (empty($parts['host'])) {
        return '…';
    }
    $scheme = !$host && isset($parts['scheme']) ? $parts['scheme'] . '://' : '';
    return $scheme . $parts['host'] . (isset($parts['port']) ? ':' . $parts['port'] : '') . '/…';
}

/** A destination of a task in a few words: a path, "USB «LABEL» \\path", "sftp://host/path", "s3://bucket". */
function destination_label(array $d): string
{
    $kind = (string) ($d['kind'] ?? '');
    $path = summary_location((string) ($d['path'] ?? ''));
    return match ($kind) {
        'local', 'unc' => $path,
        'usb' => trim('USB «' . ($d['usb_label'] ?? '') . '» ' . $path),
        's3' => 's3://' . summary_location((string) ($d['bucket'] ?? ''), true) . ($path !== '' ? '/' . ltrim($path, '/') : ''),
        default => $kind . '://' . summary_location((string) ($d['host'] ?? ''), true) . ($path !== '' ? '/' . ltrim($path, '/') : ''),
    };
}

/** Compact description for lists which already show the schedule and last run. */
function task_route(array $task, ?array $applicationCheck = null): string
{
    if (isset($task['workspace_database'])) {
        return t('workspace.db_task');
    }
    if (isset($task['workspace_helper'])) {
        return t('workspace.tasks');
    }
    if (isset($task['application'])) {
        $app = $task['application'];
        $label = match (true) {
            !ApplicationTasks::supported($app) => t('application.title'),
            $app['version'] === ApplicationTasks::PROFILE_VERSION => $app['kind'] . ' · ' . t('application.capture.' . $app['capture']),
            default => t('application.' . $app['kind']),
        };
        return $label . ' · ' . t('application.readiness.' . ($applicationCheck['readiness'] ?? 'unknown'));
    }
    $sources = array_map(fn($s) => summary_location((string) ($s['path'] ?? '')), array_filter((array) ($task['sources'] ?? []), 'is_array'));
    $destinations = array_map('destination_label', array_filter((array) ($task['destinations'] ?? []), 'is_array'));
    $type = (string) ($task['backup_type'] ?? '');
    $head = t('summary.type.' . $type);
    if ($type === 'mirror' && ($task['mirror_mode'] ?? null) !== null) {
        $head .= ' (' . t('summary.mirror.' . $task['mirror_mode']) . ')';
    }
    $databases = db_servers_label($task);
    if ($databases !== '') {
        $sources[] = t('summary.databases', ['servers' => $databases]);
    }
    return trim($head . ' ' . implode(', ', $sources) . ($destinations === [] ? '' : ' → ' . implode(', ', $destinations)));
}

/** Full description for task details, history and the list tooltip. */
function task_summary(array $task, ?array $applicationCheck = null, ?array $agent = null, bool $includeRetention = true): string
{
    $route = task_route($task, $applicationCheck);
    if (isset($task['application']) || isset($task['workspace_helper']) || isset($task['workspace_database'])) {
        return $route;
    }
    $parts = [$route];
    $parts[] = schedule_label($task['schedule'] ?? null);

    $archive = (array) ($task['archive'] ?? []);
    $format = (string) ($archive['format'] ?? 'none');
    if ($format === 'none') {
        $parts[] = t('summary.no_compression');
    } else {
        $text = t('summary.archive', ['format' => $format, 'level' => (int) ($archive['level'] ?? 5)]);
        if (!empty($archive['encrypt'])) {
            $text .= ', ' . t(!empty($archive['encrypt_names']) ? 'summary.encrypted_names' : 'summary.encrypted');
        }
        if ((int) ($archive['split_mb'] ?? 0) > 0) {
            $text .= ', ' . t('summary.split', ['mb' => (int) $archive['split_mb']]);
        }
        $parts[] = $text;
    }

    if ($includeRetention) {
        [$rule, $params] = \Custos\Domain\TaskRetention::describe($task);
        $parts[] = t($rule, $params);
    }
    if (!empty($task['vss']['enabled'])) {
        $parts[] = t(match ($agent['edition'] ?? null) {
            \Custos\Domain\Agents::LINUX => 'task_form.fold.vss_linux',
            \Custos\Domain\Agents::MACOS => 'task_form.fold.vss_mac',
            default => 'task_form.fold.vss',
        });
    }
    $pre = count((array) ($task['events']['pre'] ?? []));
    $post = count((array) ($task['events']['post'] ?? []));
    if ($pre + $post > 0) {
        $parts[] = t('summary.events', ['pre' => $pre, 'post' => $post]);
    }
    $after = (string) ($task['events']['after'] ?? 'none');
    if ($after !== 'none') {
        $parts[] = t('summary.after.' . $after);
    }
    if (isset($task['enabled']) && $task['enabled'] === false) {
        $parts[] = t('summary.disabled');
    }
    return implode(' · ', array_filter($parts, fn($p) => $p !== ''));
}

/** The space forecast of a destination (section 11): "≈ 40 дн. до заполнения", "место не убывает". */
function forecast_text(?array $f): string
{
    return match ($f['state'] ?? 'unknown') {
        'filling' => (int) $f['days_left'] === 0 ? t('forecast.full') : t('forecast.days', ['n' => (int) $f['days_left']]),
        'steady' => t('forecast.steady'),
        default => t('forecast.unknown'),
    };
}

/**
 * The id of one destination in the storage block of the machine page, so a link can bring it into view: the dashboard
 * tile "Least free space" ends its link with it.
 */
function storage_anchor(array $storage): string
{
    return 'storage-' . $storage['task_id'] . '-' . $storage['destination_id'];
}

/** Keep an engine from a newer client readable even before the site has a name for it. */
function db_engine_label(string $engine): string
{
    $key = 'db.engine.' . $engine;
    $name = t($key);
    return $name === $key ? $engine : $name;
}

/** Source names only. A server-side staging directory is neither the source nor a backup destination. */
function db_servers_label(array $task): string
{
    $parts = [];
    foreach ((array) ($task['db_servers'] ?? []) as $server) {
        if (!is_array($server)) {
            continue;
        }
        $engine = is_string($server['engine'] ?? null) ? $server['engine'] : '';
        $name = db_engine_label($engine);
        $path = is_string($server['database_path'] ?? null) ? summary_location($server['database_path']) : '';
        if ($engine === 'sqlite') {
            $parts[] = trim($name . ' ' . $path);
            continue;
        }
        $host = is_string($server['host'] ?? null) ? $server['host'] : '';
        // A host field should never contain a connection URI with embedded credentials.
        if (strpbrk($host, '@?#') !== false || str_contains($host, '://')) {
            $host = '…';
        }
        if (isset($server['port'])) {
            $host = (filter_var($host, FILTER_VALIDATE_IP, FILTER_FLAG_IPV6) ? "[$host]" : $host) . ':' . (int) $server['port'];
        }
        if ($engine === 'oracle' && is_string($server['service_name'] ?? null) && $server['service_name'] !== '') {
            $host .= '/' . $server['service_name'];
        }
        if ($engine === 'firebird') {
            $which = $path;
        } else {
            $all = !empty($server['all_databases']);
            $list = $server[$all ? 'exclude' : 'include'] ?? [];
            $names = implode(', ', array_filter((array) $list, 'is_string'));
            if ($all) {
                $which = t($engine === 'oracle' ? 'db.all_schemas' : 'db.all');
                if ($names !== '') {
                    $which .= t('db.except', ['names' => $names]);
                }
            } else {
                $which = $engine === 'oracle' && $names !== '' ? t('db.schemas', ['names' => $names]) : $names;
            }
        }
        $parts[] = trim($name . ' ' . $host) . ($which === '' ? '' : ' (' . $which . ')');
    }
    return implode(', ', $parts);
}

/** A notice of the bell (7.7) as text. */
function notice_text(array $n): string
{
    $params = json_decode((string) $n['params'], true) ?: [];
    if (isset($params['kind'])) {
        $params['kind'] = t('command.' . $params['kind']) === 'command.' . $params['kind'] ? $params['kind'] : t('command.' . $params['kind']);
    }
    if (isset($params['status'])) {
        $params['status'] = t('status.' . $params['status']);
    }
    $params['machine'] = ($n['hostname'] ?? null) === null ? '' : \Custos\Domain\Agents::name($n);
    return t('notice.' . $n['kind'], $params);
}

/** A message whose parameters may be messages too: ['key' => …, 'params' => […]] (errors of the task editor). */
function t_msg(array $message): string
{
    $params = [];
    foreach ((array) ($message['params'] ?? []) as $name => $value) {
        $params[$name] = is_array($value) && isset($value['key']) ? t_msg($value) : $value;
    }
    return t((string) $message['key'], $params);
}

/** An account in a few words: "OFFICE\backup1 (Windows)", "пароль архива". */
function account_label(array $c): string
{
    $kind = (string) ($c['kind'] ?? '');
    if ($kind === 'archive_password') {
        return t('credential.kind.archive_password');
    }
    $name = \Custos\Domain\Templates::accountName($c);
    return ($name === '' ? '—' : $name) . ' (' . t('credential.kind.' . $kind) . ')';
}

/** "checked" for a checkbox or radio button. */
function checked(bool $on): string
{
    return $on ? ' checked' : '';
}

/** "selected" for an option. */
function selected(mixed $value, mixed $current): string
{
    return (string) $value === (string) $current ? ' selected' : '';
}

/**
 * One of the site's icons: Material Symbols Rounded in public/assets/icons.svg (tools/make-icons.py), a file the browser
 * keeps. It is decoration: the word next to it says what it means. "name-fill" is the filled form where there is one.
 */
function icon(string $name, string $class = ''): string
{
    $sprite = View::$current !== null ? asset('icons.svg') : '/assets/icons.svg';
    return '<svg class="icon' . ($class === '' ? '' : ' ' . e($class)) . '" aria-hidden="true" focusable="false"><use href="'
        . e($sprite) . '#i-' . e($name) . '"/></svg>';
}
