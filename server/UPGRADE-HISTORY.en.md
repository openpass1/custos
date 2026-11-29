# CUSTOS Monitor upgrade history

[По-русски](UPGRADE-HISTORY.md)

These notes cover early Monitor versions. For a current installation, follow the [current update instructions](INSTALL.en.md#updating).

**By hand (versions before 0.4.11).** **Do not delete the old `server` folder:** the new package is unpacked over it. It holds the settings and the server key. If the key is lost, every connected agent stops trusting the server and has to register again.

1. Download the new package `custos-server-X.Y.Z.zip` ([step 1](INSTALL.en.md#part-1-download-the-package-on-your-computer)) and upload it to the folder `custos.lan` ([step 6](INSTALL.en.md#part-3-upload-the-package-to-the-server)).
2. Over SSH as the site user:
   ```bash
   cd ~/htdocs/custos.lan
   unzip -o custos-server*.zip
   rm custos-server*.zip
   php8.4 server/bin/migrate.php
   ```

✅ The last command prints `[ok] Database schema is up to date` or `[ok] Applied N migration(s)`.

After updating, open Home: the new version is shown at the bottom of the page. If "Needs attention" shows a red message about cron, check [step 12](INSTALL.en.md#part-5-cron-in-cloudpanel): since version 0.2.0 missed runs are not checked and no messages are sent without cron.

The settings (`config/config.php`), the server keys (`config/keys/`) and the `var/` folder are not in the package, so unpacking over them leaves them alone.

**Version 0.3.0 (management).** `migrate.php` applies migration `003`. New:
- the Updates page: once a day the server asks `api.github.com` for a new 7-Zip version. If the server has no internet access, turn the check off on the same page and upload the 7-Zip installer by hand;
- uploaded update packages and 7-Zip installers are kept in `server/var/packages/`;
- a CUSTOS update package is uploaded through the site. If it is larger than the PHP limit, the site says so; the limit is raised in CloudPanel: site → **Settings** → **PHP Settings**, `upload_max_filesize` and `post_max_size`, for example `100M`.

**Version 0.4.0 (analytics and integrations).** `migrate.php` applies migrations `004` and `005` and creates two tokens (lines `[ok] Generated zabbix_token ...` and `[ok] Generated wall_token ...`). New:
- Home has a heat map of results for 30 days, the task page has charts, the machine page has a "Storages" block with a forecast of when the space runs out;
- a storage warning: when the forecast says the space runs out within 14 days, Home shows a "space" problem and one message is sent. The limit (or 0 to turn it off) is in Settings → Thresholds;
- Runs has a "Download CSV" button (for Excel);
- Zabbix and the wall screen (part 10);
- the user profile: click your login at the top right for language, theme and password. The default language for everyone is set under Settings → General;
- the site icon in the browser tab.

Nothing has to be set up. If the site runs without CloudPanel, check the nginx block: `favicon.ico`, `favicon.svg` and `assets/vendor/chart.umd.min.js` must be served from `server/public` like the other files (the example in [Without CloudPanel](INSTALL.en.md#without-cloudpanel) does this).

**Version 0.4.1.** No migrations. A new storage warning limit applies as soon as the settings are saved, not an hour later. Long pages get a "Back to top" button at the bottom right.

**Version 0.4.2.** `migrate.php` applies migrations `006` and `007`: the default heartbeat interval is now 20 seconds instead of 60, and a machine counts as "offline" after 15 minutes instead of 60. A site that had the old values of 60 gets the new ones; values chosen by hand stay. Also in this version:
- in the task and template editors, "Create task" and "Save" send the form again (they silently did nothing when the schedule was not "by timer");
- Settings → General: a connection string, the server address and the registration code in one line for the program on the machine; hints for the heartbeat interval and "offline";
- a disabled machine contacts the site every 5 minutes, so it comes back sooner after it is enabled (needs a client with this change);
- the example path of sources and destinations follows the chosen kind;
- "Replace password" looks like a link. SSH keys and cloud drives cannot get a password from the site: they are made on the machine.

**Version 0.4.3.** No migrations. Settings → General keeps one connection string: it holds both the server address and the registration code. The separate "Server address" and "Registration code" fields are gone. `bin/install.php` prints the connection string at the end as well, and the fake agent takes it in `--connect='...'`. When there is nothing to update (the machines already run this version or newer), the site says so in a plain message, not in red.

**Version 0.4.4.** No migrations. Pages are put in order (the first part of the new look):
- a machine page starts with the name, the state and the main buttons, "Add task" and "Agent settings"; rare actions (inventory, rename, group, disable, delete) are in the "More" menu, and rename and group open a small dialog;
- one line under the name sums the machine up (group, OS, IP, versions, last contact); the full machine details fold into "Machine details";
- a task row has one button ("Run" or "Stop") and the rest under "⋯"; the task page has the same: the main button, "Edit" and "More";
- while nothing runs, one line with the nearest run replaces the empty "Now" block; empty blocks take one line;
- buttons get icons and one set of rules: blue is the main action, white an ordinary one, a red outline deletes or does something risky and asks first;
- the tables of "Machines", "Runs", "Audit log", "Users" and "Notices" sit in panels, and a row lights up under the pointer;
- the "Copy" button answers "✓ Copied".

**Version 0.4.5.** No migrations. The site answers what you do (the second part of the new look):
- the question before deleting, disabling and other important actions is asked in the site's own dialog, not in the grey browser box; the button names the action ("Delete machine"), a risky action has a red button and the focus on "Cancel";
- messages after an action float in the bottom right corner and push nothing down: a plain one goes away by itself after a few seconds, an error stays until it is closed; disabling, enabling, renaming a machine and changing its group now say so too;
- a pressed button shows that the site is working, and a second click does not send the command again;
- in live blocks a task row that changed lights up for a moment, a new problem or run fades in, a progress bar glides to its new value, and "running" has a pulsing dot;
- a row of the machine, task, run and template tables opens with a click anywhere in the row;
- "More" menus and dialogs fade in, "Machine details" and other folded blocks open smoothly, pages change with a short cross-fade (Chrome, Edge, Safari; Firefox may stay as before);
- with Windows animation effects off (or "Reduce motion" on another system) the site shows everything without animation, and the bottom of the page says that effects are off and where to switch them on.

**Version 0.4.7.** No migrations. Navigation (the third part of the new look):
- the top menu bar stays at the top while the page scrolls; on a wide screen (1440 pixels and more) all sections stand in the middle, on a narrower one the rarer sections (templates, updates, users, audit log, settings) are under "Manage", on a tablet or phone all of them open with the ☰ button;
- there is no "Profile" page any more: everything moved to the menu under your login at the top right: theme (same as the system, light, dark), language, "Change password" (opens a dialog) and "Log out"; after a choice you stay on the same page. An old bookmark to `/profile` opens the home page;
- on a phone the lists of machines, tasks, runs, problems and notices are shown as cards, with no sideways scrolling; menu items and row buttons are bigger for a finger.

**Version 0.4.8.** No migrations. Big forms (the last part of the new look):
- task editor: a table of contents on the left marks the current section and jumps to any section; rarely changed sections ("Compression, encryption, verification", "Reliability and log", "Events before and after", account passwords) are folded into one line with a summary of what is set; the backup type is chosen on cards. When saving finds errors, all sections are open and the table of contents puts a red dot on the section with the error;
- Settings → General: each group (General, Thresholds, Retention, Allowed networks) has its own Save button, short fields stand in several columns, and units (min, days, %) are written inside the field;
- Machines: one table with groups as heading rows; above it "All", "With problems", "Running", "Offline" with counts and a search by name (they work at once, without reloading);
- Home: the 30-day heat map moved up under "Needs attention"; the Tasks tile has a bar of states with words;
- the notice "New machine … waits for approval" becomes read by itself once the machine is approved. Close older ones with "Mark all as read".

**Version 0.4.9.** No migrations. The task and template editor knows cloud drives (Google Drive, Yandex Disk, Dropbox; client stage 4b). A cloud drive account is connected only in CUSTOS on the machine itself, in the browser; the site chooses an account already connected there and cannot create one. 7z and a mirror are not available for a cloud drive; the archive can be written in parts ("Part size, MB"). A template keeps no account: when it is applied, each machine gets the account of that service connected on it; if there is none or several, the site says so.

**Version 0.4.10.** No migrations. Pages refresh themselves, no F5 needed: every 10–15 seconds the site quietly reads the data again and changes only what changed.
- Machines: a new machine shows up under "Awaiting approval" by itself, and once approved its tasks appear in the list as soon as the agent sends them. The numbers on "All", "With problems" and the other buttons follow too; the chosen button and the search text stay;
- the machine page: besides problems, "Now" and tasks, the head (online, last contact, the Approve and update buttons), "Machine details", "Storages", "Recent runs" and "Commands" (sent → done) are refreshed as well;
- the task page (state, progress, problems, expected runs, runs, commands, "change not confirmed by the agent yet"), the run page (while it runs or while its log, also a requested one, is missing), Runs, Problems, Notices, the machine list of Updates and of a template, Agent settings;
- the menu numbers (Machines waiting for approval, Problems) and the bell are refreshed on any of these pages;
- what you are working with is left alone: an open "More" menu, selected text, an open question dialog, a folded or unfolded block stay as they are. A form in which you changed something (agent settings, machine ticks in Updates) is no longer refreshed until it is sent. The task and template editors never refresh themselves;
- these requests do not extend the login: an open page does not prevent the logout after inactivity.

Also in this version: the logout after inactivity is set on the site, Settings → General → "Log out after inactivity of", in days; 7 days by default (it used to be 8 hours), 0 = never log out for inactivity. The login still ends with "Log out" and when the browser is closed. The `session_timeout_hours` line of `config.php` is no longer used and can be deleted.

**Version 0.4.11.** No migrations. The site updates itself: with "Update the site to …" under Updates or with `php8.4 bin/update.php` (the Updating section above). Install this version by hand; the next ones go that way. Also in this version:
- once a day the site looks at the CUSTOS releases on GitHub, of the site and of the Windows program, and tells about a new version in the bell. The check can be turned off in the "Monitoring site" block (a server without internet); the 7-Zip check is turned on and off separately, as before;
- the CUSTOS block has an "On GitHub" line and a "Download X to the server" button: the site downloads the program's update package from GitHub, checks its checksum and signs it like an uploaded one. You make it current, as before;
- while the site is being updated (usually less than a minute), pages show "The site is being updated" and open by themselves, agents repeat their requests a minute later, and Zabbix and the wall screen see the site as unavailable for that time;
- `bin/cron.php` runs an update asked for on the site instead of its usual pass.

**Version 0.4.12.** No migrations. Update it with "Update the site to …" or `php8.4 bin/update.php`. The task and template editors have two new fields for a folder, a network folder and a USB disk: "WORM on the NAS, days of protection" and "Locked after, h from writing" (for the program with WORM support on a NAS). With WORM a task writes only archives or a separate folder for each backup: a mirror and a shared folder without compression are not saved, and the site tells why. The site now checks the same for S3 with protection from deletion (Object Lock).

**Version 0.4.13.** No migrations. Update it with "Update the site to …" or `php8.4 bin/update.php`. The speed limit of a destination in the task and template editors is now typed in MB/s (tenths allowed: 1.5), as in the program. Limits already set do not change: 500 KB/s shows as 0.5 MB/s and stays 500 KB/s unless it is changed. A task with WORM on a NAS or S3 Object Lock is not saved if its retention would delete backups before their protection is over: the site says what to set, as the program does. The "disconnect the network folder after copying" box is gone: the program always ends its logon to the share after a run anyway.

**Version 0.4.14.** No migrations. Update it with "Update the site to …" or `php8.4 bin/update.php`. The agent settings have a new field "Keep run history on the machine, days" (365 by default). The program keeps its run history apart from the logs from the version with this field on; an older one keeps it as long as the logs, and the site says so under the field.

**Version 1.0.0.** The first public release: the same code as 0.4.14, no migrations. Update it with "Update the site to 1.0.0": the site finds the release on GitHub by itself and tells about it in the bell. From now on new versions of the site and the program come out on the [Releases](https://github.com/openpass1/custos/releases) page (tags `server-v…` and `client-v…`).

**Version 1.0.1.** No migrations. Update it with "Update the site to 1.0.1" or `php8.4 bin/update.php`. Each tile at the top of the dashboard opens its own page:
- "Machines": the machine list, as before;
- "Tasks": the new "Tasks" page with all tasks of all machines in one list, errors and missed runs first, then warnings, running, other, OK and disabled. The buttons above the list are the parts of the tile ("Errors and missed", "With warnings", "Running", "Other", "OK", plus "Disabled"), with a search by task or machine. The "Machines" page links to it with "All tasks";
- "Least free space": the page of that machine, scrolled to "Storages", with that destination outlined;
- "Written in a day": "Runs" for the last 24 hours. The run list now also says how much its runs wrote in all: opened from this tile, the same figure as on the tile.

**Version 1.0.2.** No migrations. Update it with "Update the site to 1.0.2" or `php8.4 bin/update.php`. The days of a monthly schedule in the task and template editors are picked in a small calendar: 1–30 and "last day of the month". The 31st is gone; a task with it shows "last day of the month". A month without the chosen day (30 February) runs on its last day: so counts the program from version 1.0.1 on, and so the site expects runs and reports missed ones. A program older than 1.0.1 skips such a month.
