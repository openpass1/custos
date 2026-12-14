#!/usr/bin/env bash
# Run on Linux with MariaDB (client and server), Python 3 and the .NET SDK.
# DBBASE can point at an unpacked installation (default /usr). All databases, sockets,
# client options, test credentials and imports live in a private temporary directory.
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
export DBBASE="${DBBASE:-/usr}"
export PATH="$DBBASE/bin:$DBBASE/sbin:$PATH"
project=tests/Custos.Linux.Tests
if [[ -z "${CUSTOS_LINUX_TEST_DLL:-}" ]]; then
    dotnet build "$project" -v:q
    CUSTOS_LINUX_TEST_DLL="$project/bin/Debug/net11.0/Custos.Linux.Tests.dll"
fi

root=$(mktemp -d /tmp/custos-db.XXXXXXXX)
export CUSTOS_TEST_MARIADB_PAIR="$root"
pids=()
cleanup() {
    for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
    for pid in "${pids[@]}"; do wait "$pid" || true; done
    rm -rf -- "$root"
}
trap cleanup EXIT
trap 'exit 1' INT TERM
python3 - > "$root/ports" <<'PY'
import socket
sockets = [socket.socket(), socket.socket()]
for sock in sockets:
    sock.bind(("127.0.0.1", 0))
    print(sock.getsockname()[1])
PY
mapfile -t ports < "$root/ports"
user=$(id -un)
password=$(python3 -c 'import secrets; print(secrets.token_hex(24))')
sql() {
    "$DBBASE/bin/mariadb" --no-defaults --protocol=SOCKET --socket="$root/db-$1.sock" --user="$user" -N -B "${@:2}"
}
for port in "${ports[@]}"; do
    data="$root/data-$port"
    "$DBBASE/bin/mariadb-install-db" --no-defaults --basedir="$DBBASE" --datadir="$data" --skip-test-db \
        --auth-root-authentication-method=socket --auth-root-socket-user="$user" > "$root/install-$port.log" 2>&1 ||
        { cat "$root/install-$port.log"; exit 1; }
    "$DBBASE/sbin/mariadbd" --no-defaults --basedir="$DBBASE" --datadir="$data" --user="$user" \
        --bind-address=127.0.0.1 --port="$port" --socket="$root/db-$port.sock" --pid-file="$root/db-$port.pid" \
        --skip-name-resolve --innodb-buffer-pool-size=16M --lower-case-table-names=0 > "$root/server-$port.log" 2>&1 &
    pid=$!
    pids+=("$pid")
    for ((attempt=0; attempt<200; attempt++)); do
        kill -0 "$pid" 2>/dev/null || break
        if sql "$port" -e 'SELECT 1' >/dev/null 2>&1; then break; fi
        sleep .1
    done
    [[ "$(sql "$port" -e 'SELECT @@port')" == "$port" ]] || { cat "$root/server-$port.log"; exit 1; }
    sql "$port" <<SQL
CREATE USER 'custos_test'@'127.0.0.1' IDENTIFIED BY '$password';
CREATE USER 'custos_test'@'localhost' IDENTIFIED BY '$password';
GRANT SELECT, SHOW VIEW, EVENT, TRIGGER ON *.* TO 'custos_test'@'127.0.0.1', 'custos_test'@'localhost';
CREATE DATABASE shop;
CREATE TABLE shop.items (marker VARCHAR(32));
INSERT INTO shop.items VALUES ('shop-$port');
CREATE DATABASE Shop;
CREATE TABLE Shop.items (marker VARCHAR(32));
INSERT INTO Shop.items VALUES ('Shop-$port');
SQL
done

# Give both clients the same default socket, as on a computer with multiple instances.
# Only an explicit TCP connection should reach the second server.
cat > "$root/client.cnf" <<CONF
[client]
user=custos_test
password=$password
socket=$root/db-${ports[0]}.sock
CONF
mkdir "$root/bin"
for tool in mariadb mariadb-dump; do
    cat > "$root/bin/$tool" <<'SCRIPT'
#!/bin/sh
set -eu
for arg do
    case "$arg" in
        --socket="$CUSTOS_TEST_MARIADB_PAIR"/db-*.sock) ;;
        --socket=*) exit 95 ;;
    esac
done
exec "$DBBASE/bin/${0##*/}" --defaults-file="$CUSTOS_TEST_MARIADB_PAIR/client.cnf" "$@"
SCRIPT
    chmod 700 "$root/bin/$tool"
done
dotnet "$CUSTOS_LINUX_TEST_DLL" -class Custos.Linux.Tests.DatabasePortTests

# Both instances have shop. Only the application's server also has the mail database.
sql "${ports[0]}" -e 'CREATE DATABASE mail'
dotnet "$CUSTOS_LINUX_TEST_DLL" -class Custos.Linux.Tests.ApplicationDatabaseTests

for port in "${ports[@]}"; do
    for name in shop Shop; do
        sql "$port" -e "CREATE DATABASE restored_$name"
        sql "$port" "restored_$name" < "$root/$port-$name.sql"
        marker=$(sql "$port" -e "SELECT marker FROM restored_$name.items")
        [[ "$marker" == "$name-$port" ]] || { echo "Expected $name-$port, got $marker" >&2; exit 1; }
        echo "Restored $marker"
    done
done
