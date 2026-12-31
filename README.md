# CUSTOS

Backup agents for Windows, macOS and Linux with the self-hosted CUSTOS Control Panel.

[Русская версия](README.ru.md)

[![Client releases](https://img.shields.io/github/v/release/openpass1/custos?filter=client-v*&label=Client%20releases)](https://github.com/openpass1/custos/releases)
[![Monitor](https://img.shields.io/github/v/release/openpass1/custos?filter=server-v*&label=Monitor)](https://github.com/openpass1/custos/releases)
[![Client build](https://github.com/openpass1/custos/actions/workflows/build.yml/badge.svg)](https://github.com/openpass1/custos/actions/workflows/build.yml)
[![Server](https://github.com/openpass1/custos/actions/workflows/server.yml/badge.svg)](https://github.com/openpass1/custos/actions/workflows/server.yml)
[![License: GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-blue)](LICENSE)

> **CUSTOS 2.0 is in development.** Some features in this branch are still unavailable in stable releases.
> Choose your platform in the [stable releases table](#choose-what-to-install)
> and follow the guide next to the version number.
> Only install test packages numbered 1.99.x in isolated environments.

The agents make backups on each machine. In the panel you can change schedules, start tasks and investigate
errors across machines. The panel alerts you to problems. On Windows, macOS or Linux Desktop, you can also set up
tasks locally. For a headless Linux server, configure its tasks in the panel.

## Backup destinations

- **Folders and drives** include local folders, USB drives and SMB network shares such as a NAS.
- **File servers** use SFTP, FTP, FTPS or WebDAV. See the [server destination guide](client/README.md#backups-on-servers-sftp-ftp-webdav-s3).
- **Object storage** includes Amazon S3 and compatible services such as MinIO. [Object Lock](client/README.md#s3-rights-of-the-key-and-protection-from-deletion-object-lock)
  can protect backups against deletion on buckets that support it.
- **[Cloud drives](client/README.md#cloud-drives-google-drive-yandex-disk-dropbox)** include Google Drive, Yandex Disk
  and Dropbox for ZIP archives or backups without compression. Connect an account in the standard Windows client,
  on [macOS](client/README.md#macos) or in [Linux Desktop](client/linux/desktop/README.md#connect-a-cloud-drive).
  On a headless Linux server, you can connect the account from the terminal. In 2.0, the panel owner can also
  start the Yandex Disk and Dropbox sign-in flows after the local administrator grants cloud access.
  For Google Drive, complete the first sign-in in Desktop or the CLI.

One task can write to several destinations in the same run.

## Choose what to install

| Component | Runs on | Stable release and guide | 2.0 branch documentation |
|---|---|---|---|
| Windows agent | Windows 10 and 11, Windows Server 2019, 2022 and 2025 (x64) | <!-- release:windows-x64 -->[1.7.5](https://github.com/openpass1/custos/releases/tag/client-v1.7.5) · [Guide](https://github.com/openpass1/custos/blob/client-v1.7.5/client/README.md#windows)<!-- /release --> · `CUSTOS-Setup-<version>.exe` | [Windows](client/README.md#windows) |
| Windows Legacy | Windows 7 SP1 and 8.1 (32-bit build) | <!-- release:windows-legacy -->[1.1.5](https://github.com/openpass1/custos/releases/tag/client-legacy-v1.1.5) · [Guide](https://github.com/openpass1/custos/blob/client-legacy-v1.1.5/client/README.md#edition-for-windows-7-and-81)<!-- /release --> · `CUSTOS-Legacy-Setup-<version>.exe` | [Legacy edition](client/README.md#edition-for-windows-7-and-81) |
| macOS agent | macOS 15+ (Apple silicon or Intel) | <!-- release:macos-universal -->[1.7.4](https://github.com/openpass1/custos/releases/tag/client-v1.7.4) · [Guide](https://github.com/openpass1/custos/blob/client-v1.7.4/client/README.md#macos)<!-- /release --> · `Custos-<version>.pkg` | [macOS](client/README.md#macos) |
| Linux Desktop | Ubuntu 22.04+, Debian 12+, Linux Mint 22, Fedora 44/45 or Rocky Linux 9. See the guide for architectures. | <!-- release:linux-desktop -->[1.7.4](https://github.com/openpass1/custos/releases/tag/client-v1.7.4) · [Guide](https://github.com/openpass1/custos/blob/client-v1.7.4/client/linux/desktop/README.md)<!-- /release --> · `.deb` / `.rpm` | [Linux Desktop](client/linux/desktop/README.md) |
| Headless Linux agent | Ubuntu 22.04+, Debian 12+ and compatible Linux servers with systemd (x64 or ARM64) | <!-- release:linux-headless -->[1.7.4](https://github.com/openpass1/custos/releases/tag/client-v1.7.4) · [Guide](https://github.com/openpass1/custos/blob/client-v1.7.4/client/README.md#custos-for-linux)<!-- /release --> · `custos-linux-x64.tar.gz` or `custos-linux-arm64.tar.gz` | [Linux agent](client/README.md#custos-for-linux) |
| CUSTOS Monitor for Linux | nginx, PHP 8.3+, MariaDB 10.11+ or MySQL 8.0+ | <!-- release:monitor-linux -->[2.0.2](https://github.com/openpass1/custos/releases/tag/server-v2.0.2) · [Guide](https://github.com/openpass1/custos/blob/server-v2.0.2/server/INSTALL.en.md)<!-- /release --> · `custos-server-<version>.zip` | [Install and update](server/INSTALL.en.md) |
| CUSTOS Monitor for Windows | Windows 10 and 11 (x64) | <!-- release:monitor-windows -->[2.0.2](https://github.com/openpass1/custos/releases/tag/server-v2.0.2) · [Guide](https://github.com/openpass1/custos/blob/server-v2.0.2/packaging/windows-monitor/README.md)<!-- /release --> · `CUSTOS-Monitor-Setup-<version>-x64.exe` | [Offline installer](packaging/windows-monitor/README.md) |

Standard clients ship with .NET 11. Their x64 builds require **x86-64-v2**, including SSE4.2 and POPCNT.
On an older Windows PC you can choose the separate Windows Legacy installer.

Choose the installer or archive for your platform under **Assets**. Windows, macOS and Linux share one client
version sequence. A release contains packages for the platforms updated in it. See all published versions on [Releases](https://github.com/openpass1/custos/releases).

ZIP packages such as `custos-linux-<version>.zip` are for the **Updates** page in the panel. To include pre-releases
in checks, select the **Preview** release channel there.

The [custos-helper](helper/README.md) script is a separate tool that lets a CUSTOS agent read files and database dumps
from a Linux server over SSH.

## Quick start

In 2.0, CUSTOS Monitor is called CUSTOS Control Panel. In 1.x clients, choose **Monitoring server**
where this guide says **Control Panel**.

- **Windows:** run the installer and [set up your first backup](client/README.md#windows). To connect to the panel,
  copy the connection string from its **Connect** page, then paste it under
  **Settings → All settings… → Control Panel**. Approve the machine in the panel under **Machines**.
- **Windows legacy and macOS:** use the platform guides in the table for the system requirements and installation steps.
- **Linux Desktop.** [Install the `.deb` or `.rpm`](client/linux/desktop/README.md#download-and-install).
  The package installs the backup service and the window. Open **CUSTOS** from the applications menu to create a task.
  To connect to the panel, use **Settings → All settings… → Control Panel**.
- **Linux server.** In the panel, save the `custos-linux-<version>.zip` package on **Updates**,
  copy the Linux command from **Connect**, run it on the Linux machine and approve the machine under **Machines**.
  [Linux installation and commands](client/README.md#custos-for-linux)
- **Control Panel on Linux.** Follow the guide for [CloudPanel](server/INSTALL.en.md) or [plain Debian or Ubuntu](server/INSTALL.en.md#debian-and-ubuntu-one-command).
  The [update section](server/INSTALL.en.md#updating) covers the web UI and offline upgrades.
- **Control Panel on Windows.** Run the [offline installer](packaging/windows-monitor/README.md) to set up the panel with its
  bundled web server and database.

<img src="docs/screenshots/en/client-main-window.png" alt="CUSTOS for Windows: the main window with the task list and the card of the selected task">

<img src="docs/screenshots/en/site-dashboard.png" alt="CUSTOS Control Panel in dark mode with the Manage sidebar, backup progress and 30-day results">

Desktop clients show the size of the selected source files, estimate 7-Zip compression memory, and let you copy
several journal entries or the full log of a run. [Task settings and logs](client/README.md#task-settings-and-logs)

## CUSTOS for Windows

- Full, incremental, differential and mirror backups (exact, or safe with deleted files kept for a while). Schedules
  by day, week, month or timer; a run missed while the computer was off is made after it starts.
- Writes straight to the destination without a temporary copy on the local disk. Finds USB drives by volume label.
- 7z or ZIP archives with AES-256 encryption, 7z volumes, verification of new and stored copies.
- Retention by count, by age or grandfather-father-son (GFS). A set is deleted only as a whole, never after a failed
  run, and the last good full copy is always kept.
- Open files through VSS, NTFS permissions, low priority so that the computer stays usable during a backup.
- Database dumps: MySQL, MariaDB and PostgreSQL, OSPanel included.
- Linux servers: files and database dumps are pulled over SSH through the read-only script
  [custos-helper](helper/README.md).
- Restore to a date, moving tasks to another computer (export to a file and import, passwords encrypted if wanted),
  import of tasks from Cobian Backup 11.
- A program password and a limited interface for users who are not administrators (state only, or hidden); actions on
  several tasks at once.
- Russian and English, light and dark theme.

<a id="custos-monitor"></a>

## CUSTOS Control Panel

- Notices not only failed backups but also the ones that never happened: a disabled task, a hung service, a computer
  that was switched off.
- Dashboard with live progress, a 30-day heat map, run history with logs, free space of the storages with a forecast.
- **Optimization** shows actual runs and a 90-day forecast for shared storage. See overlaps, compare durations and
  review verification results. Plan new start times and restore previous schedules from change history.
- The **Wall screen** shows problems and machine status on a dedicated display or TV. It refreshes every 30 seconds.
  [Open the wall screen](server/INSTALL.en.md#wall-screen)
- Telegram and email alerts, and a Zabbix template.
- Remote control: run and stop tasks, edit them, apply templates to groups of computers, update the program and 7-Zip.
- Keep desktop installers in the panel for download from **Connect** on networks without access to GitHub.
- A computer is approved on the site by its key fingerprint; every request and answer is signed.
- Search of machines and tasks; Russian and English, light and dark theme, works on a phone.

## Documentation

| Document | What is in it |
|---|---|
| Agent guides | [Windows](client/README.md#windows), [legacy](client/README.md#edition-for-windows-7-and-81), [macOS](client/README.md#macos), [Linux desktop](client/linux/desktop/README.md), [Linux server](client/README.md#custos-for-linux). Backups, destinations, updates, task migration and development. |
| Control Panel setup and operation | [Linux setup](server/INSTALL.en.md), [Windows setup](packaging/windows-monitor/README.md), [Optimization](server/INSTALL.en.md#shared-storage-load), alerts and site updates |
| [Recover or move the control panel](server/RECOVERY.en.md) | Restore the database, server keys, configuration and access for existing agents |
| [Release CUSTOS](docs/RELEASING.md) | Build and publish Windows, macOS, Linux, Legacy and Control Panel releases |
| [server/README.md](server/README.md) | How the site is built, tests, the fake agent |
| [helper/README.md](helper/README.md) | Using custos-helper to read backups over SSH (in Russian) |
| [docs/](docs/) | Specifications (in Russian) and the [protocol](docs/protocol.md) between the program and the site |

## Checking a download

Every release has `SHA256SUMS.txt`. On Windows, compare it with the output of
`certutil -hashfile CUSTOS-Setup-<version>.exe SHA256`; on Linux run `sha256sum -c --ignore-missing SHA256SUMS.txt` in the folder with
the files. The Windows files are not code-signed yet: the project has applied for free code signing by SignPath
Foundation, see the [code signing policy](CODE_SIGNING.md).

## Privacy

CUSTOS has no telemetry and sends nothing to its authors. The only connection that you do not set up yourself is a
daily question to GitHub about a new version, and it can be turned off: [PRIVACY.md](PRIVACY.md).

## Feedback and security

Bugs and ideas: [Issues](https://github.com/openpass1/custos/issues), in English or Russian. Please report security
problems privately, as described in [SECURITY.md](SECURITY.md).

## Support the project

CUSTOS is free. If it is useful to you, you can support its development with a donation in cryptocurrency:
the wallets, their networks and QR codes are in [DONATE.md](DONATE.md).

## License

CUSTOS is free software under the [GNU General Public License v3.0](LICENSE). It ships with third-party components
under their own licenses: [client/THIRD-PARTY-NOTICES.txt](client/THIRD-PARTY-NOTICES.txt),
[server/THIRD-PARTY-NOTICES.txt](server/THIRD-PARTY-NOTICES.txt). 7-Zip (`7z.dll`) is licensed under the GNU LGPL.

CUSTOS comes **without any warranty**, to the extent permitted by law: it is provided "as is", and its authors are not
liable for any damage from using it, including lost data (sections 15 and 16 of the license). Check your backups by
restoring them now and then.
