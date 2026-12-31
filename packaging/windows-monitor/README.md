# CUSTOS Control Panel for Windows

Download `CUSTOS-Monitor-Setup-<version>-x64.exe` from the current CUSTOS Control Panel release listed in the [project README](../../README.md#choose-what-to-install) and run it as an administrator on Windows 10 or 11 (x64). Setup includes the Control Panel website, Apache 2.4.72, PHP 8.5.14 Thread Safe, MariaDB 11.8.10 and the Visual C++ runtime. The target computer can be offline.

**Before signing in.** Setup serves the Control Panel over HTTP. Your password and session ID travel without TLS encryption and can be intercepted. Keep access local to this computer or a trusted LAN. Do not forward the HTTP port to the internet. Prefer HTTPS when available.

1. Choose a password for the first administrator account, `admin`.
2. Select local-network access if other computers will use the Control Panel. The default address for a local installation is http://127.0.0.1:8088. Network mode uses the computer name and creates a Windows Firewall rule for the local subnet on Private and Domain networks. The bundled database listens on loopback port 33317.
3. Open **CUSTOS Control Panel** in Start. To connect a backup client, including one on this computer, copy the connection string from **Connect** into the client and approve it in **Machines**.

After connecting your machines, the [Optimization guide](../../server/INSTALL.en.md#shared-storage-load) explains how to check shared storage and reschedule backups.

Apache and MariaDB start as separate Windows services at boot. Task Scheduler runs `CUSTOS Monitor maintenance` every minute. The Windows backup client has its own installer and service.

To upgrade from CUSTOS Monitor, back up the installation as described below, then run the new installer in place. Setup replaces the Start menu shortcut and keeps `Monitor.url` and the installation path for compatibility. Uninstall removes the Control Panel services and scheduled task and retains the data directory for reinstallation.

For unattended first installation set the process environment variable `CUSTOS_ADMIN_PASSWORD` and run the installer with `/VERYSILENT /NORESTART`. Add `/TASKS=lan` for local-network access. Subsequent installs retain the existing password and network settings.

Component licenses are included with their distributions. [MariaDB 11.8.10 source](https://archive.mariadb.org/mariadb-11.8.10/source/) · [PHP source](https://github.com/php/php-src/tree/php-8.5.14) · [Apache HTTP Server source](https://archive.apache.org/dist/httpd/).

### Backup and recovery on Windows

1. Schedule downtime. In an elevated Windows PowerShell window, run `& "$env:ProgramFiles\CUSTOS Monitor\manage.ps1" -Action Stop`. Verify that `CustosMonitorWeb` and `CustosMonitorDB` are stopped and `CUSTOS Monitor maintenance` is disabled.
2. Copy the entire `%ProgramFiles%\CUSTOS Monitor\data` folder to protected storage, preserving access permissions. Keep the database, `settings.json`, `root.txt`, `installed`, keys and packages together. Verify the copy before upgrading. Keep a complete restorable system image if you may need the previous software version.
3. If Setup fails, inspect `monitor-setup.log` in the program folder. For a port conflict before migrations, resolve the conflict, verify the services and maintenance are still stopped, and move the failed data folder aside. Restore the complete cold copy as `data` and rerun the same verified Setup. Restoring the copy discards later changes.
4. Sign in, verify the address and firewall scope, check the connection string privately, and compare the machines, tasks and backup history. Confirm that maintenance runs again.

The Windows CI test simulates a busy database port in both local and LAN modes. It checks recovery with the same EXE before migrations. An older EXE cannot be assumed to support an upgraded database. If the migration state is unknown or a downgrade is needed, restore the complete pre-upgrade system image in isolation and verify it before reconnecting clients.

**Experimental 2.0.2 with schema 028 or 029.** This unpublished build and the build with schema 030 have the same version and EXE name. Make the cold backup and system image described above. Verify the SHA-256 of the new `CUSTOS-Monitor-Setup-2.0.2-x64.exe` and rerun Setup in place as an administrator.

Confirm that `schema_migrations.version` contains `030_storage_report_failure.sql` and that `storage_sets` has a `report_failed` column. From schema 028, Setup runs migration 029 first. If migration 029 is already recorded, Setup skips it even if the file has changed. Keep its entry and compare the latest task results with the run history. To return to the previous build, restore the pre-upgrade system image.

**Windows CI for 2.0.2.** By default the LAN upgrade test starts with the official 2.0.0 EXE. To start with 2.0.1 or experimental 2.0.2 with schema 028 or 029 instead, run **Windows Control Panel installer** manually on the candidate branch. Supply the standalone EXE's artifact ID and SHA-256 from a successful manual run of this workflow in the same repository. Leave both previous installer inputs empty to test the upgrade from 2.0.0.

To retest the EXE from a draft, run the same workflow on `main` at the commit used for Release. Set `release_run_id` to the successful Release run ID and `release_sha256` to the EXE digest from the draft's `SHA256SUMS.txt`. The workflow uses the existing Windows artifact, which is retained for seven days. The checks run without rebuilding or uploading Setup. The two previous installer inputs still select the starting version.

## Установка

Скачайте `CUSTOS-Monitor-Setup-<версия>-x64.exe` из текущего выпуска «Панели управления CUSTOS» в [таблице загрузок](../../README.ru.md#что-установить). Запустите его от имени администратора на Windows 10 или 11 (x64). В комплект входят Apache 2.4.72, PHP 8.5.14, MariaDB 11.8.10 и среда выполнения Visual C++. Установка работает без интернета.

**До входа в Панель.** Установщик настраивает HTTP. Пароль и идентификатор сеанса передаются без шифрования TLS. Их можно перехватить. Ограничьте доступ этим компьютером или доверенной локальной сетью. Не перенаправляйте порт HTTP из интернета. По возможности включите HTTPS.

1. Задайте пароль пользователя `admin`.
2. Если к панели будут подключаться другие компьютеры, выберите доступ из локальной сети. Для локальной установки откройте http://127.0.0.1:8088. В сетевом режиме установщик использует имя компьютера и разрешает доступ из локальной подсети в профилях брандмауэра «Частная сеть» и «Домен».
3. Откройте **CUSTOS Control Panel** из меню «Пуск». Скопируйте строку из раздела **«Подключение»** в клиент CUSTOS и подтвердите машину в разделе **«Машины»**. Клиент на том же компьютере подключается таким же способом.

В [руководстве по «Оптимизации»](../../server/INSTALL.md#нагрузка-на-общее-хранилище) описано, как проверить нагрузку на общие хранилища и подобрать время запуска заданий.

Перед обновлением сделайте резервную копию по инструкции ниже. Запустите новый установщик поверх CUSTOS Monitor. Он заменит ярлык в меню «Пуск». Для совместимости сохранятся файл `Monitor.url` и прежний путь установки. При удалении панели её службы и задание `CUSTOS Monitor maintenance` удаляются, а каталог данных остаётся.

### Резервное копирование и восстановление в Windows

1. Запланируйте перерыв в работе. Запустите Windows PowerShell от имени администратора и выполните `& "$env:ProgramFiles\CUSTOS Monitor\manage.ps1" -Action Stop`. Убедитесь, что службы `CustosMonitorWeb` и `CustosMonitorDB` остановлены, а задание `CUSTOS Monitor maintenance` отключено.
2. Скопируйте весь каталог `%ProgramFiles%\CUSTOS Monitor\data` в защищённое хранилище с сохранением прав доступа. Храните базу данных, `settings.json`, `root.txt`, `installed`, ключи и пакеты вместе. Проверьте копию до обновления. Если может потребоваться возврат к прежней версии программы, подготовьте полный образ системы для восстановления.
3. При сбое изучите `monitor-setup.log` в папке программы. Если до начала миграций оказался занят порт, устраните конфликт. Проверьте, что службы по-прежнему остановлены, а задание отключено. Переименуйте каталог данных после сбоя, восстановите всю копию под именем `data` и повторно запустите тот же проверенный установщик. Изменения после создания копии будут потеряны.
4. Войдите в Панель, проверьте адрес и ограничения брандмауэра. Сверьте строку подключения, сохраняя её в секрете. Сравните машины, задания и историю резервного копирования. Убедитесь, что обслуживание снова выполняется.

Автоматический тест Windows моделирует занятый порт базы до миграций на локальной и сетевой установках. Он проверяет восстановление с тем же EXE. Совместимость старого EXE с обновлённой базой не гарантирована. Если ход миграций неизвестен или нужна прежняя версия, восстановите полный образ системы до обновления в изолированной среде и проверьте его перед подключением клиентов.

**Экспериментальная 2.0.2 со схемой 028 или 029.** У этой непубличной сборки и сборки со схемой 030 совпадают номер версии и имя EXE. Сделайте копию данных при остановленных службах и полный образ системы по инструкции выше. Сверьте SHA-256 нового `CUSTOS-Monitor-Setup-2.0.2-x64.exe` и запустите его от имени администратора поверх прежней установки.

Убедитесь, что в `schema_migrations.version` есть `030_storage_report_failure.sql`, а в таблице `storage_sets` появился столбец `report_failed`. При переходе с 028 установщик сначала выполнит миграцию 029. Если она уже применена, установщик пропустит её даже при изменении файла. Не удаляйте её запись. Сверьте последние результаты заданий с историей запусков. Для возврата к прежней сборке восстановите образ системы, созданный до обновления.

**Автотест Windows для 2.0.2.** По умолчанию тест обновления в локальной сети сначала устанавливает Панель из официального EXE 2.0.0. Чтобы проверить переход с 2.0.1 или экспериментальной 2.0.2 со схемой 028 или 029, вручную запустите **Windows Control Panel installer** в ветке кандидата. Укажите ID артефакта и SHA-256 отдельного EXE из успешного ручного запуска этого процесса в том же репозитории. Для проверки перехода с 2.0.0 оставьте оба поля предыдущей версии пустыми.

Для проверки EXE из черновика запустите тот же процесс на ветке `main` с тем же коммитом, на котором выполнялся Release. В `release_run_id` укажите ID успешного запуска Release, в `release_sha256` впишите SHA-256 самого EXE из `SHA256SUMS.txt` черновика. Для проверки используется готовый артефакт Windows, который хранится семь дней. Повторной сборки и размещения установщика не будет. Два поля предыдущей версии по-прежнему задают исходную сборку.
