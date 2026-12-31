# Helper 2 · журнал подготовки к испытаниям О4

Ветка `codex/helper2-o4-acceptance`, база [b85c3e4](https://github.com/openpass1/custos/commit/b85c3e4925265d614c8433a01b5d4c87bc883551) из `origin/main`. Время МСК. Если не указано другое, локальные команды выполняются в Debian 13.7 x86_64, ядро 6.18.64, SDK .NET 11.0.101. Для каждого этапа указана проверенная ревизия. SHA коммита, которым добавлена сама запись, виден в истории файла. Последняя точка продолжения и прогоны итоговой ревизии сохраняются в описании PR.

## 31.12.2026 09:39 · исходное состояние

- Проверены `git status -sb`, `git ls-remote origin HEAD refs/heads/main`, `git fetch origin main`, открытые PR, `gh run list --status in_progress` и `--status queued`. Отдельная чистая ветка создана от b85c3e4. Открытого PR и выполняющихся проверок по Helper не было. Предыдущий стенд перезагрузки обновлялся в a052e72. Результаты прежних сборок не засчитываются.
- На b85c3e4 прошли `bash -n helper/custos-helper` и 8 из 8 проверок `python3 -I -S helper/tests/test_signed_package.py -v`. Это тесты упаковщика и правил выбора. Запуск systemd в Cloud ограничен доступом к /run, проверка таймера остаётся на стенде.
- Существуют SSH-миграция, контроль истории, проверка SQL и раздельный отзыв. Требуется сверить восстановление с каждого носителя, повтор после частичного сбоя, локальное пересоздание доступа и обновление служб. Условие Count внутреннего планировщика несовместимо с None у согласованного задания. Удаление после копирования запрещено. Публичный шаблон исключает Helper.
- Дальше запустить SnapshotReview, SnapshotConfig и публикацию, усилить стенды миграции и установки, подключить отдельную ручную операцию. Оборудование и публичная поставка остаются за пределами автоматической проверки. Релиз, теги и ключ издателя не создаются.

## 31.12.2026 09:43 · Стенд установки и перезагрузки

[PR №187](https://github.com/openpass1/custos/pull/187) · [a9e8d2d](https://github.com/openpass1/custos/commit/a9e8d2daf4c467d4ff2a6ebbd6fc39dafa98304e). Вторая учётная запись ограничена двумя корнями, двумя исключениями и SQLite. Стенд отклоняет смену состава и ключа, сверяет данные и очистку рабочего каталога после прерывания. Обязательные отметки BOUND и SCOPED.

Пройдены `bash -n helper/tests/reboot/guest.sh`, 8 проверок `python3 -I -S helper/tests/test_signed_package.py`, проверка синтетического потока и отказов на повреждённой сигнатуре, усечении и лишних данных. Дальше проверить [QEMU x64 и ARM64](https://github.com/openpass1/custos/actions/workflows/helper-reboot.yml) и [Bash](https://github.com/openpass1/custos/actions/workflows/helper.yml) в Actions, затем повторить на итоговом SHA. Проверка QEMU не заменяет физические машины.

## 31.12.2026 09:47 · Обновление служб получателя

[e4d3406](https://github.com/openpass1/custos/commit/e4d3406b4b31123844500978cb4c8c9427bbcf57) · PR №187. Для systemd и launchd добавлена установка двух разных тестовых версий из одной ревизии со сверкой идентичности службы, бинарника и подтверждения запуска изолированного обработчика. Для macOS это стенд с одноразовым файловым ключом. Уже существующая проверка переустановки с System Keychain остаётся отдельной. Для Windows сохранена проверка под LocalSystem.

Прошли `bash -n` и ShellCheck 0.12.0 для `client/tests/check-unix-parser-upgrade.sh` и скриптов перезагрузки. Вне GitHub скрипт установки отказывает. Установка на локальной машине не запускалась. На 960a516 [Bash прошёл](https://github.com/openpass1/custos/actions/runs/52917890287), [QEMU в работе](https://github.com/openpass1/custos/actions/runs/52917890298). Промежуточные записи журнала пропускают CI, чтобы не перезапускать эти задачи. Дальше сверить результаты миграции и повторить платформенные сборки на итоговой ревизии.

## 31.12.2026 09:53 · Два носителя и чистое восстановление

[0bf0b48](https://github.com/openpass1/custos/commit/0bf0b488958fe172030be229d929b16054c7b632) · PR №187. Две даты с одинаковыми mtime и размером меняемого файла, два отдельных тома ext4, три корня и пять баз из шести. После остановки источника каждая из четырёх копий получает свой пустой каталог, отдельную службу и импорт в чистую СУБД. Сверяются состав, SHA-256, ограничения и вход приложения. Служебные пространства имён отделяют процессы в пределах одной ВМ.

Прошли `dotnet build tests/Custos.Linux.Tests -c Release` (0 ошибок и предупреждений), `bash -n` и ShellCheck по трём скриптам миграции. В двух контейнерных запусках без сети проверены служба и CLI на синтетических ZIP Bash v1 и Helper 2.2. Без обработчика версия 2.2 получила отказ. Локально нет loop-control и mapper/control. Это не результат импорта и не прогон LVM. [QEMU x64 на 960a516](https://github.com/openpass1/custos/actions/runs/52917890298/job/163830731733) прошёл. Далее проверить на итоговой ревизии PostgreSQL в linux.yml, MySQL и MariaDB в workspace-database.yml с x64 и ARM64.

## 31.12.2026 09:54 · Перенос и новое локальное разрешение

[3037a3c](https://github.com/openpass1/custos/commit/3037a3cccf465c4ae15278bb28e9d144d34ea846) · PR №187. Мастер публичного шаблона и обычный экспорт объясняют [повторную настройку](portable-templates.ru.md#как-заново-настроить-helper-2-на-другом-компьютере). Служба уже блокировала перенос. При прямом создании файла тест воспроизвёл вызов поставщика секретов до отказа. Теперь задача и помеченный SSH-ключ отклоняются при создании, сериализации и чтении.

Метод `TaskExportTests.Helper_permissions_and_keys_are_refused_even_when_exporting_directly` до правки упал, после правки прошёл (1/1). Создана синтетическая проверка двух исполнителей с новым ключом, ID, разрешением и независимым отзывом. Дальше прогнать все тесты переноса, диалоги Desktop и проверки публикации на обоих дисках.

## 31.12.2026 09:58 · Отчёты и повтор после сбоя

[155063b](https://github.com/openpass1/custos/commit/155063b42e27d2e0730750d02cf02ff5d6a668fc) · [PR №187](https://github.com/openpass1/custos/pull/187). В отдельной MariaDB 10.11.19 с PHP 8.4.28 прошли `php -l tests/Integration/WorkspaceTest.php` и `php vendor/bin/phpunit --do-not-cache-result --fail-on-skipped --filter testHelperPartialPublication tests/Integration/WorkspaceTest.php` (1 тест, 78 утверждений). Проверены подпись синтетических отчётов о пяти запусках, статус в БД и HTML, скрытие деталей и сохранение последней успешной даты до повтора. Сквозная доставка от службы на другом компьютере остаётся для натурного испытания.

Для переноса 3037a3c в отдельной сборке проверены 152 теста без пропусков (`Custos.Core.Tests.dll -failSkips` с классами TaskExport, TemplateAuthor, TemplateDocument, HelperWorkspace, SnapshotConfig и WorkspaceDatabaseConfig), в Desktop.Shots с `CUSTOS_SHOTS_ONLY=template`, `export` и `connection` все флаги положительные. Далее завершить повторную проверку публикации на двух дисках и реальной нехватки места. [CI ветки](https://github.com/openpass1/custos/actions?query=branch%3Acodex%2Fhelper2-o4-acceptance).

## 31.12.2026 09:59 · История на каждом носителе

[d3b0eff](https://github.com/openpass1/custos/commit/d3b0eff986824b8b6329dc2e7ef16426ce6af780) · [PR №187](https://github.com/openpass1/custos/pull/187). До правки воспроизведены четыре ложных успеха при расхождении второго носителя и четыре неверных допуска при смене имени, порядка или типа БД. Служба проверяет последнюю локальную запись на каждом активном носителе. Повторное согласование не разрешает незаметно пропустить пустой диск.

Сборка b85c3e4 с тремя файлами правки, без анализаторов. В Docker без сети с `--tmpfs /lab:rw,noexec,nosuid,nodev,size=8m,mode=0700` и `CUSTOS_HELPER_VOLUME_LAB=/lab` прошли 78 из 78 проверок `dotnet Custos.Core.Tests.dll -failSkips` с классами SnapshotSessionTests, SnapshotReviewTests, SnapshotConfigTests. Включены оба реальных ENOSPC, обрыв, перезапуск, частичная публикация, повтор и восстановление прежней версии. После уточнения счётчика в отчёте повторены 2/2 проверки Transfer_lost. [Дальнейшая проверка в Linux](https://github.com/openpass1/custos/actions/workflows/linux.yml). Следующий этап — ручной просмотр, защита последних версий и подтверждение удаления.

## 31.12.2026 10:02 · Ручное хранение копий

[Служба 0541c08](https://github.com/openpass1/custos/commit/0541c08609db090a67269f203444c2529cf35e12) и [интерфейс 19e128f](https://github.com/openpass1/custos/commit/19e128fb0499d71270359aeffed7e1c861599ed6) · [PR №187](https://github.com/openpass1/custos/pull/187). У задания остаётся None, число задаётся только для ручного просмотра. Служба удерживает проверенные файлы до удаления одного ZIP по дескриптору на несъёмном NTFS. Другие платформы ограничены просмотром. Независимое ревью помогло устранить обратный порядок блокировок. После повторной проверки кода блокирующих замечаний нет. Время на подтверждение вместе с повторным чтением ограничено пятью минутами.

Воспроизведено сохранение пометки кандидата после ошибки чтения другого ZIP. Теперь выбор блокируется целиком. Исправлен вызов ExtractManifest в тесте по сигналу xUnit1051. Собран Core.Tests Release без анализаторов. Повтор с анализаторами и тесты скомпонованной версии в работе. На Linux с Avalonia.Headless прошли `Custos.Desktop.Shots` с `CUSTOS_SHOTS_ONLY=connection` и полный `Custos.Mac.Shots` с имитацией ответов службы. После добавления снимка режима просмотра повторён Desktop. Далее проверить 22 сценария координатора и операции с дескриптором на одноразовых файлах [Windows](https://github.com/openpass1/custos/actions/workflows/build.yml) и сверить все платформы на одной ревизии.

## 31.12.2026 10:03 · Программа испытаний и общая проверка

[18bca40](https://github.com/openpass1/custos/commit/18bca407036963487d698772cb80db7d0b8799b6) · [PR №187](https://github.com/openpass1/custos/pull/187). Обновлены О4, К2 и инструкции по установке, переносу, согласованию, хранению и восстановлению. Сверены названия команд, ссылки и `git diff --check`. Обе архитектуры в [QEMU на промежуточной 960a516](https://github.com/openpass1/custos/actions/runs/52917890298) прошли. Это отдельное испытание виртуальных машин.

Далее сверить `gh pr checks 187`, `gh run view <номер> --json jobs` и логи по SHA этой записи. Точную ревизию, результаты [всех проверок](https://github.com/openpass1/custos/pull/187/checks), пропуски и продолжение сохранять в [описании PR](https://github.com/openpass1/custos/pull/187), чтобы новая запись журнала не сменила проверенный SHA. Следующий шаг при успешном CI — [испытание на отдельных машинах](helper-2.ru.md#испытание-о4-на-отдельных-машинах). Допуска к выпуску нет.

## 31.12.2026 10:21 · Повторяемое переполнение LVM

[6c49bab](https://github.com/openpass1/custos/commit/6c49babcc7c4e460174f5db5a19a0a31cdb2177a) · [PR №187](https://github.com/openpass1/custos/pull/187). В `pull_request` GitHub проверял объединение 39b221a с 43c6b71. Сверены `gh pr checks 187`, шаги и журналы. Пройдены четыре стенда [MySQL и MariaDB](https://github.com/openpass1/custos/actions/runs/52920414637) на x64 и ARM64, каждый с четырьмя чистыми восстановлениями. [Bash](https://github.com/openpass1/custos/actions/runs/52920414473) совместим. На [Windows](https://github.com/openpass1/custos/actions/runs/52920414541/job/163838886076) 47/47 проверок хранения и разрешений, включая 22 проверки координатора с NTFS, затем изоляция до и после обновления LocalSystem 0.5.445 → 0.5.445.1. Обе матрицы [Панели](https://github.com/openpass1/custos/actions/runs/52920414485) прошли по 360 тестов.

Локально `dotnet build -c Release` с анализаторами для Core.Tests и Linux.Tests прошли после восстановления зависимостей `dotnet restore --locked-mode`. Из 240 целевых проверок выполнены 213, пропущены 25 Windows и две tmpfs. В отдельном Docker с tmpfs 8 МиБ прошли 204/204, включая обе ENOSPC. Отдельно по 9/9 WorkspaceHelperTests и WorkspaceHelperServiceTests от обычного пользователя и администратора с PHP. Через временный тестовый адаптер сверены данные фактических `RunReports.Start` и `RunReports.FinishHelper` с PHP 8.4.28 и MariaDB 10.11.19. Дважды пройдено 12 тестов и 1587 утверждений PHPUnit. Во всех 39 запусках последняя успешная дата совпала в SQLite и Панели. Четыре частичных публикации остались ошибками. Без сетевого транспорта и браузера.

[3106ef3](https://github.com/openpass1/custos/commit/3106ef3211f1ed9069d6ccd4dc4fc9ba64dc6214). [Linux ARM64](https://github.com/openpass1/custos/actions/runs/52920414416/job/163838885739) прошёл миграцию PostgreSQL и обновление systemd 0.7.0 → 0.7.297. На следующей проверке тест переполнения LVM завершился до вызова confirmLayout. Первичное исключение в старом тесте не выводилось. По примеру d7dff3d оба пути, Helper и служба, теперь перезаписывают 32 МиБ сохранённых блоков при резерве 24 МиБ. Обязательны конкретная причина InvalidSnapshot и отсутствие монтирования, временного каталога, лишних томов и архива. Изменены только тесты. Сборка `dotnet build tests/Custos.Linux.Tests -c Release --no-restore` прошла без ошибок и предупреждений. Локально нет loop-control и mapper/control. Далее устранить отказ загрузки образа на [стенде восстановления](https://github.com/openpass1/custos/actions/runs/52920414421/job/163838886102) и повторить CI на новой общей ревизии без параллельного запуска тех же задач.

## 31.12.2026 10:22 · Восстановление тестового приложения

[8dffe8c](https://github.com/openpass1/custos/commit/8dffe8ccba858f6d97a508aaedcb5b9b257ec801) · [PR №187](https://github.com/openpass1/custos/pull/187). В `application-restore.yml` не запускался тест переноса HedgeDoc. Для прежнего индекса 32f8b20b реестр ответил manifest unknown, что независимо повторено через `docker buildx imagetools inspect`. Обновлена одна ссылка в `client/tools/profile-lab/hedgedoc.sh`. Версия стенда 1.12.3 прежняя. SHA-256 индекса f25066ac совпал с `--raw | sha256sum`, для загруженного amd64 без запуска приложения сверена версия в package.json. Прошли `bash -n` и ShellCheck. Клиент и Панель в этой правке не менялись.

На 6c49bab обе архитектуры в [QEMU](https://github.com/openpass1/custos/actions/runs/52920414443) дошли до RECOVERED и PASSED. Это промежуточный результат. Дождаться завершения [текущих проверок](https://github.com/openpass1/custos/actions?query=branch%3Acodex%2Fhelper2-o4-acceptance), затем одной отправкой запустить общий CI. Перезапуск прежней ревизии без исправления недоступного образа не устранит ошибку.

## 31.12.2026 10:31 · Контрольная ревизия после правок стендов

[7b65801](https://github.com/openpass1/custos/commit/7b65801881a6c300062ef87f5ba0991bc39181b2) · [PR №187](https://github.com/openpass1/custos/pull/187). Перед повторной проверкой ветка синхронизирована с [origin/main f2e44e5](https://github.com/openpass1/custos/commit/f2e44e5b53470933c0caa3797bd3c0d6e7d97488). Исходная база работ b85c3e4. В main обновились версии GitHub Actions и зависимость Legacy. Проверены `git diff --stat origin/main HEAD`, перечни файлов до и после синхронизации, `git -c core.whitespace=cr-at-eol diff --check origin/main HEAD`. Состав правок О4 не изменился. Обновление тестового образа совпадает с PR №190. Чужие ветки не менялись.

На 6c49bab [Linux x64](https://github.com/openpass1/custos/actions/runs/52920414416/job/163838886081) и [macOS Intel и ARM64](https://github.com/openpass1/custos/actions/runs/52920414435) подтвердили сохранение идентичности и изоляцию обработчика старой и новой установки. Не засчитываем промежуточный CI за новую ревизию. После завершения старых задач общая проверка запущена отправкой этой записи. Итоговый SHA, время, результаты, ссылки на каждый стенд и следующее действие сохранить в [описании PR](https://github.com/openpass1/custos/pull/187). Проверить точно эту ревизию через `gh pr checks 187`, `gh run list --branch codex/helper2-o4-acceptance` и логи Linux, Windows, macOS, PostgreSQL, MariaDB, MySQL и QEMU.

## 31.12.2026 11:18 · Сверка перед объединением с main

В [№187](https://github.com/openpass1/custos/pull/187) добавлены обновления клиентских библиотек и стендов из [9e484e7](https://github.com/openpass1/custos/commit/9e484e7ddc908e1861e28e2cc8f739decca4d95d). Уже собранный черновик Legacy 1.1.5 остаётся на своей ревизии.

- [a9506b5](https://github.com/openpass1/custos/commit/a9506b5abb34d0208f3a9fb6ba2fee896a52dc55) блокирует ручной выбор при обнаружении части 7z, манифеста в корне или архива без даты. До исправления три проверки из семи воспроизводили пропуск, после исправления прошли все семь. Позднее появление соседних файлов проверяется в Windows на временном каталоге NTFS.
- [5e67a3f](https://github.com/openpass1/custos/commit/5e67a3fd92fe3fbf885d9300097c20a143b79ad7) проверяет, что после отказа по занятости службы требуется новый просмотр.
- [7606637](https://github.com/openpass1/custos/commit/76066376132f1d821df53702a478fbc0328e2651) разделяет по времени восстановление и ручную очистку с момента выбора копии до завершения работы с архивом. Временная служба на Linux воспроизвела пересечение до правки. После правки проверены отказ и освобождение ресурса. Обе сборки службы Windows прошли локально без предупреждений.

Проверки GitHub для обновлённого PR дополняют испытания на временных данных. Пилот с двумя физическими носителями остаётся отдельным этапом.
