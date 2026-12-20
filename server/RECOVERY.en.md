# Recover or move CUSTOS Control Panel

[По-русски](RECOVERY.md)

Use this procedure to move to another server or recover after losing the original.

## Prepare the backup

- Save a consistent SQL dump of the panel database and record the panel version at the time of the backup.
  For a planned move, stop cron and close access to the old site while taking the final backup so reports and
  commands cannot change the database between the backup and cutover. This example uses MariaDB with a database
  and user named `custos`:

  ```sh
  umask 077
  mariadb-dump --single-transaction --quick --host=127.0.0.1 --user=custos --password custos > /path/to/monitor.sql
  ```

  Use a restricted backup path outside the site. For MySQL use `mysqldump`.
- Keep `server/config/config.php` and the entire `server/config/keys/` directory. If you configured `keys_dir`,
  back up the keys at that location. Record the server key fingerprint from **Settings**.
- Keep `server/var/packages/` if you want to reuse the stored update packages. If you configured `var_dir`,
  use its `packages/` subdirectory. Without these files, download the packages again and verify which versions
  are assigned for deployment.
- Keep the site URL and the nginx and cron configuration. If the site uses HTTPS, arrange for a certificate
  for the original hostname. Store the dump, configuration and keys in restricted backup storage.

## Restore on the replacement server

1. Prepare PHP, nginx, the site user and an **empty** database using the [installation guide](INSTALL.en.md).
   Extract the `custos-server-<version>.zip` package matching the backup version. Look for **CUSTOS Monitor** for
   1.x releases and **CUSTOS Control Panel** for 2.0 and later. Set the nginx document root to
   `server/public`. Keep the new site closed to agents and leave its cron job disabled during verification.
2. Import the SQL dump into the empty database. This example uses a local MariaDB database and user named `custos`:

   ```sh
   mariadb --host=127.0.0.1 --user=custos --password custos < /path/to/monitor.sql
   ```

   Substitute your database name, user and dump path. Add the port if required. Use `mysql` for MySQL.
3. Restore `config.php` and the key directory. Update the configuration with the new database credentials.
   Keep the same URL for agents, including the scheme and path. If the paths or proxy change, review `keys_dir`,
   `var_dir` and `trusted_proxies`. If you backed up the packages, copy them to the `packages/` directory on the new server.
4. Verify that the site user owns the files and PHP running as that user can read the configuration and keys
   and write to `var/`, `var/sessions/` and `var/log/`. Create these directories under `var_dir` if you configured
   a different path. Use mode `0700` for the key directory and `0600` for `server.key`. From the `server`
   directory, run these checks as the site user, substituting your PHP version:

   ```sh
   php8.4 bin/migrate.php
   php8.4 bin/update.php --self-test
   ```

5. Sign in to the replacement site. In **Settings**, compare the server key fingerprint with the one you
   recorded. Check machines, tasks, recent runs and, if you restored the packages, the **For deployment** column.

## Bring the server back online

1. Point the original site address at the new server. Make sure only the new panel handles agent requests.
   Enable the cron job only on the replacement server.
2. Open `/api/health` at the site address to check the database and cron. Under **Machines**, wait for several
   approved agents to report a fresh contact time and check that a new run report arrives. Check notifications
   and integrations if you use them.
3. If an agent remains offline, check DNS, TLS, the original site URL and the key fingerprint first. The
   original URL, key and restored machine record allow the agent to reconnect without registering again.
   If the URL has to change, give the agents a new connection string. If the key is lost, bind them to the new key.

An update rollback restores the previous version on the same server.
[Rollback over SSH](INSTALL.en.md#update-monitor-itself)
