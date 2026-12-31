# CUSTOS

Резервное копирование для Windows, macOS и Linux. Панель управления CUSTOS размещается на вашем сервере.

[English version](README.md)

[![Выпуски клиента](https://img.shields.io/github/v/release/openpass1/custos?filter=client-v*&label=Client%20releases)](https://github.com/openpass1/custos/releases)
[![Версия CUSTOS Monitor](https://img.shields.io/github/v/release/openpass1/custos?filter=server-v*&label=Monitor)](https://github.com/openpass1/custos/releases)
[![Client build](https://github.com/openpass1/custos/actions/workflows/build.yml/badge.svg)](https://github.com/openpass1/custos/actions/workflows/build.yml)
[![Server](https://github.com/openpass1/custos/actions/workflows/server.yml/badge.svg)](https://github.com/openpass1/custos/actions/workflows/server.yml)
[![Лицензия: GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-blue)](LICENSE)

> **CUSTOS 2.0 в разработке.** Некоторые возможности этой ветки ещё недоступны в стабильных выпусках.
> Выберите свою платформу в [таблице стабильных выпусков](#что-установить)
> и откройте инструкцию рядом с номером версии.
> Тестовые пакеты 1.99.x предназначены только для изолированных стендов.

Агенты делают резервные копии на каждой машине. В панели можно менять расписания, запускать задания
и разбирать ошибки на подключённых машинах. Панель предупреждает о проблемах. На Windows, macOS и в Linux Desktop
задания можно настроить и локально. Для Linux-сервера без графического интерфейса задания настраивают в панели.

## Куда сохранять резервные копии

- **Папки и диски** — локальные папки, USB-диски и сетевые папки SMB, в том числе на NAS.
- **Файловые серверы** — SFTP, FTP, FTPS и WebDAV. См. [настройку серверных назначений](client/README.ru.md#копии-на-серверах-sftp-ftp-webdav-s3).
- **Объектные хранилища** — Amazon S3 и совместимые сервисы, например MinIO. В бакетах с поддержкой
  [Object Lock](client/README.ru.md#s3-права-ключа-и-защита-от-удаления-object-lock) можно защитить копии от удаления.
- **[Облачные диски](client/README.ru.md#облачные-диски-google-drive-яндекс-диск-dropbox)** — Google Диск, Яндекс Диск
  и Dropbox для ZIP-архивов или копий без сжатия. Аккаунт можно подключить в основном клиенте для Windows,
  на [macOS](client/README.ru.md#macos) и в [Linux Desktop](client/linux/desktop/README.ru.md#подключение-облачного-диска).
  На Linux-сервере без графического интерфейса можно подключить аккаунт из терминала. В 2.0 владелец Панели
  может также начать вход в Яндекс Диск и Dropbox [после локального разрешения](docs/panel-cloud.ru.md).
  Первый вход в Google Диск выполняется через Desktop или командную строку.

За один запуск задание может сохранить копии в несколько хранилищ.

## Что установить

| Компонент | Где работает | Стабильный выпуск и инструкция | Документация ветки 2.0 |
|---|---|---|---|
| Агент для Windows | Windows 10 и 11, Windows Server 2019, 2022 и 2025 (x64) | <!-- release:windows-x64 -->[1.7.5](https://github.com/openpass1/custos/releases/tag/client-v1.7.5) · [Инструкция](https://github.com/openpass1/custos/blob/client-v1.7.5/client/README.ru.md#windows)<!-- /release --> · `CUSTOS-Setup-<версия>.exe` | [Windows](client/README.ru.md#windows) |
| Windows Legacy | Windows 7 SP1 и 8.1 (32-битная сборка) | <!-- release:windows-legacy -->[1.1.5](https://github.com/openpass1/custos/releases/tag/client-legacy-v1.1.5) · [Инструкция](https://github.com/openpass1/custos/blob/client-legacy-v1.1.5/client/README.ru.md#версия-для-windows-7-и-81)<!-- /release --> · `CUSTOS-Legacy-Setup-<версия>.exe` | [Версия для старых Windows](client/README.ru.md#версия-для-windows-7-и-81) |
| Агент для macOS | macOS 15+ (Apple silicon или Intel) | <!-- release:macos-universal -->[1.7.4](https://github.com/openpass1/custos/releases/tag/client-v1.7.4) · [Инструкция](https://github.com/openpass1/custos/blob/client-v1.7.4/client/README.ru.md#macos)<!-- /release --> · `Custos-<версия>.pkg` | [macOS](client/README.ru.md#macos) |
| Linux Desktop | Ubuntu 22.04+, Debian 12+, Linux Mint 22, Fedora 44/45 или Rocky Linux 9. Архитектуры указаны в инструкции. | <!-- release:linux-desktop -->[1.7.4](https://github.com/openpass1/custos/releases/tag/client-v1.7.4) · [Инструкция](https://github.com/openpass1/custos/blob/client-v1.7.4/client/linux/desktop/README.ru.md)<!-- /release --> · `.deb` / `.rpm` | [Рабочий стол Linux](client/linux/desktop/README.ru.md) |
| Агент для Linux-серверов | Ubuntu 22.04+, Debian 12+ и совместимые Linux-серверы с systemd (x64 или ARM64) | <!-- release:linux-headless -->[1.7.4](https://github.com/openpass1/custos/releases/tag/client-v1.7.4) · [Инструкция](https://github.com/openpass1/custos/blob/client-v1.7.4/client/README.ru.md#custos-для-linux)<!-- /release --> · `custos-linux-x64.tar.gz` или `custos-linux-arm64.tar.gz` | [Агент Linux](client/README.ru.md#custos-для-linux) |
| CUSTOS Monitor для Linux | nginx, PHP 8.3+, MariaDB 10.11+ или MySQL 8.0+ | <!-- release:monitor-linux -->[2.0.2](https://github.com/openpass1/custos/releases/tag/server-v2.0.2) · [Инструкция](https://github.com/openpass1/custos/blob/server-v2.0.2/server/INSTALL.md)<!-- /release --> · `custos-server-<версия>.zip` | [Установка и обновление](server/INSTALL.md) |
| CUSTOS Monitor для Windows | Windows 10 и 11 (x64) | <!-- release:monitor-windows -->[2.0.2](https://github.com/openpass1/custos/releases/tag/server-v2.0.2) · [Инструкция](https://github.com/openpass1/custos/blob/server-v2.0.2/packaging/windows-monitor/README.md#установка)<!-- /release --> · `CUSTOS-Monitor-Setup-<версия>-x64.exe` | [Офлайн-установщик](packaging/windows-monitor/README.md#установка) |

Стандартные клиенты поставляются с .NET 11. Для этих клиентов на x64 нужен процессор уровня **x86-64-v2** с поддержкой
SSE4.2 и POPCNT. Для старого компьютера с Windows можно выбрать отдельный установщик Windows Legacy.

В разделе **Assets** выберите установщик или архив для своей платформы. У Windows, macOS и Linux общая нумерация
клиентских выпусков. В каждый выпуск входят пакеты тех платформ, для которых он собран. Все опубликованные версии
доступны на странице [Releases](https://github.com/openpass1/custos/releases).

ZIP-пакеты, например `custos-linux-<версия>.zip`, загружаются в раздел **«Обновления»** панели. Чтобы панель
проверяла и предварительные выпуски, выберите **предварительный** канал.

Скрипт [custos-helper](helper/README.md) позволяет агенту CUSTOS читать файлы и дампы баз на Linux-сервере по SSH.

## Быстрый старт

«Панель управления CUSTOS» — новое название CUSTOS Monitor в версии 2.0. В клиентах 1.x вместо раздела
**«Панель управления»** откройте **«Сервер мониторинга»**.

- **Windows.** Запустите установщик и [настройте первое задание](client/README.ru.md#windows). Чтобы подключиться к
  панели, скопируйте строку подключения со страницы **«Подключение»** и вставьте в программе в разделе
  **«Настройки» → «Все настройки…» → «Панель управления»**. Подтвердите машину в разделе **«Машины»**.
- **Windows legacy и macOS.** Системные требования и шаги установки описаны в инструкциях из таблицы.
- **Linux Desktop.** [Установите `.deb` или `.rpm`](client/linux/desktop/README.ru.md#скачивание-и-установка).
  Пакет установит службу и графическое окно. Откройте **CUSTOS** из меню приложений и создайте задание. Для подключения
  к панели откройте **«Настройки» → «Все настройки…» → «Панель управления»**.
- **Linux-сервер.** В панели сохраните пакет `custos-linux-<версия>.zip` в
  **«Обновлениях»**, скопируйте команду для Linux со страницы **«Подключение»**, запустите её на Linux-машине и
  подтвердите машину в разделе **«Машины»**. [Установка Linux-агента и команды](client/README.ru.md#custos-для-linux)
- **Панель управления на Linux.** Следуйте инструкции для [CloudPanel](server/INSTALL.md) или [Debian и Ubuntu без панели](server/INSTALL.md#debian-и-ubuntu-одной-командой).
  В разделе [«Обновление»](server/INSTALL.md#обновление) описаны обновление через сайт и установка пакета без интернета.
- **Панель управления на Windows.** Запустите [офлайн-установщик](packaging/windows-monitor/README.md#установка). В нём уже
  есть веб-сервер и база данных.

<img src="docs/screenshots/ru/client-main-window.png" alt="CUSTOS для Windows: главное окно со списком заданий и карточкой выбранного задания">

<img src="docs/screenshots/ru/site-dashboard.png" alt="Панель управления CUSTOS в тёмной теме с меню управления, ходом копирования и результатами за 30 дней">

Графические клиенты показывают объём файлов источников с учётом фильтров, оценивают расход памяти для сжатия 7-Zip
и позволяют копировать несколько записей журнала или весь журнал запуска. [Настройки заданий и журналы](client/README.ru.md#настройки-заданий-и-журналы)

## CUSTOS для Windows

- Полные, инкрементальные, дифференциальные копии и зеркало (точное или безопасное, где удалённые файлы хранятся
  ещё какое-то время). Расписание по дням, неделям, месяцам или по таймеру; запуск, пропущенный из-за выключенного
  компьютера, выполняется после включения.
- Пишет сразу в место назначения без временной копии на локальном диске. Находит USB-диски по метке тома.
- Архивы 7z и ZIP с шифрованием AES-256, тома 7z, проверка новых и хранящихся копий.
- Хранение по количеству, по возрасту или по схеме «дед-отец-сын» (GFS). Набор удаляется только целиком, никогда
  после неудачного запуска, а последняя удачная полная копия остаётся всегда.
- Открытые файлы через VSS, права NTFS, низкий приоритет, чтобы на компьютере можно было работать во время копии.
- Дампы баз данных: MySQL, MariaDB и PostgreSQL, в том числе в OSPanel.
- Linux-серверы: файлы и дампы баз забираются по SSH через скрипт только для чтения
  [custos-helper](helper/README.md).
- Восстановление на дату, перенос заданий на другой компьютер (экспорт в файл и импорт, пароли по желанию в
  зашифрованном виде), импорт заданий из Cobian Backup 11.
- Пароль программы и урезанный интерфейс для пользователей, которые не администраторы (только состояние или скрыт);
  действия сразу над несколькими заданиями.
- Русский и английский язык, светлая и тёмная тема.

<a id="custos-monitor"></a>

## Панель управления CUSTOS

- Замечает не только упавшие копии, но и те, что вообще не случились: задание отключили, служба зависла, компьютер
  был выключен.
- Сводка с ходом выполнения в реальном времени, карта результатов за 30 дней, история запусков с журналами, место в
  хранилищах с прогнозом.
- **Оптимизация** показывает фактические запуски на общих хранилищах и прогноз на 90 дней. В ней можно увидеть
  пересечения, сравнить длительность, посмотреть результаты проверок копий, подобрать время старта и вернуть расписание из истории.
- **Настенный экран** показывает проблемы и состояние машин на отдельном дисплее или телевизоре. Данные обновляются
  каждые 30 секунд. [Как открыть настенный экран](server/INSTALL.md#настенный-экран)
- Уведомления в Telegram и на почту, шаблон для Zabbix.
- Удалённое управление: запуск и остановка заданий, их редактирование, шаблоны для групп компьютеров, обновление
  программы и 7-Zip.
- Хранение установщиков графических клиентов в панели. Их можно скачать из раздела **«Подключение»** в сети без
  доступа к GitHub.
- Компьютер подтверждается на сайте по отпечатку ключа; каждый запрос и ответ подписаны.
- Поиск машин и заданий; русский и английский язык, светлая и тёмная тема, работает на телефоне.

## Документация

| Документ | Что в нём |
|---|---|
| Руководства агентов | [Windows](client/README.ru.md#windows), [legacy](client/README.ru.md#версия-для-windows-7-и-81), [macOS](client/README.ru.md#macos), [Рабочий стол Linux](client/linux/desktop/README.ru.md), [Linux-сервер](client/README.ru.md#custos-для-linux). Резервное копирование, места хранения, обновления, перенос заданий и разработка. |
| Установка панели и работа с ней | [Установка на Linux](server/INSTALL.md), [установка на Windows](packaging/windows-monitor/README.md#установка), [«Оптимизация»](server/INSTALL.md#нагрузка-на-общее-хранилище), уведомления и обновление сайта |
| [Восстановление и перенос панели](server/RECOVERY.md) | Восстановление базы, настроек, ключей и связи с агентами |
| [Как выпустить CUSTOS](docs/RELEASING.ru.md) | Сборка и публикация Windows, macOS, Linux, Legacy и панели управления |
| [server/README.md](server/README.md) | Устройство сайта, тесты, имитатор агента (на английском) |
| [helper/README.md](helper/README.md) | Как забирать данные через custos-helper по SSH |
| [docs/](docs/) | Технические задания и [протокол](docs/protocol.md) между программой и сайтом |

## Проверка скачанного файла

В каждом выпуске есть `SHA256SUMS.txt`. В Windows сравните его с тем, что выведет
`certutil -hashfile CUSTOS-Setup-<версия>.exe SHA256`; в Linux выполните `sha256sum -c --ignore-missing SHA256SUMS.txt` в папке с
файлами. Файлы для Windows пока не подписаны цифровой подписью: проект подал заявку на бесплатную подпись от
SignPath Foundation, см. [политику подписи кода](CODE_SIGNING.md#по-русски).

## Конфиденциальность

У CUSTOS нет телеметрии, авторам она ничего не отправляет. Единственное соединение, которое вы не настраиваете сами, —
ежедневный вопрос к GitHub о новой версии, и его можно выключить: [PRIVACY.md](PRIVACY.md#по-русски).

## Ошибки, идеи и безопасность

Ошибки и предложения: [Issues](https://github.com/openpass1/custos/issues), по-русски или по-английски. Об уязвимостях
пишите не публично, как описано в [SECURITY.md](SECURITY.md).

## Поддержать проект

CUSTOS бесплатна. Если она вам полезна, можно поддержать её развитие переводом в криптовалюте: кошельки,
их сети и QR-коды — в [DONATE.md](DONATE.md).

## Лицензия

CUSTOS — свободная программа под лицензией [GNU General Public License v3.0](LICENSE). В комплекте есть сторонние
компоненты под своими лицензиями: [client/THIRD-PARTY-NOTICES.txt](client/THIRD-PARTY-NOTICES.txt),
[server/THIRD-PARTY-NOTICES.txt](server/THIRD-PARTY-NOTICES.txt). 7-Zip (`7z.dll`) распространяется по лицензии GNU LGPL.

CUSTOS поставляется **без каких-либо гарантий** в той мере, в какой это допускает закон: программа даётся «как есть», и
её авторы не отвечают за ущерб от её использования, в том числе за потерю данных (разделы 15 и 16 лицензии). Время от
времени проверяйте копии, восстанавливая их.
