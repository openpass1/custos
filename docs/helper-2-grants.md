# Keep application database privileges when moving from Bash to Helper 2

[По-русски](helper-2-grants.ru.md)

**Before disabling the Bash job**, restore the new backup on a separate database server and sign in as the application.
An administrator can import a dump successfully while the application still has no access to its data.

A [Bash backup](CUSTOS-remote-pull.md) may include `db/<engine>/_users.sql` alongside the database dumps.
This file covers the entire server or cluster, including accounts for other applications.
It can contain password hashes. Restrict access to old backups and avoid replaying the whole file.
[Helper 2](helper-2.ru.md) exports selected databases without a separate account dump.
Permission to fetch a backup over SSH gives the application no privileges in the database.

## What to keep separately

1. Review the databases, schemas, accounts, allowed client hosts, roles and object owners with the application owner.
   Record the login method, the required operations and at least one operation the server must deny.
2. Prepare two sets of reviewed commands. Before importing, create the required roles and owners.
   After importing, grant access to the restored objects. Leave out system accounts, excess permissions and the ability to delegate privileges.
3. Keep the commands, database engine version and review date in protected storage outside the source folders.
   Associate them with the relevant application version and backup. Review them whenever permissions change.
   Provision passwords and keys separately through a secret store. Keep them out of SQL files, jobs and logs.
4. Restore the backup to an empty folder. Check `README.txt` for the correct file under `db/<engine>/`.
   Treat SQL as executable code. Inspect client commands, routines, triggers and calls to external systems.
   Use a fresh, isolated instance for each trial, with no production connections or scheduled events.
   Stop on the first import error and start again on a clean instance after correcting it.

## MariaDB 10.11

The example application runs locally as a dedicated Linux user, `shopapp`, and reads and adds rows in `shop.orders`.
On the source server, an administrator checks direct table privileges without exporting authentication data.

```sql
SELECT TABLE_SCHEMA, TABLE_NAME, PRIVILEGE_TYPE, IS_GRANTABLE
FROM information_schema.TABLE_PRIVILEGES
WHERE GRANTEE = CONCAT(QUOTE('shopapp'), '@', QUOTE('localhost'))
ORDER BY TABLE_SCHEMA, TABLE_NAME, PRIVILEGE_TYPE;
```

Expect two rows for `shop.orders`, one each for `INSERT` and `SELECT`, with `NO` in the last column.
Review role memberships and global, database, column and routine privileges separately. This query omits them.
Check objects with a `DEFINER`, including views and events. Agree on the necessary owners before the import.
Avoid substituting `root` for a missing owner.

Create the empty database using the original character set and collation.
Import the reviewed dump over the local socket as a temporary restore account.
For the two test tables, the following privileges on the empty database are sufficient. An administrator grants them
to a dedicated Linux user, `shoprestore`. Review the dump for privileges needed by other objects.
This example requires both Linux users on the test server and the `unix_socket` plugin.
Stop if `CREATE USER` fails. Leave pre-existing accounts unchanged.

Check the database name before granting privileges on the whole database. In `GRANT`, `_` and `%` can act as wildcards even inside backticks.
On the MySQL 8.0 and MariaDB 10.11 servers tested here, `app_stage` also matched `appXstage`.
In these configurations the exact match required `app\_stage`. Verify that the importer cannot read a similarly named database.

```sql
CREATE USER 'shoprestore'@'localhost' IDENTIFIED VIA unix_socket;
GRANT CREATE, DROP, ALTER, INSERT, SELECT, LOCK TABLES ON shop.* TO 'shoprestore'@'localhost';
```

From the restore folder on the test server, set the socket path for that instance and import the dump as `shoprestore`.

```sh
test_socket=/run/mysqld/mysqld.sock
mariadb --no-defaults --protocol=SOCKET --socket="$test_socket" --user=shoprestore shop < db/mariadb/shop.sql
```

After the import, the administrator removes the database account created for this trial and creates the application account.

```sql
DROP USER 'shoprestore'@'localhost';
CREATE USER 'shopapp'@'localhost' IDENTIFIED VIA unix_socket;
```

Run `mariadb --no-defaults --protocol=SOCKET --socket=/run/mysqld/mysqld.sock --user=shopapp`
as Linux user `shopapp`. Use the same test socket.
Check that `SELECT CURRENT_USER();` returns `shopapp@localhost`.
Before the grant, `SELECT * FROM shop.orders;` should fail with table access error 1142.
The administrator now applies the saved rule.

```sql
GRANT SELECT, INSERT ON shop.orders TO 'shopapp'@'localhost';
```

Reconnect as the application. In the test InnoDB table, check a known source row and insert an unused ID.

```sql
SELECT id, label FROM shop.orders WHERE id = 1;
START TRANSACTION;
INSERT INTO shop.orders VALUES (2, 'restored');
ROLLBACK;
```

Test each denial separately. Both `DELETE FROM shop.orders WHERE 1 = 0;` and `SELECT * FROM shop.private_notes;`
should fail with error 1142. First confirm that both tables exist as the administrator.
A failed login or missing object cannot establish whether the privileges are correct.

## MySQL

MySQL accounts also include a client host. Review it along with authentication, TLS requirements,
direct privileges, role assignments and default roles. Provision the account using the target MySQL version.
MariaDB's `IDENTIFIED VIA unix_socket` syntax does not apply.
After the import, grant only the reviewed privileges and repeat the allowed and denied operations using the application's actual login method.
Keep the `mysql` system database out of the import. The old Bash file can contain executable statements from `SHOW CREATE USER` and `SHOW GRANTS`.

## PostgreSQL

The Bash `_users.sql` file may include roles and tablespaces from the whole cluster via `pg_dumpall --globals-only`.
The regular Bash dump preserves object ownership and privileges. Helper 2 runs `pg_dump --no-owner --no-acl`.
Restore both owners and object privileges separately for the new backup.

In this example, `custos_owner` owns `public.inventory`, `custos_read` can read it and `custos_user` belongs to that role.
On PostgreSQL 16, collect the following records from each selected database as `custos_user`.

```sql
SELECT rolname, rolcanlogin, rolsuper, rolcreatedb, rolcreaterole, rolinherit, rolreplication, rolbypassrls
FROM pg_roles WHERE rolname IN ('custos_owner','custos_read','custos_user') ORDER BY rolname;
SELECT roleid::regrole, member::regrole, admin_option, inherit_option, set_option
FROM pg_auth_members WHERE member = 'custos_user'::regrole ORDER BY 1;
SELECT c.relowner::regrole, a.grantee::regrole, a.privilege_type, a.is_grantable
FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) a
WHERE c.oid = 'public.inventory'::regclass AND a.grantee <> c.relowner ORDER BY 2, 3;
```

The last query shows explicit privileges of other roles on one table. If it returns no rows, check the owner using
`SELECT relowner::regrole FROM pg_class WHERE oid = 'public.inventory'::regclass;`.
Also review `PUBLIC` privileges, database `CONNECT`, schema `USAGE`, sequence and function privileges,
row security policies and default privileges for future objects.

Before importing either dump, the administrator creates the reviewed roles on a fresh cluster.
Configure login for `custos_user` separately.

```sql
CREATE ROLE custos_owner NOLOGIN;
CREATE ROLE custos_read NOLOGIN;
CREATE ROLE custos_user LOGIN;
GRANT custos_read TO custos_user;
```

Import the reviewed dump into an empty database under an account with permission to restore it.
Substitute the socket directory and port of your test cluster, your database name and the path from `README.txt`.

```sh
psql -X -w -v ON_ERROR_STOP=1 -h /run/postgresql -p 55294 -d shop < db/postgresql/shop.sql
```

For the Helper 2 backup, restore ownership and grant access. For Bash, verify what the dump has already applied.

```sql
ALTER TABLE public.inventory OWNER TO custos_owner;
GRANT SELECT ON TABLE public.inventory TO custos_read;
```

In a separate session as `custos_user`, check `SELECT current_user;` and the result of `SELECT label FROM public.inventory;`.
Expect `UPDATE public.inventory SET label = 'denied' WHERE false;` to fail with a table access error (SQLSTATE `42501`).
Compare privilege records before and after the migration. The [PostgreSQL SSH test](../client/tests/Custos.Linux.Tests/HelperSshLabTests.Migration.cs)
uses two separate recovery clusters. In each cluster the lab opens new `custos_user` sessions through
a private local socket. Peer authentication maps the `postgres` OS account to the application role only for
the five test databases. The lab checks the login identity, reads the expected restore point and verifies
that updates fail. The application role must also be denied a connection to the `postgres` maintenance database.
Verify the application's actual login method separately.

## Repeat the MariaDB test

Run `bash helper/tests/mariadb-grants.sh` from the repository root with Docker and a local `mariadb:10.11` image.
The [test](../helper/tests/mariadb-grants.sh) runs offline with no host directories mounted.
It creates a source and two fresh data directories, each with its own system tables.
Inside the container, `backup` imports the dump and `www-data` acts as the application.
One import uses the Bash helper's actual `db-dump` command, the other uses `mariadb-dump`
with [Helper 2's options](../client/src/Custos.Helper/SnapshotDatabases.Tools.cs).
Expect `PASS bash` and `PASS v2-options`. This test does not run SSH, Helper 2, a filesystem snapshot or MySQL.

## Checking privileges on MySQL 8.0 and MariaDB 10.11

Before the grant, the application must sign in successfully and receive error `1142` when it tries to read the table.
In [GitHub Actions](../.github/workflows/workspace-database.yml), [ci-helper-grants.sh](../client/tools/ci-helper-grants.sh)
checks login as Linux user `www-data` via `auth_socket` on MySQL and `unix_socket` on MariaDB.

The script runs the original Bash helper's `db-dump` and changes the source data.
For the second dump, the [Helper 2 test](../client/tests/Custos.Linux.Tests/HelperGrantLabTests.cs) calls `SnapshotDatabases.ExportAsync`.
The script imports each dump into a separate, freshly initialized instance using a restricted account, without applying `_users.sql`.
After `GRANT`, the application must read the data specific to that backup (`SELECT`) and add a row (`INSERT`).
Deleting rows and reading the private table must still fail with error `1142`.
This test runs locally without SSH or filesystem snapshots.

## Transferring two backups over OpenSSH

A [separate test](../client/tests/Custos.Linux.Tests/HelperMysqlMigrationTests.cs) creates a ZIP with Bash,
changes the files and rows, and creates a second ZIP with Helper 2 using an LVM snapshot. It checks that the first archive is unchanged.
Each of two independent volumes holds both dates. After the source shuts down, an [isolated recovery service](../client/tools/helper-migration-recover.sh) reads one ZIP at a time without network access. Each of the four restores uses a clean directory and a fresh database import. Checks cover three folders, exclusions, SHA-256 digests and five of six databases. PostgreSQL uses the same [migration scenario](../client/tests/Custos.Linux.Tests/HelperSshLabTests.Migration.cs). The lab isolates processes on a single VM. Repeat the test on separate computers before switching.
It checks the application account and its grant in the old `_users.sql`. The [lab](../client/tools/helper-migration-tables.sh)
uses only predefined rules to create the account and grant access on each clean server.
The filesystem snapshot and SQL dumps are taken separately. The lab makes no changes to the source data during each backup.

Before switching jobs, repeat the exercise with an actual application backup on a test server.
Check application startup, reads, writes and denied operations. Keep the Bash job available until the checks pass.
