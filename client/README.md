# CUSTOS backup agents for Windows, macOS and Linux

[По-русски](README.ru.md)

[Windows](#windows) · [Windows legacy](#edition-for-windows-7-and-81) · [macOS](#macos) · [Linux Desktop](#linux-desktop) · [Linux server](#custos-for-linux)

## Windows

Download `CUSTOS-Setup-<version>.exe` from a [release](https://github.com/openpass1/custos/releases) that
includes Windows and run it as an administrator. For Windows 7 SP1 and 8.1, see the
[legacy edition](#edition-for-windows-7-and-81).

On **Windows 10** with an x64 CPU below x86-64-v2, install the x86 Legacy edition manually. Download
`CUSTOS-Legacy-Setup-<version>.exe` from a `client-legacy-v…` release, run it as administrator and choose
**Yes** when it asks whether to install the edition for Windows 7 and 8.1 anyway. Its available features
and update packages are listed in the [Legacy guide](#edition-for-windows-7-and-81).

In the main window, create a task, add a source and a destination, then choose a schedule. Save the task, run it once
and check the result. [Connect to CUSTOS Control Panel](#monitoring-server) if you want to manage the machine remotely.

### Test your first restore on Windows

1. Back up a small folder and confirm the run completed under **Run history**.
2. As an administrator, choose **Restore**, then **Backups of the task**. Select the task and choose **Find backups**.
   Enter the archive password in the search dialog if the backup needs one.
3. Pick a backup date. Under **Restore to**, choose **Another folder** and specify an empty folder outside the
   source and backup storage. Leave **Skip it** selected for existing files and choose **Restore**.
4. Check the restored and skipped file counts. With **Skip it** selected, the operation can succeed even when
   every file already existed. In that case repeat the test in a new empty folder. Open several restored files
   and compare them with the originals.

### Trial restore with a service receipt

In the standard Windows client or the Linux desktop client, open **Restore** → **Backups of the task**.
Choose the task, date and destination, then **Trial restore with the service receipt**. The service
looks up the receipt for that exact backup in its history. This step does not write any restored files.

Choose an existing empty local folder outside the source and backup storage, with no links in its path.
On Linux, root must own the folder with mode 0700 and other users must have no write access to its
parent directories. Choose **Preview instructions without writing files**. Review the date, destination,
path and warnings. Confirm that you trust the receipt, then choose **Restore with receipt** and confirm
the start. Overwriting is disabled. Check the result and open several restored files.

This option is for complete file sets with a known destination. It excludes mirrors, application sets
and remote server backups. If history has expired, open a trusted receipt saved earlier for the same
backup. Keep it separate from the backup data.

## Task settings and logs

### Hardware requirements

Starting with 1.7.0, the standard clients use .NET 11. Their x64 builds require x86-64-v2, including SSE4.1, SSE4.2
and POPCNT. Intel Core 2 and AMD K8 and Family 10h processors fall below this baseline.
Expose the full x86-64-v2 feature set to virtual machines before updating. Linux ARM64 and Apple silicon
use native ARM64 builds. The legacy Windows edition uses .NET 6 x86.
[.NET hardware requirements](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-11/runtime#updated-minimum-hardware-requirements).

### Backup type and source size

New tasks in the desktop window start with **Full** selected under **Backup type**. Cloning a task or importing a
CUSTOS task file preserves the original backup type.

The **Size** column and the task card show the total size of source files after filters. CUSTOS measures accessible
files and folders in the background when the service starts and when you save a task. A backup can refresh the size
from its own scan, including for a server read over SSH. The total excludes database dumps and includes the full
file selection even for incremental or differential tasks. On Linux, both the standalone service and the service
installed with the Desktop package provide this estimate.

### Queued backups after a service restart

If a monthly backup falls due while another task is running, the service saves the pending run in its
local database. At restart it checks the saved task revision, permissions and age of the pending run.
With catch-up enabled a run can be up to seven days late. With catch-up disabled the grace period is
five minutes. The service keeps one pending scheduled run per task. Check the journal for reasons a run
was skipped.

If the clock moves back, the service keeps a queued backup until its scheduled time. For example,
a noon backup waits if the clock reads 11:59 after a restart. Other tasks can run in the meantime.
The service records an expired request before removing it from the queue. Once recorded, that
request stays expired even if the clock moves back and the service restarts.

To clear a pending request, stop its task or choose to stop all tasks. Restarting the service preserves
the schedule queue. Reissue manual and remote requests after a restart. For a backup that already
started, check its history. An upgrade cannot recover requests lost by an earlier release.

### Testing file names and paths

If two files would share a single ZIP or 7z member name, keep the top folder of each source or adjust
the selection. Tasks that include both files and databases reserve the top-level `db` directory for dumps.
Use a separate mirror directory outside the sources. Check that different network aliases do not point
to the same location.

On Windows, macOS and Linux Desktop, select a task and choose **Test** in the toolbar. The task card shows the result
for each destination. Choose **Show in journal** for details. On a headless Linux machine, run `sudo custos test 'Documents'`.
When a task is saved, the service also checks the paths of files selected by its filters during the source size scan.
Use **Check access** in the destination editor to test a share.
CUSTOS checks the actual volume or share. SMB name limits are checked with small test files. The NAS's full path limit can remain unknown.
See the journal and text report for details, including checks limited by WORM or an unavailable share.

If a NAS rejects long names, enable **Shorten incompatible names and paths in the copy** under destinations.
For file backups to a disk, USB drive or network share, CUSTOS records the original and stored names in the set
manifest. Keep the manifest with the files and use CUSTOS 1.7.2 or newer to restore sets created with shortening.
Restore returns the original names when the chosen volume supports them, including their spelling and case.
Choose **Use an archive** in the warning to open compression settings. ZIP and 7z keep the source paths inside the
archive. The backup destination must accept the archive name, and the restore volume must accept the extracted paths.
For Unix names with a literal backslash or colon, use a plain file backup to a volume that supports the name or
enable shortening. The archive path reader cannot restore those characters as part of a name.
For a first test, use a separate destination folder, restore to an empty folder and compare the files.
Both mirror modes preserve the original paths. If a path conflict is reported, shorten the destination root,
rename the source item or create a separate file or archive backup task.

### 7-Zip compression

Under **Compression and checks**, select **7z** and a compression level above zero to see **Dictionary size**,
**Compression threads** and the **Compression memory** estimate. **Auto** starts with the standard dictionary for
the selected level and caps threads at the number of available physical cores.

Before writing the archive, the service checks available RAM and can reduce automatic settings to fit. Windows also
checks available commit, Linux accounts for the service's cgroup memory limits, and macOS accounts for system memory
pressure. The Legacy edition also accounts for its 32-bit process limit. CUSTOS keeps manually chosen values and
reports insufficient memory in the run log if the settings cannot fit.

### Copy and diagnose a run

In **Log** or in a run log, use Shift to select a range and Ctrl (Command on macOS) to select individual entries.
Copy them with the context menu or Ctrl+C (Command+C on macOS). Open a run log by double-clicking its row in
**Run history**. **Copy all** includes entries hidden by the current filter or display limit.

Administrators can enable **Backup diagnostics (Debug)** in **Logs and copying** under **Settings**. In the standard
desktop clients, open **All settings…** first. New run logs include stage timings, file and data volumes, destination
details, memory use and error codes. For 7z they also show the compression plan and the results of 7-Zip calls.
Connected agents can send the log to the panel.

## Projects

The standard clients use C# 15.

Specification:
[`docs/CUSTOS-client.md`](../docs/CUSTOS-client.md), interface design: [`docs/client-ui.md`](../docs/client-ui.md) (both in Russian).

| Project | Output | What it is |
|---|---|---|
| `src/Custos.Core` | `Custos.Core.dll` | Shared code: task model, schedule, copy engine, set manifests, Cobian import, the interface/service pipe protocol |
| `src/Custos.Service` | `CustosService.exe` | Windows service (LocalSystem): does all the work — queue, runs, VSS, share logons, database |
| `src/Custos.Windows`, `src/Custos.Desktop` | `Custos.exe` | Avalonia window and tray interface of the current Windows edition |
| `src/Custos.Gui` | `Custos.exe` | Windows Forms tray interface of the legacy edition |
| `src/Custos.Updater` | `Custos.Updater.exe` | Installs an update (from the panel or GitHub): stops the service, replaces the files, starts it again, rolls back on failure |
| `tests/Custos.Core.Tests` | | xUnit tests of the core; `tests/fixtures` holds sample files for them |
| `tests/Custos.Gui.Tests` | | Window tests: open the real windows with made-up data (run on Windows only) |
| `src/Custos.Mac` | `Custos.app` | CUSTOS for macOS: one program that is both the service (`Custos agent`, started by launchd as root) and the window with the menu bar icon (Avalonia). The service is the code of `src/Custos.Service` with a macOS platform layer. See [macOS](#macos) |
| `tests/Custos.Mac.Tests`, `tests/Custos.Mac.Shots` | | Tests of the macOS program (its service started inside the tests and driven over its socket) and pictures of every window |
| `mac/` | | The macOS installer: `build-mac.sh`, `build-7z.sh`, the launchd jobs, the uninstaller |
| `src/Custos.Linux`, `linux/` | `custos` | Linux systemd service and command-line client, with x86_64 and ARM64 packages |
| `src/Custos.Linux.Desktop`, `src/Custos.Desktop`, `linux/desktop/` | `custos-gui` | Avalonia window that connects to the Linux agent over a local socket |
| `tests/Custos.Linux.Tests` | | Linux agent and platform tests |
| `installer/custos.iss` | | Inno Setup script |

## Build

Needs Windows x64 with the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and
[Inno Setup 6.3+](https://jrsoftware.org/isdl.php). 7-Zip need not be installed (see below).

```powershell
cd client
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

The installer appears in `artifacts\installer\CUSTOS-Setup-<version>.exe`, the update package for the panel
in `artifacts\update\custos-<version>.zip` (the program files and `manifest.json` with the SHA-256 of each).
Options: `-SkipTests`, `-SkipInstaller`, `-Version 0.4.1`, `-TestUpdateVersion 0.4.1.1` (also builds the same code
with a higher version into `artifacts\update-test\custos-0.4.1.1-test.zip`, to try an update from the server on a
machine installed from this very build). The standard installer and update ZIP include the runtime, so existing
clients can upgrade from .NET 10 offline. Rebuild and deploy CUSTOS to deliver .NET runtime servicing updates.
Use `-RefreshRuntime` with `-Legacy` to refresh its bundled Desktop Runtime installer.

`7z.dll` always comes from the 7-Zip build pinned in [`installer/7-zip.json`](installer/7-zip.json) (version, links and
SHA-256 of the official x64 installer and `7zr.exe` from [github.com/ip7z/7zip](https://github.com/ip7z/7zip/releases)).
The build downloads both once into `installer\redist\7-zip\<version>`, refuses a file whose SHA-256 differs, unpacks
`7z.dll` and the 7-Zip license from the installer and ships them; the tests use the same `7z.dll`. To move to a new
7-Zip, change the seven values in `7-zip.json`. Once a month the workflow `7-Zip release check` opens an issue when a
newer 7-Zip is out, with the values to paste.

GitHub Actions runs the same script on every change under `client/` (workflow `Client build`) and keeps three files
for 14 days: the installer (`CUSTOS-Setup`, a zip around the .exe) and two files that go to the site as they are,
without unpacking: the update package `custos-0.4.<run number>.zip` and a test update
`custos-0.4.<run number>.1-test.zip`. Each run has its own version `0.4.<run number>`, so a newer build can be
installed over an older one from the server. The update package has the version of the installer of the same run: it
updates machines that run an older build. The test update is the same code with a higher version, to try an update
from the site on a machine that was just installed from this run. The page of a run says the same above the files.
The job `monitor` checks the whole protocol against a running CUSTOS Control Panel instance (`server/`, PHP's own web server and
MariaDB). The job `destinations` runs whole backups into real servers on the runner: OpenSSH, vsftpd with and without
TLS, Apache WebDAV over http and https, MinIO with Object Lock ([`tools/ci-destinations.sh`](tools/ci-destinations.sh);
the same script starts the servers on a development machine and prints the `CUSTOS_TEST_*` variables the tests read).
MinIO no longer publishes programs or images, so the job builds the server from its source with Go at a fixed version
and keeps the result in the Actions cache.

For development: `dotnet build Custos.sln` and `dotnet test --solution Custos.sln`. The solution also builds on Linux and macOS
(tests that need Windows are skipped there, and the window tests are not run).

The window tests open windows on the desktop for a moment; a test that waits longer than a minute (a message box
nobody clicks) fails instead of hanging the build.

Texts of the program are in `src/Custos.Core/Resources/Messages.tsv` and `src/Custos.Gui/Resources/Strings.tsv`
(English and Russian side by side); after a change run `python3 tools/make-strings.py` in `client/`.

## Edition for Windows 7 and 8.1

A separate build of the same code for old computers: **.NET 6, 32-bit (x86)**, for Windows 7 SP1 and 8.1, 32- and
64-bit. It is released as is (`client-legacy-vX.Y.Z` on [Releases](https://github.com/openpass1/custos/releases),
«CUSTOS for Windows 7 and 8.1»: `CUSTOS-Legacy-Setup-<version>.exe`) and updated only when something serious breaks.
Windows 7 and 8.1 and .NET 6 get no more fixes from Microsoft, so use it only where Windows cannot be upgraded.

- **Setup.** The installer carries the x86 .NET 6 Desktop Runtime and installs it when missing. It refuses Windows 8 (8.0, needs the free update to 8.1), and Windows 7 without the updates
  .NET 6 needs: KB3063858 and the Universal C Runtime (KB2999226 or the Visual C++ 2015-2019 Redistributable x86). On
  Windows 10 and later it suggests the standard CUSTOS instead.
- **Not in this edition:** cloud drives (Google Drive, Yandex Disk, Dropbox: their sign-in needs a current browser),
  the dark theme, the 7-Zip update from the site (the site keeps the 64-bit 7-Zip). These are not shown at all, in
  the program and on the site. 7z.dll is the 32-bit one: the button «Check for a 7-Zip update» downloads the 32-bit
  7-Zip from GitHub, and by hand 7z.dll is taken from the 32-bit 7-Zip (`7zXXXX.exe`, without `-x64`).
- **Works the same:** local, network and USB folders, SFTP, FTP/FTPS, WebDAV, S3 with Object Lock, VSS, MySQL, MariaDB, PostgreSQL,
  custos-helper, scripts, the control panel, export and import, Cobian import. Connections over TLS use TLS 1.2
  (Windows 7 offers only TLS 1.0 unless asked; neither knows TLS 1.3).
- **Shadow copies.** The service accesses VSS through the WMI interface built into Windows. Shadow copies
  work without installing .NET Framework 4 separately.
- **64-bit Windows.** The 32-bit program reads sources as 64-bit Windows sees them: `C:\Windows\System32` (not
  SysWOW64), `%ProgramFiles%` = `C:\Program Files`, the 64-bit registry, cmd.exe and PowerShell for task scripts.
- **Updates.** On a standalone machine, an administrator can select **Stable** (the default) or **Preview**
  in **Settings → Updates** and press **OK**. Preview includes published pre-releases. Both channels use
  `client-legacy-vX.Y.Z` releases with a matching `custos-legacy-X.Y.Z.zip`. For managed machines, choose
  the channel and the Legacy package for distribution on the **Updates** page in the panel.
- **Journal.** Each entry shows its full local date and time, including seconds, in both the main journal
  and individual run logs.
- **File names and paths.** Use **Test** on a task or **Check access** for a destination. For a file backup,
  you can enable shortening in the destination settings. Keep the set manifest with the files so restore can
  recover their original names. Both mirror modes keep the source paths.
- **Build:** `powershell -ExecutionPolicy Bypass -File .\build.ps1 -Legacy` with the same .NET 11 SDK. It downloads
  the x86 .NET 6 Desktop Runtime and the 32-bit 7-Zip installer (`installer32Url` in `7-zip.json`) and writes
  `artifacts-legacy\installer\CUSTOS-Legacy-Setup-<version>.exe` and `artifacts-legacy\update\custos-legacy-<version>.zip`.
  Build with `-p:CustosLegacy=true` (`CUSTOS_LEGACY`). The missing .NET APIs are in `src/Legacy`. The `legacy` job of
  `Client build` installs it on a current Windows runner, opens the WinForms interface, and exercises path testing,
  backup, and restore against the installed 32-bit service.

## macOS

CUSTOS for macOS runs on Macs with Apple silicon (M1 and newer) and on Macs with Intel, with macOS 15 Sequoia or
newer. One installer serves both: it puts on the Mac the program built for its processor. It does the same
work as on Windows: the service makes the copies on schedule, also when nobody is logged in, and the window with the
icon in the menu bar only shows and sends commands. The tasks, the destinations, the control panel and the export
file are the same, so a task can move between Windows and a Mac.

**Install.** Run `Custos-<version>.pkg` from the release. The program is not signed by Apple yet (that needs an Apple
Developer ID, a paid membership), so macOS says it «was not opened» because Apple could not check it. Press **Done**
(not «Move to Trash»), then System Settings → Privacy & Security, scroll down to **Security**: next to the line about
`Custos-<version>.pkg` press **Open Anyway** and type the password of the Mac. Open the .pkg again and press **Open
Anyway** in the question. (macOS 15 no longer opens such a file with right click → Open.) The button stays there for
about an hour after the first try. Another way, in Terminal: type `xattr -c ` with a space, drag the .pkg into the
Terminal window, press Enter; then the .pkg opens with a double click. The installer puts `Custos.app` into
Applications, starts the service and the menu bar icon, and opens the window.

**Updating from 1.7.4.** A new ad-hoc build may lose access to the CUSTOS item in the System keychain.
For these installations the package stops before replacing the program. The existing service keeps running.
Check the macOS installation log for the reason. Keep the existing version, keychain item and configuration.
Deleting the item, manually creating `credentials.key` or performing a full uninstall can make saved passwords
unreadable. Upgrades are supported if the agent already uses the private key file. Reinstalling the exact same
package is also supported.

**Full Disk Access.** Without it macOS hides the Desktop, Documents, Mail and other folders of the users from the
service, and APFS snapshots cannot be read. System Settings → Privacy & Security → **Full Disk Access** → **+** →
Applications → **Custos**, and switch it on. While the program is signed only ad hoc, macOS may forget the switch after
an update: check it after each update.

**What differs from Windows:**
- Instead of a shadow copy (VSS) the files are read from an APFS snapshot of the disk («Read files from a snapshot»);
  it is deleted when the run ends.
- The service keeps its password protection key in the System keychain (item `org.custos.agent`).
  Installations with an existing file key continue to use `config/credentials.key`. Keychain access errors
  never create a new file key. Keep the original key and check that the service can read it.
- A network folder (`//server/share` or `\\server\share`) is mounted with the stored account for the run and unmounted
  after it. A USB disk is found by its name under `/Volumes`.
- The window can connect Google Drive, Yandex Disk and Dropbox from **All settings → Accounts** or while adding a
  destination. If the build needs your own OAuth application, configure it in the sign-in window. Database and Linux
  server (custos-helper) sources can be imported with a task. The panel preserves them when editing.
- Scripts before and after a run are run as root by `/bin/sh` (`.zsh` files by `/bin/zsh`). Shutdown, restart or
  sleep after a run work as on Windows, and the Mac does not fall asleep during a run.
- 7-Zip comes inside the program (`7z.so`, built from the same pinned 7-Zip sources); there is no 7-Zip update button
  and the site does not update it.

**Settings.** Change the interface language in **All settings → Look**. The window and its menu reload in the
selected language. The journal shows the full local date and time. The backup service has its own log language.
In **All settings → Control Panel**, paste the connection string from the panel. When connected, the page shows the
address and key fingerprints. Choose **Change server…** to edit the connection.

**Menu bar.** Administrators can start, stop and restart the service from the CUSTOS icon. macOS asks for
administrator authorization. The permission to edit tasks does not grant access to service settings or accounts.

**Updates.** For an independent Mac, select **Stable** or **Preview** in **All settings → Updates** and save.
The service checks GitHub for packages for macOS. It installs the verified package after an administrator chooses
**Update**. A Mac connected to the panel receives the macOS package selected on its **Updates** page.
The installer restarts the service and the menu bar app. An open window reopens for the active user when upgrading
from a version that records this preference. Save any open edits before installing a new version.

**Uninstall.** In Terminal:

```sh
sudo /Applications/Custos.app/Contents/Resources/uninstall.sh          # the program; tasks, settings and logs stay
sudo /Applications/Custos.app/Contents/Resources/uninstall.sh --all    # also tasks, settings, logs and the key
```

The copies already made are never touched.

**Files on a Mac:**

| Where | What |
|---|---|
| `/Applications/Custos.app` | The program (with its own .NET and `7z.so`) |
| `/Library/LaunchDaemons/org.custos.agent.plist` | The service: `sudo launchctl kickstart -k system/org.custos.agent` restarts it |
| `/Library/LaunchAgents/org.custos.menu.plist` | The menu bar icon of every user who logs in |
| `/Library/Application Support/CUSTOS/` | `config/`, `db/`, `logs/` as in `C:\ProgramData\CUSTOS` on Windows; `logs/launchd.log` holds what the service printed |
| `/var/run/custos.sock` | The connection between the window and the service |
| `~/Library/Application Support/CUSTOS/` | Window size, card and columns of this user |

**Build** (on a Mac with Apple silicon or Intel, the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and the
command line tools of Xcode: `xcode-select --install`):

```sh
bash client/mac/build-mac.sh 1.7.0
```

The installer appears in `client/artifacts-mac/Custos-<version>.pkg`, the update package in
`client/artifacts-mac/custos-macos-<version>.zip`. `7z.so` is built first from the 7-Zip sources pinned in
[`mac/7-zip-source.json`](mac/7-zip-source.json) (download checked by SHA-256). GitHub Actions does the same on a Mac
of GitHub for every change under `client/` (workflow `macOS client`): it runs the tests of the core and of the Mac
program (as a user and as root), draws every window, builds the installer, installs it on that Mac, checks that the
service answers and runs a task, opens the window and removes everything with the uninstaller. The run keeps the
installer, the update package and the pictures of the windows for 14 days.

<a name="linux-desktop-preview"></a>

## Linux Desktop

The desktop package installs the Linux agent and adds CUSTOS to the applications menu. Use the `.deb` on
Ubuntu 22.04 or newer, Debian 12 or newer, or a compatible Linux Mint release. Use the `.rpm` on Fedora or Rocky Linux.
Set up and run local backup tasks from the window. Connecting to the panel is optional for local backups. See the
[desktop guide](linux/desktop/README.md) for downloads, installation and setup.

### Control Panel permissions

A local administrator can grant permissions on the first connection. If the machine is already linked, you can
change permissions only for that panel. The service must be running and support the permissions editor.
If a program password is set, enter it when prompted.

1. Open **Settings → All settings… → Control Panel**. To grant or change permissions, enable
   **Allow the server to change tasks** and save the settings. You can revoke access locally with this option off.
2. In the same section, select **Control Panel permissions**. Paste the full connection string from **Connect → Desktop client**
   in the panel, including the HTTPS address, registration code and key fingerprint.
   To revoke access, select **Revoke all permissions** and skip to step 5.
3. Enter **all** permissions you want to keep or add. The service does not show previous paths.
   Add at least one local storage folder owned by `root`, such as `/srv/backup`. The panel can browse these folders
   and test writes. Optionally allow Helper 2, databases and cloud drives. For applications, list search
   folders in one field and local task templates or saved presets in the other.
   SFTP access covers every SFTP destination in the tasks you list.
4. Each list accepts up to eight entries. Enter one absolute path, exact task name or task UUID per line.
   Storage and search folders must be distinct and cannot contain one another.
5. Select **Review permissions** and verify the address, fingerprint and permissions.
   Tick **I have checked the Control Panel and the permissions** and select **Grant access**, **Replace permissions**
   or **Revoke access**. Any permissions you omit will be revoked.

After the first connection, approve the machine in the panel. A normal reconnect to the same panel preserves
permissions. A service upgrade does not grant new permissions.

**Revocation** takes effect immediately on the machine and keeps it linked. The service reports revocation to the
panel only when remote editing is enabled. To return to ordinary management, check **Allow the server to change tasks**.
If it is off, turn it on, save the settings and wait for the service to report. This does not restore previous permissions.
Once the panel receives confirmation, the owner selects **Restore ordinary management** and enters their password.

## CUSTOS for Linux

The Linux agent is a systemd service for backups, archives, schedules, retention and verification. For a headless
installation, create and edit the server's tasks in CUSTOS Control Panel.
Use Ubuntu 22.04 or newer, Debian 12 or newer, version 8 or newer of RHEL, AlmaLinux, Rocky Linux or Oracle Linux,
or openSUSE Leap 15.6 or 16. The agent requires systemd and glibc, and ships for x86-64-v2 and ARM64 (aarch64).

**Install from the panel.** First download or upload the Linux update package under
**Updates**. Then open **Connect** (or **Machines** → **Add a machine**), copy the command for Linux and run it on the
Linux machine:

```sh
curl -fsSL 'https://backup.example.lan/install/linux/<token>' | sudo bash
```

(`wget -qO- '…' | sudo bash` where curl is missing.) The command downloads the program for the processor of the
server from the site (the package for Linux under **Updates**), checks its SHA-256, installs it into `/opt/custos`,
starts the service `custos` and connects it to the site, where the machine waits for approval under **Machines**. The
token in the address is made from the registration key: after a new key the old commands stop working. The update
package is named `custos-linux-<version>.zip`. The server must reach the site, and its address must be in the networks
allowed for agents. The packages the program needs
(libicu, OpenSSL, cifs-utils) are installed when they are missing.

**Install from a GitHub release archive.** Download `custos-linux-x64.tar.gz` or `custos-linux-arm64.tar.gz` and
`SHA256SUMS.txt` from the same [release](https://github.com/openpass1/custos/releases). In the download directory,
check the archive, extract its installer and give it the connection string copied from **Connect** in the panel.
For ARM64, change the archive name in the first line.

```sh
archive=custos-linux-x64.tar.gz
awk -v name="$archive" '$2 == name' SHA256SUMS.txt | sha256sum --check - &&
  tar -xzf "$archive" ./install.sh &&
  sudo bash ./install.sh --archive "$archive" '<connection string from Monitor>'
```

**Snapshots instead of VSS.** «Read files from a snapshot» takes an LVM snapshot of the logical volume, a btrfs snapshot
of the subvolume or a ZFS snapshot for the run and deletes it afterwards. An LVM snapshot needs free room in the volume
group, and the usual Ubuntu install gives all of it to the volume. Then a task goes on without a snapshot and warns
(the default for Linux; it can be set to stop instead). The machine page on the site shows each volume of the tasks
(block **Snapshots**) with what to do, and a volume without room, or whose last snapshot ran full, opens a problem for
its tasks, sent by Telegram or e-mail like the others. The fix is a new disk of 10–20 GB in the group; nothing has to
be shrunk:

```sh
lsblk                                            # the new disk, for example /dev/sdb
sudo pvcreate /dev/sdb && sudo vgextend ubuntu-vg /dev/sdb
custos snapshots                                 # the volumes and their state
```

**What differs from Windows:**
- Paths are Linux paths (`/var/www`, `/etc/nginx`). A network folder (`//server/share` or `\\server\share`) is mounted
  with the stored account for the run (cifs-utils) and unmounted after it.
- «Owners and permissions» are copied instead of NTFS rights.
- Scripts before and after a run are run as root by `/bin/sh`; a service to stop is a systemd unit (`mariadb`).
- 7-Zip comes inside the program (`7z.so`) and is updated together with it.
- On a headless server, use the terminal and the panel. [Linux Desktop](#linux-desktop) includes a window and an optional program password.

**Commands:** `custos status` (the service, the tasks, the connection), `custos run <task>`, `custos stop`,
`custos log -f`, `custos snapshots`, `custos connect '<line>'`, `custos disconnect`, `custos version`, `custos help`.

`connect`, `disconnect`, `cloud login` and `cloud app` require administrator privileges. If a program password is set,
these commands prompt for it in an interactive terminal. The terminal hides the password as you type.
Redirected input cannot unlock the program.
If the connection settings change while you enter the password, check `custos status` before trying again.
Use `custos disconnect` to disconnect from the Control Panel. With `--help` it only displays instructions.

Use `sudo custos pause <task>` and `sudo custos resume <task>` with the name or ID of a single running task.
Copying pauses at the next safe point. Check the state with `custos status`. A different task, a queued task
or a task requiring manual approval cannot be paused by this command.

#### Optional Linux administration from the Control Panel

A local administrator can grant the panel access from [Linux Desktop](#control-panel-permissions) or the command line.
To grant permissions, enable remote editing and use the HTTPS connection string with its key fingerprint. Choose existing,
dedicated local directories owned by root. The command accepts up to eight separate roots. Choose
`--workspace-helper` to manage Helper connections and tasks, `--workspace-database` for the database
backup wizard, or both flags together. Neither permission implies the other.

```sh
sudo custos connect '<line>' --workspace-root /srv/backup --workspace-root /mnt/archive
sudo custos connect '<line>' --workspace-root /srv/backup --workspace-helper
sudo custos connect '<line>' --workspace-root /srv/backup --workspace-database
sudo custos connect '<line>' --workspace-root /srv/backup --workspace-helper --workspace-database
```

These are alternative grants. Each command replaces the entire previous selection. The same options work
after the connection line in `install.sh`. A plain reconnect to the same panel preserves the grant. Repeating an
unchanged selection preserves its revision. Check the owner account on the panel before enrolling a machine.
Use `custos status` to check the local selection. Upgrading the agent alone preserves prior permissions.
Changing the roots or flags creates a new revision. Review the affected Helper and database tasks before
relying on them again.

**What changes for other users.** Once enrolled, only the panel owner can send ordinary management commands to
this machine, including task edits, scripts, group actions, restore and updates. Other operators need explicit
machine permissions for browsing, checking storage, managing Helper or databases, and starting tasks. A panel that cannot
authorize these commands will lose remote control of this machine. Other machines keep their existing behavior.

The browser receives directory names on request. The agent avoids symlinks, writable-by-others directories,
network filesystems, system folders and nested mounts. Grant a mounted disk as a separate root. The write check
uses an unnamed temporary file, verifies a byte and reports available space. A failed or unsupported probe
does not certify a destination. The agent checks the approved filesystem and folder again before a Helper run.
Changes to the device source, mounted root, filesystem identifier or directory inode require review. Mount IDs
alone can change after reboot without invalidating the selection.

A request expires after five minutes. After a lost reply the service can return its recorded result without
running the operation again, even after restart. If the service stopped between reserving an operation and
recording its outcome, check the actual state before starting another operation.

**SQLite over SSH with Helper 2.** Select SQLite and enter up to 64 absolute file paths below the
approved directories on one Linux volume, one file per line. Each file and its WAL can total up to 1 GiB.
The source needs Python 3 with sqlite3 and ctypes, libseccomp and local scratch space under `/var/tmp`.
The Helper produces standalone images from the same read-only snapshot as the directories. It omits the
selected originals and their WAL, SHM and rollback files from the tar. Restore to a clean, inactive directory.
Use README.txt to match each original path to its image in db/sqlite/. See the
[installation requirements](../docs/helper-2-install.ru.md) and [restore procedure](../docs/helper-2.ru.md).
The original Bash Helper and Legacy client have no such mode.

**Moving from Bash to Helper 2.** Check exclusions on nested paths. The old `/site/*.tmp` pattern also matched
`/site/sub/skip.tmp`. Add that path explicitly if it must remain excluded. Helper 2 omits `_users.sql`.
Before turning off the Bash task, [save application privileges separately](../docs/helper-2-grants.md)
and verify that you can restore both backups to clean locations.

**Database wizard.** Enable `--workspace-database` to let authorized panel users see instance details and database
names and plan exports. The wizard supports PostgreSQL, MariaDB and MySQL on the Linux agent itself. It requires
local query and dump tools and access through a trusted Unix socket. The agent chooses the socket, local account
and executable paths. The wizard does not ask for a database password.

In the panel, choose an instance, inspect its databases and select the ones to export. A trial reads the full
export and discards it. Allow for the database load before starting a trial. Choose destinations separately
within the granted roots, then review and confirm the plan. The agent rechecks the permission and folder
identity before a run. To verify recovery, a panel owner can restore the exports into an isolated folder
and test importing the files into a separate instance.

**Revoke access** using the same pinned panel connection. To [restore ordinary management](#control-panel-permissions),
the owner needs a fresh report from the service with remote editing enabled.
Disabling remote editing or losing the connection does not grant other users access.
A suspended grant requires renewed permission for affected Helper and database tasks.

```sh
sudo custos connect '<line>' --workspace-off
```

**Linux inventory and database source checks.** In Linux Desktop, an administrator can use the arrow next to Create and choose Disks and snapshots.
Leave the input empty for an overview or enter up to 16 absolute paths, one per line. Click Check disks.
Match each path to its mount by number and check any nested mounts. Multiple LVM volumes may share the same free space.
The service estimates availability from metadata without taking a snapshot or connecting to a database.

With `custos analyze`, an administrator can ask the same local service to check standard paths,
list mounted filesystems and identify MariaDB, MySQL, PostgreSQL, SQL Server, Firebird, MongoDB and Oracle candidates. A separate Oracle listener does not identify a database. A conventional directory alone
does not establish which application uses it.

```sh
sudo custos analyze
sudo custos analyze --path /var/www --path /var/vmail
sudo custos analyze --path /var/vmail --json
sudo custos analyze --sqlite /srv/site/app.db
sudo custos analyze --task 'Accounts'
sudo custos analyze --task 'Accounts' --check-db --json
```

Supply up to 16 absolute paths to see resolved paths, mount IDs and nested mounts. The agent skips remote paths
and autofs and does not read user files. The LVM estimate shares free extents among the selected volumes.
No snapshots are created. Unverified thin pool, Btrfs and ZFS conditions remain explicit. Processes, ports and
socket paths come from /proc. Each entry in `candidates` describes the network and mount namespaces relative
to the agent. A container port may be unreachable from the host. Runtime hints are inferred. The agent never
enters containers. The state `partial` indicates incomplete observations.

By default the service does not connect to databases. Use `--sqlite` to check the metadata of one local file,
which counts towards the 16 paths. Use `--task` with a saved name or ID to list database `sources` separately
in task order (up to 64). Supply `--path` explicitly for storage analysis. Checks cover settings and available
tools. For SQL Server and Oracle, staging space is observed from the agent (`agent_only`). Verify server
access and the space needed for a real export separately.

Only `--task … --check-db` allows the service to open configured databases, including remote servers,
using saved credentials. It checks connectivity and visibility of the selected databases or schemas.
The report gives the selection state and count without the catalog names or passwords. Retry if the task changes.
Analysis never runs the task, tests export privileges or performs a restore. A matching port does not establish
which database an application uses.

Exit code 0 means the report was returned, even if some observations were incomplete. Code 1 means a request error.
In schema version 1, `not_found`, `unknown` and `unsupported` distinguish absence within the visible scope, insufficient
evidence and lack of support. The `snapshot` field is an estimate per mount. Review local paths and volume names
before sharing the output. The report stays local.

**Linux application profiles.** Listing built-in profiles and validating descriptions work offline without root or a running agent.

```sh
custos profile list
custos profile operations
custos profile show wordpress | custos profile validate
custos profile validate < example.json
```

Validation checks format and supported operation versions. It cannot install a description or probe services.
See the [example](tests/fixtures/profiles/office.json) and [format guide in Russian](../docs/application-profiles.ru.md).
Select a built-in profile by ID, for example `sudo custos application plan --from WebMail --name Shop --profile wordpress --root /var/www/shop`.
New approvals include the profile revision and SHA-256 of the original JSON. After a change, review the
plan again using `--replace`. An agent predating the catalog cannot run these new approvals.
Only the operator selects destinations. Profiles cannot change them or run commands.
The panel shows the status of new profile IDs without granting remote control.

**[Install signed profiles (Russian)](../docs/application-profiles.ru.md#установка-и-обновление).**
In Linux Desktop, choose **Settings → Application profiles → Open package…**. This verifies the signature
locally without administrator privileges or a service connection. In the terminal, use
`custos profile inspect < package.json`. A valid signature alone does not establish trust in the publisher.

To compare or install a profile or view **Installed revisions**, connect to the service as a local administrator.
If you opened the window before connecting, reopen it and select the package again.
Obtain the SHA-256 fingerprint of the publisher's public key through an independent channel. Enter all 64
hexadecimal digits in **Expected fingerprint** and select **Compare**. Review the changes, tick
**I trust this key and have reviewed the profile** and select **Install**. The client sends the same package
bytes it verified. If the operation fails, check **Installed revisions** or run `sudo custos profile installed`
before retrying.

The Control Panel cannot manage profiles. Existing tasks keep their approved revision until you review and
approve a new plan with `--replace`.

**Discover Linux installations.** Run `sudo custos analyze --discover` to look for WordPress,
Dovecot and Nextcloud in conventional locations. To replace the defaults, use
`sudo custos analyze --discover /srv/sites --discover /etc/dovecot`. The agent checks each root
and its immediate children. Review the installation markers, volumes, database details and
gaps before planning a backup.
[Scope and report comparison (Russian)](../docs/application-profiles.ru.md#найти-установки-на-сервере).

**Nextcloud on Linux.** The built-in `nextcloud` profile covers a single offline instance of Nextcloud
32.0.5 or 32.0.15 with local storage. Stop all writers including background jobs and enable maintenance mode.
Confirm that the site uses a single static `config/config.php`, standard apps and a local TCP database
with an explicit port in `dbhost`. Use a saved template with exactly that database selected, a saved
account and protected local destinations. Preview with
`sudo custos application plan --profile nextcloud --root /var/www/nextcloud --from CloudDB --name Cloud`.
Review before repeating with the returned `--accept` value. Run `sudo custos run Cloud` individually and
wait for completion in `custos status` before `sudo custos application check Cloud`. Restore the original
maintenance and job state yourself after success, cancellation or failure. Keep the matching distribution
for recovery. Config files and dumps contain secrets. Restore tests use MariaDB and PostgreSQL.
See [supported layouts and recovery (Russian)](../docs/application-profiles.ru.md#профиль-nextcloud).

**WordPress and Dovecot plans for manual review.** Only application flags opt in to reading selected local
configuration files. No application is launched. The report includes configured database names and endpoints.
Keep it private. Passwords, configuration text and message bodies are omitted.

```sh
sudo custos analyze --wordpress /var/www/shop
sudo custos analyze --sites /var/www --dovecot /etc/dovecot
sudo custos analyze --sites /var/www --dovecot /etc/dovecot --task 'WebMail' --check-db
umask 077
sudo custos analyze --sites /var/www --dovecot /etc/dovecot --json > review.json
sudo custos analyze --sites /var/www --dovecot /etc/dovecot --compare review.json
```

- Repeat `--wordpress` for individual roots containing `wp-config.php`, or use `--sites` to look one directory
  below a parent. Up to eight sites in total. Only literal settings and simple path expressions are interpreted.
  PHP is never executed. Review dynamic settings, Multisite, `upload_path` and plugin overrides manually.
- Point `--dovecot` at a directory containing `dovecot.conf`. The reader covers a subset of Dovecot 2.3 Maildir
  settings including local includes, namespaces, archives and SQL. For patterns like `/srv/mail/%d/%n`, review the
  shared root and per-user overrides. Mail delivery, DNS and other server components are outside this review.
- Configuration reads are confined to each selected root, using local regular UTF-8 files without symlinks,
  up to 256 KiB per file and 1 MiB per search area. Check `applications.incomplete` for incomplete scans.
  Data paths may be symlinks. The report shows their resolved targets and mount IDs.
- Matching requires an unambiguous TCP host with an explicit port. Review localhost, sockets, duplicate matches
  and ambiguous transport manually. Only `--task … --check-db` connects to saved task sources, including other
  sources in that task. Application credentials and endpoints are never used to open connections. A visible
  database does not guarantee access to all tables. A single-database dump can include server-wide accounts
  and grants on MySQL/MariaDB or cluster roles and tablespaces on PostgreSQL. If applications name the same
  endpoint and database, review the shared scope. The dump includes tables belonging to other sites.
- Inspect `review.json` before using it as a reference on the same host. Repeat the same options for comparable
  results. The CLI reads the reference locally. The service never receives it. See `applications.changes`
  for added and missing apps, changed paths, database observations and mounts. A detached filesystem produces
  `mount_missing` even if an empty directory remains. Compare the expected mount and current filesystem.
  Session mount IDs are ignored across observations.
  A `blocked` review does not modify a task or prevent scheduled runs.

**Linux application tasks (pilot).** First save an ordinary task called `WebMail` with the database
connections, installed tools, local accounts, existing separate local destination directories and schedule.
Try a manual schedule first. Disable the original task if needed to avoid duplicate dumps.
Each application gets a separate task. Preview contacts the selected database using the saved connection.

```sh
sudo custos application plan --from WebMail --name Shop --wordpress /var/www/shop
sudo custos application plan --from WebMail --name Mail --dovecot /etc/dovecot
```

Review the paths, selected database, destinations, schedule and warnings. Repeat the chosen command with
`--accept` and the displayed 64-character code. Approval saves a task without requesting a run.
An enabled task follows the copied schedule.

```sh
sudo custos run Shop
sudo custos application check Shop
```

- Protect the destinations. Each full plain set includes all files under the approved roots, one whole
  database and server-wide grants, potentially passwords and keys. No encryption, compression, snapshots
  or automatic pruning. Watch free space. Choose a quiet window without writes since files and SQL are
  captured at different times. Scripts, filters and other sources from the original task are omitted.
- The agent checks scope, mounts, links and database access before every run. Editing the original task
  does not update the approved task. To change settings or rotate an account, prepare an ordinary task
  with the new settings and approve again with `--replace Shop`. Accounts referenced by an approved plan
  are protected against replacement. Approval is machine-bound. Approve again on a new host.
- For remote actions, add `--monitor` to both preview and approval and allow remote editing on the machine.
  The panel shows readiness and individual destination results. A remote check updates readiness. Starting
  a backup requires a separate action. Scope changes, approval and restore stay local.
- Local `application check` also rereads the last verified set at each destination using the manifest
  digest held by the agent. This can take time. A failed check preserves the last successful verification
  time. Both `application` commands support `--json`. Check exit code 2 needs attention, 1 indicates a request
  error. Before the first backup, 0 indicates readiness only. A successful check of an older backup
  after an interruption can also return 0.
- From 2.0.1 the CLI and Control Panel show the last attempt separately from the verified sets.
  In JSON, compare the `run_id`, `started_at` and `status` in `status.last_attempt` with the expected run.
  The object can be absent if history is unavailable, belongs to another plan or predates the upgrade.
  If the attempt was `aborted`, check each destination ID and verified run ID. Receipts saved before
  the interruption remain available. Otherwise the check can refer to an earlier backup. Keep that
  backup until the retry succeeds.
- Restore files and SQL to a separate directory, inspect paths and recreate links. Import the database
  into an isolated compatible environment. Review grants before applying them. Check the page and upload
  or the message and attachment. File verification alone cannot establish application recovery.
  See the [synthetic restore lab](tools/ci-application-restore.sh) on a disposable host.

**Recover one logical application backup on another Linux machine (2.0.1).** Pause writes for the
whole backup and verification window. A verified set can still contain files and SQL from different
moments. Check the application after recovery.

On the source, record the task, destination ID, date and run ID. Use `application check` to confirm
that the destination is `verified` and that `run_id` and `verified_run_id` match the new run.
Replace the example IDs below. Export the receipt for each date and destination while the task,
agent key and run history are still available. For backups made with 2.0.0 only the last verified
receipt still held for that destination can be exported after upgrading. The agent saves it in
history before the next backup or plan replacement. If one disk fails, the other may still have
a verified copy. Check each destination and keep the previous good date until the retry succeeds.

```sh
sudo custos application check Shop --json
sudo custos application receipt Shop --set RUN_ID --destination DEST_ID
```

Keep the 64 hex digits with the IDs in a trusted place separate from the backup. Transfer this
record independently. Never take the expected digest from the disk you are checking. On the
recovery machine, mount the backup read-only, create a new private directory outside it and use
the recorded run ID and digest. No source task or installed profile is required.

```sh
sudo mkdir -m 0700 /srv/restored
sudo custos restore start --from /mnt/backup --set RUN_ID --to /srv/restored --manifest-sha256 HEX
```

This mode checks the manifest, both SQL dumps and all listed files before writing to the empty
directory. It accepts a single full local folder, excludes archives and physical snapshots, and
never restores in place. Use `sudo custos restore status` and `sudo custos restore stop --job JOB_ID`.
Cancellation or a failure during copying can leave partial results. Retry in a fresh directory.
Check owners and permissions before starting the isolated service. Import only the application
database and review required grants individually. Never replay the whole `_users.sql`.

**Single-node Carbonio CE on Linux (experimental).** Run the CLI without the agent for inventory.
The second command queries local services and checks the source layout even with no free VG space.
Neither command creates a snapshot.

```sh
sudo custos application inspect --carbonio
sudo custos application inspect --carbonio --check-layout
```

The whole running PostgreSQL cluster, MariaDB, LDAP, configuration and all mail stores must fit in
one classic LVM root snapshot on ext4 or XFS. The volume group needs unallocated extents (`VFree`).
Space reported by `df` inside the filesystem cannot be used for that reserve. On an isolated clone
with the agent installed, prepare a dedicated root-owned directory (0700) on a separate local ext4
or XFS filesystem with a UUID. Parents must be root-owned, free of links and protected from writes by
other users. Use `--to` for one directory or `--from` to take only the destinations from an existing task.

```sh
sudo custos application plan --carbonio --name MailLab --to /mnt/backup/mail
```

Review all components and repeat the command with the printed `--accept` argument. Only a local
administrator can start the task with `sudo custos run MailLab`. Wait for completion in `custos status`
before running `sudo custos application check MailLab`. The panel is read-only for this profile.
The tar.gz includes unencrypted mail and keys. No automatic pruning. The snapshot is crash-consistent.
Rehearse recovery on an isolated compatible host before relying on it. Check daemon recovery logs,
LDAP login, old and new messages, attachments, sharing and a PostgreSQL-backed service.
See the [lab guide in Russian](../docs/carbonio-lab.ru.md) and [component recovery test](tools/ci-strict-restore.sh).

**Check backup paths.** Run `sudo custos test 'Documents'` to test a saved task by name or ID. The command shows queued
and scanning states, detected conflicts and the path to the full report. Ctrl+C stops waiting while the service continues.
Use `custos test --status 'Documents'` to read the current state or the last result. Exit code 0 means the configured task
can handle the checked paths, 2 means conflicts or incomplete checks need attention, and 3 means no result is ready.
Exit code 1 indicates a request error.

**Preview the selection.** Run `sudo custos test --preview 'Documents'` to include examples of selected and skipped files,
databases the service can enumerate and the destinations being tested. Run `sudo custos test --status --preview 'Documents'`
to read the previous result. Details require local administrator rights and the program password if set. The service keeps
examples in memory until a new check, a task change or a restart. The terminal output can contain private names and paths.
The shared path diagnostics can still include the names of inaccessible files.

When a task includes both files and databases, the preview card and the detailed report warn that the files
and the database export can reflect different points in time. Pause writes to the application for the entire
backup. After a test restore, open a record in the application and check that its attachment is the right version.

Selecting a file directly includes it even when a folder filter would exclude it. A skipped directory counts once.
The preview includes unchanged files. The actual set depends on the snapshot, history and storage at run time.
The absence of a shared-volume warning does not prove that the drives are independent. Verify the first backup by
restoring the selected date into an empty folder and opening a restored file.
The preview ends with commands for this task. Replace `RUN_ID` with the selected backup ID from `restore list`
and `EMPTY_FOLDER` with the absolute path to a new empty folder outside the sources and backup storage.
Exit code 0 allows existing files to be skipped. If any were skipped, repeat the test in another empty folder.

**Configure path shortening.** Use the task name or ID to read or change the saved setting.

```sh
custos paths 'Documents'
sudo custos paths 'Documents' --shorten on
sudo custos paths 'Documents' --shorten off
```

Shortening applies to uncompressed file backups to disks, USB drives, and network shares from sources the agent
can read directly. The service queues a path check after a setting change. Run
`custos test --status 'Documents'` to see the result.

**Restore.** Use an administrator account to list the available backup sets and choose the ID shown in the first column.
Use `--task` to search a task's destinations, or `--from /mnt/backup` to search a folder, including copies from another machine.

```sh
sudo custos restore list --task 'Documents'
sudo custos restore start --task 'Documents' --set RUN_ID --to /srv/restored
sudo custos restore status
sudo custos restore stop --job JOB_ID
```

If the set appears at multiple destinations, pass `--destination DEST_ID` with the destination ID shown in the list. The service
restores to the selected date and leaves existing files alone by default. Use `--existing overwrite-older` or
`--existing overwrite` to replace files. Use `--original` instead of `--to` to put the files back in their original
locations. `--dumps-to /srv/dumps` puts saved database dumps in a separate folder. Use `custos restore help` for encrypted
archives and the exit codes. `start` shows progress until the restore finishes. Ctrl+C requests cancellation of that restore.

If a program password is set, `list` and `start` prompt for it in the terminal. The `--password-stdin` option reads only
the archive password. Redirected input cannot unlock the program. For an encrypted backup of a known task, use `--task`
with its saved archive password.

Use the restore ID shown by `start` or `status` for `JOB_ID` to stop only that restore. Without `--job`,
`stop` stops the current restore, even if a different one has started since you checked the status.

**Restore from CUSTOS Control Panel.** Open an existing task on an approved Linux machine.
Choose **Restore backup files** (under **More** in 1.x) → **Find available backups**, then select a backup
set and choose **Restore**. The agent must allow the site to change tasks. Use **Request status** to get the current
progress or result and **Stop restore** to request cancellation.

Each restore puts its files in a new private directory on the Linux machine, `/var/lib/custos/restores/<job_id>` by default.
The site shows the job state, output directory and file counts. Stopping a restore leaves any files already written
in that directory. The agent uses the task's saved account and archive password, if any. Use
`sudo custos restore` locally to choose a destination, restore to the original paths, change the overwrite mode, or
enter a password for this restore.

**Cloud drives.** On the desktop, [connect accounts in the CUSTOS window](linux/desktop/README.md#connect-a-cloud-drive).
On a headless server, connect each account from the terminal, then select it as a destination in the panel.
`custos cloud list` shows the connected accounts and their IDs. Viewing the list requires administrator privileges.
No program password is required. To renew access without changing tasks, pass `--account <id>` to the login command.
If the program password changes during sign-in, `cloud login` may prompt for it again.

```sh
sudo custos cloud login gdrive
sudo custos cloud login yadisk
sudo custos cloud login dropbox
sudo custos cloud list
```

- **Google Drive.** Use the link printed by the command. If the browser is on your workstation, first run the SSH
  port-forward command printed by CUSTOS in another terminal on that workstation. Replace `USER@SERVER` with the
  SSH account and host and keep the connection open until authentication finishes. Google sends the response to
  the local port through that connection.
- **Yandex Disk and Dropbox.** Open the printed link in your browser, then paste the authorization code the service
  displays into the CUSTOS prompt. Yandex needs the registered redirect `https://oauth.yandex.ru/verification_code`.
  Dropbox displays the code without a redirect.

The official release uses the project's Google Desktop app if configured at build time. If a provider needs your own
application, follow the [registration steps](#custos-applications-at-the-services), then run `sudo custos cloud app gdrive`
(or `yadisk` or `dropbox`). If a program password is set, `cloud app` checks it before asking for the client ID and
app secret. Google Drive and Yandex Disk require the app secret. Enter the code from the browser and the app secret
separately from the program password. The terminal hides both as you type. The service keeps the account tokens on
the Linux server.

**Updates.** For an agent managed through the panel, use the `custos-linux-<version>.zip` package in **Updates**. The service
rolls back the update if the new version fails to start. For a standalone agent, run `custos update channel` to see
its channel. To change it, run `sudo custos update channel stable` or `sudo custos update channel preview`. Use
`sudo custos update check` to check for a release and `sudo custos update install` to install it. Running the install
command again also updates the agent. Updates retain settings, tasks and logs.

**Uninstall:** `sudo /opt/custos/uninstall.sh` removes the program and keeps the settings, the database and the logs;
`--purge` removes them too. The copies already made are never touched.

**Files on a Linux server:**

| Where | What |
|---|---|
| `/opt/custos` | The program (with its own .NET, `7z.so` and SQLite), `install.sh`, `uninstall.sh` |
| `/usr/local/bin/custos` | The command |
| `/etc/systemd/system/custos.service` | The service: `systemctl restart custos`, `journalctl -u custos` |
| `/var/lib/custos` | Settings, the database, downloaded updates |
| `/var/log/custos` | The logs |
| `/run/custos.sock` | The connection between the commands and the service |

**Build** (on Linux with the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and Docker, on an x86_64
machine for x64 and an ARM machine for arm64):

```sh
bash client/linux/build-linux.sh 1.7.0 x64          # client/artifacts-linux/custos-linux-x64.tar.gz
bash client/linux/build-linux.sh package 1.7.0      # custos-linux-1.7.0.zip from both archives
```

`7z.so` and SQLite are built in AlmaLinux 8 (Docker) against glibc 2.28. GitHub Actions does the same for
every change under `client/` (workflow `Linux agent`): on an x86_64 and an ARM machine it runs the tests (as root too,
with LVM, btrfs and XFS on loop disks), installs the program with `install.sh`, tests the installed service and removes
it; then it starts the program on other distributions in containers and makes the update package.

## Archives

A task can pack each set into one 7z or ZIP archive (the "Compression and checks" page of the task). They are ordinary
archives: 7-Zip, Windows Explorer (ZIP without a password) and other archivers open them without CUSTOS. Encrypted
archives use AES-256 and ask for the task's archive password. Each archive also holds `custos-set.json`, the list of
the set's files with their SHA-256, which restore and the checks use. A split archive is `name.7z.001`, `.002`, ...;
open the first part.

## Databases

Open Databases in the standard desktop task editor on Windows, Linux or macOS. You can create a database-only task.
The Mac service must be able to access the database and any required export tools. Only an administrator can add a
database account or edit a connection that uses one. A new password is sent for storage only when saving the task.
Changing credentials creates a separate entry so other tasks keep their original login. If the task fails to save,
check for an unused account in Settings before retrying in another editor session.
Windows Legacy and the former Bash SSH helper support MySQL, MariaDB and PostgreSQL. Helper 2 uses a separate selection.

| Provider | Required settings and tools | Restore the file from the set |
|---|---|---|
| SQLite | Absolute local path. Online backup and quick_check are built in. | Open the standalone .sqlite file in a clean folder. |
| SQL Server | sqlcmd, TCP port, a staging directory accessible to both services at the same path. Integrated or SQL login. | RESTORE DATABASE from a full COPY_ONLY .bak with CHECKSUM. Also save any keys needed for TDE. |
| Firebird | gbak, isql or isql-fb, alias or server path, user and password. | gbak -create to a fresh database from .fbk. |
| Oracle 12c+ | SQL*Plus, service, schema, user, password, DIRECTORY mapped to the same staging path for both services. | impdp for each Data Pump schema export (.dmp). Full instance recovery requires separate backups. |
| MongoDB | mongosh and mongodump (100.3+), no authentication or a user in admin. Quiesce writes for consistency. | mongorestore --archive per database. No oplog, roles, users or internal databases. |

Use trusted tools in one administrator-controlled directory. Restrict access to staging. Each export needs room on disk before compression. With 7z all binary exports for a run must fit at once. Test the restored data on an isolated instance. CUSTOS extracts files and provides instructions in db/README.txt. It never imports into production.

### MySQL, MariaDB, PostgreSQL and OSPanel

Task page «Databases» → «Add» → «Find…»: CUSTOS shows the running servers (with the address and port they listen on;
OSPanel 6 uses addresses like `127.127.126.x`) and the program folders it found. Choose a server, enter the user
(`root` for MySQL and MariaDB, `postgres` for PostgreSQL) and the password, or tick «No password», and press «Test
connection». The list of databases appears; the ticked ones go into the backup. «All databases»: everything is ticked
and new databases are added by themselves; unticking a database switches the choice to «Selected databases», where
only the ticked ones are dumped.

- Every run dumps the databases whole into the `db` folder of the backup: `db\mysql\<database>.sql` and
  `db\mysql\_users.sql` (users and grants). There is no need to copy the server's data folder as files.
- If the server is not running (for example, OSPanel is off) or a dump breaks off, the run ends with an error, but the
  files and the other databases are copied and old backups are not deleted.
- Files and database exports in the same backup may reflect different points in time. The run log, recovery plan
  and `db/README.txt` include a reminder. Open several records in a test instance of the application and compare
  their attachments with the restored files.
- On restore the dumps are written as `.sql` files into the `db` folder together with `README.txt`, which gives the
  commands to load them into a server (run them in `cmd`, not in PowerShell). CUSTOS does not load dumps into a server
  itself. When restoring to the original locations, select a separate folder for database dumps. On macOS,
  check the path to the `db` subfolder in the confirmation dialog. If you leave the field blank, the dialog
  warns that CUSTOS will skip the databases.
- A 1C .dt export can still be scheduled via the «Events» page before copying.

## Linux servers (custos-helper over SSH)

Task page «Sources» → «Linux server…». Specification: [`docs/CUSTOS-remote-pull.md`](../docs/CUSTOS-remote-pull.md)
(in Russian); the script on the server and how to install it by hand: [`helper/README.md`](../helper/README.md).

1. The address of the server, the SSH port and the office IP (the external address of this computer: the key will
   work only from it; several addresses or networks with commas). Leave it empty for a dynamic IP: the key then works
   from any address, and the window warns about it. To change the address later, edit the field and run the block
   below again: the line of the key on the server is replaced.
2. What to take: «ispmanager: sites only» (the default), «ispmanager: sites and panel» or «Plain Linux»; the folders,
   exclusions and database servers can be adjusted.
3. «Create key»: the service makes an ed25519 key; the private part stays with it (DPAPI) and never leaves.
4. The block under the key is pasted whole into a root session on the server (after `sudo -i`); use «Copy» or «Save as
   file…». It creates the user `custos`, installs custos-helper (checking its SHA-256), its settings, sudo for
   custos-helper only, and the key. Running it again replaces the shared server configuration.
5. «Test connection»: CUSTOS shows the server's key; compare it on the server
   (`for f in /etc/ssh/ssh_host_*_key.pub; do ssh-keygen -lf "$f"; done`) and confirm. Then the version of
   custos-helper, the databases, the number of files and the size are shown.
6. Databases in the backup: the server's databases appear in the list after the test, as with OSPanel. «All databases»:
   everything is ticked and new databases go into the backup by themselves; an unticked database switches the choice
   to «Selected databases», where only the ticked ones are dumped. The choice is kept in the task; the block on the
   server need not be run again after it.

**Completeness checks in 2.0.** Helper v1 reads live files without a snapshot. A warning during enumeration or
archiving, a mismatch between the listing and the tar, or loss of all regular files under a previously populated
root stops the run. Check mounted volumes, permissions and concurrent writers. Comparison requires the previous
listing to be readable. It cannot confirm disk identity.

When the script reports skipped database names such as names containing spaces or Cyrillic, «All databases» fails.
To take specific supported databases use «Selected databases» and verify the selection. Skips are reported as a
warning in this mode. The `_users.sql` dump still includes roles and grants for the whole instance. All v1 keys
share the same server configuration. Check other tasks using it before reinstalling.

- A task with a Linux server has no other sources, no mirror, and the filters of the page do not apply.
- The set: `files.tar` (all files or the changed ones), `db\<server>\<database>.sql`, `_users.sql` and
  `custos-set.json`. The tar is never unpacked on Windows.
- A changed server key, an unreachable server (three tries a minute apart) or a broken dump end the run with an error.
- Restore goes to a folder only: a tar for each folder of the server (`var-www.tar` …), the dumps and `README.txt` with
  the commands for the server. Settings (`/etc` and `etc` folders) are unpacked on the server into `/root/old-etc`, not
  over the system.
- The existing-file policy applies to tar files, dumps and instructions. The older-file option compares the
  backup start time with each file's modification time. New instructions cover only the files restored.
  If CUSTOS skipped an existing README, it may describe a different backup. The old Bash helper's `_users.sql`
  contains server-wide grants. [Review the required accounts](../docs/helper-2-grants.ru.md) before migration.
- If the server sends data faster than the archive can compress it (more than 256 MB waiting in memory), the run stops:
  set a speed limit in the server window or lower the compression level.

## How CUSTOS detects changes

A file on disk or on a network share can change without changing its size or timestamp. When
selecting files for an incremental or differential backup, CUSTOS reads matching files and compares
their SHA-256 digests with the saved values. All destinations share this comparison. Changed files
are read again for copying. Allow time for these reads even when few files change. Older index
entries without a digest require another copy after an upgrade. Separate differential sets can
include those files until the next full backup. SSH tasks using Bash have their own selection rules.

With files and databases in separate sets or archives, CUSTOS reads the files again and checks the
source tree before publication. For 7z, the archiver controls the read order, so the agent makes an extra
pass after packing. If it detects a concurrent change, pause application writes and retry.
A consistent application backup requires a common recovery point for files and databases.
If a backup is marked incomplete, recover any available files and check which database exports and
documents are present.

## Backups on servers: SFTP, FTP, WebDAV, S3

A task's destination can be a server: «SFTP server», «FTP server», «FTP server with TLS (FTPS)», «WebDAV» (Nextcloud
too) and «S3 storage» (Amazon S3 and compatible ones: MinIO, cloud providers). Everything that works with a folder
works on a server: archives and backups without compression, mirror, retention, checks, restore.

- **Accounts** for servers are added where the accounts of network folders are: «Settings» → «Accounts for network
  folders, servers and cloud drives», or with «Add…» in the destination window. FTP and WebDAV: user and password.
  S3: access key and secret key. SFTP: a password, or a private key in OpenSSH or PEM format without a passphrase
  (convert a PuTTY `.ppk` key first: PuTTYgen → Conversions → Export OpenSSH key).
- **The server's key.** On the first «Check access» to an SFTP server the program shows the fingerprint of its key
  (`SHA256:…`). Compare it with what `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` shows on the server, and
  confirm. The same goes for an FTPS, WebDAV or S3 certificate that Windows does not trust (self-signed). If the key or
  the certificate changes later, the task stops before sending anything and says so in its log: confirm the new one in
  the destination window only if you know why it changed. A key cannot be confirmed from the panel.
- **7z** is written only where the program can go back to the start of the file: a folder, a network folder, a USB
  disk, SFTP. For FTP, WebDAV and S3 choose ZIP or a backup without compression.
- **Speed limit** is set on the destination in KB/s (network folders and servers); 0 means no limit.
- **Mirrors and shared folders.** CUSTOS can reuse the saved destination digest when timestamps and
  recorded history are reliable. Otherwise it may need to read the destination over the network.
  Enable storage verification to detect external replacements that preserve size and timestamp.
- NTFS permissions and modification times are not kept on servers; on restore the time is taken from the set's list.

### S3: rights of the key and protection from deletion (Object Lock)

CUSTOS neither creates buckets nor changes their settings. Create the bucket yourself and give the CUSTOS key only
these rights (an AWS policy; replace `office-backup` with the name of your bucket):

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": [
        "s3:ListBucket",
        "s3:ListBucketVersions",
        "s3:GetBucketVersioning",
        "s3:GetBucketObjectLockConfiguration"
      ],
      "Resource": "arn:aws:s3:::office-backup"
    },
    {
      "Effect": "Allow",
      "Action": [
        "s3:GetObject",
        "s3:GetObjectVersion",
        "s3:GetObjectRetention",
        "s3:PutObject",
        "s3:PutObjectRetention",
        "s3:AbortMultipartUpload",
        "s3:DeleteObject",
        "s3:DeleteObjectVersion"
      ],
      "Resource": "arn:aws:s3:::office-backup/*"
    }
  ]
}
```

What the policy **must not** have: `s3:BypassGovernanceRetention` (lifts the protection in Governance mode),
`s3:PutBucketObjectLockConfiguration`, `s3:PutBucketVersioning`, `s3:PutLifecycleConfiguration`, `s3:DeleteBucket`,
and `s3:*` at all. Then whoever gets the CUSTOS key (for example, ransomware on this computer) cannot delete the
protected backups before their time.

- **Object Lock is turned on when the bucket is created**; it cannot be done later (MinIO: `mc mb --with-lock`). In the
  destination window «Check access» says whether the bucket has it.
- «Protection from deletion», days: each file of a set cannot be deleted or replaced for this many days after it is
  written. **Governance** mode (the default): the owner of the storage with a special right can lift the protection,
  for example to free space after a mistake. **Compliance** mode: nobody lifts the protection before its time, not the
  owner and not the provider; the space for such backups is paid for until the end of the term.
- Protection works with archives and with «A separate folder for each backup». A mirror and a shared folder replace
  files, so they do not keep the protection.
- Retention skips a set whose protection has not run out yet (the log says «protected from deletion until …») and
  deletes it on the first run after that date, with all versions of its objects. It makes sense to set no more days of
  protection than the retention keeps backups.
- Whatever a failed run managed to write into a protected bucket stays there until the end of the term, like
  everything else.
- Add a lifecycle rule to the bucket that deletes incomplete multipart uploads older than a few days: after a lost
  connection or a power cut such parts stay behind and take up space.

## Cloud drives: Google Drive, Yandex Disk, Dropbox

A task's destination can be a cloud drive: «Google Drive», «Yandex Disk», «Dropbox». CUSTOS sees only its own folder
on the drive: on Google it is the folder «CUSTOS» that the program creates itself (the other files of the drive are
invisible to it), on Yandex and Dropbox it is the app folder («Apps/…»). Archives, grandfather-father-son retention,
checks and restore work as they do with a folder.

- **Connecting an account.** In the standard Windows client, go to **Settings → All settings… → Accounts for network folders, servers and cloud
  drives**, then select the provider. You can also use **Connect…** in the destination dialog. Administrator rights are needed: the account lets the service (SYSTEM) into somebody's cloud. The program
  opens the sign-in page of the service in the browser; after sign-in and consent the browser returns to the program
  by itself. If the browser is open on another computer or could not return, copy the code from the service's page
  (or the address from the browser's address bar) into «Code or address» and press «Connect». CUSTOS never sees or
  keeps the cloud password: only an access token is kept, encrypted for this computer.
- **An account is connected on each computer separately.** The panel can only select accounts
  already connected on that machine. A template has no account: when it is
  applied, the account of the same service connected on the machine is used (if there are several, set the
  destination in the machine's task first).
- **Disconnecting.** Revoke the access of the CUSTOS application in the settings of the service's account (Google:
  «Third-party apps & services», Yandex: «Logins and devices», Dropbox: «Connected apps»). The task says in its log
  that the access was revoked and writes the other destinations. «Connect again…» in the settings of CUSTOS gives the
  access back to the same account in the program: the tasks need no change.
- **ZIP or a backup without compression only.** 7z is not written to a cloud. A mirror to a cloud is not supported.
- **Parts of an archive.** «Part size» (MB) cuts the archive into files `.zip.001`, `.zip.002`…; 0 means one file. For
  Yandex Disk the default is 900 MB: the free plan takes files up to 1 GB. Restore joins the parts by itself.
- **A broken connection.** Google Drive and Dropbox resume the upload where it broke off. Yandex Disk cannot: a file
  whose upload broke off is not written, the destination counts as failed for this run (the other destinations of the
  task are written), and the next run starts the file again. So it is better to write to Yandex Disk in parts.
- **Restore on another computer.** Connect the same account there, then in the restore window «Backups on a server or
  a cloud drive» → «Choose…», and pick the service, the account and the destination folder.
  On macOS, search by task or folder. If the task is unavailable, first copy the complete set with its parts
  and required earlier backups to a separate folder, then search that folder.
- **Speed limit** is set as for servers, in KB/s.

### CUSTOS applications at the services

Cloud sign-in requires an application registered with the provider. The **Cloud drives** section lists the
applications included in your build. If the provider you need is missing, register your own application using
the steps below. In Windows, enter the values under **Settings → All settings… → Cloud drives → Own applications…**
or select **Own applications…** in the sign-in dialog. To use a different application with an existing account,
select **Connect again…** for that account.

**Google Drive** (https://console.cloud.google.com):

1. Create a project, for example «CUSTOS».
2. «APIs & Services» → «Library» → «Google Drive API» → «Enable».
3. «Google Auth Platform» (formerly «OAuth consent screen») → «Get started»: app name «CUSTOS», support email, type
   «External», contact email. Do not upload a logo: with one, Google requires a brand verification.
4. «Data Access» → «Add or remove scopes» → tick `.../auth/drive.file` («See, edit, create, and delete only the
   specific Google Drive files you use with this app») → «Update» → «Save». This is a non-sensitive scope: it needs no
   app verification by Google.
5. «Clients» → «Create client» → type «Desktop app», name «CUSTOS» → «Create». Save the Client ID and the Client
   secret.
6. «Audience» → «Publish app» → status «In production». **Required:** in the «Testing» status only test users can
   sign in, and tokens stop working after 7 days, so the backups stop.

**Yandex Disk** (https://oauth.yandex.ru):

1. «Create app», name «CUSTOS», platform «Web services».
2. Redirect URI: `http://localhost:47901/`, and tick «Add debug URL» (it adds
   `https://oauth.yandex.ru/verification_code`, the page that shows a code to enter by hand).
3. Access: «Yandex Disk REST API» → «Access to the app folder on Disk» (`cloud_api:disk.app_folder`) and «Access to
   information about Disk» (`cloud_api:disk.info`). Tick nothing else.
4. Save the ClientID and the Client secret.

**Dropbox** (https://www.dropbox.com/developers/apps):

1. «Create app» → «Scoped access» → «App folder» → the app name (unique in all of Dropbox, for example
   «CUSTOS Backup <your organisation>»).
2. Tab «Permissions»: tick `account_info.read`, `files.metadata.read`, `files.metadata.write`,
   `files.content.read`, `files.content.write` → «Submit».
3. Tab «Settings»: «App folder name» — `CUSTOS` (this is what the folder in «Apps» will be called); in «Redirect
   URIs» add `http://localhost:47901/`; leave «Allow public clients (Implicit Grant & PKCE)» at «Allow». Save the «App
   key»: it is the Client ID. CUSTOS needs no secret.
4. In the «Development» status up to 500 accounts can connect the app, but after the 50th connected account there are
   two weeks to get the «Production» status («Apply for production»); otherwise no new accounts can connect until it
   is given. Applications are accepted from 50 accounts; they need an app icon on the «Branding» tab and must follow
   the Dropbox developer rules. For your own app on a few computers this does not matter.

Port 47901 on the computer must be free while connecting (for Google the port does not matter). If it is busy, you
can still sign in: the code is entered by hand.

**For the project owner: applications in GitHub Actions builds.** The identifiers are not kept in the repository. In
the repository on GitHub: «Settings» → «Secrets and variables» → «Actions».

- Tab «Variables» → «New repository variable»: `CUSTOS_GDRIVE_CLIENT_ID`, `CUSTOS_YADISK_CLIENT_ID`,
  `CUSTOS_DROPBOX_CLIENT_ID`.
- Tab «Secrets» → «New repository secret»: `CUSTOS_GDRIVE_CLIENT_SECRET`, `CUSTOS_YADISK_CLIENT_SECRET`.

The next build puts them into the program. A service without these values is built without an application: it can
be connected only with your own application. For a desktop application the Google and Yandex secret is not a real
secret (it can be taken out of the program); the sign-in is protected by PKCE. It is kept in GitHub secrets so that it
does not end up in the public repository.

<a id="monitoring-server"></a>

## CUSTOS Control Panel

In 1.x clients, the **Control Panel** section is called **Monitoring server**.

Connecting is optional: CUSTOS works fully without a server. Connecting needs the connection line. It is copied on the
**Connect** page in the panel, also available from **Machines → Add a machine**. The line contains the site
address, the registration code and the server key fingerprint: `http://custos.example.lan#K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#3F2A-91C0-77DE-0B14`.
[Managing permissions in Linux Desktop](#control-panel-permissions) requires an HTTPS connection string.

Paste the line in the installer or open **Settings → All settings… → Control Panel**, use the paste button in the
connection field, then select **Connect** as an administrator. The fingerprint verifies the server on first
contact. Once connected, the page shows the address and both key fingerprints. In the standard Windows client,
choose **Change server…** to enter another address. Confirming the change discards reports queued for the old
server. Cancelling keeps the connection and its queue.

If another administrator switches panels during setup, run `custos status` on Linux and check the address and
permissions before retrying. If the address changes while `custos connect` is waiting for the service, the command
exits with an error. The service keeps the last confirmed connection. A late reply to a report or configuration
snapshot from the previous panel cannot change the new panel's permissions.

After connecting, the computer appears on the site under «Machines» as «awaiting approval». Until it is approved, the
service sends only heartbeats; after approval it sends run reports, progress, a snapshot of its settings and the
inventory of backups (every 6 hours). If the server cannot be reached, the reports wait in a queue (`custos.db`, up to
10,000) and go out in order when the connection is back. The standard desktop status bar shows a green indicator
for an approved machine in contact, an amber indicator when the connection needs attention, or a muted cloud when
the panel connection is not configured. The settings show the address and last contact.

- **Allow the server to change tasks** in **Control Panel** is on by default. It controls remote edits to tasks,
  accounts and settings, including new start times from **Optimization → Schedule planner** in the panel. To apply
  start times, use a standard client 1.6.2 or newer or Legacy 1.1.1 or newer. The client keeps any newer task edits.
  Remote starts, stops, log requests and updates remain available with this permission off.
- **Update from the server:** the package `custos-<version>.zip` from a build is uploaded to the site («Updates») and
  installed on the chosen computers. The service checks the server's signature and the SHA-256, waits for the current
  task to end and starts `Custos.Updater.exe`: it stops the service, replaces the files (the previous ones are kept in
  `C:\ProgramData\CUSTOS\updates\backup-<version>`), starts the service and puts the previous version back if that
  fails. Log: `C:\ProgramData\CUSTOS\logs\updater.log`; the result goes to the Windows event log (4000 / 4001).
- **«Reset the binding to the server…»** in the settings forgets the server, its key, the code and the queue of
  reports. The agent's own key (`config\agent.key`) stays, so after a new connection the server recognises the
  machine: it comes back with its previous status, without a new approval. A machine deleted on the site registers
  anew and waits for approval.
- **If the agent key or binding is unavailable at startup**, the service pauses the Control Panel connection.
  Local jobs can continue if they have access to the data they need. When a Control Panel address is configured,
  run reports stay queued and the Control Panel retains control of updates. The service blocks account changes
  while the key, binding or `credentials.json` is unavailable. Importing tasks from a transfer file is also blocked,
  even when you select no new accounts. Keep the original files in `config`. Restore the service's
  access to `agent.key`, `server.json`, the accounts and the original key store, then restart the service.
  Compare the agent fingerprint with the Control Panel and test restoring an earlier backup to a separate folder.
- If access to `settings.json` is blocked, the service stops during startup. The backup file could contain older
  permissions or a previous Control Panel address. Restore access to the current file and restart the service.
- **A machine switched off on the site** works on its own and sends only heartbeats, at the interval the server sets
  (5 minutes), so after it is switched on again on the site the connection returns within a few minutes.

<a id="new-versions-from-github-without-a-monitoring-server"></a>

## New versions from GitHub (without the control panel)

On a standalone Windows machine the service checks GitHub daily, starting a few minutes after it starts.
An administrator can choose **Stable** (the default) or **Preview** in **All settings → Updates**.
Preview also offers published pre-releases. Both channels select a release with a package for the installed
edition. A machine connected to the panel receives the package selected on its server.

- When an update is available, the main window shows the version, an **Update** button and a link to the release notes.
- «Update» is for administrators only. The service downloads the package `custos-X.Y.Z.zip` of the same release,
  compares its SHA-256 with the one published on GitHub (the file's digest or `SHA256SUMS.txt`) and installs it the
  same way as an update from the site: it waits for the current task to end, starts `Custos.Updater.exe`, and puts the
  previous version back if the new one fails. A package that does not match the sum is deleted and not installed.
- **Settings → All settings… → Updates → Check GitHub for new versions once a day** (on by default) and the «Check now» button. The
  same place shows when the last check was and what it found. With the box unticked the service never asks GitHub.
- **A computer connected to the panel never asks GitHub**, even with the box ticked: the site installs its
  updates.

Each check is written to the service log (`C:\ProgramData\CUSTOS\logs\service-YYYYMMDD.log`, lines `GitHub: …`); the
state of the last check is kept in `C:\ProgramData\CUSTOS\config\program-update.json`. The result of the installation
goes to the Windows event log (4000 / 4001), as with an update from the site.

The request carries only the name of the program, nothing about the computer or its tasks; the installer says so
before installing. Everything the program sends over the network is listed in the [privacy policy](../PRIVACY.md).

## Create a portable backup template

In the 2.0 development build for standard Windows x64 and Linux Desktop, open **Create ▾** as an administrator.
Create a template from scratch or select parts of a task. Review the slot names, filters and full description.
The signature protects integrity. Anyone with the file can read its contents. For databases with attachments,
arrange a pause in writes with the application owner.

Share the `.custos-template` file and send the full publisher fingerprint separately over a trusted channel.
Keep your `.custos-key` and password private.

Recipients can review a template offline from **Create ▾**. After verifying the publisher, a local administrator
chooses paths, databases, accounts and destinations. The service may create a folder and a temporary file
to test access. Confirmation saves a disabled task. Configure encryption and retention before enabling it.
Test a restore from each destination after the first backup.

Use the original key to sign the next revision. Recipients can open the new file to compare rules and keep
their local paths and accounts. Open the currently installed file for a one-step rollback of the rules.
Both operations disable the task. Existing backups stay intact. Task import below uses a separate file format.

### Check recovery before losing a computer

In the standard Windows x64 or Linux desktop client, select **Restore** by task. Export a separate
`.custos-receipt` for each date and destination you need. Keep receipts away from the backup media,
protect them from changes and test each copy before the service history expires. A receipt is unsigned.
Only accept one from a trusted source.

On another computer, open the folder or storage account, select the date and load the receipt.
Use an empty local folder protected from other writers. On Linux use a root-owned folder with mode
0700 and protected parents. Preview checks the manifests. Restore checks individual files before
publishing them. If recovery stops, previously verified files can remain. Check the log before using them.
Older sets and archives with missing hashes may only support ordinary restore.

## Moving tasks: export and import

Use `custos-tasks-<computer>-<date>.json` to migrate tasks after a reinstall or to another trusted computer.
Export requires administrator rights. **Do not publish this file as a template.** Even with an export password,
anyone with the file can read or edit tasks. The computer name, users and domains, public SSH keys, paths, server
addresses, comments, extra fields, commands and arguments remain in plain text and may contain secrets.
The export password does not authenticate these settings. Protect the file in storage and in transit.

**Export** from the main window via «Create ▾» → «Export tasks to a file…».

- On Windows x64, Linux Desktop and macOS you can transfer ordinary tasks, including regular database backups.
  Helper 2, Control Panel database wizard and application tasks require local setup on the new machine.
  If both types are present, check the number of skipped tasks and confirm export of the rest.
  In Legacy you can untick individual tasks. If none are portable, CUSTOS creates no file.
- By default only accounts used by the selected tasks go into the file. To migrate the entire computer,
  explicitly include unused accounts from Settings. This option is unavailable if any tasks require local setup.
- The stored secrets section is omitted by default. To include it, set an export password of at least 8 characters.
  Only this section is encrypted (PBKDF2-SHA256, 600,000 iterations, AES-256-GCM). It can contain account and archive
  passwords, private SSH keys, cloud drive tokens and the app secrets for those tokens. Keep the export password
  separately. Save your archive password too, as you need it to open existing backups.

**Import** via «Create ▾» → «Import tasks from a file…». Only choose files from trusted sources.
Before confirming, check schedules, retention and actions before and after the backup. Select «Show paths, commands
and arguments» to review addresses, accounts, database utilities and external commands. In Legacy select the task
row first. These details may contain confidential text.

- Tasks keep their IDs. If an ID matches, importing replaces the local task **including all local edits**.
  Compare its name and revision. Windows x64, Linux Desktop and macOS ask for separate consent to replace all
  matches. In Legacy tick each task to replace. If the task list changes during review, the updated service
  rejects the request. Start again. A queued run for the previous task will not start the imported task.
- Tasks are **disabled by default** on import. Review them before enabling or starting them manually. If you choose
  to keep them enabled, scheduled runs may start immediately and execute commands with service privileges.
  Backups with the same ID remain available for restore and are subject to retention rules.
- To migrate stored secrets, enter the export password. To skip them, clear «Use stored secrets from the file»
  or select «Without passwords from the file» in Legacy. You can enter account and archive passwords separately.
  Tasks missing a required password, private SSH key or token stay disabled even if you opted into active schedules.
  Reconnect cloud drives in Settings or create a new SSH key in the editor and install it on the server.
- If an account ID matches, the local account keeps its password. The file can fill a missing secret only when the
  account type, login, domain and any SSH key or cloud application binding match. If the account types differ, Desktop
  blocks the entire file. In Legacy, you can untick the conflicting task and import the rest. If the types match but
  the login details differ, compare both accounts and confirm use of the local account separately. In Legacy, tick
  the affected task manually. If a password is needed, enter the local account's password or keep the task disabled.
  Accounts unused by any task in the file require a separate opt-in.
- On Windows, variables such as `%USERPROFILE%` use the task creator's profile when available, otherwise the
  importing user's profile. On Linux, correct unsupported paths before enabling tasks.
  If the computer is connected to the Control Panel, imported tasks are sent to it as ordinary local edits.

## Moving from Cobian Backup

Main window → «Import from Cobian Backup…» → the file `MainList.lst` (usually
`C:\Program Files (x86)\Cobian Backup 11\DB`). Tasks are added switched off, so that they do not run alongside Cobian:
check each one in the editor, switch them off in Cobian and switch them on here. To switch all on at once, select them
in the list (Ctrl+A, or clicks with Ctrl and Shift) and press «Switch on» on the toolbar or in the right-click menu.
Several tasks can be switched off, started, stopped or deleted the same way.

- Cobian keeps the events before and after in its own format, so the import puts them as text into the task's
  comment. Set them again on the «Events» page.
- A pair of tasks on one folder, "incremental every day" + "full once a week", is better replaced with one incremental
  task: «Forced full backup» → «On the weekday» and «Grandfather-father-son» retention (for example, 7 days, 4 weeks,
  12 months). Then the backups do not get in each other's way, and old ones are deleted as whole chains.

## Replacing 7z.dll

CUSTOS works with 7z archives through `C:\Program Files\CUSTOS\7z.dll` from 64-bit 7-Zip. A new version of 7-Zip can
be put in by hand, without waiting for a new CUSTOS build:

1. Download and install 64-bit 7-Zip (x64) from [7-zip.org](https://www.7-zip.org) or
   [github.com/ip7z/7zip](https://github.com/ip7z/7zip/releases) on any computer.
2. On the computer with CUSTOS open a command prompt as administrator (in PowerShell type `cmd` first) and stop the
   service: `net stop CustosService`.
3. Keep the old file for a rollback:
   `copy /y "C:\Program Files\CUSTOS\7z.dll" "C:\Program Files\CUSTOS\7z.dll.old"`.
4. Copy the new `7z.dll` from the 7-Zip folder (usually `C:\Program Files\7-Zip\7z.dll`) into
   `C:\Program Files\CUSTOS\`, replacing the old one.
5. Start the service: `net start CustosService`.
6. Check the version: CUSTOS → «Settings», section «Archiver». It also says there if the file does not fit (for
   example, a 32-bit one). The version is in the service log `C:\ProgramData\CUSTOS\logs\service-YYYYMMDD.log` too.

Rollback: stop the service the same way, copy `7z.dll.old` back to `7z.dll`, start the service.

Easier, with the button: CUSTOS → «Settings» → «Archiver» → «Check for a 7-Zip update» (needs administrator rights and
internet). The service shows the installed and the latest version and, after you agree, downloads the 64-bit 7-Zip
installer from GitHub, compares its SHA-256 with the published one, checks the new `7z.dll` and replaces the old one
(which stays as `7z.dll.old`). While a task or a restore runs, the update does not start. The service never checks
7-Zip by itself: only with the button.

If `7z.dll` is missing or does not fit, the service writes so to the Windows «Application» event log at start (event
3002), and only tasks with the 7z format end with an error, with a clear reason in the run log. Tasks with ZIP and
without compression work as usual. The CUSTOS installer never replaces a newer `7z.dll` with an older one.

## Rights, program password and theme

CUSTOS → «Settings» → «Rights and protection» (only an administrator of this computer can change them):

- **«Allow all users to change tasks»**: off by default. The service runs as SYSTEM, so this in effect gives every
  user administrator rights; the program asks for confirmation. Restoring backups and changing the rights themselves
  stay with administrators.
- **«Interface for users»**: what users who are not administrators see: «Full», «State only» (the tray icon and a
  window with the task list, without buttons that change anything) or «Hidden» (no icon; the Start menu opens the state
  window). Administrators always see the full interface. The countdown window before a shutdown after a task appears
  in every mode.
- **«Program password»**: «Set…», «Change…», «Remove password». When a password is set, it must be entered to change
  tasks and settings, to restore, and to export and import tasks, even by an administrator. Once entered, it is not
  asked again for 30 minutes after the last change or until the main window is closed. The password can also be set
  and removed in the panel (machine → «Agent settings»). Only its hash is kept (PBKDF2-SHA256). This
  protects against accidental edits and outsiders, not against a Windows administrator.

**If the password is forgotten.** The easiest way is to remove it in the panel. If the machine is not connected,
use the following steps on the computer itself with administrator rights.

1. Open a command prompt as administrator (in PowerShell type `cmd` first) and stop the service:
   `net stop CustosService`.
2. Open the settings file in Notepad: `notepad C:\ProgramData\CUSTOS\config\settings.json`.
3. Find the line `"program_password_hash": "pbkdf2-sha256$…",` and replace the value with `null`:
   `"program_password_hash": null,`. Save the file.
4. Start the service: `net start CustosService`.

**Theme**: «Settings» → «Look» → «Theme»: «As in Windows» (the default, following the colour mode of Windows apps),
«Light» or «Dark». One for the whole computer; the open windows of CUSTOS are reopened in the new theme.

**Language.** In the standard Windows client, choose **All settings → Look → Interface language** to use
English, Russian or the system language for your Windows account. The window and tray menu switch as soon
as you save. The service has its own log language. Every journal entry shows its full local date and time.

## Files on the computer

| Where | What |
|---|---|
| `C:\ProgramData\CUSTOS\config\tasks.json`, `settings.json`, `credentials.json` | Tasks, settings, accounts (passwords encrypted with DPAPI). Only SYSTEM and Administrators may read the folder |
| `C:\ProgramData\CUSTOS\db\custos.db` | Run history (kept 365 days by default) and file states for incremental and differential backups |
| `C:\ProgramData\CUSTOS\logs\` | Service log; `journal\` holds the journal of every day (the lines of the «Log» tab), `runs\YYYY-MM\` one log file per run. Kept 180 days by default |
| `C:\ProgramData\CUSTOS\config\server.json`, `agent.key` | The control panel address, the pinned server key and the registration code (DPAPI); the agent's own RSA key (DPAPI) |
| `C:\ProgramData\CUSTOS\updates\` | The 7-Zip installer downloaded by the update button and the new `7z.dll` until the service restarts; update packages from the server or GitHub and the backup of the previous version. Only SYSTEM and Administrators may read the folder |
| `C:\ProgramData\CUSTOS\config\program-update.json` | The last check of GitHub for a new version of the program (computers without a panel connection) |
| `%APPDATA%\CUSTOS\window.json` (standard), `ui.json` (Legacy) | Window layout and preferences for this Windows user |
| `%APPDATA%\CUSTOS\last-known.json` | The theme and the tray mode the service gave last, so the interface starts in them before the service answers |
| `%APPDATA%\CUSTOS\desktop-errors.log` | Unexpected errors of the standard Windows window |
| `%APPDATA%\CUSTOS\gui-errors.log` | Unexpected errors of the Legacy window |
| `C:\Program Files\CUSTOS\7z.dll`, `7-Zip-License.txt` | 7-Zip library for 7z archives (x64, GNU LGPL) and its license |
| `C:\Program Files\CUSTOS\THIRD-PARTY-NOTICES.txt` | Licenses of the other libraries CUSTOS ships with (SSH.NET, BouncyCastle, SharpZipLib, Serilog, SQLite …) |

The interface starts with Windows only in the tray (`Custos.exe --tray`, set by the installer); started from the
Start menu or by the installer it also opens its window. A second start only brings the running copy to the front.
Use the tray menu to start, stop or restart the service in the standard edition. Windows asks for administrator
approval. After an update from GitHub or the panel, each session with the new client returns to the open window
or the tray as the user left it. This applies on the first update **from** a version that supports it.

## Diagnostics

- Service log: `C:\ProgramData\CUSTOS\logs\service-YYYYMMDD.log`, kept as long as the other logs (Settings →
  «Keep logs, days», 180 by default).
- The «Log» tab shows the last 2000 lines of all tasks and filters them by level, by the selected tasks and by text; the
  same lines go to `logs\journal\YYYY-MM-DD.log`. The full log of a run (with every file at «Every file» detail) opens
  with a double click on the run in «Run history».
- To collect and copy diagnostics for a backup, see [Copy and diagnose a run](#copy-and-diagnose-a-run).
- Windows event log "Application", source `CUSTOS`: 1000 service started, 1001 service stopped,
  2000-2005 runs, 2006-2008 shutdown or sleep after a run (done, cancelled, failed), 3002 7z.dll missing or unusable,
  3003/3004 7-Zip updated / update failed, 1100/1101 connection to the panel lost for 5 minutes / restored, 4000/4001 update
  installed / failed (from the server or GitHub), 9000 unexpected error (details in the log file). Full list in
  section 6.10 of the specification.
- For a connection failure, take the full local date and time from the daily journal or events 1100 and 1101.
  Look for `/api/v1/agent/heartbeat` from the machine's IP in the site's nginx access log for the same interval,
  accounting for the server's time zone. Its path is set in the site's nginx virtual host.
- To watch the service live, stop it and start it in an administrator console:
  `sc.exe stop CustosService`, then `& "C:\Program Files\CUSTOS\CustosService.exe"` (Ctrl+C to stop), then
  `sc.exe start CustosService`.

## Interface ↔ service pipe

`\\.\pipe\custos`. Each message is a 4-byte little-endian length followed by UTF-8 JSON:
`{"kind":"request","id":1,"method":"hello","data":{...}}`, answered by `{"kind":"response","id":1,"data":{...}}` or
`{"kind":"response","id":1,"error":{"code":"...","message":"..."}}`; the service also sends
`{"kind":"event","event":"service.state","data":{...}}` at any time. Types are in `src/Custos.Core/Ipc`.

Any signed-in local user may connect; network clients are refused. The interface connects at the Identification
impersonation level, so the service can see who is calling (and whether they are an administrator) but cannot act
on their behalf. The service creates the pipe with `FirstPipeInstance`, so another program cannot occupy the name first.
