# Recover or move CUSTOS Control Panel

[По-русски](RECOVERY.md)

Use this procedure to move to another server or recover after losing the original. It restores the panel's
records of tasks and runs. Keep the actual backups made by the agents separately.

## Prepare the backup

- Record the panel version, URL and server key fingerprint from **Settings**. Record a few machine names,
  approval states, task schedules and last run results for comparison. For a planned move, stop cron, close
  the old site to requests and wait for running updates and writes to finish before the final copy.
- Save the database, `config/config.php` and the entire key directory together. Run the example from `server`
  as the site user on Linux. Replace `/path/to` with a private backup directory outside the site. Substitute
  the actual paths if you use `CUSTOS_CONFIG` or `keys_dir`. The MariaDB database and user here are both named
  `custos`. Use `mysqldump` for MySQL. Stop on any error.

  ```sh
  umask 077
  backup=$(mktemp -d /path/to/custos.XXXXXXXX) &&
  mariadb-dump --single-transaction --quick --hex-blob --host=127.0.0.1 --user=custos --password custos > "$backup/monitor.sql" &&
  cp config/config.php "$backup/config.php" &&
  cp -R config/keys "$backup/keys" &&
  (cd "$backup" && sha256sum monitor.sql config.php keys/server.key keys/server.pub > SHA256SUMS) &&
  printf '%s\n' "$backup"
  ```

  Keep an independently protected copy of `SHA256SUMS`. The database and configuration can contain credentials
  and tokens. Restrict access to the entire backup and encrypt it in storage and in transit.
- Keep `server/var/packages/` if you want to reuse the stored update packages. If you configured `var_dir`,
  use its `packages/` subdirectory. Without these files, download the packages again and verify which versions
  are assigned for deployment.
- Keep the nginx and cron configuration. For HTTPS, arrange for a certificate for the original hostname.

## Restore on the replacement server

1. Prepare PHP, nginx, the site user and an **empty** database using the [installation guide](INSTALL.en.md).
   Extract the `custos-server-<version>.zip` package matching the backup version. Look for **CUSTOS Monitor** for
   1.x releases and **CUSTOS Control Panel** for 2.0 and later. Set the nginx document root to
   `server/public`. Do not run `bin/install.php`. Keep cron off, block outbound notifications and deny access
   to agents during verification. For a rehearsal use an isolated machine with no route to the live database.
2. Verify the trusted checksums and import into a separate empty database. This example uses a local MariaDB
   database and user named `custos_restore`. Run from the newly unpacked `server` directory as its site user.

   ```sh
   backup=/path/to/custos.XXXXXXXX
   checksums=/path/to/trusted/SHA256SUMS
   (cd "$backup" && sha256sum -c "$checksums") &&
   mariadb --host=127.0.0.1 --user=custos_restore --password custos_restore < "$backup/monitor.sql"
   ```

   Substitute your database name, user and absolute paths to the backup and trusted checksums. Add the port if required. Use `mysql` for
   MySQL. If a check or the import fails, stop and start again with a verified copy and an empty database.
3. Restore `config.php` and the key directory. These commands assume the default paths.

   ```sh
   umask 077
   install -m 0600 "$backup/config.php" config/config.php &&
   install -d -m 0700 config/keys var/log var/sessions &&
   cp -R "$backup/keys/." config/keys/ &&
   chmod 0600 config/keys/server.key
   ```

   Before running PHP, set the new database credentials and check which file `CUSTOS_CONFIG` selects.
   Use fresh session directories. Leave old sessions, locks and the update queue behind.
   Keep the same URL for agents, including the scheme and path. If the paths or proxy change, review `keys_dir`,
   `var_dir` and `trusted_proxies`. If you backed up the packages, copy them to the `packages/` directory on the new server.
4. Verify that the site user owns the files and PHP running as that user can read the configuration and keys
   and write to `var/`, `var/sessions/` and `var/log/`. Create these directories under `var_dir` if you configured
   a different path. Use mode `0700` for the key directory and `0600` for `server.key`. From the `server`
   directory, run these checks as the site user, substituting your PHP version.

   ```sh
   php8.4 bin/migrate.php &&
   php8.4 bin/update.php --self-test
   ```

5. Sign in with an existing account in a fresh browser session. In **Settings**, compare the server key
   fingerprint with the one you recorded. If it differs or the private key is missing, keep the site offline
   and recover the original key. A passing self-test alone does not establish identity.
6. Compare approved and pending machines, tasks, schedules, recent runs and, if restored, the **For deployment**
   column. Reconcile accounts, permissions, revoked tokens and pending commands with changes made since the
   backup. An older copy can restore access that was revoked later. For a rehearsal, record the result and
   elapsed time, discard the isolated copy securely and stop here.

## Bring the server back online

1. Point the original site address at the new server. Make sure only the new panel handles agent requests.
   Enable the cron job only on the replacement server.
2. Open `/api/health` at the site address to check the database and cron. Under **Machines**, wait for several
   approved agents to report a fresh contact time and check that a new run report arrives. Check notifications
   and integrations if you use them.
3. If an agent remains offline, check DNS, TLS, the original site URL and the key fingerprint first. The
   original URL, key and restored machine record allow the agent to reconnect without registering again.
   If the URL has to change, give the agents a new connection string. If the key is lost, bind them to the new key.

## Repeat the automated recovery check

In a source checkout with development dependencies installed, prepare a **disposable local** database and
user named `custos_test` with privileges only on this database. Supply `CUSTOS_TEST_DB_PASSWORD` through the
test environment. **The test drops all tables in this database.** Run from `server`.

```sh
CUSTOS_TEST_DB_HOST=127.0.0.1 CUSTOS_TEST_DB_PORT=3306 \
CUSTOS_TEST_DB_NAME=custos_test CUSTOS_TEST_DB_USER=custos_test \
vendor/bin/phpunit --fail-on-skipped tests/Integration/PanelRecoveryTest.php
```

The test copies all tables with the panel's internal snapshot code, restores the configuration and keys,
checks a fresh login and accepts a signed report from the original simulated agent. It also checks older
snapshots containing generated columns. Rehearse the SQL import above separately with the actual backup tools.
[Rollback over SSH](INSTALL.en.md#update-monitor-itself) on the same server normally saves only tables
affected by migrations and leaves the configuration and keys in place.

Before rollback, the panel checks the database snapshot structure and compares its SHA-256 with the update
journal or `backup.json`. For older snapshots without a checksum it can detect a truncated gzip stream,
but a whole record lost before recompression may go undetected. Restoring old snapshots that contain
generated columns requires the `CREATE TEMPORARY TABLES` privilege.

If verification fails before a manual rollback, the current installation stays in place. If automatic recovery
fails after migration, the panel stays in maintenance mode. Stop cron, preserve a copy of `var/update/`
and `server/.update/` if present, and recover a consistent set using the instructions above. Leave maintenance
mode enabled until you have verified that the application files match the database version.
