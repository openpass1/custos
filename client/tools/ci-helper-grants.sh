#!/usr/bin/env bash
# Inside the disposable database workflow only. Each restore starts with new system tables.
set -euo pipefail
export LC_ALL=C.UTF-8
umask 077
engine=${CUSTOS_HELPER_GRANTS_LAB:?}
lab=/run/custos-grants
socket=/run/mysqld/mysqld.sock
[[ $EUID == 0 && -f /.dockerenv && $(ls /sys/class/net) == lo && -f /bash-helper &&
   -f /tests/Custos.Linux.Tests.dll && ! -e $socket && ! -e $lab && ! -e /etc/custos ]] || exit 2
case "$engine" in
    mysql) auth='WITH auth_socket' ;;
    mariadb) auth='VIA unix_socket' ;;
    *) exit 2 ;;
esac
if ! id mysql >/dev/null 2>&1; then useradd --system -U -d /var/lib/mysql mysql; fi
install -d -o mysql -g mysql -m 0755 /run/mysqld
install -d -m 0700 "$lab" /etc/custos
cd "$lab"

fail() { echo "FAIL $engine: $*" >&2; exit 1; }
clean=(env -i PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C HOME=/dev/null MYSQL_TEST_LOGIN_FILE=/dev/null/custos)
client=("$engine" --no-defaults --protocol=SOCKET --socket="$socket" --host=localhost --batch --skip-column-names --local-infile=0)
admin() { "${clean[@]}" "${client[@]}" --user=root "$@"; }
# No default database. A missing database privilege at login would mask the table check.
app() { runuser -u www-data -- "${clean[@]}" "${client[@]}" --user=www-data -e "$1"; }

expect_result() {
    local label=$1 expected=$2 actual
    shift 2
    actual=$("$@") || fail "query failed for $label"
    [[ $actual == "$expected" ]] || fail "unexpected result for $label"
}

start() {
    local data=/var/lib/mysql/$1 server version
    [[ ! -e $data && ! -e $socket ]] || fail "expected a fresh instance"
    install -d -o mysql -g mysql -m 0700 "$data"
    if [[ $engine == mysql ]]; then
        server=(mysqld --no-defaults --datadir="$data" --mysqlx=OFF --secure-file-priv=NULL --skip-log-bin)
        runuser -u mysql -- "${server[@]}" --initialize-insecure
        server+=(--plugin-load-add=auth_socket.so)
    else
        runuser -u mysql -- mariadb-install-db --no-defaults --datadir="$data" \
            --auth-root-authentication-method=socket --skip-test-db >/dev/null
        server=(mariadbd --no-defaults --datadir="$data")
    fi
    runuser -u mysql -- "${server[@]}" --skip-networking --socket="$socket" \
        --pid-file=/run/mysqld/lab.pid --character-set-server=utf8mb4 --innodb-buffer-pool-size=32M &
    server_pid=$!
    for _ in {1..160}; do
        if admin -e 'SELECT 1' >/dev/null 2>&1; then break; fi
        kill -0 "$server_pid" || fail "server exited during $1"
        sleep 0.2
    done
    if [[ $engine == mysql ]]; then
        admin -e "ALTER USER 'root'@'localhost' IDENTIFIED WITH auth_socket"
    fi
    version=$(admin -e 'SELECT VERSION()')
    case "$engine:$version" in
        mysql:8.0.*|mariadb:10.11.*MariaDB*) ;;
        *) fail "unexpected database version $version" ;;
    esac
    expect_result 'data directory' "$data/" admin -e 'SELECT @@datadir'
    admin -e 'CREATE DATABASE shop CHARACTER SET utf8mb4'
    echo "PASS $engine $version fresh database for $1"
}

stop() {
    admin -e 'SHUTDOWN'
    wait "$server_pid"
}

denied() {
    if app "$1" >/dev/null 2>denied.log; then fail "unexpected access to $2"; fi
    grep -Eq '^ERROR 1142 \(42000\)( |:)' denied.log || fail "expected table denial 1142 for $2"
}

check_grants() {
    local grantee="CONCAT(QUOTE('www-data'), '@', QUOTE('localhost'))"
    expect_result 'table grants' $'shop\torders\tINSERT\tNO\nshop\torders\tSELECT\tNO' admin -e "
        SELECT TABLE_SCHEMA, TABLE_NAME, PRIVILEGE_TYPE, IS_GRANTABLE
        FROM information_schema.TABLE_PRIVILEGES WHERE GRANTEE=$grantee
        ORDER BY TABLE_SCHEMA, TABLE_NAME, PRIVILEGE_TYPE"
    expect_result 'additional grants' '' admin -e "
        SELECT 1 FROM information_schema.USER_PRIVILEGES WHERE GRANTEE=$grantee AND PRIVILEGE_TYPE <> 'USAGE'
        UNION SELECT 1 FROM information_schema.SCHEMA_PRIVILEGES WHERE GRANTEE=$grantee
        UNION SELECT 1 FROM information_schema.COLUMN_PRIVILEGES WHERE GRANTEE=$grantee"
    expect_result 'roles' 0 app 'SELECT COUNT(*) FROM information_schema.APPLICABLE_ROLES'
}

check_login() {
    expect_result 'application identity' 'www-data@localhost' app 'SELECT CURRENT_USER()'
    # A passwordless account open to every local user must not pass as socket authentication.
    if runuser -u backup -- "${clean[@]}" "${client[@]}" --user=www-data -e 'SELECT 1' >/dev/null 2>login.log; then
        fail "another OS account logged in as the application"
    fi
    grep -Eq '^ERROR (1045|1698) \(28000\)' login.log || fail "expected a login denial for the other OS account"
}

create_app="CREATE USER 'www-data'@'localhost' IDENTIFIED $auth;"
# Only this independently reviewed rule may be applied. Never export or execute db-users here.
grant_app="GRANT SELECT, INSERT ON shop.orders TO 'www-data'@'localhost';"
start source
admin -e "CREATE TABLE shop.orders (id INT PRIMARY KEY, label VARCHAR(32)) ENGINE=InnoDB;
    CREATE TABLE shop.private_notes (id INT PRIMARY KEY) ENGINE=InnoDB;
    INSERT INTO shop.private_notes VALUES (99);
    $create_app $grant_app"
check_login
app "INSERT INTO shop.orders VALUES (1, 'first')"
check_grants
printf '[client]\nprotocol=SOCKET\nsocket=%s\nuser=root\n' "$socket" > client.cnf
printf 'db_engine = %s\ndb_defaults_file = %s/client.cnf\n' "$engine" "$lab" > /etc/custos/helper.conf
"${clean[@]}" bash /bash-helper db-dump "$engine" shop > bash.sql
[[ -s bash.sql ]] || fail "empty Bash dump"

# Changing the source makes accidentally reusing the first dump observable.
admin -e "UPDATE shop.orders SET label='second' WHERE id=1"
touch backup.ready
/dotnet/dotnet /tests/Custos.Linux.Tests.dll -noColor -class Custos.Linux.Tests.HelperGrantLabTests -failSkips
[[ -s helper2.sql ]] || fail "missing verified Helper 2 dump"
stop

for phase in bash helper2; do
    start "$phase"
    if [[ $phase == bash ]]; then expected=first; else expected=second; fi
    # The importer can recreate these tables but cannot create users or grant access.
    admin -e "CREATE USER 'backup'@'localhost' IDENTIFIED $auth;
        GRANT CREATE, DROP, ALTER, INSERT, SELECT, LOCK TABLES ON shop.* TO 'backup'@'localhost';"
    runuser -u backup -- "${clean[@]}" "${client[@]}" --user=backup --binary-mode shop \
        < "$phase.sql" > import.log 2>&1 || fail "import $phase"
    admin -e "DROP USER 'backup'@'localhost'"
    rows='SELECT id, label FROM shop.orders ORDER BY id'
    expect_result 'backup date' $'1\t'"$expected" admin -e "$rows"
    expect_result 'private data' 99 admin -e 'SELECT id FROM shop.private_notes'

    admin -e "$create_app"
    check_login
    denied 'SELECT label FROM shop.orders' 'read before grant'
    admin -e "$grant_app"
    check_grants
    expect_result 'application read' $'1\t'"$expected" app "$rows"
    app "INSERT INTO shop.orders VALUES (2, 'restored')"
    denied 'DELETE FROM shop.orders WHERE 1=0' 'delete'
    denied 'SELECT * FROM shop.private_notes' 'private table'
    expect_result 'application insert' $'1\t'"$expected"$'\n2\trestored' admin -e "$rows"
    stop
    echo "PASS $engine $phase $expected: login, denied 1142 before grant, SELECT/INSERT allowed, DELETE/private denied 1142"
done
