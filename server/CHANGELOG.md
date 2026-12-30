# Changelog: CUSTOS Control Panel

One section per release, newest first. The section of a version is the text of its `server-v…` release on the
[Releases](https://github.com/openpass1/custos/releases) page, word for word.

How to write it:
- Groups in this order: **Added**, **Improved**, **Fixed**, **Removed**. Leave out a group with nothing in it.
- One short line per item (up to 140 characters): what the user gets. No explanations, no "before, it did …".
- New items go under the version at the top while it is not released; if the version changes before the release,
  rename that heading. Once a version is released, start a new section above it.
- The version at the top is always `VERSION` in `src/App.php`.

`.github/release-notes.sh` prints the text of a release and checks these rules; CI runs it on every change.

## 2.0.2

### Added
- Review machines, schedule changes and skipped recipients before confirming a template distribution.
- Compare installed components with the versions listed in a newer Control Panel package.

### Improved
- See a warning before signing in over unencrypted HTTP.
- Wall refreshes no longer send the display token in the URL. New nginx installations keep links out of access logs.
- See known omissions separately from successful integrity checks when reviewing backups and recovering files.
- Identify interrupted backups and missing application copies in the dashboard, wall display and monitoring integrations.
- Review conflicting template edits before deployment and retain the task link when replacing a registered machine.
- Linux tasks that require local recovery now show the commands or snapshot instructions for that backup.
- See interrupted application backups and compare the latest attempt with the last verified copy at each destination.
- See urgent incidents and live jobs together. Filter the heat map by group or repeated failures and open a day in the journal.
- Calendar tasks wait for a scheduled run and its grace period before warning about old copies. A fixed age limit is still available.
- Check what each destination received and why folder management may require HTTPS or local permission.
- Rotate all wall incidents, see stale reports and hide sensitive names on a shared display.
- Owners can check installed PHP, PHPMailer and Chart.js versions and see the last successful release check in Updates.
- Email notifications use PHPMailer 7.5.3.
- Task charts use Chart.js 4.6.4.
- The Windows installer includes the PHP 8.5.14 security update.
- Set machine history to 7, 14 or 30 days per account and browser, or let it fit the available space automatically.
- The wall display uses larger machine names and clearer labels for problems, running tasks and free space.

### Fixed
- Keep failed writes and database exports visible on matching backup sets after the detailed run reports expire.
- Refresh task results and backup sizes from retained reports when upgrading the Control Panel again after a rollback.
- Keep the latest task result and size in Zabbix after history expires. Hide links to expired reports in the Panel.
- Keep queued templates for a compatible agent when cloud storage or path shortening support changes before delivery.
- See the last requested template revision and its outcome separately. Retry undelivered requests even after history cleanup.
- Ignore unchanged agent defaults and show accented cloud account names and apostrophes in template previews.
- Keep an error or warning visible when two backups have identical start, finish and receipt times.
- Keep the latest task result and open incidents consistent when the same machine sends multiple reports at once.
- Stop a queued template if a selected cloud account changes before delivery. Review older queued cloud templates again.
- Keep the password on the machine when replacing a pending template update with an empty password field.
- Check database snapshot integrity before rollback and keep the site in maintenance mode after an interrupted manual rollback.
- Preserve the original Panel identity on reinstalls by requiring an explicit choice after permanent key loss.
- Detect outdated task controls, stale editing forms and changed definitions after agent re-registration.
- Match inventory checks to the configured destination even when a task moves to another storage location.
- With --https, issue the connection string only after certificate setup and a matching site address.
- Restore database snapshots containing problem history, including snapshots created by earlier Panel versions.
- The wall reports an incomplete write when the matching backup set has known omissions.
- Keep the warning for an incomplete set when an older agent only checks its bytes.
- Keep proxy passwords, tokens and sensitive error details out of notification history and diagnostic messages.

## 2.0.0

### Added
- Delegate specific operations on a managed Linux machine within the permissions granted by its local administrator.
- Browse approved folders, test write access and set up database and Helper 2 tasks on a Linux agent.
- Review application backup plans and start approved WordPress and Dovecot tasks on Linux.
- Share a ZIP of restored files on Linux with the local custos-restore group.
- Start Yandex Disk and Dropbox sign-in for Linux agents with local permission.

### Improved
- Use the redesigned CUSTOS Control Panel to manage machines, tasks, backup history and updates.
- Show which update packages match each machine, including Linux Desktop installations.
- Distinguish DNS errors from GitHub outages and retry update checks after temporary failures.

## 1.5.6

### Added
- See the operating system, client type and version in separate columns and expand the OS details on the Machines page.
- Search machines by operating system or client type, including Legacy and the Linux installation type.

### Improved
- Show whether a Linux agent runs on its own, comes with CUSTOS Desktop or has a separate desktop app.

### Fixed
- Distinguish client installers from update packages when showing which files are already on the server.
- Keep backup inventories, free space and verification results tied to the correct task settings and destination.
- Keep pending schedule checks after a monitoring interruption and prevent late reports from clearing newer problems.

## 1.5.5

### Added
- Configure S3 Object Lock in tasks and templates.

### Improved
- Filter the stored update files by name or version and delete multiple selected files at once.
- Edit destinations in a compact list and see when path shortening can be used.
- Enter a full WebDAV address and see how to connect cloud drives from Linux Desktop or the command line.
- Choose the days of the week for tasks that run on a timer.

### Fixed
- Keep the Stored files section open and return to the same part of the list after deleting a file.
- Save mirror tasks without archive settings that the agent would reject.
- Describe the macOS copy permissions as Unix ownership and permissions.

## 1.5.4

### Added
- Turn path shortening on or off for supported file backup tasks in Monitor.
- See path check results from agents for the current task settings, including conflicts and incomplete checks.

## 1.5.3

### Added
- Download a newer Windows Monitor installer directly from the Updates page.
- Show the wall overview alone or rotate it through all machine pages at a configurable interval.

### Improved
- Use the CUSTOS shield with a machine management badge in the web panel and Windows installer, app and Start menu.
- Show open problems, run outcomes for the past 24 hours and storage forecasts on the wall overview.

### Fixed
- Open the Windows Monitor installer without an error before the administrator password page.
- Download client updates directly to disk and keep other Monitor tabs responsive during the download.
- Find published Monitor updates by tag when GitHub omits them from the release list.

## 1.5.2

### Added
- Restore previous backup start times from Optimization settings. Keep three changes per machine and three bulk changes.

### Improved
- Drag task start times on a 24-hour ruler with a live time label in the renamed Optimization section.
- Group network storage by host or mount. Folders on the same host share one settings entry.

### Fixed
- Highlight complete rows in backup verification and update packages, including the first column.

## 1.5.1

### Improved
- View all shared storage in one calendar with daily run, overlap and overrun indicators. Filter all load reports with one selection.
- Set any backup window with sliders or exact times. Edit start times in compact, expanded machine rows.
- Review every task with verification enabled and manage network folder groups in Analytics settings.
- Clear your Problems badge by viewing new failures and delete individual problem records after confirmation.

### Fixed
- Return to the machine after queuing a task deletion and use the same server download label for Linux Desktop installers.

## 1.5.0

### Added
- Install CUSTOS Monitor on Windows 10 and 11 with one offline x64 installer.
- See actual runs, 90-day forecasts and overlaps on shared storage in one load calendar.
- Arrange and apply backup start times across machines, with a configurable window and an Undo action.
- Compare run durations and source sizes, review verified backup dates and track when backups finish past the window.

## 1.4.6

### Added
- Save Windows, macOS and Linux Desktop installers on Monitor and download them from the Connect page, including on offline networks.

### Improved
- Connect desktop clients with a shared connection string or open the separate command for headless Linux servers.
- Start a task template with a full backup and one empty source and destination ready to fill in.

### Fixed
- Keep field labels, add buttons and hints readable in the template editor, including on narrow screens.

## 1.4.5

### Improved
- View update packages by platform, see which versions are assigned for deployment and upload CUSTOS or 7-Zip from one place.
- Update a mixed selection of CUSTOS clients with one button. Ticking a machine switches the target from all outdated to selected machines.
- Group problem reports with the affected machine, task, dates and notification status on desktop and mobile.

### Fixed
- Give update buttons consistent spacing and keep long action labels visible on narrow screens.
- Vertically align task details, status badges and actions in task and machine lists.

## 1.4.3

### Added
- Choose Stable or Preview for CUSTOS Monitor and client releases discovered on GitHub.

## 1.4.2

### Added
- Linux agents that support cloud drives can use Google Drive, Yandex Disk and Dropbox as task destinations.
- Find a Linux task's backup sets, restore files to the agent, request status and stop the restore from the site.

### Fixed
- Improve text and button contrast for pending machines in the Graphite and Blue colour schemes.

## 1.4.1

### Fixed
- The Linux package can be downloaded from GitHub under Updates before adding the first Linux machine.
- The Linux install command downloads the archive on CloudPanel and other nginx setups that serve .gz URLs as static files.

## 1.4.0

### Added
- **Install** page and **Add a machine** button: how to connect a new Windows, Mac or Linux machine.
- Linux servers install CUSTOS with one command copied from **Install**: it downloads the program from this site and connects it.
- Machines with CUSTOS for macOS or Linux are marked **macOS** or **Linux** across the site.
- **Updates** take packages of CUSTOS for macOS and for Linux, uploaded or found on GitHub, each in a section of its own.
- A Mac or a Linux server is offered only its own update packages and never 7-Zip.
- The task editor of a Mac or a Linux server shows its own paths and its own snapshot: APFS, or LVM, btrfs and ZFS.
- **Snapshots** block on the page of a Linux machine, with the command to fix a volume group without room.
- A problem and a notification when a Linux volume has no room for a snapshot; it closes once snapshots work again.

### Improved
- A network folder may also be written as `//server/share`, as macOS writes it.
- The settings of a Linux machine leave out the program password, the tray icon and other users, which it does not have.

## 1.2.1

### Improved
- Pages open at once, without the dissolve between them.
- The press effect on buttons is quick again, with Material 3 timing.

### Fixed
- The logo is visible in the **Blue** colour scheme.
- Clicks are no longer lost when the mouse moves slightly during a press.
- Clicks are no longer lost on blocks that refresh themselves.
- Quick clicks in Chrome on Windows soon after a page opens are no longer lost.

## 1.2.0

### Added
- Machines with CUSTOS for Windows 7 and 8.1 are marked **Windows 7, 8.1** across the site.
- Such machines are offered only what their edition supports: no cloud drives and no 7-Zip update.
- **Updates** take packages of the Windows 7 and 8.1 edition, uploaded or found on GitHub.
- **Colour** in the user menu: Neutral grey, Graphite, Blue, Warm or Sepia, each light and dark.

### Improved
- Neutral grey backgrounds and cards instead of slightly blue-violet ones.
- Smoother press effect and page changes.

## 1.1.1

### Added
- Search of machines and tasks in the top bar; the **/** key jumps to it.
- Light/dark switch in the top bar.
- Bottom navigation bar on phones.
- A running task shows its progress in the task list of its machine.

### Improved
- New Material Design 3 look: navigation rail, rounded cards, new icons, buttons and fields.
- Thicker progress bars that move smoothly.
- Animations follow the system setting to reduce motion.
- Smooth moves between sections; the tabs of **Settings** stay in place.
- Monthly schedule: days are picked in a calendar of 1–30 and **last day of the month**.
- `install.sh` and the nginx example let browsers cache styles, fonts and icons for 30 days.

### Fixed
- A monthly schedule on the 29th or 30th no longer skips February.
- Letters no longer change their shape a moment after a page opens.

## 1.0.1

### Added
- **Tasks** page: all tasks of all machines in one list, with filters and search.
- The run list shows the total amount written.
- **Support the project** link in the page footer.

### Fixed
- The dashboard tiles **Tasks**, **Least free space** and **Written in a day** open their own pages.

## 1.0.0

### Added
- First public release.
