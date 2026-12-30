# CUSTOS Control Panel

Use the panel to manage and monitor CUSTOS backup agents. On GitHub, look for **CUSTOS Control Panel**
for version 2.0 and later or **CUSTOS Monitor** for version 1.x.

The panel runs on PHP 8.3+ without a framework, MariaDB 10.11+ (or MySQL 8.0+) and nginx with PHP-FPM.
See `docs/CUSTOS-monitor.md` for the specification and `docs/protocol.md` for the agent protocol.
For CloudPanel or plain nginx, see [INSTALL.md](INSTALL.md) (Russian) or [INSTALL.en.md](INSTALL.en.md) (English).
On Windows 10 or 11 x64, use the [offline CUSTOS Control Panel installer](https://github.com/openpass1/custos/blob/main/packaging/windows-monitor/README.md).
For the Optimization calendar, schedule planner and backup verification, see the [operator guide](INSTALL.en.md#shared-storage-load).

Open the task editor to configure path shortening for supported plain file backups. The task page shows the current
path check once the agent reports it, including unresolved conflicts and incomplete checks. CUSTOS Monitor 1.5.4 can set
shortening on clients starting with 1.7.2. Path check reports require client 1.7.3 or Windows Legacy 1.1.3.

An agent can send the optional integer `task_revision` on each destination in `agent/inventory`. The panel ignores
entries for a different revision or a removed destination, keeping entries for other tasks in the same report.
Older agents still work. For local folders and UNC shares their reported path also protects against a delayed
inventory after a move. Other stores report a display label, so detecting a delayed report reliably needs the
revision. After upgrading the panel, refresh inventory to bind existing checks and free space to each destination.

Stage 1 is done: login, users, CSRF, login rate limiting, IP allow-lists, audit log, server keys, the whole agent
API with signed requests and responses, machine approval, the machine page, run history and run logs.

Stage 2 is done: presence and expected slots in the agent's time zone, missed / missed_offline / stale / anomaly,
problems and the bell, the dashboard with live progress, the machines × tasks grid with groups, the task page, and
Telegram and e-mail notifications with retries. All of it is driven by `bin/cron.php`, which must run every minute
(`--verbose` prints what one pass did).

Stage 3 is done: commands from the site with their lifetimes and status (run, stop, pause, enable, disable, delete,
log and inventory requests, cancel while undelivered), the task editor with passwords encrypted for the agent, version
history with differences and "return this version", agent settings (`settings.update`), task templates applied to
groups or chosen machines, agent update packages (upload, sign, current version, update machines) and 7-Zip updates
(daily check of github.com/ip7z/7zip, download or manual upload of the installer, `sevenzip.update`).

Stage 4 is done (0.4.0): task charts (Chart.js, source size, written, duration, anomalies in red), the 30-day heat map
of results on the dashboard, storages of a machine from the inventory with a free-space forecast (least squares over
30 days, recalculated hourly by cron) and a "space" problem when a storage fills up within `space_warn_days` (14 by
default), CSV export of runs, the Zabbix endpoints with the template in `zabbix/`,
`/api/health`, the wall screen (`/wall?token=…`), the user menu (theme, language, password), the dark theme,
the English interface and the site icon. Database dumps reported by agents (`databases` in `runs/finish`) are kept and
shown on the run page; tasks that only dump databases need no file sources.

The panel also recognises Microsoft SQL Server, SQLite, Firebird, Oracle Database (schema exports) and MongoDB in
task summaries and run reports. Configure the database sources on the client. The web editor keeps those settings
when editing the rest of the task. Templates use the target machine's own account IDs and encrypted secrets.
Legacy receives only tasks using the original MySQL, MariaDB and PostgreSQL providers. A mixed task is never
partially applied. If a machine switches to Legacy while such an edit is queued, delivery waits for a compatible
client or the usual expiry of the command.

Once a day `Domain\Releases` reads the CUSTOS releases on GitHub, cross-checks Monitor tags
and gives a bell notice about a newer site or program. `Domain\GitHubCheck` schedules independent retries
for CUSTOS and 7-Zip metadata on later cron passes. See [the update guide](INSTALL.en.md).
The «Update the site» button on the Updates page (or an uploaded `custos-server-X.Y.Z.zip`) only queues the update in
`var/update/state.json`; `bin/cron.php` runs it with `Infra\Updater` instead of its pass, and `bin/update.php` does the
same over SSH (`--package=FILE`, `--rollback`, `--check`). The updater checks the package, PHP, disk space and
permissions, puts up `var/update/maintenance.json` (`public/index.php` answers 503 before loading any class), copies
the tables that the new migrations touch (`Infra\DbSnapshot`), swaps the top-level folders (old ones go to
`var/update/backup`), runs `bin/migrate.php` and `bin/update.php --self-test` of the new version in their own
processes, and puts everything back on any failure. The program's update package can be downloaded from its GitHub
release on the same page; it is checked and signed like an uploaded one. Tests: `SiteUpdaterTest` (a copy of the site
in a temporary folder) and `tests/update/run.sh` (the real package, in CI).

Where the logic lives: `Domain\Monitor` (presence, slots, problems), `Domain\Board` (statuses for the pages),
`Domain\Notifier` (outbox), `Domain\Maintenance` (retention), `Cron` (the order of the steps), `Domain\Commands`
(command queue), `Domain\TaskForm` (the editor's checks), `Domain\TaskEdits` (task.upsert, versions),
`Domain\Templates`, `Domain\Packages` (update files), `Domain\UpdateWatch` (version notices, the 7-Zip check),
`Domain\Analytics` (heat map, chart points), `Domain\Storage` (forecasts), `Domain\Integrations` (tokens, Zabbix data,
health), `Http\Api\IntegrationApi` (`/api/health`, `/api/zabbix/*`).

## Zabbix

`/api/zabbix/discovery/agents`, `/api/zabbix/discovery/tasks` and `/api/zabbix/status` need the Zabbix token
(`?token=` or `X-Custos-Token`) and an address from the integrations allow-list; `/api/health` is open. Task ids can
repeat on different machines, so a task is keyed `{agent_id}/{task_id}` (`{#TASK_KEY}` in discovery). `status_code`
is the most serious flag of the task: 0 ok, 1 running or paused (only instead of 0 or 9), 2 warning or anomaly,
3 missed_offline, 4 stale, 5 missed, 6 error, 9 disabled or never run. `last_success_age_s` is -1 when there was no
success yet. `space_days` is the forecast of an open "space" problem of the task, -1 without one. The template is written by `tools/make-zabbix-template.py` in Zabbix 7.0 format (Zabbix 8.0 imports it);
run it again after changing items or triggers.

## Layout

```
bin/         install.php, migrate.php, cron.php, update.php (command line only)
config/      config.example.php -> config.php; keys/ holds the server key pair (created by install.php)
lang/        interface strings: ru.php (the reference) and en.php with the same keys
migrations/  SQL migrations, applied in name order
public/      web root: index.php front controller, assets, favicon.*; assets/vendor holds third-party files (see its README)
src/         Custos\ classes: Infra (config, DB, crypto), Domain (data), Http (agent API and web pages)
templates/   page templates
tools/       fake-agent.php and its Custos\Tools\ classes, make-update-package.php, make-favicon.py (site icons from
             the client's shield), make-zabbix-template.py, fake-space.php, make-icons.py (icons.svg),
             make-colors.mjs (the colour schemes in app.css)
tests/       PHPUnit tests
var/         sessions, logs, cron lock, update packages, fake agent state, update/ (site updates: state.json, the
             previous version in backup/), created at run time
zabbix/      custos_template.yaml, the Zabbix template "CUSTOS by HTTP"
```

## Local development

```bash
composer install
cp config/config.example.php config/config.php    # point it at a local database
php bin/install.php
php -S 127.0.0.1:8080 -t public public/index.php
```

`CUSTOS_CONFIG=/path/to/config.php` makes the scripts and the site use another configuration file.

## Fake agent

`tools/fake-agent.php` is an independent implementation of the agent side of the protocol. It registers, sends
heartbeats, the configuration snapshot, runs with logs and inventory, and answers commands. Agents keep their keys
and state in `var/fake-agents` between runs.

```bash
php tools/fake-agent.php --connect='http://127.0.0.1:8080#KEY#FINGERPRINT' --once   # one pass, exit code 0 if all went well
php tools/fake-agent.php --connect='http://127.0.0.1:8080#KEY#FINGERPRINT' --count=5 --run-now  # five machines until Ctrl+C
php tools/fake-agent.php --help
```

`--connect` takes the connection string from the site (Settings): the address and the registration code in one line.
If the site is reached at another address than its `url` in the config, add `--url=...`: it wins over the address in
the string. Once the agents are registered, `--url` alone is enough.

Stage 2 scenarios: `--skip-schedule` (scheduled runs are skipped: "missed"), `--offline=MIN` (the machine is off
and catches up: "missed_offline"), `--pause=SEC` (paused runs), `--result=error` (error problems).

Stage 3: the fake agent carries out commands from the site (edits, settings, runs) and installs updates: it checks the
signature and SHA-256 of `update.install` and `sevenzip.update`, downloads the file and then reports the new version.
`--sevenzip=23.01` sets the 7z.dll version it reports (`none`: not reported). A test update package:

```bash
php tools/make-update-package.php --version=1.0.1     # writes custos-1.0.1.zip with manifest.json
```

Stage 4: a forecast needs days of inventory, so `tools/fake-space.php` makes up a filling storage on a test site. It
works on the database of `config/config.php` directly (run it on the server), keeps what it changed in
`var/fake-space.json` and puts it back with `--undo`:

```bash
php tools/fake-space.php --host=FAKE-PC-01 --days=7   # storages of FAKE-PC-01 full in about 7 days: a "space" problem
php tools/fake-space.php --undo
```

## Testing file masks in a task or template

Under Sources, enter a sample path relative to a source folder and choose **Check masks**. The browser checks the
include list, file exclusions and excluded parent folders without submitting the sample. It cannot verify attributes,
recursive scanning or access to the actual files. If a rule depends on an absolute path or a pattern the browser cannot
evaluate reliably, test the saved task on the agent.

## Tests

Run `node --test tests/task-filters.test.cjs` to check the browser preview without a server or a database.

The integration tests need an empty MariaDB or MySQL database that they may drop and recreate tables in.

```bash
CUSTOS_TEST_DB_USER=custos CUSTOS_TEST_DB_PASSWORD=custos vendor/bin/phpunit
```

Variables: `CUSTOS_TEST_DB_HOST`, `_PORT`, `_NAME`, `_USER`, `_PASSWORD` (defaults `127.0.0.1`, `3306`,
`custos_test`, `root`, empty). Without a database the integration tests are skipped.

`tests/Unit/LangTest.php` checks that every language has every Russian string with the same placeholders and that
the code asks only for strings that exist: add a new string to `lang/ru.php` and `lang/en.php` together.

## CI

`.github/workflows/server.yml` runs on changes under `server/`: PHP syntax check and PHPUnit against MariaDB 10.11
(PHP 8.4) and MySQL 8.4 (PHP 8.5), then it builds the installable package (with `vendor/`, without tests) and uploads it as the `custos-server-<version>.zip`
artifact.
