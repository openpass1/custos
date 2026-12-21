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
# shellcheck source=helper-mysql-lab.sh
source "$(dirname "$0")/helper-mysql-lab.sh"
if ! id mysql >/dev/null 2>&1; then useradd --system -U -d /var/lib/mysql mysql; fi
install -d -o mysql -g mysql -m 0755 /run/mysqld
install -d -m 0700 "$lab" /etc/custos
cd "$lab"

# Only this independently reviewed rule may be applied. Never export or execute db-users here.
grant_app="GRANT SELECT, INSERT ON shop.orders TO 'www-data'@'localhost';"
start source
admin -e 'CREATE DATABASE shop CHARACTER SET utf8mb4'
admin -e "CREATE TABLE shop.orders (id INT PRIMARY KEY, label VARCHAR(32)) ENGINE=InnoDB;
    CREATE TABLE shop.private_notes (id INT PRIMARY KEY) ENGINE=InnoDB;
    INSERT INTO shop.private_notes VALUES (99);
    $create_app $grant_app"
check_login
app "INSERT INTO shop.orders VALUES (1, 'first')"
check_grants shop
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
    admin -e 'CREATE DATABASE shop CHARACTER SET utf8mb4'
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
    check_grants shop
    expect_result 'application read' $'1\t'"$expected" app "$rows"
    app "INSERT INTO shop.orders VALUES (2, 'restored')"
    denied 'DELETE FROM shop.orders WHERE 1=0' 'delete'
    denied 'SELECT * FROM shop.private_notes' 'private table'
    expect_result 'application insert' $'1\t'"$expected"$'\n2\trestored' admin -e "$rows"
    stop
    echo "PASS $engine $phase $expected: login, denied 1142 before grant, SELECT/INSERT allowed, DELETE/private denied 1142"
done
