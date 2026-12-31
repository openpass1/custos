# Changelog: CUSTOS for Windows, macOS and Linux

One section per release, newest first. The section of a version is the text of its `client-v…` release on the
[Releases](https://github.com/openpass1/custos/releases) page, word for word.

How to write it:
- Groups in this order: **Added**, **Improved**, **Fixed**, **Removed**. Leave out a group with nothing in it.
- One short line per item (up to 140 characters): what the user gets. No explanations, no "before, it did …".
- New items go under the version at the top while it is not released; if the version changes before the release,
  rename that heading. Once a version is released, start a new section above it.
- The version at the top is the one to type when running the Release workflow.
- One version for every system. An item for one system only starts with its name (`Windows:`, `macOS:`, `Linux:`);
  a release carries the files of the systems that changed, so the others skip it.

`.github/release-notes.sh` prints the text of a release and checks these rules; CI runs it on every change.

The edition for Windows 7 and 8.1 has its own file, [CHANGELOG-legacy.md](CHANGELOG-legacy.md).

## 2.0.1

### Added
- Linux: Save a separate receipt for each application backup and verify the selected date before restoring files and SQL.
- Linux: Use the built-in profile to back up Nextcloud 32.0.15 or 32.0.5 and restore it to a clean installation of the same version.
- Review Helper 2 backup retention on the desktop and see which copies must be kept.
- Windows x64: Manually remove one eligible Helper 2 ZIP on a fixed NTFS disk after review. The two latest copies are always kept.

### Improved
- Stop a Helper 2 backup if a destination lacks its last confirmed copy or the approved database selection has changed.
- Windows and Linux desktop users can try a restore to an empty folder with a receipt from the service history.
- The task preview now reminds you to pause application writes when backing up files and databases together.
- Review local account mappings and open settings before importing tasks. Imported tasks start disabled by default.
- Identify incomplete backups before recovery and see a warning after files have been restored.
- See when files and databases may reflect different times and how to repeat a restore that skipped files.
- Recovery plans now show database import steps only for usable exports, even when server roles are restored separately.
- Linux: Use the commands in the task preview to list backup dates and test a restore in a separate folder.
- Linux: Application checks now show interrupted attempts separately from the last verified backup at each destination.

### Fixed
- Restore reports now mark the backup as incomplete when a file version required for the selected date is missing or damaged.
- Keep queued backups after a clock correction and wait until their scheduled time before starting them.
- Keep expired backups from starting after a clock correction and restart if the queue could not remove them.
- Leave cloud app settings unchanged when a missing agent key blocks a task import.
- Reject a Control Panel template when the selected cloud account name has changed since review.
- Detect file changes that preserve both size and modification time when selecting local and network files.
- Stop publication of separate backup sets when files change during a combined database and file backup.
- Linux and macOS: Show the selected SMB share in the task preview even after the temporary mount is closed.
- Keep local changes when a Control Panel template arrives with an outdated task revision.
- Reject outdated Control Panel commands after a task is replaced by an import or a newer template.
- macOS: Keep the installed agent when a package cannot safely reuse protected configuration files.
- Linux: Reconnecting, switching or resetting a Control Panel connection now stops if the binding changed during confirmation.
- Linux: If an application backup fails on one disk, only copies that reached their final location are marked as verified.

## 2.0.0

### Added
- Back up SQL Server, SQLite, Firebird, Oracle and MongoDB alongside the original three database engines.
- Set up restricted SSH backups with Helper 2, review changes and select folders, exclusions and databases in the desktop app.
- Linux: Review application backup plans and install signed profiles for approved applications.
- Linux: Grant, change or revoke Control Panel permissions on the machine from the desktop app or command line.
- Linux: Inspect filesystems and snapshot support before setting up a backup.

### Improved
- Review which tasks can be exported before transferring a mixed list of tasks to another machine.
- Check database dumps before replacing files and apply the selected overwrite policy to recovery instructions.
- Linux: Confirm the first SFTP host key in the Control Panel and test write access before saving the key.
- macOS: Keep the installed service running if an update cannot guarantee access to its existing keychain credentials.

### Fixed
- Keep program password approvals local to the connection that supplied the password.
- Linux: Allow password-protected panel and cloud commands to request approval for the current operation.
- Prevent an incomplete database dump from replacing a usable file during recovery.

## 1.7.5

### Fixed
- Windows: Prevent the idle interface from using a full CPU core, even after the window closes to the system tray.

## 1.7.4

### Improved
- Report the operating system to Monitor after the service restarts, without registering the machine again.
- Linux: Report whether the machine uses a standalone agent, CUSTOS Desktop or a standalone agent with the desktop app.
- Check mounted sources before copying files or removing older backups.

### Fixed
- Check incremental backup chains at each destination so a missing backup cannot silently restore an older file.
- Track deleted files and changes reverted to the original version in differential backups.
- Run scheduled checks even when source files have not changed and keep older backups if verification fails.
- Select the requested local MySQL or MariaDB instance on a custom port and check SQL dumps for incomplete data.
- Windows: Fix shadow copy creation on systems where the WMI helper could not start.
- macOS: Detect mounted folders missing from the APFS snapshot of the startup disk.
- Linux: Read nested filesystems from their own snapshots and stop if a previously recorded source mount disappears.
- Linux: Restore the previous installation if the upgraded service cannot start.

## 1.7.3

### Added
- Report path check results to CUSTOS Monitor for the current task settings.

## 1.7.2

### Added
- Test a task and review files whose names or paths exceed a destination's limits.
- Optionally shorten incompatible paths in file backups and restore their original names from the backup.
- Linux: Test a task and configure path shortening from the command line.

### Improved
- Open archive settings directly from a warning about incompatible paths in the desktop app.
- Add multiple files or folders as sources in a single selection in the desktop app.
- Show the Monitor connection status with an indicator and text.

### Fixed
- Refresh the open run history when a backup finishes.
- Stage individual files under short unique names so a temporary suffix does not push a valid name over the limit.

## 1.7.1

### Fixed
- Windows: Import Cobian Backup file masks correctly and repair masks in previously imported tasks.
- Windows: Refresh the source size after changing filters and count only files selected for backup.

## 1.7.0

### Improved
- Run the standard agents on .NET 11. Intel and AMD machines require x86-64-v2, including SSE4.2 and POPCNT.
- Windows: Include the runtime in the standard installer and update ZIP for offline upgrades.

## 1.6.4

### Improved
- Update the desktop interface to Avalonia 12.2.1, with improvements to rendering and text handling.
- Update the S3 SDK used by backup destinations.

## 1.6.3

### Fixed
- Prevent excessive memory allocation when an SFTP server reports invalid entry counts during a backup.

## 1.6.2

### Added
- Apply start times from the CUSTOS Monitor schedule planner while keeping newer task edits on the client.

### Improved
- Desktop: See a green indicator when Monitor is online, an amber indicator when it needs attention, or a muted cloud when unconfigured.

## 1.6.1

### Added
- macOS and Linux Desktop: See the total size of filtered source files in the task list and card, measured in the background.
- macOS and Linux Desktop: Set the 7-Zip dictionary size and thread count, and see an estimate of compression memory.

### Improved
- macOS and Linux Desktop: Select and copy multiple entries in the journal and run log, or copy the entire run log.
- macOS and Linux Desktop: Start new tasks with the Full backup type selected.
- macOS: Fit automatic 7-Zip settings to physical cores, available memory, and system memory pressure.
- Linux: Fit automatic 7-Zip settings to CPU and memory limits for both desktop and headless backups.

## 1.6.0

### Added
- Windows: See the total size of filtered source files in the task list and card, measured in the background.
- Windows: Set the 7z dictionary and thread count, and see an estimate of compression memory.
- Windows: Enable Debug diagnostics for backup runs in the program settings.

### Improved
- Windows: Select and copy several journal entries, or copy the entire log from run history.
- Windows: Start new tasks with the Full backup type selected.
- Windows: Fit automatic 7z compression settings to physical cores and available memory.

### Fixed
- Windows: Show a clear message in the regular run log when 7z compression cannot get enough memory.
- Windows: Record a 7-Zip run stopped by the user as cancelled.

## 1.5.5

### Added
- Windows: Choose Stable or Preview for standalone updates.
- Windows: Restart the backup service from the tray menu.

### Improved
- Windows: Switch the interface language from All settings and configure your cloud application from the account dialog.
- Windows: Paste the Monitor connection line in the field and confirm before switching servers.
- Windows: Restore each open window or tray icon when updating from a version that reports its visibility.

### Fixed
- Windows: Show the full local date and time on every journal entry.
- Windows: Keep actions within reach on smaller screens and centre the selected radio indicator.

## 1.5.4

### Added
- macOS: Choose stable or preview releases for standalone updates.
- macOS: Connect Google Drive, Yandex Disk and Dropbox accounts from the client, with setup for your own OAuth application.
- macOS: Start, stop and restart the backup service from the menu bar.

### Improved
- macOS: Switch the interface language from All settings without restarting CUSTOS.
- macOS: Paste the Monitor connection line inside the field and confirm before switching servers.
- macOS: Reopen a previously visible window after updating from a version that remembers it.
- macOS: Keep service settings and backup accounts under administrator control when all users can edit tasks.

### Fixed
- macOS: Show the full local date and time on every journal entry.
- macOS: Keep actions accessible in narrow windows and centre the selected radio indicator.
- macOS: Disable task actions with no selection and accept up to 3,650 days of run history.

## 1.5.3

### Improved
- Linux: Reopen the desktop window after subsequent DEB or RPM updates when the updated service connects.
- Linux: Start, stop and restart the CUSTOS service from the tray menu.

### Fixed
- Linux: Show the full date and time on every journal entry, including in windows left open overnight.

## 1.5.2

### Improved
- Linux: Use the tray menu to start, stop or restart the backup service.

## 1.5.1

### Added
- Linux: Update the desktop application and its packaged service from Monitor using the matching DEB or RPM release.

## 1.5.0

### Added
- Linux: Install the desktop window and backup service together with a `.deb` or `.rpm` package for x86_64 or ARM64.
- Linux: Create, edit, clone, switch on or off and delete tasks from the desktop window.
- Linux: Import and export CUSTOS task files from the desktop window.
- Linux: Restore files and connect cloud drive accounts from the desktop window.
- Linux: Start and stop the backup service from the desktop window with system authorization.
- Linux: Check stable or preview releases and download the desktop package for the installed distribution and architecture.
- Linux: Check for updates, select a release channel and update a standalone agent with the custos update command.

### Improved
- Linux: Change the interface language in Settings without closing CUSTOS.
- Linux: See the connected Monitor and paste a new connection line directly into its field when switching servers.
- Linux: Configure a Google Drive, Yandex Disk or Dropbox application directly from the sign-in dialog.

### Fixed
- Linux: Keep Create and Settings accessible on small screens and at high display scaling.
- Linux: Skip sockets, named pipes and symbolic links to them when backing up local files.
- Linux: Exclude local backup folders nested inside a source from new backups.

## 1.4.0

### Added
- Linux: List and restore backup sets from the terminal, with progress, status and cancellation.
- Linux: Sign in to Google Drive, Yandex Disk and Dropbox from the terminal for use as backup destinations.
- Linux: Restore files from a task's backup set through CUSTOS Monitor 1.4.2 into a private directory on the agent.

## 1.3.0

### Added
- Linux: CUSTOS for Linux servers (x86_64 and ARM), a service without a window that a monitoring site manages.
- Linux: Ubuntu 20.04+, Debian 10+, RHEL, AlmaLinux, Rocky and Oracle Linux 8+, openSUSE 15+.
- Linux: one command from the **Install** page of a monitoring site 1.4.0 or newer installs and connects it.
- Linux: files are read from an LVM, btrfs or ZFS snapshot; the site says which disk to add when there is no room for one.

### Fixed
- Windows: the service no longer logs «CUSTOS service terminated unexpectedly» each time it is stopped normally.

## 1.2.0

### Added
- macOS: CUSTOS for Macs with Apple silicon or Intel, macOS 15 or newer: one installer with the service, the window and a menu bar icon.
- macOS: the same tasks as on Windows; files are read from an APFS snapshot, passwords are kept in the System keychain.
- macOS: the window of the new Windows look, with the theme and the five colour schemes in the **Settings** menu.
- macOS: updates from GitHub releases or from the monitoring site 1.3.0 or newer.

### Fixed
- Windows: the service no longer logs «CUSTOS service terminated unexpectedly» each time it is stopped normally.

## 1.1.0

### Added
- New program window in the Material 3 style, with light and dark themes and five colour schemes.
- Privacy note in the installer: what the program sends over the network and how to turn it off.
- **Support the project** link in the main window.
- A separate edition for Windows 7 SP1 and 8.1 is released as `client-legacy-v…`.

### Improved
- Monthly schedule: days are picked in a calendar of 1–30 and **last day of the month**.
- The manual install of custos-helper asks for the public key and the office IP itself.

### Fixed
- A monthly task on the 29th, 30th or 31st no longer skips shorter months.
- Changing **Office IP** of a Linux server task replaces the old address on the server.

## 1.0.0

### Added
- First public release.
