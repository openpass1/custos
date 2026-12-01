# CUSTOS Monitor for Windows

Download `CUSTOS-Monitor-Setup-<version>-x64.exe` from the CUSTOS Monitor release and run it as an administrator on Windows 10 or 11. Setup includes the Monitor website, Apache 2.4.71, PHP 8.5.13 Thread Safe, MariaDB 11.8.10 and the Visual C++ runtime. The target computer can be offline.

1. Choose a password for the first Monitor account, `admin`.
2. Select local-network access if other computers will use Monitor. The default address for a local installation is http://127.0.0.1:8088. Network mode uses the computer name and creates a Windows Firewall rule for the local subnet on Private and Domain networks. The bundled database listens on loopback port 33317.
3. Open **CUSTOS Monitor** in Start. To connect a backup client, including one on this computer, copy the connection string from **Connect** into the client and approve it in **Machines**.

Apache and MariaDB start as separate Windows services at boot. Task Scheduler runs Monitor maintenance every minute. The Windows backup client has its own installer and service.

Run a newer Monitor installer to upgrade. Settings, agent registrations, keys, packages and the database are kept under `%ProgramFiles%\CUSTOS Monitor\data`. Uninstall stops and removes the Monitor services and scheduled task and retains this directory for reinstallation. Back up the database and keys before an upgrade. For a consistent file backup, stop both Monitor services and the maintenance task first. On an installation error, see `monitor-setup.log` in the program folder.

For unattended first installation set the process environment variable `CUSTOS_ADMIN_PASSWORD` and run the installer with `/VERYSILENT /NORESTART`. Add `/TASKS=lan` for local-network access. Subsequent installs retain the existing password and network settings.

Component licenses are included with their distributions. [MariaDB 11.8.10 source](https://archive.mariadb.org/mariadb-11.8.10/source/) · [PHP source](https://github.com/php/php-src/tree/php-8.5.13) · [Apache HTTP Server source](https://archive.apache.org/dist/httpd/).

## Установка

Скачайте `CUSTOS-Monitor-Setup-<версия>-x64.exe` из релиза CUSTOS Monitor и запустите от имени администратора, задайте пароль пользователя `admin` и откройте «CUSTOS Monitor» из меню «Пуск». Для подключения других компьютеров выберите в мастере доступ из локальной сети. В разделе «Подключение» скопируйте строку для клиента. Клиент на том же компьютере подключается таким же способом. Для обновления запустите новый EXE. База данных, ключи и подключённые машины сохраняются.
