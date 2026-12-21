#!/usr/bin/env bash
# Sourced only in the disposable SSH migration lab. Keep the list independent of the archive.
selected=(site stock jobs-archive app_stage sales)
grant_site="GRANT SELECT, INSERT ON site.orders TO 'www-data'@'localhost';"

seed_source() {
    local db
    for db in "${selected[@]}" unselected; do
        admin -e "CREATE DATABASE \`$db\` CHARACTER SET utf8mb4;
            CREATE TABLE \`$db\`.orders (id INT PRIMARY KEY, label VARCHAR(32)) ENGINE=InnoDB;
            INSERT INTO \`$db\`.orders VALUES (1, 'before-$db');"
    done
    admin -e "CREATE TABLE site.private_notes (id INT PRIMARY KEY) ENGINE=InnoDB;
        INSERT INTO site.private_notes VALUES (99);
        ${create_app:?} $grant_site"
}

change_source() {
    local db
    for db in "${selected[@]}"; do
        admin -e "UPDATE \`$db\`.orders SET label='after-$db' WHERE id=1"
    done
}

check_selected() {
    local db
    for db in "${selected[@]}"; do
        expect_result "$db rows" $'1\t'"$1-$db" admin -e "SELECT id, label FROM \`$db\`.orders ORDER BY id"
    done
    expect_result 'private data' 99 admin -e 'SELECT id FROM site.private_notes'
}

check_site_access() {
    check_grants site
    expect_result 'application read' $'1\t'"$1-site" app 'SELECT id, label FROM site.orders ORDER BY id'
    denied 'DELETE FROM site.orders WHERE 1=0' 'delete'
    denied 'SELECT * FROM site.private_notes' 'private table'
    denied 'SELECT * FROM stock.orders' 'other database'
}

verify_source() {
    check_selected "$1"
    expect_result 'sixth database' $'1\tbefore-unselected' admin -e 'SELECT id, label FROM unselected.orders'
    check_login
    check_site_access "$1"
    denied 'SELECT * FROM unselected.orders' 'unselected database'
}

restore_tables() {
    local phase=$1 folder=$2 db scope
    local importer=(runuser -u backup -- "${clean[@]}" "${client[@]}" --user=backup --binary-mode)
    [[ $folder == /* && -d $folder && ! -e $folder/unselected.sql ]] || fail 'unexpected restore folder'
    case "$phase" in
        before) [[ -s $folder/_users.sql ]] || fail 'missing Bash account dump' ;;
        after) [[ ! -e $folder/_users.sql ]] || fail 'unexpected Helper 2 account dump' ;;
        *) fail 'unknown backup date' ;;
    esac

    # Backticks alone do not prevent a database-level GRANT from matching '_' as a wildcard.
    admin -e 'CREATE DATABASE appXstage; CREATE TABLE appXstage.orders (id INT PRIMARY KEY)'
    for db in "${selected[@]}"; do
        [[ -f $folder/$db.sql && ! -L $folder/$db.sql ]] || fail "missing dump for $db"
        scope=$db
        if [[ $db == app_stage ]]; then scope='app\_stage'; fi
        admin -e "CREATE DATABASE \`$db\` CHARACTER SET utf8mb4;
            CREATE USER 'backup'@'localhost' IDENTIFIED ${auth:?};
            GRANT CREATE, DROP, ALTER, INSERT, SELECT, LOCK TABLES ON \`$scope\`.* TO 'backup'@'localhost';"
        if "${importer[@]}" -e 'SELECT * FROM appXstage.orders' >/dev/null 2>denied.log; then
            fail 'importer can access appXstage'
        fi
        grep -Eq '^ERROR 1142 \(42000\)( |:)' denied.log || fail 'expected table denial for appXstage'
        "${importer[@]}" "$db" < "$folder/$db.sql" > import.log 2>&1 || fail "import $phase $db"
        admin -e "DROP USER 'backup'@'localhost'"
    done
    expect_result 'excluded database' 0 admin -e "SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME='unselected'"
    check_selected "$phase"

    # Recreate only the reviewed application account. Never import _users.sql.
    admin -e "${create_app:?}"
    check_login
    denied 'SELECT * FROM site.orders' 'read before grant'
    admin -e "$grant_site"
    check_site_access "$phase"
    app "INSERT INTO site.orders VALUES (2, 'restored')"
    expect_result 'application insert' $'1\t'"$phase-site"$'\n2\trestored' admin -e 'SELECT id, label FROM site.orders ORDER BY id'
}
