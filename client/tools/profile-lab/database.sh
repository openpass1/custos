#!/usr/bin/env bash
# One short-lived database per phase. No network except loopback. No host configuration.
set -euo pipefail
umask 077
[[ $# == 2 && ( $2 == backup || $2 == restore ) ]] || exit 2
[[ $(id -u) == 1000 && $(ls /sys/class/net) == lo ]]
mkdir /work/site /tmp/database
if [[ $1 == postgres ]]; then
    pg=/usr/lib/postgresql/15/bin
    "$pg/initdb" -D /tmp/database --locale=C.UTF-8 --encoding=UTF8 \
        --auth-local=peer --auth-host=scram-sha-256 >/dev/null
    "$pg/postgres" -D /tmp/database -k /tmp/database -h 127.0.0.1 -p 15432 -c shared_buffers=32MB &
    pid=$!
    trap 'kill -TERM "$pid"; wait "$pid"' TERM
    for _ in {1..100}; do
        if "$pg/pg_isready" -h /tmp/database -p 15432 -d postgres -q; then break; fi
        sleep 0.1
    done
    sql=("$pg/psql" -Xqw -v ON_ERROR_STOP=1 -h /tmp/database -p 15432 -d postgres)
    "${sql[@]}" <<'SQL'
CREATE ROLE custoslab LOGIN PASSWORD 'Lab-Db-1-local';
CREATE DATABASE custoslab OWNER custoslab;
SQL
    if [[ $2 == backup ]]; then
        "${sql[@]}" <<'SQL'
CREATE ROLE copier LOGIN PASSWORD 'backup-fixture';
GRANT CONNECT ON DATABASE custoslab TO copier;
GRANT pg_read_all_data TO copier;
GRANT SELECT ON pg_catalog.pg_authid TO copier;
SQL
    fi
    touch /tmp/ready
    wait "$pid"
    exit 0
fi
case "$1" in
    mysql)
        mariadb-install-db --no-defaults --basedir=/usr --datadir=/tmp/database --skip-test-db \
            --auth-root-authentication-method=socket --auth-root-socket-user=lab >/dev/null
        server=(mariadbd --no-defaults --datadir=/tmp/database)
        sql=(mariadb --no-defaults --user=lab)
        ;;
    mysql8)
        server=(mysqld --no-defaults --datadir=/tmp/database --secure-file-priv=NULL --mysqlx=OFF --skip-log-bin)
        "${server[@]}" --initialize-insecure
        sql=(mysql --no-defaults --user=root)
        ;;
    *) exit 2 ;;
esac
"${server[@]}" --socket=/tmp/db.sock --pid-file=/tmp/db.pid \
    --port=14306 --bind-address=127.0.0.1 --skip-name-resolve --innodb-buffer-pool-size=96M \
    --character-set-server=utf8mb4 --collation-server=utf8mb4_unicode_ci --max-allowed-packet=64M &
pid=$!
trap 'kill -TERM "$pid"; wait "$pid"' TERM
sql+=(--protocol=SOCKET --socket=/tmp/db.sock)
for _ in {1..200}; do
    if "${sql[@]}" -e 'SELECT 1' > /dev/null 2>&1; then break; fi
    kill -0 "$pid"
    sleep 0.1
done
version=$("${sql[@]}" -N -B -e 'SELECT VERSION()')
case "$1:$version" in
    mysql:10.11.*MariaDB*|mysql8:8.0.*) ;;
    *) echo "Unexpected database for $1: $version" >&2; exit 1 ;;
esac
printf '%s\n' "$version" > /tmp/version
"${sql[@]}" <<'SQL'
CREATE DATABASE custoslab CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
CREATE USER 'custoslab'@'127.0.0.1' IDENTIFIED BY 'Lab-Db-1-local';
GRANT ALL ON custoslab.* TO 'custoslab'@'127.0.0.1';
SQL
if [[ $2 == backup ]]; then
    "${sql[@]}" <<'SQL'
CREATE USER 'copier'@'127.0.0.1' IDENTIFIED BY 'backup-fixture';
GRANT SELECT ON mysql.* TO 'copier'@'127.0.0.1';
GRANT SELECT, SHOW VIEW, EVENT, TRIGGER ON custoslab.* TO 'copier'@'127.0.0.1';
SQL
    # Only mysqldump on the source needs to inspect tablespaces.
    if [[ $1 == mysql8 ]]; then
        "${sql[@]}" -e "GRANT PROCESS ON *.* TO 'copier'@'127.0.0.1'"
    fi
else
    "${sql[@]}" <<'SQL'
CREATE USER 'loader'@'localhost';
GRANT ALL ON custoslab.* TO 'loader'@'localhost';
SQL
fi
if [[ $1 == mysql8 ]]; then
    "${sql[@]}" -e "ALTER USER 'root'@'localhost' ACCOUNT LOCK"
fi
touch /tmp/ready
wait "$pid"
