#!/usr/bin/env bash
# Shared by the two disposable database labs after their isolation checks.
case "$engine" in
    mysql) auth='WITH auth_socket' ;;
    mariadb) auth='VIA unix_socket' ;;
    *) exit 2 ;;
esac

fail() { echo "FAIL $engine: $*" >&2; exit 1; }
# The native Ubuntu server may only create a PID file with the standard name.
# Both labs have a private /run/mysqld, including when the runner already has MySQL.
pid_file=/run/mysqld/mysqld.pid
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
    [[ ! -e $data && ! -e $socket && ! -e $pid_file ]] || fail "expected a fresh instance"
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
        --pid-file="$pid_file" --character-set-server=utf8mb4 --innodb-buffer-pool-size=32M &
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
    local schema=$1 grantee="CONCAT(QUOTE('www-data'), '@', QUOTE('localhost'))"
    expect_result 'table grants' "$schema"$'\torders\tINSERT\tNO\n'"$schema"$'\torders\tSELECT\tNO' admin -e "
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
