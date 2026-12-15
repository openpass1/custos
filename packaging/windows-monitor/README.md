# CUSTOS Control Panel for Windows

Download `CUSTOS-Monitor-Setup-<version>-x64.exe` from the current CUSTOS Control Panel release listed in the [project README](../../README.md#choose-what-to-install) and run it as an administrator on Windows 10 or 11 (x64). Setup includes the Control Panel website, Apache 2.4.72, PHP 8.5.13 Thread Safe, MariaDB 11.8.10 and the Visual C++ runtime. The target computer can be offline.

1. Choose a password for the first administrator account, `admin`.
2. Select local-network access if other computers will use the Control Panel. The default address for a local installation is http://127.0.0.1:8088. Network mode uses the computer name and creates a Windows Firewall rule for the local subnet on Private and Domain networks. The bundled database listens on loopback port 33317.
3. Open **CUSTOS Control Panel** in Start. To connect a backup client, including one on this computer, copy the connection string from **Connect** into the client and approve it in **Machines**.

After connecting your machines, the [Optimization guide](../../server/INSTALL.en.md#shared-storage-load) explains how to check shared storage and reschedule backups.

Apache and MariaDB start as separate Windows services at boot. Task Scheduler runs `CUSTOS Monitor maintenance` every minute. The Windows backup client has its own installer and service.

To upgrade from CUSTOS Monitor, run the new installer over the existing installation. Setup replaces the Start menu shortcut and keeps `Monitor.url` and the installation path for compatibility. Settings, agent registrations, keys, packages and the database are kept under `%ProgramFiles%\CUSTOS Monitor\data`. Uninstall stops and removes the Control Panel services and scheduled task and retains this directory for reinstallation. Back up the database and keys before an upgrade. For a consistent file backup, stop both services and the maintenance task first. On an installation error, see `monitor-setup.log` in the program folder.

For unattended first installation set the process environment variable `CUSTOS_ADMIN_PASSWORD` and run the installer with `/VERYSILENT /NORESTART`. Add `/TASKS=lan` for local-network access. Subsequent installs retain the existing password and network settings.

Component licenses are included with their distributions. [MariaDB 11.8.10 source](https://archive.mariadb.org/mariadb-11.8.10/source/) · [PHP source](https://github.com/php/php-src/tree/php-8.5.13) · [Apache HTTP Server source](https://archive.apache.org/dist/httpd/).

## Установка

Скачайте `CUSTOS-Monitor-Setup-<версия>-x64.exe` из текущего выпуска «Панели управления CUSTOS» в [таблице загрузок](../../README.ru.md#что-установить). Запустите его от имени администратора на Windows 10 или 11 (x64). В комплект входят Apache 2.4.72, PHP 8.5.13, MariaDB 11.8.10 и среда выполнения Visual C++. Установка работает без интернета.

1. Задайте пароль пользователя `admin`.
2. Если к панели будут подключаться другие компьютеры, выберите доступ из локальной сети. Для локальной установки откройте http://127.0.0.1:8088. В сетевом режиме установщик использует имя компьютера и разрешает доступ из локальной подсети в профилях брандмауэра «Частная сеть» и «Домен».
3. Откройте **CUSTOS Control Panel** из меню «Пуск». Скопируйте строку из раздела **«Подключение»** в клиент CUSTOS и подтвердите машину в разделе **«Машины»**. Клиент на том же компьютере подключается таким же способом.

В [руководстве по «Оптимизации»](../../server/INSTALL.md#нагрузка-на-общее-хранилище) описано, как проверить нагрузку на общие хранилища и подобрать время запуска заданий.

Для обновления запустите новый установщик поверх CUSTOS Monitor. Он заменит ярлык в меню «Пуск». Для совместимости сохранятся файл `Monitor.url` и прежний путь установки. База данных, ключи, настройки и подключённые машины сохраняются в `%ProgramFiles%\CUSTOS Monitor\data`. При удалении панели её службы и задание `CUSTOS Monitor maintenance` удаляются, а каталог данных остаётся. При ошибке установки посмотрите `monitor-setup.log` в папке программы.
