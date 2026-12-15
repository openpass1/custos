#!/usr/bin/env bash
# One short-lived database per phase. No network except loopback. No host configuration.
set -euo pipefail
umask 077
[[ $(id -u) == 1000 && $(ls /sys/class/net) == lo ]]
mkdir /work/site /tmp/database
if [[ $1 == postgres ]]; then
    pg=/usr/lib/postgresql/15/bin
    "$pg/initdb" -D /tmp/database --locale=C.UTF-8 --encoding=UTF8 \
        --auth-local=peer --auth-host=scram-sha-256 >/dev/null
    "$pg/postgres" -D /tmp/database -k /tmp/database -h 127.0.0.1 -p 15432 -c shared_buffers=32MB &
    pid=$!
    trap 'kill -TERM "$pid"; wait "$pid"' TERM
    for i in {1..100}; do
        if "$pg/pg_isready" -h /tmp/database -p 15432 -d postgres -q; then break; fi
        sleep 0.1
    done
    "$pg/psql" -Xqw -v ON_ERROR_STOP=1 -h /tmp/database -p 15432 -d postgres <<'SQL'
CREATE ROLE custoslab LOGIN PASSWORD 'Lab-Db-1-local';
CREATE DATABASE custoslab OWNER custoslab;
CREATE ROLE copier LOGIN PASSWORD 'backup-fixture';
GRANT CONNECT ON DATABASE custoslab TO copier;
GRANT pg_read_all_data TO copier;
GRANT SELECT ON pg_catalog.pg_authid TO copier;
SQL
    touch /tmp/ready
    wait "$pid"
    exit 0
fi
[[ $1 == mysql ]]
mariadb-install-db --no-defaults --basedir=/usr --datadir=/tmp/database --skip-test-db \
    --auth-root-authentication-method=socket --auth-root-socket-user=lab >/dev/null
mariadbd --no-defaults --datadir=/tmp/database --socket=/tmp/db.sock --pid-file=/tmp/db.pid \
    --port=14306 --bind-address=127.0.0.1 --skip-name-resolve --innodb-buffer-pool-size=96M \
    --character-set-server=utf8mb4 --collation-server=utf8mb4_unicode_ci --max-allowed-packet=64M &
pid=$!
trap 'kill -TERM "$pid"; wait "$pid"' TERM
sql=(mariadb --no-defaults --protocol=SOCKET --socket=/tmp/db.sock --user=lab)
for i in {1..100}; do
    if "${sql[@]}" -e 'SELECT 1' > /dev/null 2>&1; then break; fi
    sleep 0.1
done
"${sql[@]}" <<'SQL'
CREATE DATABASE custoslab CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
CREATE USER 'custoslab'@'127.0.0.1' IDENTIFIED BY 'Lab-Db-1-local';
GRANT ALL ON custoslab.* TO 'custoslab'@'127.0.0.1';
CREATE USER 'loader'@'localhost';
GRANT ALL ON custoslab.* TO 'loader'@'localhost';
CREATE USER 'copier'@'127.0.0.1' IDENTIFIED BY 'backup-fixture';
GRANT SELECT ON mysql.* TO 'copier'@'127.0.0.1';
GRANT SELECT, SHOW VIEW, EVENT, TRIGGER ON custoslab.* TO 'copier'@'127.0.0.1';
SQL
touch /tmp/ready
wait "$pid"
