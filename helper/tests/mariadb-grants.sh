#!/bin/bash
# Run after "docker pull mariadb:10.11". Only the Bash helper enters the offline container.
set -euo pipefail
helper=$(cd "$(dirname "$0")/.." && pwd)

check=$(cat <<'CHECK'
export LC_ALL=C
umask 077
cat > /tmp/custos-helper
echo 'db_engine = mariadb' > /etc/custos/helper.conf
socket=/run/mysqld/mysqld.sock
client=(--no-defaults --protocol=SOCKET --host=localhost --socket="$socket")
admin() { mariadb "${client[@]}" --user=root --batch --skip-column-names "$@"; }
app() { gosu www-data mariadb "${client[@]}" --user=www-data --batch --skip-column-names -e "$1"; }
fail() { echo "FAIL: $*" >&2; exit 1; }

start() {
  # A new data directory also gives each restore its own system tables and accounts.
  local options=(--no-defaults --datadir="/var/lib/mysql/$1" --innodb-log-file-size=8M --innodb-buffer-pool-size=16M)
  gosu mysql mariadb-install-db "${options[@]}" --auth-root-authentication-method=socket --skip-test-db \
    > /tmp/install.log 2>&1 || { cat /tmp/install.log >&2; fail "database initialization ($1)"; }
  gosu mysql mariadbd "${options[@]}" --skip-networking --socket="$socket" --pid-file=/run/mysqld/server.pid \
    > /tmp/server.log 2>&1 &
  server=$!
  for _ in {1..200}; do
    if admin -e 'SELECT 1' >/dev/null 2>&1; then return; fi
    [[ -d /proc/$server ]] || break
    sleep 0.1
  done
  cat /tmp/server.log >&2
  fail "MariaDB startup ($1)"
}

stop() {
  mariadb-admin "${client[@]}" --user=root shutdown
  wait "$server"
}

denied() {
  local out
  if out=$(app "$1" 2>&1); then fail "unexpected success: $1"; fi
  # A failed login must not pass as a privilege check.
  [[ $out == *'ERROR 1142 (42000)'* ]] || fail "expected a table privilege error: $out"
}

check_grants() {
  local grants
  grants=$(admin -e "SELECT TABLE_SCHEMA, TABLE_NAME, PRIVILEGE_TYPE, IS_GRANTABLE
    FROM information_schema.TABLE_PRIVILEGES
    WHERE GRANTEE = CONCAT(QUOTE('www-data'), '@', QUOTE('localhost'))
    ORDER BY TABLE_SCHEMA, TABLE_NAME, PRIVILEGE_TYPE")
  [[ $grants == $'shop\torders\tINSERT\tNO\nshop\torders\tSELECT\tNO' ]] || fail "unexpected table grants"
}

create_app="CREATE USER 'www-data'@'localhost' IDENTIFIED VIA unix_socket;"
grant_app="GRANT SELECT, INSERT ON shop.orders TO 'www-data'@'localhost';"
start source
admin -e 'SELECT VERSION()'
admin -e "CREATE DATABASE shop CHARACTER SET utf8mb4;
  CREATE TABLE shop.orders (id INT PRIMARY KEY, label VARCHAR(32)) ENGINE=InnoDB;
  CREATE TABLE shop.private_notes (id INT PRIMARY KEY) ENGINE=InnoDB;
  INSERT INTO shop.private_notes VALUES (99);
  $create_app $grant_app"
app "INSERT INTO shop.orders VALUES (1, 'source')"
check_grants
# Save only the reviewed statement, never server-generated account definitions or db-users.
printf '%s\n' "$grant_app" > /tmp/approved.sql
bash /tmp/custos-helper db-dump mariadb shop > /tmp/bash.sql
# Same MariaDB dump arguments as Custos.Helper/SnapshotDatabases.Tools.cs. No SSH or snapshot here.
mariadb-dump --no-defaults --skip-password --protocol=SOCKET --host=localhost --socket="$socket" \
  --user=root --default-character-set=utf8mb4 --single-transaction --quick --routines --triggers \
  --events --hex-blob --no-tablespaces shop > /tmp/v2-options.sql
stop

for format in bash v2-options; do
  start "$format"
  # The restore operator can import these two tables but cannot provision any accounts.
  admin -e "CREATE DATABASE shop CHARACTER SET utf8mb4;
    CREATE USER 'backup'@'localhost' IDENTIFIED VIA unix_socket;
    GRANT CREATE, DROP, ALTER, INSERT, SELECT, LOCK TABLES ON shop.* TO 'backup'@'localhost';"
  gosu backup mariadb "${client[@]}" --user=backup shop < "/tmp/$format.sql"
  admin -e "DROP USER 'backup'@'localhost'"
  [[ $(admin -e 'SELECT id FROM shop.private_notes') == 99 ]] || fail "missing private table data"
  # CREATE USER would fail if the dump had already installed this account.
  admin -e "$create_app"
  [[ $(app 'SELECT CURRENT_USER()') == 'www-data@localhost' ]] || fail "wrong application identity"
  denied 'SELECT label FROM shop.orders'
  admin < /tmp/approved.sql
  check_grants
  [[ $(app 'SELECT id, label FROM shop.orders') == $'1\tsource' ]] || fail "missing source data"
  app "INSERT INTO shop.orders VALUES (2, 'restored')"
  denied 'DELETE FROM shop.orders WHERE 1=0'
  denied 'SELECT * FROM shop.private_notes'
  [[ $(admin -e 'SELECT COUNT(*) FROM shop.orders') == 2 ]] || fail "unexpected row count"
  stop
  echo "PASS $format: fresh database, app login, read denied before grant, SELECT/INSERT allowed, DELETE and private table denied"
done
CHECK
)

docker run --rm -i --pull=never --network none --read-only --security-opt=no-new-privileges \
  --cap-drop=ALL --cap-add=SETUID --cap-add=SETGID --tmpfs /etc/custos:mode=0700,size=1m \
  --tmpfs /var/lib/mysql:mode=1777,size=256m --tmpfs /run/mysqld:mode=1777,size=1m \
  --tmpfs /tmp:mode=1777,size=16m --entrypoint bash mariadb:10.11 -euo pipefail -c "$check" \
  < "$helper/custos-helper"
