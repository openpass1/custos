# Installing CUSTOS Control Panel on CloudPanel, step by step

[Русская версия](INSTALL.md)

Starting with version 2.0, GitHub releases are named **CUSTOS Control Panel**. For 1.x releases, look for **CUSTOS Monitor**.

On Windows 10 or 11 x64, download `CUSTOS-Monitor-Setup-<version>-x64.exe` from the panel release. The **CUSTOS Control Panel** installer works offline. To connect agents from other computers, select local-network access in the installer. [Install and upgrade the panel on Windows](https://github.com/openpass1/custos/blob/main/packaging/windows-monitor/README.md)

On a clean Debian 12/13 or Ubuntu 24.04/26.04 server, use the [installer for systems without CloudPanel](#without-cloudpanel). For CloudPanel, follow the steps below.

Do the steps in order. Each step says what you should see afterwards. If you see something else, look at [If something goes wrong](#if-something-goes-wrong) at the end.

The examples use these names. If you chose others, use yours everywhere:

| What | In the examples |
|---|---|
| Site address | `custos.lan` |
| PHP version of the site | 8.4, so the commands say `php8.4`. If CloudPanel uses 8.5, type `php8.5` |
| Site user in CloudPanel | `custos` |
| Database | `custos` |
| Database user | `custos` |

Two rules:

- Every SSH command runs **as the site user** (`custos`), not as root.
- PHP scripts are always started like this: `php8.4 bin/install.php`. Without `php8.4` in front you get `Permission denied` or `?php: No such file or directory`. No `chmod` is needed.

---

## Part 1. Download the package (on your computer)

**Step 1.** Open the releases page: https://github.com/openpass1/custos/releases. Find the latest **CUSTOS Control Panel** release (**CUSTOS Monitor** for 1.x), open **Assets** and download `custos-server-X.Y.Z.zip`, where X.Y.Z is the version.

✅ A file such as `custos-server-1.5.2.zip` is downloaded. Do not unpack it on your computer.

> For a test build, open **Actions → Server**, choose the successful run for your commit and download `custos-server-<version>.zip` from **Artifacts**. Compare its SHA-256 with the run summary. The separate **.1-test.zip** is for testing updates. Both are kept for 14 days.

---

## Part 2. CloudPanel (in the browser)

**Step 2. Site.** **Sites → + Add Site → Create a PHP Site**. Fill in:

- Application: **Generic**
- Domain Name: `custos.lan`
- PHP Version: **8.4** or newer
- Site User: `custos`, Site User Password: make one up and write it down (you need it for SSH)

Press **Create**.

✅ The site is in the list of sites.

**Step 3. Root folder.** Open the site, **Settings** tab. In **Root Directory**, replace `custos.lan` with `custos.lan/server/public`. Press **Save**.

**Step 4. Database.** In the site, **Databases → Add Database**:

- Database Name: `custos`
- Database User Name: `custos`
- Database User Password: make one up and write it down (you need it in step 10)

✅ The database is in the list.

**Step 5. Only if the site will work over HTTP (without a certificate).** In the site, **Vhost** tab. Find this block, delete it completely, then **Save**:

```nginx
if ($scheme != "https") {
  rewrite ^ https://$host$request_uri permanent;
}
```

If there is no such block, do nothing. With this block agents cannot work over HTTP.

---

## Part 3. Upload the package to the server

**Step 6.** In the site, **File Manager** tab. Open the folder `custos.lan` and upload the downloaded package `custos-server-….zip` there (**Upload** button).

WinSCP works too: protocol SFTP, login `custos` and the password from step 2, folder `/home/custos/htdocs/custos.lan/`.

✅ The folder `custos.lan` contains `custos-server-….zip`.

---

## Part 4. Installing over SSH

**Step 7. Log in as the site user.** On your computer (PowerShell or PuTTY):

```bash
ssh custos@server-address
```

The password is from step 2. Then check who you are:

```bash
whoami
```

✅ It prints `custos`. If it prints `root`, log out (`exit`) and log in as `custos`.

**Step 8. Unpack the package.**

```bash
cd ~/htdocs/custos.lan
unzip -o custos-server*.zip
rm custos-server*.zip
cd server
ls
```

✅ Among other things, `ls` shows the folders `bin`, `config`, `public`, `src` and `vendor`.

From here on every command runs in the folder `~/htdocs/custos.lan/server`.

**Step 9. Create the settings file.**

```bash
cp config/config.example.php config/config.php
```

The command prints nothing, that is normal.

**Step 10. Fill in the settings.**

```bash
nano config/config.php
```

Change the values in these lines (keep the quotes):

```php
        'name' => 'custos',          // database name from step 4
        'user' => 'custos',          // database user from step 4
        'password' => 'change-me',   // ← database password from step 4
...
    'url' => 'http://custos.lan',    // ← site address as it is opened in the browser, with http:// or https://
...
    'timezone' => 'UTC',             // ← your time zone, for example 'Europe/Berlin'
```

Save: **Ctrl+O**, then **Enter**. Exit: **Ctrl+X**.

**Step 11. Run the installation.** `--language=en` makes English the default language of the site and of the messages (without it the site starts in Russian; it can be changed later under Settings):

```bash
php8.4 bin/install.php --language=en
```

The script asks three questions:

1. `Login of the first administrator:` the login for the site, for example `admin`.
2. `Password (at least 8 characters):` a password of at least 8 characters. It is not shown while you type, that is normal.
3. `Repeat the password:` the same password again.

✅ The result looks like this (your code and fingerprint differ):

```
[ok] PHP 8.4.x with all required extensions
[ok] Database 10.11.x-MariaDB
[ok] Applied migration 001_init.sql
...
[ok] Applied migration 017_schedule_history.sql
[ok] Folder /home/custos/htdocs/custos.lan/server/var is ready
[ok] Created the server key pair in /home/custos/htdocs/custos.lan/server/config/keys
Login of the first administrator: admin
Password (at least 8 characters):
Repeat the password:
[ok] Created administrator "admin"
[ok] Generated the agent registration key
[ok] Generated zabbix_token
[ok] Generated wall_token
[ok] Default language: en

Server key fingerprint:  XXXX-XXXX-XXXX-XXXX
Connection string:       http://custos.lan#XXXXX-XXXXX-XXXXX-XXXXX-XXXXX#XXXX-XXXX-XXXX-XXXX
It is also shown on the site under Settings.

Add a cron job that runs every minute:
  * * * * * /usr/bin/php8.4 /home/custos/htdocs/custos.lan/server/bin/cron.php
```

The **Connection string** contains the server address and registration code. In the client settings, paste it under **Control Panel**. In 1.x clients, this section is called **Monitoring server**. Later, you can copy it again from **Connect**.

If a line starts with `[error]`, fix what it says and run `php8.4 bin/install.php --language=en` again. Running it again breaks nothing.

---

## Part 5. Cron (in CloudPanel)

**Step 12.** In the site, **Cron Jobs → Add Cron Job**:

- Name: `custos`
- Schedule: every minute (all fields `*`)
- Command:
  ```
  /usr/bin/php8.4 /home/custos/htdocs/custos.lan/server/bin/cron.php
  ```

Press **Add Cron Job**.

---

## Part 6. Check the site

**Step 13.** Open `http://custos.lan` in the browser.

✅ The CUSTOS login page opens. The browser tab shows the CUSTOS shield icon. Log in with the login and password from step 11. You see Home: the tile "Machines 0 / 0", the block "Needs attention" saying "No problems." and below it "Results for 30 days" saying "No approved machines yet.".

Each user chooses their own language (Russian or English), theme (light, dark or same as the system) and password: click your login at the top right.

If "Needs attention" shows a red message about cron, wait a minute and reload the page. If the message stays, the cron job from step 12 does not work: check the path to `cron.php` and the PHP version in the command.

---

### Linux management from Control Panel 2.0

The first account created during installation owns the panel. On upgrade, this is the active account with ID 1. If this account is disabled or missing, ownership is left unassigned. To transfer or recover ownership, run `php bin/workspace-owner.php LOGIN` in the panel's `server` folder as the site user. Specify the exact login of an existing active user. Sign in again after upgrading.

1. Configure HTTPS on the panel and in `config.php`. If you use a reverse proxy, list its address in `trusted_proxies`. Verify the panel key fingerprint.
2. A local administrator enables remote task editing and chooses the folders the panel can access on this machine. The panel cannot extend these local permissions.
   - Under **Connect → Desktop client**, copy the connection string with the HTTPS address, registration code and fingerprint. In [Linux Desktop](../client/README.md#control-panel-permissions), open **Settings → All settings… → Control Panel**. Enable **Allow the server to change tasks** and save the settings. In the same section, select **Control Panel permissions**, paste the string, enter the full set of permissions and confirm the change.
   - For a headless server, open **Connect → Headless Linux server**. Specify up to eight non-overlapping folders when installing or connecting the agent, for example `--workspace-root /srv/backup`. Add `--workspace-helper` to pull backups from other Linux servers over SSH.
3. Approve the machine, wait for the settings and open **Machines → machine → Folders and connections**. Request the folder list and check write access to your chosen destination. Results refresh automatically. Each user sees their own requests. If disconnected, wait for a response with the same operation ID. If delivery has already occurred and the request expires, verify the state on the executor before retrying.
4. The owner delegates permissions under **Access to this machine**. Creating a Helper task requires connections and destination checks. Scheduling and approving changes additionally require permission to run tasks. Approval authorises one manual run. Administrative password resets and account deactivation revoke the user's permissions.
5. Ordinary commands and settings on managed machines are owner-only. This also applies to modifying shared packages, accessing registration codes and panel settings.

**Revoke access.** In Linux Desktop, open **Control Panel permissions**, paste the same panel's connection string, select **Revoke all permissions** and confirm. To revoke access from the terminal, reconnect to the same panel using `--workspace-off`. Revocation takes effect immediately on the machine even with remote task editing off.

**Return to ordinary management.** The service reports revocation to the panel only when remote editing is enabled. If **Allow the server to change tasks** is off, turn it on, save the settings and wait for the service to report. This does not restore previous permissions. Once the panel receives confirmation, the owner selects **Restore ordinary management** and enters their password. Missing heartbeats and disabling remote edits do not restore other users' access.

## Part 7. Check the work with an agent (fake agent)

The fake agent behaves like a real agent: it registers and sends tasks and runs. The commands run over SSH as in part 4, in the folder `~/htdocs/custos.lan/server`.

**Step 14.** Open **Connect → Desktop client** and copy the connection string. Paste it into the command between the single quotes:

```bash
php8.4 tools/fake-agent.php --connect='PASTE-STRING-HERE' --once
```

✅ The last lines of the output:

```
FAKE-PC-01: waiting for approval on the site (key fingerprint XXXX-XXXX-XXXX-XXXX); 3 report(s) kept in the outbox
done: every answer was signed and accepted
```

**Step 15.** On the site, reload the Machines page. `FAKE-PC-01` is in the block "Awaiting approval", and its key fingerprint matches the output. Press **Approve**.

**Step 16.** Run the fake agent again. The code is not needed any more, only the site address:

```bash
php8.4 tools/fake-agent.php --url=http://custos.lan --once
```

✅ It ends with `done: every answer was signed and accepted` again. On the site the machine `FAKE-PC-01` has 4 tasks, and Runs lists runs with logs. On the Machines page tasks are shown as colored marks: green is fine, yellow has warnings, red is an error. If the fake agent picked the result "error", Home shows this error under "Needs attention".

The machine page now has a "Storages" block: where the tasks write, how much space is free and which backup sets are there. A forecast of when the space runs out appears once there is data for at least a day. If 14 days or fewer are left (the limit is in Settings → Thresholds), Home shows a "space" problem and one message is sent. Run the fake agent once more with the same command: the page of the first task shows charts (source size, written, duration), and the heat map on Home gets a colored cell for today.

**Step 17. Remove the test machine.**

```bash
php8.4 tools/fake-agent.php --reset
```

On the site open the machine `FAKE-PC-01` and press **Delete**.

The installation is finished.

---

## Part 8. Before connecting real agents

Agents send logs of up to 8 MB, so nginx and PHP must accept requests of up to 10 MB. The fake agent does not need this, so the step can wait.

**Step 18. PHP.** Open **Settings → PHP Settings** for the site. A `post_max_size` of at least `10M` is enough for agent traffic. For manual uploads of large packages set `upload_max_filesize = 256M` and `post_max_size = 260M`.

**Step 19. nginx.** This command runs **as root**:

```bash
nginx -T 2>/dev/null | grep client_max_body_size
```

✅ Allow at least `10m` for agent traffic. For manual uploads up to 256 MiB set `client_max_body_size 260m;` in this site’s `server { ... }` block on the **Vhost** tab. Click **Save**. Allow the same request size on any reverse proxy.

**Connect an agent.** Open **Connect** or choose **Machines → Add a machine**. Under **Desktop client**, copy the
connection string for Windows, macOS or [Linux Desktop](../client/linux/desktop/README.md#connect-to-custos-monitor).
In the client settings, paste it under **Control Panel** (**Monitoring server** in 1.x). For a headless Linux server, save the
`custos-linux-<version>.zip` package under **Updates**, then run the command from **Headless Linux server** on
the server. Approve the machine under **Machines**. [Linux agent requirements and commands](../client/README.md#custos-for-linux)

**Set up the same task on several machines.** Open **Templates → New template**. The editor starts with a full backup, one empty source and one empty destination. Fill in the paths and schedule, then save the template.

1. Choose a group, individual machines or previously linked tasks. Select **Review distribution**. This step does not queue any changes.
2. Check names, time zones, current and proposed schedules, enabled states and storage destinations. The panel explains why each skipped machine is ineligible. Review pre- and post-backup commands and arguments in the template editor.
3. Review the connections. A new password goes to every eligible machine using that account. A blank field preserves an existing password on the machine, even when replacing a pending distribution. Send separately to machines with different passwords. Cloud accounts must already be connected locally.
4. Select **Confirm distribution**. A review is valid once for 15 minutes. If the group, task or settings change, reopen the template and review again. The panel queues a task creation or update. It sends no separate run command. An enabled task can start on schedule or catch up on a missed run. Wait for the agent to respond and try a restore.

After upgrading, review pending cloud distributions again. The panel cancels old commands without a record of the selected cloud connection. Review again if the login changed after confirmation. Update the agent as well to check at execution time. If two accounts display the same name, verify the profile on the machine.

These internal templates are for your own machines. Share a `.custos-template` file separately using a desktop client that includes the template wizard. Recipients check the author, choose their own paths and configure their own connections.

---

### Shared storage load

Open **Optimization**. The **Storage** filter defaults to **All storage**. Select a destination, such as your NAS. The selection carries over between **Load calendar**, **Schedule planner** and **Duration**.

**Load calendar.** The calendar shows reported runs for the past 30 days and a 90-day forecast starting today. Day indicators flag runs, overlaps or gaps of up to 10 minutes on shared storage, and runs past the end of the backup window. Select a date to see the runs on a timeline in the panel's time zone. Each bar spans the whole run, from preparation through verification. The forecast estimates duration from the median of up to seven recent successful runs of the same backup type in the past 90 days. If there is no estimate, only the start is shown. Under **Backup window**, drag the sliders or enter hours and minutes, then select **Save**. The window can cross midnight. Matching start and end times mean all day.

**Schedule planner.** You can change start times for enabled tasks that run on a daily, weekly or monthly schedule. Manual and interval tasks have no fixed start time. To send changes, approve the machine in the panel and enable **Allow the server to change tasks** in the agent settings. The command requires standard agent 1.6.2 or later, or Windows Legacy 1.1.1 or later.

1. Select the machines and choose **Arrange selected**. The arrow beside a machine arranges its tasks. The arrow beside a single start arranges just that start. To set a time yourself, expand the machine and drag the marker on its 24-hour ruler or enter the exact time. The ruler uses the machine's local time. Hover over the task name or focus it to see its schedule, time zone and estimated duration.
2. Review the draft. The panel checks the next 90 days against the backup window, other runs on the machine and the shared storage used by the task. If the duration is unknown or the run does not fit, the planner shows the reason below the list. Choose **Reset draft** to start over.
3. Select **Apply changes**, compare the old and new times and confirm. The days and frequency stay the same. Check the command status for each task. If someone has since edited the task on the machine, the agent keeps that edit.

For the latest change, choose **Undo changes** in the notification or under **Latest schedule changes** in the planner. The panel cancels commands still in the queue and sends a reverse command for edits already applied. Later, open **Settings → Schedule change history**. It keeps the last three changes for each machine and the last three bulk changes. Expand an entry, compare the current and previous times, choose **Restore** and confirm. If a schedule has changed since you opened the page or another command is still pending, refresh the page and check the schedules before retrying.

**Duration.** Find tasks whose latest successful run took at least 25% and five minutes longer than usual. The comparison needs at least three previous successful runs of the same backup type. The report shows the source sizes and the number of other tasks running at the same time.

**Backup verification.** This tab lists every task that verifies new or stored copies, including local destinations. For each destination, check the last successful write, the creation date of the newest verified copy, the date of the last successful verification and how many copies failed verification. **No report** means the panel has no data for that field.

**Settings → Group destinations.** Network folders on the same host are already grouped. If machines reach one NAS by hostname, IP address or a mount, assign those entries the same group name and save each entry. The calendar and planner will then account for them as one NAS.

## Part 9. Telegram and email notifications (optional)

The panel sends one message when a problem opens. Causes include a failed task, a scheduled run missed while the machine was on, a storage destination projected to fill up, or a Linux volume without space for a snapshot.

Open **Problems** to see the machine, task, dates and notification status. Viewing the page clears the unread count for your account. Another occurrence will appear in the count again. When a task runs successfully or with warnings after a failure, the panel moves its failure record to **Closed**. To delete an individual record for all users, select **Delete** and confirm. A new failure will create a new record.

**Telegram.**

1. In Telegram, send `/newbot` to `@BotFather` and choose a name. It sends a token like `123456789:AA...`.
2. Add your bot to the group that should get the messages and write any message in the group. For personal messages just send `/start` to the bot.
3. Find the Chat ID. Open in the browser (put the token from item 1 instead of `TOKEN`):
   ```
   https://api.telegram.org/botTOKEN/getUpdates
   ```
   Find `"chat":{"id":-100...`. The number with its minus sign is the Chat ID. A group's starts with `-100`, a personal chat's has no minus. If it is empty (`"result":[]`), write one more message in the group and reload the page.
4. On the site: Settings → tab "Telegram and email". Paste the token and the Chat ID, press **Save and send a test to Telegram**.

✅ A green message "Test message sent" at the top, and a message from the bot in Telegram.

**Email.** On the same tab fill in the SMTP server, port, encryption, mailbox login and password, the sender address and the recipients. Press **Save and send a test email**.

✅ A green message "Test message sent", and the email arrived (check the spam folder too).

The token and the password are not shown after saving. To keep them, leave the field empty.

---

## Part 10. Zabbix and the wall screen (optional)

### Zabbix

The template works with Zabbix 7.0 and newer (checked on 7.0 and 8.0). Zabbix makes one request a minute and gets everything at once: machines, tasks and the state of the site itself. It finds machines and tasks by itself, once an hour.

**Step 20. Check that the Zabbix server can reach the site.** On the Zabbix server run (with your site address):

```bash
curl -s http://custos.lan/api/health
```

✅ The answer is `{"status":"ok","db":"ok","cron_lag_s":...}`. If it is `"status":"fail"` and `cron_lag_s` is above 300 or `null`, cron does not work (step 12). If there is no answer, the Zabbix server cannot reach the site: check DNS and the network.

**Step 21. Import the template.** On the site: Settings → tab "Zabbix and wall screen". Click the link `custos_template.yaml` to download the file. In Zabbix: **Data collection → Templates**, **Import** at the top right, choose the file, **Import**.

✅ The template list has `CUSTOS by HTTP`.

**Step 22. Create a host.** **Data collection → Hosts → Create host**:

- Host name: `CUSTOS`
- Templates: `CUSTOS by HTTP`
- Host groups: any, for example `Applications`
- Interfaces: none needed

**Macros** tab, press **Add** twice:

| Macro | Value |
|---|---|
| `{$CUSTOS.URL}` | the site address from the page "Zabbix and wall screen", without `/` at the end, for example `http://custos.lan` |
| `{$CUSTOS.TOKEN}` | the token from the same page ("Copy" button); value type "Secret text" |

Press **Add**.

**Step 23. Check.** After 1–2 minutes open **Monitoring → Latest data** and filter by the host `CUSTOS`.

✅ "CUSTOS: health" is `ok`, "CUSTOS: machines" is the number of machines. Machines and tasks appear within an hour. To skip the wait: **Data collection → Hosts**, the **Discovery** link in the `CUSTOS` row, tick both rules and press **Execute now**, then reload Latest data after a minute.

What Zabbix reports:

| Trigger | Severity |
|---|---|
| "machine / task: backup failed": the task ended with an error | High |
| "machine / task: backup did not start on schedule": a missed start while the machine was on | Average |
| "machine / task: no recent successful copy" | Warning |
| "machine / task: storage will be full soon": a storage of the task fills up within 14 days (the same as the "space" problem on the site) | Warning |
| "machine has been offline for more than 24h" (the macro `{$CUSTOS.OFFLINE.MAX}` sets the time) | Warning |
| "monitoring site is unhealthy (database or cron)" | High |
| "no data from the monitoring site for 10 minutes" | High |

Task status code (the item "status code"): 0 fine, 1 running or paused, 2 warning or anomaly, 3 missed while the machine was off, 4 no recent successful copy, 5 missed, 6 error, 9 disabled or not run yet. If a task has several problems, the code shows the most serious one. While a new run goes, an error or a missed start stays visible (the code does not change to 1).

### Wall screen

**Step 24.** Open **Settings → Zabbix and wall screen**. Copy the wall screen link and open it in the browser on the TV or monitor. The token in the link grants access to the display. Press F11 to enter full screen.

By default the display shows the overview for 10 seconds, then each page of machines for 10 seconds before returning to the overview. The display fits as many machine cards on each page as its size allows. On the same settings tab you can choose to show only the overview or change the page duration to any whole number from 5 to 300 seconds.

The display checks for new data and settings every 30 seconds. If it loses contact with the server, a warning appears at the top. The last update time tells you how old the displayed data is.

Do not share the link publicly. If it got to the wrong place, press "Generate a new token": the old link stops working at once, and the screens need the new one.

**Limit the addresses.** In the field "Allowed from" on the same tab list the addresses of the Zabbix server and the screens (one per line, networks like `192.0.2.0/24` are fine) and press "Save". An empty field means any address. This is a separate list: the wall screen does not open the site itself, and `/api/health` is always open.

---

## If something goes wrong

| What you see | What to do |
|---|---|
| `Permission denied` or `?php: No such file or directory` | The script was started without `php8.4`. Type `php8.4 bin/install.php`. |
| `PHP 8.3 or newer is required` | It was started with `php` instead of `php8.4`. |
| "The form is out of date" when logging in | The site is opened over `http://`, but `url` in `config.php` says `https://`, or the package is older than 06.11.2026. Fix `url` (step 10) or update the package (see Updating). |
| `config.php not found` | Step 9 was skipped. |
| `Cannot connect to the database: ... Access denied` | The database name, user or password in `config.php` differ from step 4. Fix them (step 10) and run the installation again. |
| `unzip: command not found` | Unpack the archive in the CloudPanel File Manager (right click on the file → Extract) and continue with `cd server` in step 8. |
| The site shows 404 or someone else's page | Step 3 was skipped: Root Directory must be `custos.lan/server/public`. |
| The browser goes to `https://` and complains about the certificate | Step 5 was skipped. |
| `custos.lan` does not open at all | Your local DNS has no record for `custos.lan` pointing to the server. |
| In step 14 `custos.lan` does not open from the server itself | As root, add the line `127.0.0.1 custos.lan` to `/etc/hosts`. |
| Home shows a red message "Background jobs (cron) …" | Cron does not work: check step 12. By hand: `php8.4 bin/cron.php --verbose` in the `server` folder must print a `{ ... }` block without errors. |
| Telegram test: `Telegram is not reachable` | The server cannot reach `api.telegram.org`. If your provider blocks it, enter a proxy in the "Proxy" field, for example `socks5h://192.0.2.1:1080`. |
| Telegram test: `HTTP 401` | Wrong token: copy it from the `@BotFather` message again. |
| Telegram test with `Telegram answered HTTP 400` | Check the Chat ID and whether the bot has been added to the group. Telegram may also reject an invalid request. |
| Telegram test with `Telegram answered HTTP 403` | Check whether the bot can post in the target chat and whether it is blocked. |
| Test email: `Could not connect to SMTP host`, `SMTP delivery failed` or `Could not authenticate` | Check the server, port and encryption (587 is STARTTLS, 465 is SSL), login and password. Many mail services require an "app password" instead of the normal one. |
| The page says "Internal server error", and the log in `var/log` has `Server key is missing` or `Server key is damaged` | First [restore the original keys, configuration and database](RECOVERY.en.md) from the same backup. Only after permanent key loss, move any damaged key to protected storage, create a new pair with `php8.4 bin/install.php --replace-lost-key` and register every agent again. |
| Error 500, or `Permission denied` for the `var` folder or `Server key cannot be read` in the log | The files were unpacked or the installation was run as root. As root run `chown -R custos:custos /home/custos/htdocs/custos.lan` and check again. |
| Zabbix: the item "CUSTOS: status data" is not supported, the error has `401` | The `{$CUSTOS.TOKEN}` macro is wrong (or the token was generated again). Copy the token from the page "Zabbix and wall screen" again. |
| Zabbix: the error has `403` and `ip_not_allowed` | The Zabbix server address is not in "Allowed from". Add it (the address is in the answer) or clear the field. |
| Zabbix: the error has `Couldn't resolve host` or `Connection refused` | The Zabbix server cannot reach the site: check `{$CUSTOS.URL}` and step 20. |
| Wall screen: "The link is outdated" | The token was generated again. Open the new link from the page "Zabbix and wall screen". |
| Wall screen: "Access from … is not allowed by the site settings" | The screen's address is not in "Allowed from" (part 10). |

If the error is different, send its full text or a screenshot.

---

## Updating

### GitHub release channel

On **Updates**, choose **Stable** or **Preview** under **GitHub release channel** and select **Save channel**.
Stable is the default. Preview also includes published pre-releases. Both skip drafts. Switching to Stable
cancels a queued pre-release update for the panel that has yet to start. Choose which stored packages to deploy
separately under **For deployment**.

Owners can expand **Updates → Components** to compare installed PHPMailer and Chart.js versions with the
newer package on the selected channel. Bundled PHP applies only to Windows Setup. The ZIP leaves the system
PHP version unchanged. Releases without a component inventory show installed versions only. If a request
fails, check the time of the last successful check.

When two runs share the same start, finish and receipt times down to the second, the Panel keeps the error
or warning visible and records the last successful backup separately. Upgrading does not reopen historical
incidents. The next finish report refreshes the task summary. Earlier runs remain in the journal.

<a id="update-monitor-itself"></a>

### Update the panel

**On Windows.** Run the new CUSTOS Control Panel installer as an administrator. Setup keeps the database, settings, server keys and machine registrations. [Upgrade on Windows](https://github.com/openpass1/custos/blob/main/packaging/windows-monitor/README.md)

**In a browser.** The panel checks GitHub for new CUSTOS releases once a day. The bell notifies you when a new version is available.

If the host name could not be resolved, check DNS and access to `api.github.com` on the panel server.
After a temporary network failure, the panel retries after 5 minutes, then 30 minutes and then 2 hours.
Each interval starts at the last attempt. The scheduler checks on its first pass after the displayed time.
After success or the final retry, the panel resumes daily checks.
CUSTOS and 7-Zip have separate schedules. Turning off daily checks still lets you use **Check now**.
Retries never start an installation or remove saved packages.

1. Open Management → Updates. The **Control Panel** section shows the installed and available versions. In 1.x this section is called **Monitoring site**. "What is new" opens the release page.
2. Press **Update the control panel to X.Y.Z** and confirm.

✅ Within a minute cron starts the update. For about a minute the site shows "The control panel is being updated", then it opens by itself. The new version appears at the bottom of the page, and the **Control Panel** section says "The control panel was updated from … to …".

The panel downloads the package and checks its checksum, checks the PHP version, disk space and file permissions, moves the old files to `server/var/update/backup`, puts the new ones in place, applies the database migrations and checks that the new version works. If the migrations change tables, a copy of those tables is taken first. If an error occurs, the panel restores the previous files and tables and reports the error under **Control Panel**. See "Steps" for details. While the site shows the maintenance page, agents are told "being updated" and try again in a minute without losing their reports.

- **A server without internet:** download `custos-server-X.Y.Z.zip` from the releases page on your computer. Under **Control Panel**, expand "Update from a file", choose the file and press **Upload and update**. The daily check of the releases can be turned off in the same block.
- If cron does not work, the update does not start, and the page says so. Fix cron (step 12) or update over SSH.
- If the site says "No permission to change …", some files were once unpacked as root. Run the command the site shows (`chown -R …`) as root and press the button again.

**Over SSH.** As the site user:

```bash
cd ~/htdocs/custos.lan/server
php8.4 bin/update.php
```

The script uses the same GitHub release channel as the site. It shows the installed and the new version and asks `Update the control panel to X.Y.Z? [y/N]`. Answer `y` and press Enter.

✅ At the end: `[ok] The site is updated: … -> …`. The script does the same as the button on the site and puts the old version back by itself on an error, too.

- **A server without internet:** upload `custos-server-X.Y.Z.zip` to the folder `custos.lan` (as in step 6) and run:
  ```bash
  cd ~/htdocs/custos.lan/server
  php8.4 bin/update.php --package='../custos-server-X.Y.Z.zip'
  ```
  Replace `X.Y.Z` with the version of the downloaded ZIP.
- **Return to the previous version** (the one installed before the last update): `php8.4 bin/update.php --rollback`. If the update changed database tables, the script lists them and warns that what was written to them after the update is lost.
- **The site keeps showing "The control panel is being updated".** Wait 2 minutes: if the update was interrupted (for example, the server was restarted), cron puts the old version back by itself. If the page stays, run `php8.4 bin/update.php --check` in the `server` folder and send what it prints.

**Only for experimental 2.0.2 installations with schema 028 or 029 on Linux.** This unpublished build and the new build with schema 030 have the same version number. The panel will not offer the update automatically. From earlier versions, follow the normal upgrade procedure without `--force`.

Keep the old ZIP and [back up the database, settings and keys](RECOVERY.en.md). A successful reinstall replaces the previous rollback point. Check the new ZIP's SHA-256 against the digest for the build with schema 030. Run these commands as the site user from the `server` directory.

```bash
php8.4 bin/update.php --package='../custos-server-2.0.2.zip' --force
php8.4 bin/update.php --self-test --expect=2.0.2
```

After the self-test passes, confirm that `schema_migrations.version` contains `030_storage_report_failure.sql` and that `storage_sets` has a `report_failed` column. When upgrading from 028, the updater runs `029_task_report_summary.sql` first. If migration 029 is already recorded, the updater skips it even if the file has changed. Keep its entry and compare the latest task results with the run history.

To undo the last update, run `php8.4 bin/update.php --rollback`. Restoring tables discards any changes made to them since the update.

**If you already extracted the archive over an existing installation.** Update the database schema after replacing the files. As the site user, open the site's `server` directory and run:

```bash
php8.4 bin/migrate.php
```

Use the PHP version selected for the site in CloudPanel. The script applies pending migrations. For example, an upgrade from 1.5.0 to 1.5.1 prints `Applied migration 016_problem_views.sql`. A second run prints `Database schema is up to date`. Once the command succeeds, open the home page.

For a version older than 0.4.11, see the [upgrade history](UPGRADE-HISTORY.en.md). See the [changelog](CHANGELOG.md) for changes in published versions.

### Deploy client updates

In **Manage → Updates → Update packages**, **On GitHub** shows the release in the selected channel,
**On the server** lists downloaded versions, and **For deployment** shows the version machines will receive.
Downloading a package, assigning it for deployment and sending the update command are separate actions.

1. In the platform row, select **Download ZIP** for the version shown, or open **Upload a file** and choose the client ZIP
   containing `manifest.json`. Get the package from a release that includes files for the platform.
2. If the version is not yet assigned, select **Assign <version>** in the table or under **Stored files**. Check the **For deployment** column.
3. Under **Machines**, choose all outdated machines, individual machines or a group, then select **Update CUSTOS**. Checking a machine in the table switches the target to the selected machines.
   The panel picks the assigned package for each edition. It skips machines already on that version or a newer
   one. Check the command result and the reported version in the machine table.

The panel shows download progress and the result in the package row. The list refreshes automatically.
If the connection drops, the panel checks the stored files before you decide whether to retry.

**Example for Linux Desktop installed with DEB/RPM.** In the **Linux** row, download and assign the shared
`custos-linux-<version>.zip` from a release that includes Linux Desktop packages. Check for **Agent and Desktop**
under **For deployment**. Agent-only ZIPs cannot update a packaged Desktop installation.
Select the machine and choose **Update CUSTOS**. The client downloads the matching DEB or RPM over HTTPS
from GitHub Releases and verifies its size and SHA-256 against the metadata in the ZIP.

If the machine cannot reach GitHub, install the downloaded DEB/RPM locally. An upgrade from 1.5.0 or earlier
also requires an initial local installation. For a service installed separately from an archive, this panel
command updates only the service. [Linux Desktop guide](../client/linux/desktop/README.md#update-or-remove-the-package)

**First installation.** Open **Installers for new machines** to download the Windows EXE, macOS PKG or
Linux Desktop DEB/RPM to the server. The panel fetches only missing files for the selected release.
Command-line installation of the Linux agent uses the ZIP. For an offline panel, use **Upload a file**
with the original EXE, PKG, DEB or RPM filename. **Connect → Desktop client** offers the newest locally saved
installer for each format and architecture. Use **Stored files → Client installers** to remove individual installers. Saving or deleting
an installer does not change the update ZIP assigned to registered machines.

**7-Zip.** To upload manually, choose the EXE installer and enter its version. **Update 7-Zip** deploys the
newest stored installer to machines running the standard Windows client.

## What to keep in backups

- the `custos` database;
- `server/config/config.php`;
- `server/config/keys/`: the server key. If it is lost, every agent stops trusting the server and has to register again.
- `server/var/packages/` if you want to keep update packages and client installers for offline use.

Keep a record of the site URL and the nginx and cron configuration. For HTTPS, keep a valid certificate and key or arrange to issue a new certificate for the same name.

To move the panel or recover after a server loss, use the [panel recovery guide](RECOVERY.en.md).

## Without CloudPanel

### Debian and Ubuntu: one command

On a clean Debian 12, Debian 13, Ubuntu 24.04 or Ubuntu 26.04 server (the desktop edition works too), the script `install.sh` installs everything: nginx, MariaDB, PHP, the site user `custos`, the database with a random password, `config.php`, the nginx site and cron. Download `install.sh` and `SHA256SUMS.txt` from the same current **CUSTOS Control Panel** [release](https://github.com/openpass1/custos/releases) (**CUSTOS Monitor** for 1.x). On Debian, log in as root (`su -`) before entering the download directory and omit `sudo`. On Ubuntu, enter the download directory and use `sudo` as shown:

```bash
awk '$2 == "install.sh"' SHA256SUMS.txt | sha256sum --check - &&
  sudo bash install.sh
```

The script asks for the site address (it suggests `http://server-IP`) and the login and password of the first administrator.

✅ When installation finishes, the script shows the panel address, the client connection string and the file locations. The site is in `/var/www/custos/server`, the database password is in `config/config.php`.

- Running it again is safe: settings, keys, the database and users stay.
- Updating: with "Update the control panel to …" under Updates, or `sudo bash install.sh --update`. The script downloads the newest release, checks its SHA-256 and installs it with `bin/update.php`, like the button of the site: if anything fails, the old version comes back by itself. Without access to GitHub: `sudo bash install.sh --update --package=custos-server-1.5.2.zip`.
- For a site with a matching DNS name, use `--https`. The installer requests a certificate before giving out a connection string. If this fails, restrict access to the site, check DNS and nginx, and retry. Existing HTTP listeners can still be active. Check certificate trust and renewal (`certbot renew --dry-run`) before connecting agents.
- If the server cannot reach GitHub, download the package (step 1), put it next to the script and run `sudo bash install.sh --package=custos-server-1.5.2.zip` (with the name of your file).
- All options: `bash install.sh --help`.

Then check the site and the agent as in parts 6 and 7 (steps 13–17). Run the commands there as the site user (`su - custos`, then `cd /var/www/custos/server`) and type the PHP version the script named in the line `[ok] PHP 8.x`.

### By hand (other systems)

An example for Ubuntu 24.04 (PHP 8.3, MariaDB, nginx). Other systems need the same parts: PHP 8.3 or newer with PHP-FPM and the extensions `pdo_mysql`, `curl`, `mbstring`, `openssl`, `zlib`; MariaDB 10.11+ or MySQL 8.0+; nginx. Debian 12 has PHP 8.2, which is not enough: install PHP 8.4 from the packages.sury.org repository and type `php8.4` everywhere.

Every command in this section runs **as root** unless marked otherwise. The site runs as a separate user `custos`, like in CloudPanel.

**Step N1. Packages.**

```bash
apt update
apt install -y nginx mariadb-server php8.3-fpm php8.3-cli php8.3-mysql php8.3-curl php8.3-mbstring unzip
```

**Step N2. Site user and folder.**

```bash
adduser --disabled-password --gecos "" custos
mkdir -p /var/www/custos
chown custos:custos /var/www/custos
```

**Step N3. Database.** Make up your own password instead of `PASSWORD` and write it down:

```bash
mariadb -e "CREATE DATABASE custos CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci; CREATE USER 'custos'@'localhost' IDENTIFIED BY 'PASSWORD'; GRANT ALL ON custos.* TO 'custos'@'localhost';"
```

**Step N4. PHP-FPM as the site user.** Create the file:

```bash
nano /etc/php/8.3/fpm/pool.d/custos.conf
```

with this content:

```ini
[custos]
user = custos
group = custos
listen = /run/php/php8.3-fpm-custos.sock
listen.owner = www-data
listen.group = www-data
pm = ondemand
pm.max_children = 10
php_admin_value[upload_max_filesize] = 256M
php_admin_value[post_max_size] = 260M
```

**Existing installations.** Panel upgrades preserve web server settings. An older 100 MiB limit can reject a two-architecture ZIP before PHP receives it (HTTP 413). If you installed with `install.sh`, check the settings above in `/etc/php/<version>/fpm/pool.d/custos.conf` and the nginx limit below in `/etc/nginx/sites-available/custos`. Preserve local customizations, validate the configuration and reload PHP-FPM and nginx. Downloads made directly by the panel from GitHub do not require this change.

```bash
systemctl restart php8.3-fpm
```

**Step N5. nginx.**

```bash
nano /etc/nginx/sites-available/custos
```

Wall links and one-time installer URLs contain secrets. Define the log format in the nginx `http` context, outside the `server` block. An update preserves existing site and proxy settings, including those managed by Certbot. Check every access log, including HTTPS redirects. Error logs may still include URLs. Restrict access to them, redact them before sharing and revoke any exposed links.

```nginx
log_format custos_safe '$remote_addr $time_iso8601 "$request_method" $status $body_bytes_sent';
server {
    access_log /var/log/nginx/custos-access.log custos_safe;
    listen 80;
    server_name custos.lan;
    root /var/www/custos/server/public;
    index index.php;
    client_max_body_size 260m;   # agents need 10m; more is needed to upload update packages through the site

    location / {
        try_files $uri /index.php?$query_string;
    }

    # Styles, scripts, fonts and icons stay in the browser: pages open without asking for them again.
    # A file that changed gets a new address from the site, so nothing old is shown after an update.
    location /assets/ {
        expires 30d;
    }

    location = /index.php {
        include fastcgi_params;
        fastcgi_param SCRIPT_FILENAME $document_root$fastcgi_script_name;
        fastcgi_pass unix:/run/php/php8.3-fpm-custos.sock;
    }

    location ~ \.php$ {
        return 404;
    }
}
```

```bash
ln -s /etc/nginx/sites-available/custos /etc/nginx/sites-enabled/custos
nginx -t
systemctl reload nginx
```

✅ `nginx -t` says `syntax is ok` and `test is successful`.

**Step N6. Package and installation.** Download the package (step 1) and upload it to `/home/custos/` (WinSCP with protocol SFTP, or `scp custos-server-1.5.2.zip root@server-address:/home/custos/` with the name of your file). Then, **as the site user**:

```bash
chown custos:custos /home/custos/custos-server*.zip
su - custos
cd /var/www/custos
unzip -o ~/custos-server*.zip
rm ~/custos-server*.zip
cd server
cp config/config.example.php config/config.php
nano config/config.php
```

In `config.php` fill in the same as in step 10 (database `custos`, user `custos`, the password from step N3, the site address, the time zone). Then:

```bash
php8.3 bin/install.php --language=en
exit
```

✅ The output is as in step 11, every line starts with `[ok]`.

**Step N7. Cron** (as root):

```bash
echo '* * * * * custos /usr/bin/php8.3 /var/www/custos/server/bin/cron.php' > /etc/cron.d/custos
```

Then check the site and the agent as in parts 6 and 7 (steps 13–17), typing `php8.3` instead of `php8.4`; the site folder is `/var/www/custos/server`. Updating: unpack the new package over `/var/www/custos` as the user `custos` and run `php8.3 server/bin/migrate.php`.

**HTTPS (optional).** If the site has a public name: `apt install -y certbot python3-certbot-nginx`, then `certbot --nginx -d your.domain`. Change `url` in `config.php` to `https://...`.

If the site is in a subfolder or behind a reverse proxy, the part of the path from `/api/v1/` on must reach PHP unchanged: agent signatures are checked against it. List the proxy addresses in `trusted_proxies` in `config.php`.
