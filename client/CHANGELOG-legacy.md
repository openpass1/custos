# Changelog: CUSTOS for Windows 7 and 8.1

One section per release, newest first. The section of a version is the text of its `client-legacy-v…` release on the
[Releases](https://github.com/openpass1/custos/releases) page, word for word.

How to write it:
- Groups in this order: **Added**, **Improved**, **Fixed**, **Removed**. Leave out a group with nothing in it.
- One short line per item (up to 140 characters): what the user gets. No explanations, no "before, it did …".
- New items go under the version at the top while it is not released; if the version changes before the release,
  rename that heading. Once a version is released, start a new section above it.
- The version at the top is the one to type when running the Release workflow (part `client-legacy`).

`.github/release-notes.sh` prints the text of a release and checks these rules; CI runs it on every change.

This edition is the program for Windows 10 and 11 built for old Windows; its changes usually repeat
[CHANGELOG.md](CHANGELOG.md), less what this edition does not have.

## 1.1.5

### Improved
- Administrators can preview what a saved task will back up after checking its paths.
- The task preview now reminds you to pause application writes when backing up files and databases together.
- Review task settings before exporting them.
- Review local account mappings and open settings before importing tasks. Imported tasks start disabled by default.
- Keep accepted scheduled backups in the queue across service restarts.
- Identify incomplete backups before recovery and see a warning after files have been restored.
- See when files and databases may reflect different times and how to repeat a restore that skipped files.
- See where database dumps will be restored or whether they will be skipped.
- Apply the selected overwrite policy when recovering database dumps and instructions.

### Fixed
- Restore reports now mark the backup as incomplete when a file version required for the selected date is missing or damaged.
- Restore SSH backups only to a separate folder.
- Preserve long retention periods, unlimited mirror trash retention and filters containing semicolons when editing a task.
- Keep queued backups after a clock correction and wait until their scheduled time before starting them.
- Keep expired backups from starting after a clock correction and restart if the queue could not remove them.
- Detect file changes that preserve both size and modification time when selecting local and network files.
- After upgrading, the first incremental backup and differential backups until the next full backup may copy more files.
- Stop publication of separate backup sets when files change during a combined database and file backup.
- Keep local changes when a Control Panel template arrives with an outdated task revision.
- Reject outdated Control Panel commands after a task is replaced by an import or a newer template.
- Keep program password approvals local to the connection that supplied the password.
- Prevent an incomplete SQL dump from replacing a usable file during recovery.

## 1.1.4

### Improved
- Refresh the operating system shown in Monitor after the service restarts.

### Fixed
- Fix the WmiNetUtilsHelper startup error that could stop a backup on Windows 7 before any files were copied.
- Check each destination for missing incremental backups before restoring a file from an older version.
- Track deleted files and changes reverted to the original version in differential backups.
- Run scheduled checks even when source files have not changed and keep older backups if verification fails.
- Check SQL dumps for incomplete data even when 7-Zip writes the manifest before the dump.

## 1.1.3

### Added
- Test task paths before a backup and read the complete report from the task card.
- Optionally shorten incompatible paths in file backups and restore their original names from the backup.
- Report path check results to CUSTOS Monitor for the current task settings.

### Improved
- Add multiple files or folders as sources in a single selection.
- Open shortening or archive settings directly from a path warning.
- Show the Monitor connection status with an indicator and text.

### Fixed
- Refresh open run history when a backup finishes.
- Use short unique temporary names when copying files near a destination's filename limit.

## 1.1.2

### Fixed
- Prevent excessive memory allocation when an SFTP server reports invalid entry counts during a backup.

## 1.1.1

### Added
- Apply start times from the CUSTOS Monitor schedule planner while keeping newer task edits on the client.

### Improved
- See an amber server indicator when Monitor disables this machine or the connection needs attention.

## 1.1.0

### Added
- See the estimated size of source files in the task list and card. The estimate runs in the background.
- Set the 7-Zip dictionary size and thread count, or leave them on Auto. See the estimated memory use.

### Improved
- Create new tasks with Full backup selected by default.
- Select and copy multiple entries in the journal and run log, or copy the entire run log.
- Fit automatic 7-Zip settings to available memory and the 32-bit process limit.

## 1.0.2

### Added
- Choose Stable or Preview for standalone Legacy updates. Preview releases are labelled before installation.

### Fixed
- Show the full local date and time on each journal entry, including in windows left open overnight.

## 1.0.1

### Added
- First release of the edition for Windows 7 SP1, 8.1 and Server 2008 R2 – 2012 R2, 32 and 64-bit.
- The .NET 6 Desktop Runtime comes inside the installer.
- The same tasks as the standard edition, except cloud drives, the dark theme and the 7-Zip update from the site.
- On 64-bit Windows it reads the 64-bit system folders and registry, like the standard edition.
