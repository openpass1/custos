# Возможности CUSTOS 2.0 по платформам

Этап 6.9. Таблица отвечает на вопрос, **где оператор может выполнить конкретное действие**. Для работы из браузера с чистым Linux-сервером сначала установите службу и [задайте разрешения на машине](../server/INSTALL.md#управление-linux-из-панели-20). После привязки начните с обычного файлового задания, проверьте его и верните копию в отдельную папку. Для баз данных, SSH и приложений действуют отдельные условия ниже.

- **CLI** означает команду `custos` на Linux. **Desktop** означает Linux Desktop, **Windows** — современный клиент x64, **Legacy** — Windows 7 SP1 и 8.1. Настольные клиенты общаются со своей службой и работают без Панели.
- **Панель** означает браузер и подключённый Linux-агент с необходимыми правами. Обычные команды доступны и другим редакциям в пределах их возможностей. Мастера с `workspace.*` и удалённое восстановление требуют Linux.
- **Helper** означает [Helper 2 по SSH](helper-2.ru.md) на Linux-источнике. Он выполняет только разрешённую часть операции. Расписание, выбор хранилищ, публикация копий и восстановление остаются на принимающей машине.
- **Да** указывает на реализованное действие, **часть** — на условия рядом с таблицей, **нет** — на пробел интерфейса. **Запрет** обозначает намеренное ограничение. Прочерк означает, что действие к этой роли или ОС неприменимо. Ссылка в начале строки ведёт к проверке одного из условий. Это перечень реализации в ветке, без гарантии успешного испытания на каждой ОС.

## Подключение и обычные задания

Если задан пароль программы, [Linux CLI](../client/tests/Custos.Linux.Tests/ConnectionCliTests.cs) запрашивает его в терминале для `connect`, `disconnect`, `cloud login` и `cloud app`. Для `cloud list` достаточно прав администратора. Ввод пароля разблокирует только текущее соединение. [Завершение ранее начатой операции](../client/tests/Custos.Linux.Tests/PasswordSessionTests.cs) не разблокирует сеанс после смены пароля.

| Сценарий | CLI | Desktop | Windows | macOS | Legacy | Панель | Helper |
|---|---|---|---|---|---|---|---|
| [A1](../server/tests/Integration/AgentApiTest.php "testRegistrationIsCheckedBothWays") Привязка и разрыв связи | да | да | да | да | да | часть | — |
| [A2](../client/tests/Custos.Linux.Tests/WorkspaceAccessIpcTests.cs "Only_a_local_administrator_can_replace_or_revoke_the_grant_seen_in_the_dialog") Выдать, изменить или отозвать разрешения Панели на машине | да | да | — | — | — | запрет | — |
| [A3](../server/tests/Integration/WorkspaceTest.php "testCheckIsIndependentOfListingsAndRevocationIsRechecked") Делегировать действия на одной машине и отозвать их | — | — | — | — | — | да | — |
| [A4](../client/tests/Custos.Linux.Tests/WorkspaceTests.cs "Folders_must_match_their_pinned_root_and_a_probe_leaves_nothing_behind") Выбрать папку и проверить запись от имени службы | нет | да | да | да | да | часть | — |
| [F1](../server/tests/Unit/TaskFormTest.php "testFormOfATaskGivesTheSameTaskBack") Создать, изменить, отключить, удалить файловое задание | нет | да | да | да | да | да | — |
| [F2](../client/tests/Custos.Core.Tests/FileFilterTests.cs "Masks_with_a_backslash_match_the_relative_or_the_full_path") Задать маски включения и исключения | нет | да | да | да | да | да | часть |
| [F3](../server/tests/Unit/ScheduleTest.php "testDaylightSavingTime") Настроить расписание и пропущенные запуски | нет | да | да | да | да | да | — |
| [F4](../server/tests/Integration/WebTest.php "testSavedTaskTestButtonTracksAcknowledgementProgressAndFilteredTotals") Запросить новую проверку путей сохранённого задания | да | да | да | да | да | да | — |
| [F10](../client/tests/Custos.Linux.Tests/TaskPreviewTests.cs "Selection_matches_the_restored_files_and_keeps_examples_private") Состав проверенного задания с примерами и объяснением исключений, только для местного администратора | да | да | да | да | да | запрет | — |
| [F11](../client/tests/Custos.Core.Tests/TemplateFilesTests.cs "A_new_template_publishes_the_reviewed_utf8_and_only_the_public_key") Создать подписанный переносимый шаблон из правил копирования | нет | да | да | нет | нет | запрет | — |
| [F12](../client/tests/Custos.Linux.Tests/TemplateInstallationTests.cs "Only_the_reviewing_administrator_can_install_the_unchanged_selection_once") Проверить местные привязки шаблона и сохранить новое выключенное задание | нет | да | да | нет | нет | запрет | — |
| [F5](../client/tests/Custos.Linux.Tests/TaskPathsCliTests.cs "Inapplicable_modes_refuse_on_and_allow_clearing_an_old_preference") Включить сокращение несовместимых имён | да | да | да | да | да | да | — |
| [F6](../client/tests/Custos.Core.Tests/AgentTests.cs "A_task_is_queued_only_once_and_deleted_tasks_are_dropped") Запустить и остановить обычную копию | да | да | да | да | да | да | — |
| [F7](../client/tests/Custos.Linux.Tests/TaskPauseCliTests.cs "Pause_and_resume_target_only_the_selected_running_task") Поставить обычную копию на паузу и продолжить | да | да | да | да | да | да | — |
| [F8](../client/tests/Custos.Core.Tests/EventTests.cs "A_failed_event_before_stops_the_run_but_the_events_after_still_run") Настроить события до и после копии | нет | да | да | часть | да | да | запрет |
| [F9](../client/tests/Custos.Linux.Tests/AnalysisTests.cs "Fresh_report_needs_no_task_and_does_not_read_file_contents") Проанализировать диски и готовность снимков Linux | да | да | — | — | — | часть | часть |

**Доступ.** Локальный администратор задаёт границы доступа через `custos connect` или [«Разрешения Панели»](../client/README.ru.md#разрешения-панели) в настройках Linux Desktop. Для выдачи прав при первой привязке или их изменения для той же Панели нужна строка HTTPS с кодом и отпечатком ключа. В окне администратор подтверждает полную замену разрешений или их отзыв. Обычное переподключение к той же Панели сохраняет права. Обновление их не расширяет. Вернуть обычное управление после подтверждения от службы может только владелец Панели.

**Смена Панели.** В Linux служба [сверяет привязку перед записью](../client/tests/Custos.Linux.Tests/WorkspaceAccessIpcTests.cs). Если после записи другой администратор успел сменить адрес, [CLI сообщает о конфликте](../client/tests/Custos.Linux.Tests/ConnectionCliTests.cs). На всех платформах [ответы прежней Панели](../client/tests/Custos.Core.Tests/MonitorTests.cs) на отчёты, прогресс и снимки настроек не меняют новое подключение. При запросе журнала служба повторно проверяет привязку и права после упаковки файла.

**Делегирование.** На управляемой машине обычные команды остаются у владельца. Он может делегировать просмотр папок, пробу записи, работу с Helper, БД и планами приложений. Разрешение на запуск проверяется отдельно.

**Файлы.** В Панели проводник агента показывает только согласованные корни. Проба записи проверяет одну папку в момент запроса. Она не резервирует место. Маски Helper ограничены исключениями из своего плана. `custos paths` меняет одну настройку для файловых назначений без зеркала, архива и источника SSH. Общего редактора файловых заданий в CLI нет.

**Расписание и маски.** В карточке сохранённого задания Панель показывает до трёх ближайших запусков в часовом поясе агента. После проверки она может показать фактическое количество и объём отобранных файлов без их имён. В редакторе задания или шаблона «Проверить маски» проверяет относительный путь к файлу внутри папки. Пример остаётся в браузере. Учитываются три списка масок, включая пропуск родительских папок. Атрибуты, обход подпапок и реальный доступ к данным проверяйте после сохранения на агенте. Для абсолютных или неоднозначных масок браузер не даёт заключения.

**Состав копии.** После проверки обычного задания местный администратор может запросить примеры выбранных и исключённых файлов. Служба хранит их в памяти и сверяет номер проверки и редакцию задания. В Панель новые примеры и имена БД не отправляются. Результат ограничен перечнем доступных объектов на момент проверки. Состояние удалённого архива, фактическое чтение данных и успешный возврат требуют отдельных проверок.

**Проверка и пауза.** [Проверка из CLI](../client/tests/Custos.Linux.Tests/TaskTestCliTests.cs) и проверка из Панели работают с сохранённой редакцией. Панель запрашивает её у одобренного современного агента с правом редактирования и поддержкой отчётов. SSH, приложения и задания отдельных мастеров исключены. Приём команды в очередь ещё не означает завершения проверки. Для паузы и продолжения текущего задания Linux укажите одно имя или ID в `custos pause` и `custos resume`. Задания с обязательным ручным подтверждением ставить на паузу нельзя.

**Снимки и события.** [В Linux Desktop](../client/tests/Custos.Desktop.Shots/StorageCheck.cs) администратор открывает «Диски и снимки» в меню «Создать». Доступны обзор томов и отдельная оценка для выбранных путей, включая вложенные точки монтирования. Анализ использует метаданные, без пробного снимка. Полный предварительный отчёт Linux доступен через `custos analyze`. Панель получает инвентаризацию и сведения о снимках для заданий. Helper проверяет том своей политики. Windows использует VSS, macOS — APFS, Linux — доступный механизм LVM, Btrfs или ZFS. На macOS вместо гибернации используется сон. В заданиях Helper 2 произвольные действия до и после копии запрещены.

## Хранилища и доступ

| Сценарий | CLI | Desktop | Windows | macOS | Legacy | Панель | Helper |
|---|---|---|---|---|---|---|---|
| [S1](../client/tests/Custos.Core.Tests/RealDestinationTests.cs "A_chain_is_copied_checked_restored_and_thinned_out") Настроить диск, сетевую папку, FTP(S), WebDAV, SFTP или S3 | нет | да | да | да | да | да | запрет |
| [S2](../client/tests/Custos.Core.Tests/AgentTests.cs "Passwords_are_stored_protected_and_never_returned") Управлять учётными записями хранилищ | часть | да | да | да | часть | часть | запрет |
| [S3](../server/tests/Integration/WorkspaceTest.php "testSftpGrantAndFirstPinAreOwnerOnly") Сверить ключ SFTP и проверить запись | нет | да | да | да | да | часть | — |
| [S4](../server/tests/Integration/WorkspaceTest.php "testCloudSignInUsesOnlyAgentKeyAndConsumesTheParent") Подключить Яндекс Диск или Dropbox | да | да | да | да | запрет | да | — |
| [S5](../client/tests/Custos.Core.Tests/CloudTests.cs "The_browser_comes_back_to_a_loopback_port_with_the_code") Подключить Google Drive впервые | да | да | да | да | запрет | нет | — |
| [S6](../client/tests/Custos.Core.Tests/CloudTests.cs "An_expired_token_is_renewed_and_a_revoked_access_is_named") Проверить облачный доступ и отключить свободную запись | нет | да | да | да | запрет | да | — |
| [S7](../client/tests/Custos.Core.Tests/CloudTests.cs "Changing_one_cloud_application_keeps_the_other_applications") Задать клиентское приложение OAuth | да | да | да | да | запрет | запрет | — |
| [S8](../server/tests/Unit/TaskFormTest.php "testSpeedIsTypedInMegabytesAndKeptInKilobytes") Ограничить скорость передачи | нет | да | да | да | да | да | — |
| [S9](../client/tests/Custos.Linux.Tests/ServiceTests.cs "An_encrypted_7z_archive_is_written_and_restored") Настроить ZIP, 7z, шифрование и проверку | нет | да | да | да | да | да | — |
| [S10](../client/tests/Custos.Core.Tests/WormRetentionTests.cs "Gfs_keeps_a_day_for_as_many_days_as_its_daily_backups") Хранение по количеству, возрасту, GFS и защита WORM | нет | да | да | да | да | да | — |
| [S11](../server/tests/Integration/InsightsTest.php "testInventoryForecastAndSets") Сверить наличие и проверку наборов по назначениям | часть | часть | часть | часть | часть | да | — |

**SFTP и SSH.** Разрешение на [проверку SFTP](../server/src/Domain/WorkspaceSftp.php) охватывает все назначения SFTP выбранных обычных заданий Linux. Задайте папки хранения и укажите точные имена или UUID заданий в Linux Desktop или через `--workspace-root` и `--workspace-sftp`. Требуются существующая учётная запись и повторный вход владельца. Лимит составляет восемь заданий и 64 назначения. Параметры берутся из задания на машине. Перед подтверждением сверьте отпечаток независимо. Смена узла, порта, пути или записи требует нового разрешения, замена доверенного ключа выполняется локально. Получение данных по SSH с другого сервера описано отдельно ниже.

**Облака.** Разрешите облачные диски в Linux Desktop или укажите `--workspace-cloud`. Владелец Панели сможет начать [вход по коду](panel-cloud.ru.md) для Яндекс Диска и Dropbox, проверить все три подключения и отключить свободную запись на агенте. Для повторного входа через Панель нужна свободная запись того же пользователя и приложения OAuth. Google требует локального обратного адреса. На Linux без окна используйте `custos cloud login gdrive` и при необходимости перенаправление порта. Ранее подключённый аккаунт можно выбрать в Панели. Удаление на машине и отзыв у провайдера выполняются отдельно. CLI поддерживает вход, повторную авторизацию и список. Секреты из сохранённой записи Панель не показывает. Для Legacy облачные диски отключены.

**Пределы.** Для 7z нужна произвольная запись внутри файла. Подходят локальная и сетевая папки, USB или SFTP. Для S3 защита Object Lock требует настроенного бакета и отдельных копий. У защищённых заданий Helper и мастера БД свои правила хранения. В CLI и настольных клиентах можно запросить список точек. В Панели сравнивайте время инвентаризации, результат проверки набора и результат восстановления отдельно.

## Базы данных, SSH и приложения

| Сценарий | CLI | Desktop | Windows | macOS | Legacy | Панель | Helper |
|---|---|---|---|---|---|---|---|
| [D1](../server/tests/Unit/TaskFormTest.php "testDatabaseSourcesSurviveAnEditAndLegacyOnlyTakesTheOriginalEngines") Добавить PostgreSQL, MariaDB или MySQL в обычное задание | нет | да | да | да | да | нет | — |
| [D2](../client/tests/Custos.Core.Tests/RealProviderTests.cs "One_database_survives_verified_zip_and_restore") Добавить SQLite, SQL Server, Firebird, Oracle или MongoDB | нет | да | да | да | запрет | нет | — |
| [D3](../client/tests/Custos.Linux.Tests/WorkspaceDatabaseTests.cs "From_an_empty_machine_to_a_bound_job_without_granting_database_names_as_input") Создать отдельное задание БД по локальному сокету, проверить выгрузку | — | — | — | — | — | да | — |
| [D4](../client/tests/Custos.Linux.Tests/WorkspaceDatabaseLabTests.cs "Owner_can_restore_one_selected_database_from_the_older_verified_zip") Вернуть выгрузки файлами в отдельную папку | да | да | да | да | да | часть | — |
| [H1](../client/tests/Custos.Core.Tests/RealRemoteTests.cs "A_changed_key_of_the_server_stops_the_run_before_anything_is_read") Настроить прежний источник SSH с Bash | нет | да | да | нет | да | нет | — |
| [H2](../client/tests/Custos.Core.Tests/SnapshotSetupTests.cs "Installation_embeds_only_canonical_public_inputs_and_the_executor_owned_installer") Подготовить установку Helper 2, сверить ключ и политику | нет | да | да | да | запрет | да | часть |
| [H3](../client/tests/Custos.Linux.Tests/HelperSshLabTests.cs "One_SSH_grant_restores_three_roots_four_exclusions_and_five_of_six_Postgres_databases") Выбрать папки, исключения и SQL одного экземпляра | нет | да | да | да | запрет | да | да |
| [H4](../client/tests/Custos.Linux.Tests/HelperSshLabTests.cs "SQLite_WAL_and_files_restore_from_one_SSH_snapshot_while_the_live_data_changes") Выбрать SQLite вместе с папками в одном снимке | нет | да | да | да | запрет | да | да |
| [H5](../client/tests/Custos.Linux.Tests/HelperApplicationTests.cs "One_fixed_command_returns_positions_only_for_a_matching_database") Сверить WordPress в пределах разрешения SSH | нет | да | да | да | запрет | да | да |
| [H6](../client/tests/Custos.Core.Tests/SnapshotReviewTests.cs "Review_is_required_on_every_retry_until_the_exact_rewrite_is_approved") Подтвердить подозрительные изменения и повторить запуск Helper 2 | нет | да | да | да | запрет | да | — |
| [P1](../client/tests/Custos.Linux.Tests/WorkspaceApplicationTests.cs "One_time_confirmation_preserves_all_targets_and_compares_only_the_original_application") Найти приложение и подтвердить логический план | да | да | нет | нет | — | да | часть |
| [P2](../client/tests/Custos.Linux.Tests/ApplicationPresetTests.cs "First_backup_requires_no_auxiliary_job_and_revocation_blocks_a_review_and_the_next_run") Первое задание приложения без задания-образца | да | да | нет | нет | — | часть | — |
| [P3](../server/tests/Integration/AgentApiTest.php "testApplicationReportsAndCommandsAreBoundToAnApprovedLinuxRevision") Проверить и запустить утверждённые WordPress и Dovecot | да | да | нет | нет | — | часть | — |
| [P4](../client/tests/Custos.Linux.Tests/NextcloudProfileTests.cs "Logical_capture_needs_a_local_approval_for_this_revision_and_plan") Отдельно запустить Nextcloud или строгий снимок | да | да | нет | нет | — | запрет | — |
| [P5](../client/tests/Custos.Linux.Tests/InstalledProfilesTests.cs "Trust_is_explicit_scoped_to_an_id_and_cannot_be_substituted_after_inspection") Проверить и установить подписанный профиль | да | да | — | — | — | запрет | запрет |

**БД.** [Обычный редактор](../client/database-providers.ru.md) Windows, Linux Desktop и [macOS](../client/tests/Custos.Mac.Shots/Databases.cs) поддерживает восемь движков. Набор работающих утилит экспорта зависит от машины. В Linux без окна служба выполняет уже настроенные задания. Источники Bash сохраняются при правке на Mac. В обычной форме Панели сохраняются ранее заданные БД и источники Bash. [Отдельный мастер Панели](panel-databases.ru.md) поддерживает PostgreSQL, MariaDB и MySQL на самом Linux-агенте. В одном задании от 1 до 64 выбранных БД одного экземпляра, от 1 до 4 локальных папок, полная копия папкой или ZIP. Запуск вручную или ежедневно в целый час. Для другого состава нужен новый план. Автоматическое удаление отключено. Импорт в изолированную СУБД и проверка работы 1С выполняются отдельно.

**SSH.** [Старый Bash](CUSTOS-remote-pull.md) читает работающую систему. [Переход](helper-2.ru.md#переход-с-bash) создаёт отдельное задание. Установку Helper подтверждает администратор источника. До 16 папок одного тома, 64 исключений и 64 выбранных БД. Выгрузки PostgreSQL, MariaDB или MySQL идут перед снимком. SQLite использует тот же снимок, что и папки. В Панели для Helper создаётся проверяемый ZIP в одной локальной папке. В настольном мастере доступны также папка и несколько назначений. Ротация выключена. При подозрительных изменениях требуется разовое согласие на конкретную разницу.

**Приложения.** Для первого задания в [мастере Linux](panel-applications.ru.md) администратор заранее задаёт соединение с MariaDB, MySQL или PostgreSQL на `127.0.0.1` или `::1`, порт, учётную запись и от 1 до 16 смонтированных локальных каталогов. Подготовьте набор в Desktop или командой `custos application preset`. Для Панели отдельно разрешите его и корни поиска на самой машине. Права мастера обычных БД при этом не меняются. Утверждение плана не запускает копирование. Перенаправление через профиль, импорт, клонирование или обычное сохранение запрещено. При изменении плана нужна повторная сверка. Если от прежнего плана сохранился только отпечаток, прежний состав неизвестен.

**Подписанные профили.** [Проверить подпись](application-profiles.ru.md#установка-и-обновление) можно без службы и прав администратора через `custos profile inspect` или [Настройки → Профили приложений](../client/tests/Custos.Desktop.Shots/ProfileCheck.cs) в Linux Desktop. Для просмотра установленных редакций, сравнения и установки нужен локальный администратор с подключением к службе. Он независимо сверяет отпечаток ключа издателя и подтверждает изменения. Существующие задания сохраняют свою редакцию.

**Запуск.** Для удалённых действий с WordPress и Dovecot требуется разрешение на конкретное задание. Для [Nextcloud](application-profiles.ru.md#профиль-nextcloud) и строгих снимков сохранено личное подтверждение локального администратора, с проверкой номера задания, редакции и плана. Массовый запуск их пропускает. Новые задания с внешними профилями из мастера запускаются локально. SSH Helper проверяет только WordPress в утверждённых папках при однозначном соответствии разрешённой базе. Установка профилей и общее планирование приложений на SSH-источнике недоступны.

## Восстановление и эксплуатация

| Сценарий | CLI | Desktop | Windows | macOS | Legacy | Панель | Helper |
|---|---|---|---|---|---|---|---|
| [R1](../server/tests/Integration/WebTest.php "testRestoreBackupFilesFromAnApprovedLinuxTask") Вернуть выбранную точку обычного задания в новую папку | да | да | да | да | да | часть | — |
| [R2](../client/tests/Custos.Linux.Tests/RestoreCliTests.cs "The_cli_restores_an_existing_zip_from_a_folder_and_leaves_existing_files_alone") Найти набор в папке на чистой машине без исходного задания | да | да | да | да | да | нет | — |
| [R3](../client/tests/Custos.Core.Tests/RestoreEngineTests.cs "Existing_files_are_skipped_replaced_or_replaced_when_older") Вернуть обычные файлы на исходные места с выбором перезаписи | да | да | да | да | да | запрет | — |
| [R4](../client/tests/Custos.Mac.Shots/Program.cs "Restore") Остановить конкретное восстановление | да | да | да | да | да | да | — |
| [R5](../client/tests/Custos.Linux.Tests/RestoreExportFilesTests.cs "Pickup_appears_only_after_separate_consent_and_the_archive_matches_the_receipt") Выдать результат восстановления группе через папку Linux | — | — | — | — | — | часть | — |
| [R6](../client/tests/Custos.Linux.Tests/ApplicationRestoreLabTests.cs "Transfer_wordpress_and_dovecot_between_disposable_servers") Автоматически вернуть приложение в эксплуатацию | нет | нет | нет | нет | — | нет | — |
| [R7](../client/tests/Custos.Linux.Tests/RecoveryReceiptTests.cs "Only_an_administrator_can_export_and_restore_the_recorded_copy_for_each_date_and_destination") Выгрузить квитанцию, получить инструкцию и вернуть данные в пустую папку с проверкой цепочки | нет | да | да | нет | нет | запрет | — |
| [O1](../server/tests/Integration/AgentApiTest.php "testHeartbeatRefreshesTheOsAndOlderAgentsKeepTheLastReport") Показать связь, версию, ход задания и состояние очереди | да | да | да | да | да | да | — |
| [O2](../client/tests/Custos.Core.Tests/MonitorTests.cs "A_failed_run_sends_its_whole_log_and_a_good_one_only_the_tail") Показать историю и журнал запуска | да | да | да | да | да | часть | — |
| [O3](../client/tests/Custos.Linux.Tests/ServiceSettingsTests.cs "Settings_require_an_administrator_and_preserve_local_permissions") Настроить службу, сроки хранения журналов и истории | часть | да | да | да | да | часть | — |
| [O4](../client/tests/Custos.Core.Tests/ProgramPasswordTests.cs "A_password_set_on_the_site_works_here") Изменить защиту входа в клиент | — | да | да | да | да | запрет | — |
| [O5](../client/tests/Custos.Core.Tests/TaskExportTests.cs "The_secrets_open_only_with_the_export_password") Перенести обычные задания файлом экспорта | нет | да | да | да | да | нет | — |
| [O6](../client/tests/Custos.Core.Tests/CobianImportTests.cs "Weekly_differential_with_compression_is_converted_with_warnings") Импортировать из Cobian Backup | — | — | да | — | да | нет | — |
| [O7](../client/tests/Custos.Core.Tests/ProgramReleaseTests.cs "A_release_with_nothing_to_check_the_package_with_is_skipped") Проверить и установить обновление клиента | часть | часть | да | да | да | да | — |
| [O8](../client/tests/Custos.Core.Tests/SevenZipUpdateTests.cs "The_installer_is_kept_only_when_its_checksum_matches") Обновить 7-Zip отдельно | — | — | да | — | да | — | — |
| [O9](../server/tests/Integration/MonitorTest.php "testFailedSendingIsRetriedForAnHour") Настроить уведомления о сбоях парка машин | — | — | — | — | — | да | — |

**Возврат файлов.** Через Панель владелец запрашивает точки обычного задания или задания мастера БД. Служба возвращает целый набор в закрытую папку `restores/<операция>` на Linux-агенте. Нужны действующие права, доступное хранилище и однозначная пара из запуска и назначения. При отсутствии исходного задания используйте локальный поиск по папке. Данные SSH восстанавливают на принимающей машине. При отмене уже восстановленные файлы могут остаться. Автоматический импорт SQL, выбор отдельных файлов в Панели, перезапись оригиналов из браузера и восстановление защищённых приложений из Панели недоступны.

**Перенос приложения.** На [стенде WordPress и Dovecot](../client/tests/Custos.Linux.Tests/ApplicationRestoreLabTests.Cli.cs) команда `restore` на чистом Linux находит копию по папке и возвращает файлы и дампы (R2). С параметром `--manifest-sha256` агент сверяет манифест с отдельно сохранённой квитанцией до записи файлов. Импорт SQL и запуск приложений выполняет отдельный сценарий стенда. Автоматический ввод приложения в эксплуатацию (R6) остаётся за пределами команды.

**Остановка.** Во всех окнах восстановления, включая [современный Desktop](../client/tests/Custos.Desktop.Shots/Program.cs), macOS и [Legacy](../client/tests/Custos.Gui.Tests/DialogTests.cs), кнопка связана с номером показанного восстановления. Если номер исчез либо сменился, кнопка скрывается. Отменить следующее восстановление старой кнопкой нельзя.

**Выдача.** Для [выдачи результата](restore-access.ru.md) администратор машины заранее создаёт `/srv/custos-restores` с выделенной группой. Владелец отдельно подтверждает последнее успешное восстановление в Панели. Все члены группы получают доступ ко всем выданным ZIP без шифрования. Существующий файл не заменяется. Браузер файлы не получает. Проверка полного восстановления Carbonio CE остаётся отдельной задачей на изолированной копии.

**Отчёт и восстановление.** В карточке приложения для последней попытки и проверенной копии можно открыть соответствующий отчёт о запуске, когда он сохранён для этой редакции задания. Время проверки может отличаться от времени запуска. Из отчёта Helper 2 или поддерживаемого приложения действующей редакции есть переход к инструкции по локальному восстановлению.

**Журналы и настройки.** На Linux используйте `custos settings`, `custos history <задание>` и `custos log --run <UUID>`. В CLI доступен отбор `--problems`. Локальный отладочный режим, сроки хранения истории службы, ротация копий и очистка записей Панели управляются раздельно. Панель меняет только поддерживаемые параметры агента. Полные журналы защищённых заданий остаются на исполнителе. Для обычных заданий Панель может запросить сохранившийся журнал. Перенос обычных заданий через шаблоны и версии Панели не переносит секреты или полномочия другого исполнителя.

**Интерфейс и пароль.** В Панели выбор темы доступен для Linux с окном, Windows x64 и macOS, режим значка в трее только для Windows. Пароль программы и права пользователей в Linux меняются локально. Для других систем Панель проверяет наличие соответствующих полей в данных агента. Отладку можно включить только на машине.

**Обновления.** Учитывайте способ установки и управление обновлениями через Панель. Для Linux Desktop пакет должен соответствовать DEB или RPM. В Linux и macOS архиватор обновляется с клиентом. Отдельное обновление 7-Zip через Панель предусмотрено только для Windows x64, для Legacy доступна локальная версия x86.

**Восстановление после обновления Windows.** [Стенд](../.github/scripts/lab-windows-upgrade.ps1) создаёт зашифрованный ZIP в Windows x64 1.7.4 и 1.7.5 и в Legacy x86 1.1.4. Каждую версию обновляют в пределах своего издания на той же машине. Стенд проверяет ключ агента, задание и историю. При поиске по папке без пароля служба пропускает зашифрованный ZIP и сообщает об этом с указанием пути. По сохранённому заданию служба должна вернуть исходные файлы в новую папку без повторного ввода пароля и сохранить изменения в источнике. Для Legacy стенд также проверяет разрядность до и после обновления и сверяет установленные файлы с пакетом обновления. Проверка на современной Windows не заменяет ручные испытания на Windows 7 SP1 и 8.1.

## Что проверить перед тестовой сборкой

1. **Чистая установка.** Выдать на одноразовом Linux-агенте только права на тестовые папки. В браузере создать первое задание, проверить его, выполнить две копии с разным содержимым и вернуть раннюю версию. Сравнить байты с первой версией. Проверить, что оригинал не заменён и без отдельного согласия ZIP не появился.
2. **Обновление.** Сохранить обычное задание, прежний источник Bash и локальные права. Обновить сначала Панель, затем клиента. Без новых разрешений ни одна дополнительная операция не должна выполняться даже по прямому запросу. Сверить прежние назначения и восстановить старую копию на отдельной чистой машине.
3. **Утрата связи и прав.** Отключить агента после отправки операции, перезапустить, запросить состояние. Для действий `workspace.*` сверить [повторную доставку](../client/tests/Custos.Linux.Tests/WorkspaceDeliveryTests.cs) с журналом. Для обычной команды проверить результат по истории без слепого повтора. Отозвать доступ и проверить отказ для старого подтверждения, другого пользователя и изменённого задания.
4. **SSH, облако и приложения.** Проверить неверный отпечаток, отозванный токен и пропавший том. Убедиться, что ни секреты, ни полные ошибки поставщика не попали в страницу, журнал или URL. На ранее разрешённом наборе создать первое задание приложения. Подменить назначение при подтверждении и убедиться в отказе. Проработать именно сценарий восстановления в изолированном окружении.
5. **Независимые клиенты.** Без связи с Панелью в каждом современном GUI проверить обычное задание и Helper 2, включая остановку восстановления. В Legacy проверить прежнюю тройку СУБД, старую копию и отсутствие новых недоступных действий. Для проверки конкретной ОС используйте также её сборку и тесты. Рендеринг окна без экрана не проверяет APFS, VSS или системное хранилище ключей.

## Как проверяется матрица

Из корня репозитория запустите `php tools/check-parity.php` с PHP 8.3 или новее. [Проверка в CI](../.github/workflows/parity.yml) сравнивает перечень ниже с интерфейсами службы, проверяет наличие обработчиков и ссылок на тесты, выполняет проверки ограничений Панели. Ссылки ведут к файлам, имена тестов указаны во всплывающих подсказках. Изменяя функцию, обновите её строку, проверку и перечень операций вместе.

Отдельно выполняются [тесты Панели](../.github/workflows/server.yml), [Linux и SSH](../.github/workflows/linux.yml), [Windows](../.github/workflows/build.yml), [macOS](../.github/workflows/mac.yml), [мастера БД](../.github/workflows/workspace-database.yml) и [переноса приложений](../.github/workflows/application-restore.yml). Сама сверка перечня не запускает эти стенды, не обращается к провайдерам и не измеряет процент готовности.

<details>
<summary>Какие операции относятся к строкам матрицы</summary>

В таблице приведены основные команды и точки входа. Общие команды сохранения, запуска и чтения состояния указаны один раз. В последнем столбце перечислены действия мастеров Панели внутри подписанных команд `workspace.*`.

| Строки | CLI | Локальный IPC | Команды Панели | Действия мастеров |
|---|---|---|---|---|
| A1 A2 | `connect disconnect` | `server.connect server.reset` | — | — |
| A3 A4 | — | `destinations.test` | `workspace.list workspace.check` | `list check` |
| F1 F2 | — | `tasks.save tasks.delete tasks.enable` | `task.upsert task.delete task.disable task.enable` | — |
| F3 | — | — | `task.schedule` | — |
| F4 | `test` | `tasks.test` | `task.test` | — |
| F10 | — | `tasks.preview` | — | — |
| F11 | — | — | — | — |
| F12 | — | `templates.status templates.preview templates.apply` | — | — |
| F5 | `paths` | — | — | — |
| F6 | `run stop` | `tasks.run tasks.run_all runs.stop runs.stop_all` | `task.run task.stop` | — |
| F7 | `pause resume` | `runs.pause runs.resume` | `task.pause task.resume` | — |
| F8 | — | `power.cancel` | — | — |
| F9 | `analyze snapshots` | `linux.analyze` | — | — |
| S1 S2 | — | `credentials.save credentials.delete` | — | — |
| S3 | — | — | `workspace.sftp` | `sftplist sftpcheck sftpconfirm` |
| S4 S5 S6 | `cloud` | `cloud.begin cloud.finish` | `workspace.cloud` | `cloudlist cloudbegin cloudfinish cloudcheck cloudremove` |
| S7 | — | `cloud.apps_get cloud.apps_save` | — | — |
| S8 S9 S10 S11 | — | — | `inventory.refresh` | — |
| D1 D2 | — | `databases.find databases.test` | — | — |
| D3 D4 | — | — | `workspace.database` | `dbdiscover dbinspect dbtrial dbplan dbsave dbrun dbstop` |
| H1 | — | `remote.create_key remote.test` | — | — |
| H2 | — | `helper.workspace` | `workspace.helper` | `connections prepare probe confirm test revoke` |
| H3 H4 | — | — | — | `plan save` |
| H5 | — | — | — | `inspect` |
| H6 | — | — | — | `review approve run` |
| P1 P2 | `application` | `linux.application linux.application-wizard linux.application-preset` | `workspace.application` | `appdiscover appplan appsave` |
| P3 P4 | — | — | `application.analyze` | — |
| P5 | `profile` | `linux.profile` | — | — |
| R1 R2 R3 | `restore` | `restore.list restore.start restore.status restore.application.list restore.application` | `restore.list restore.start restore.status` | — |
| R4 | — | `restore.stop` | `restore.stop` | — |
| R7 | — | `restore.receipt restore.preview restore.checked` | — | — |
| R5 R6 | — | — | `restore.export` | — |
| O1 | `status version help` | `hello agent.snapshot` | — | — |
| O2 | `history log` | `log.recent history.get runs.log` | `log.fetch` | — |
| O3 | `settings` | `settings.service settings.save` | `settings.update` | — |
| O4 | — | `password.state password.unlock password.lock password.set` | — | — |
| O5 O6 | — | `tasks.import tasks.export` | — | — |
| O7 | `update` | `program.check program.channel_set program.update` | `update.install` | — |
| O8 | — | `sevenzip.check sevenzip.update` | `sevenzip.update` | — |
| O9 | — | — | — | — |

[Helper 2](../client/src/Custos.Helper/Program.cs) разрешает по SSH `snapshot-info-v2`, `snapshot-v2`, `snapshot-db-v2:<id>` и `snapshot-applications-v2`. Подготовка политики и уборка выполняются локально на источнике.

</details>
