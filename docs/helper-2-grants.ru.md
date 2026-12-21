# Как перенести права приложения при переходе с Bash на Helper 2

[English](helper-2-grants.md)

**До отключения задания Bash** восстановите новую копию на отдельном экземпляре СУБД и войдите от имени приложения.
Успешный импорт под администратором ещё не подтверждает, что приложение прочитает свои данные.

В [копии Bash](CUSTOS-remote-pull.md) рядом с дампами может быть `db/<СУБД>/_users.sql`.
Этот файл охватывает весь сервер или кластер, в том числе учётные записи других приложений.
Он может содержать хеши паролей. Ограничьте доступ к старым копиям и не исполняйте этот файл целиком.
[Helper 2](helper-2.ru.md) выгружает выбранные базы без отдельного экспорта учётных записей.
Разрешение на получение копии по SSH не предоставляет прав приложению в СУБД.

## Что сохранить отдельно

1. Сверьте с владельцем приложения базы, схемы, учётные записи, разрешённые узлы подключения, роли и владельцев объектов.
   Запишите способ входа, необходимые операции и хотя бы одну операцию, которую сервер должен запретить.
2. Подготовьте два проверенных набора команд. До импорта создайте необходимые роли и владельцев.
   После импорта назначьте права на созданные объекты. Исключите системные учётные записи, лишние права и возможность выдавать права другим.
3. Сохраните команды, версию СУБД и дату сверки в защищённом хранилище вне папок источника.
   Привяжите их к нужной версии приложения и копии. При изменении прав повторите сверку.
   Пароли и ключи выдавайте отдельно через хранилище секретов. Не включайте их в SQL, задание или журнал.
4. Восстановите набор в пустую папку. По `README.txt` найдите нужный файл в `db/<СУБД>/`.
   Рассматривайте SQL как исполняемый код. Проверьте команды клиента, процедуры, триггеры и внешние обращения.
   Для каждого испытания используйте свежий изолированный экземпляр без рабочих подключений и заданий по расписанию.
   При первой ошибке остановите импорт и после исправления начните с чистого экземпляра.

## MariaDB 10.11

В примере локальное приложение работает от отдельного пользователя Linux `shopapp` и читает и пополняет таблицу `shop.orders`.
На источнике администратор проверяет прямые права на таблицы без выгрузки данных для входа.

```sql
SELECT TABLE_SCHEMA, TABLE_NAME, PRIVILEGE_TYPE, IS_GRANTABLE
FROM information_schema.TABLE_PRIVILEGES
WHERE GRANTEE = CONCAT(QUOTE('shopapp'), '@', QUOTE('localhost'))
ORDER BY TABLE_SCHEMA, TABLE_NAME, PRIVILEGE_TYPE;
```

Для примера нужны две строки для `shop.orders`, с правами `INSERT` и `SELECT` и значением `NO` в последнем столбце.
Этот запрос не показывает права через роли, права на сервер, базу, столбцы и процедуры. Сверьте их отдельно.
Просмотрите определения объектов с `DEFINER`, включая представления и события. Заранее согласуйте нужных владельцев.
Не подставляйте `root` при отсутствии владельца.

На чистом сервере создайте базу с исходной кодировкой и параметрами сравнения.
Импортируйте проверенный дамп через локальный сокет под временной учётной записью для восстановления.
Для дампа двух тестовых таблиц достаточно следующих прав только на пустую базу. Администратор выдаёт их
отдельному пользователю Linux `shoprestore`. Для других объектов согласуйте права по содержимому дампа.
В примере на тестовой машине уже есть оба пользователя Linux и доступен модуль `unix_socket`.
Если `CREATE USER` завершится ошибкой, остановитесь. Не изменяйте и не удаляйте уже существующие записи.

```sql
CREATE USER 'shoprestore'@'localhost' IDENTIFIED VIA unix_socket;
GRANT CREATE, DROP, ALTER, INSERT, SELECT, LOCK TABLES ON shop.* TO 'shoprestore'@'localhost';
```

Из папки восстановления на тестовом сервере укажите путь к сокету этого экземпляра и выполните импорт от имени `shoprestore`.

```sh
test_socket=/run/mysqld/mysqld.sock
mariadb --no-defaults --protocol=SOCKET --socket="$test_socket" --user=shoprestore shop < db/mariadb/shop.sql
```

После импорта администратор удаляет созданную для этого испытания запись СУБД и создаёт пользователя для приложения.

```sql
DROP USER 'shoprestore'@'localhost';
CREATE USER 'shopapp'@'localhost' IDENTIFIED VIA unix_socket;
```

Откройте сеанс `mariadb --no-defaults --protocol=SOCKET --socket=/run/mysqld/mysqld.sock --user=shopapp`
от имени пользователя Linux `shopapp`. Укажите тот же тестовый сокет.
Проверьте `SELECT CURRENT_USER();` и ожидайте `shopapp@localhost`.
До выдачи прав `SELECT * FROM shop.orders;` должен завершиться ошибкой доступа к таблице 1142.
Теперь администратор применяет сохранённое правило.

```sql
GRANT SELECT, INSERT ON shop.orders TO 'shopapp'@'localhost';
```

Повторите вход от имени приложения. В тестовой таблице InnoDB проверьте известную исходную строку и вставку свободного номера.

```sql
SELECT id, label FROM shop.orders WHERE id = 1;
START TRANSACTION;
INSERT INTO shop.orders VALUES (2, 'restored');
ROLLBACK;
```

Отдельно проверьте каждый запрет. Для `DELETE FROM shop.orders WHERE 1 = 0;` и `SELECT * FROM shop.private_notes;`
ожидается ошибка 1142. Заранее проверьте наличие обеих таблиц от имени администратора.
Ошибка входа или отсутствие объекта не подтверждают правильность прав.

## MySQL

В MySQL учётная запись тоже включает узел подключения. Сверьте его, способ аутентификации, требования TLS,
прямые права, роли и роли по умолчанию. Создайте учётную запись средствами целевой версии MySQL.
Синтаксис MariaDB `IDENTIFIED VIA unix_socket` для неё не подходит.
После импорта примените только одобренные права и повторите разрешённые и запрещённые операции через фактический способ входа приложения.
Не импортируйте системную базу `mysql`. Старый файл Bash может содержать `SHOW CREATE USER` и `SHOW GRANTS` в виде исполняемых команд.

## PostgreSQL

Файл Bash `_users.sql` может содержать роли и табличные пространства всего кластера из `pg_dumpall --globals-only`.
Обычный дамп Bash сохраняет владельцев и права на объекты. Helper 2 вызывает `pg_dump --no-owner --no-acl`.
Поэтому для новой копии отдельно восстановите и владельцев, и права на объекты.

В примере роль `custos_owner` владеет таблицей `public.inventory`, роль `custos_read` может её читать,
а `custos_user` входит в эту роль. В PostgreSQL 16 получите перечень прав в каждой выбранной базе от имени `custos_user`.

```sql
SELECT rolname, rolcanlogin, rolsuper, rolcreatedb, rolcreaterole, rolinherit, rolreplication, rolbypassrls
FROM pg_roles WHERE rolname IN ('custos_owner','custos_read','custos_user') ORDER BY rolname;
SELECT roleid::regrole, member::regrole, admin_option, inherit_option, set_option
FROM pg_auth_members WHERE member = 'custos_user'::regrole ORDER BY 1;
SELECT c.relowner::regrole, a.grantee::regrole, a.privilege_type, a.is_grantable
FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) a
WHERE c.oid = 'public.inventory'::regclass AND a.grantee <> c.relowner ORDER BY 2, 3;
```

Последний запрос показывает явные права других ролей на одну таблицу. Если строк нет, проверьте владельца через
`SELECT relowner::regrole FROM pg_class WHERE oid = 'public.inventory'::regclass;`.
Согласуйте также права `PUBLIC`, `CONNECT` к базе, `USAGE` на схемы, доступ к последовательностям и функциям,
политики строк и права по умолчанию для будущих объектов.

До импорта любого из двух дампов администратор создаёт проверенные роли на чистом кластере.
Настройте вход `custos_user` отдельно.

```sql
CREATE ROLE custos_owner NOLOGIN;
CREATE ROLE custos_read NOLOGIN;
CREATE ROLE custos_user LOGIN;
GRANT custos_read TO custos_user;
```

Импортируйте проверенный дамп в пустую базу под учётной записью с правами на восстановление.
Укажите каталог сокета и порт тестового кластера, имя своей базы и путь по `README.txt`.

```sh
psql -X -w -v ON_ERROR_STOP=1 -h /run/postgresql -p 55294 -d shop < db/postgresql/shop.sql
```

Для копии Helper 2 восстановите владельца и разрешение. Для копии Bash сверьте назначения, которые сделал сам дамп.

```sql
ALTER TABLE public.inventory OWNER TO custos_owner;
GRANT SELECT ON TABLE public.inventory TO custos_read;
```

В отдельном сеансе `custos_user` проверьте `SELECT current_user;` и результат `SELECT label FROM public.inventory;`.
Команда `UPDATE public.inventory SET label = 'denied' WHERE false;` должна завершиться отказом в доступе к таблице (SQLSTATE `42501`).
Сравните результаты запросов о правах до и после переноса. [Проверка PostgreSQL по SSH](../client/tests/Custos.Linux.Tests/HelperSshLabTests.Migration.cs)
использует два отдельных кластера для восстановления и переключает сеанс на роль приложения через `SET SESSION AUTHORIZATION`.
Работу способа входа вашего приложения проверьте отдельно.

## Повторить проверку MariaDB

Из корня репозитория запустите `bash helper/tests/mariadb-grants.sh`. Нужны Docker и локальный образ `mariadb:10.11`.
[Тест](../helper/tests/mariadb-grants.sh) работает без сети и подключённых папок хоста.
Он создаёт источник и два чистых каталога данных с отдельными системными таблицами.
Внутри контейнера импорт выполняет `backup`, роль приложения выполняет `www-data`.
Проверяются два импорта, один из реального `db-dump` Bash, второй из `mariadb-dump`
с [параметрами Helper 2](../client/src/Custos.Helper/SnapshotDatabases.Tools.cs).
Ожидайте `PASS bash` и `PASS v2-options`. Этот тест не запускает сеанс SSH, Helper 2, снимок файлов или MySQL.

## Проверка прав в MySQL 8.0 и MariaDB 10.11

До выдачи прав приложение должно войти в СУБД и получить ошибку `1142` при чтении таблицы.
В [GitHub Actions](../.github/workflows/workspace-database.yml) сценарий [ci-helper-grants.sh](../client/tools/ci-helper-grants.sh)
проверяет вход от имени пользователя Linux `www-data` через `auth_socket` в MySQL и `unix_socket` в MariaDB.

Сценарий получает первый дамп командой `db-dump` старого помощника Bash и меняет исходные данные.
Для второго дампа [тест Helper 2](../client/tests/Custos.Linux.Tests/HelperGrantLabTests.cs) вызывает `SnapshotDatabases.ExportAsync`.
Каждый дамп импортируется в отдельный чистый экземпляр СУБД под учётной записью с ограниченными правами, без `_users.sql`.
После `GRANT` приложение должно прочитать данные именно этой копии (`SELECT`) и добавить строку (`INSERT`).
Удаление строк и чтение закрытой таблицы по-прежнему должны завершаться ошибкой `1142`.
Проверка выполняется локально, без SSH и снимков файловой системы.

Перед переключением повторите проверку с реальной копией своего приложения на тестовой машине.
Проверьте его запуск, чтение, запись и отказы. Сохраните возможность вернуться к заданию Bash до успешной проверки.
