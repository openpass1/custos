#!/usr/bin/env bash
# Run from a disposable Linux host with Docker and the client SDK. No host ports, project
# credentials or live databases. Only this test's scratch directory is visible to the image.
# SQL Server Developer and Oracle Free labs require an explicit --accept-terms after reviewing
# https://go.microsoft.com/fwlink/?linkid=857698 and https://www.oracle.com/downloads/licenses/oracle-free-license.html
set -euo pipefail
cd "$(dirname "$0")/.."
provider=${1:?Choose mongodb, firebird, mssql or oracle}
case $provider in
    mongodb|firebird) ;;
    mssql|oracle) [[ ${2:-} == --accept-terms ]] || { echo "Review and accept the $provider license first."; exit 2; } ;;
    *) echo 'Unknown database provider.'; exit 2 ;;
esac
# Build as the runner, before creating any databases. Only the prebuilt passive
# test below needs access to host /proc as root, never the tools or containers.
if [[ ${CUSTOS_TEST_DOCKER_DISCOVERY:-0} == 1 ]]; then
    dotnet build tests/Custos.Linux.Tests -c Release
else
    echo 'Only the export and reimport lab is enabled. Host discovery requires a trusted runner.'
fi
work=$(mktemp -d "${RUNNER_TEMP:-/tmp}/db.XXXXXXXX")
tools="$work/bin"
shared="$work/data"
mkdir -m 700 "$tools" "$shared"
password="Ci9$(openssl rand -hex 7)"
id=
peer=
cleanup() {
    if [[ -n $peer ]]; then docker rm -fv "$peer" > /dev/null; fi
    if [[ -n $id ]]; then docker rm -fv "$id" > /dev/null; fi
    rm -rf -- "$work"
}
trap cleanup EXIT

start() {
    id=$(docker run -d --mount "type=bind,src=$shared,dst=$shared" "$@")
}

ready() {
    for _ in {1..90}; do
        if "$@" >/dev/null 2>&1; then return; fi
        sleep 2
    done
    echo "$provider was not ready in time."
    exit 1
}

# Route the agent through the real vendor tools. Forward only the variables the provider sets.
tool() {
    local file="$tools/$1"
    shift
    {
        echo '#!/usr/bin/env bash'
        echo 'set -eu'
        printf '%q ' docker exec -i "$@"
        echo '"$@"'
        if [[ $provider == mssql || $provider == oracle ]]; then
            # The database may create files readable only by its own system user.
            # shellcheck disable=SC2016 # Expanded inside the container.
            printf '%q ' docker exec -u 0 "$id" sh -ec \
                'for f in "$1"/custos-*; do if [ -f "$f" ]; then chown -h "$2" "$f"; fi; done' sh "$shared" "$(id -u)"
            echo
        fi
    } > "$file"
    chmod 700 "$file"
}

# For server-side exports let the database's group write in the one dedicated directory.
share_with_server() {
    docker exec -u 0 "$id" chgrp "$(docker exec "$id" id -g)" "$shared"
    chmod 770 "$shared"
}

# Only numeric PIDs leave docker top. In particular do not log a process list or arguments.
container_pids() {
    docker top "$1" -eo pid | awk '$1 ~ /^[0-9]+$/ {print $1}' | paste -sd, -
}

discover() {
    local primary_pids peer_pids=
    if [[ $provider == firebird ]]; then
        peer=$(docker run -d -e FIREBIRD_ROOT_PASSWORD="$password" -e FIREBIRD_DATABASE=shop.fdb firebirdsql/firebird:5-bookworm)
        ready firebird shop "select 1 from rdb\$database;" "$peer"
        peer_pids=$(container_pids "$peer")
        test -n "$peer_pids"
    fi
    primary_pids=$(container_pids "$id")
    test -n "$primary_pids"
    # No inherited CI environment, login details, Docker socket mount or root MSBuild.
    # Require one passing test, including when a filter no longer selects any tests.
    sudo -n env -i PATH=/usr/bin:/bin DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 \
        CUSTOS_TEST_DISCOVERY_ENGINE="$provider" CUSTOS_TEST_CONTAINER_PIDS="$primary_pids" CUSTOS_TEST_PEER_PIDS="$peer_pids" \
        "$(command -v dotnet)" tests/Custos.Linux.Tests/bin/Release/net11.0/Custos.Linux.Tests.dll \
        -class Custos.Linux.Tests.RealDatabaseDiscoveryTests -failSkips -noColor -noLogo | tee "$work/discovery.log"
    grep -Eq 'Total: +1, Errors: +0, Failed: +0, Skipped: +0, Not Run: +0,' "$work/discovery.log"
    echo "Passive discovery verified the isolated $provider listener."
}

roundtrip() {
    if [[ ${CUSTOS_TEST_DOCKER_DISCOVERY:-0} == 1 ]]; then
        discover
    fi
    local setting="CUSTOS_TEST_${provider^^}"
    output="$shared/restored.$2"
    env "$setting=$tools|127.0.0.1|$1" "${setting}_OUTPUT=$output" \
        dotnet test --project tests/Custos.Core.Tests/Custos.Core.Tests.csproj -c Release \
        --filter 'FullyQualifiedName~RealProviderTests'
    # A missing test or an accidental skip must also fail the job.
    test -s "$output"
    test -z "$(find "$shared" -maxdepth 1 -name 'custos-*' ! -name custos-tests -print -quit)"
    if [[ $provider == mssql || $provider == oracle ]]; then
        docker exec -u 0 "$id" chgrp "$(docker exec "$id" id -g)" "$output"
        chmod 640 "$output"
    fi
}

mongo() {
    docker exec "$id" mongosh --norc --quiet --eval \
        "const auth = db.getSiblingDB('admin'); auth.auth(process.env.MONGO_INITDB_ROOT_USERNAME, process.env.MONGO_INITDB_ROOT_PASSWORD); $1"
}

firebird() {
    docker exec -i -e ISC_USER -e ISC_PASSWORD "${3:-$id}" isql -q -b "127.0.0.1/3050:/var/lib/firebird/data/$1.fdb" <<< "$2"
}

mssql() {
    docker exec -i -e SQLCMDPASSWORD "$id" /opt/mssql-tools18/bin/sqlcmd -C -S tcp:127.0.0.1,1433 -U sa -l 4 -b -Q "$1"
}

oracle() {
    docker exec -i "$id" sqlplus -S -L /nolog <<SQL
WHENEVER SQLERROR EXIT FAILURE
WHENEVER OSERROR EXIT FAILURE
CONNECT / AS SYSDBA
ALTER SESSION SET CONTAINER=FREEPDB1;
$1
EXIT
SQL
}

case $provider in
    mongodb)
        start -e MONGO_INITDB_ROOT_USERNAME=operator -e MONGO_INITDB_ROOT_PASSWORD="$password" mongo:8.0
        # The entrypoint briefly runs a temporary instance to create its first user.
        ready docker exec "$id" grep -qx mongod /proc/1/comm
        ready mongo 'db.getSiblingDB("admin").getUsers()'
        mongo 'db.getSiblingDB("shop").items.insertOne({value: "custos-marker"})'
        tool mongosh -u "$(id -u):$(id -g)" -e HOME=/tmp -e CUSTOS_MONGO_USER -e CUSTOS_MONGO_PASSWORD "$id" mongosh
        tool mongodump -u "$(id -u):$(id -g)" "$id" mongodump
        TMPDIR="$shared" roundtrip "27017|operator|$password|shop" archive
        docker exec "$id" sh -ec 'umask 077; printf "password: %s\n" "$MONGO_INITDB_ROOT_PASSWORD" > /tmp/restore.yml
            mongorestore --config=/tmp/restore.yml --username=operator --authenticationDatabase=admin \
            --archive="$1" --nsFrom="shop.*" --nsTo="restored.*" --stopOnError' sh "$output"
        mongo 'if (db.getSiblingDB("restored").items.countDocuments({value:"custos-marker"}) !== 1) quit(2)'
        ;;
    firebird)
        start -e FIREBIRD_ROOT_PASSWORD="$password" -e FIREBIRD_DATABASE=shop.fdb firebirdsql/firebird:5-bookworm
        export ISC_USER=SYSDBA ISC_PASSWORD="$password"
        ready firebird shop "select 1 from rdb\$database;"
        firebird shop "create table items (val varchar(30)); commit; insert into items values ('custos-marker'); commit;"
        for program in gbak isql; do
            tool "$program" -u "$(id -u):$(id -g)" -e ISC_USER -e ISC_PASSWORD "$id" "$program"
        done
        TMPDIR="$shared" roundtrip "3050|SYSDBA|$password|/var/lib/firebird/data/shop.fdb" fbk
        docker exec -e ISC_USER -e ISC_PASSWORD "$id" gbak -c "$output" 127.0.0.1/3050:/var/lib/firebird/data/restored.fdb
        firebird restored 'set heading off; select val from items;' | grep -Ex '[[:space:]]*custos-marker[[:space:]]*'
        ;;
    mssql)
        start -e ACCEPT_EULA=Y -e MSSQL_PID=Developer -e MSSQL_SA_PASSWORD="$password" mcr.microsoft.com/mssql/server:2022-latest
        export SQLCMDPASSWORD="$password"
        ready mssql 'SELECT 1'
        share_with_server
        # The disposable local instance uses a self-signed certificate. -C belongs to the lab only.
        tool sqlcmd -e SQLCMDPASSWORD "$id" /opt/mssql-tools18/bin/sqlcmd -C
        mssql 'CREATE DATABASE shop'
        mssql "CREATE TABLE shop.dbo.items (val varchar(30)); INSERT INTO shop.dbo.items VALUES ('custos-marker');"
        roundtrip "1433|sa|$password|shop|$shared" bak
        mssql "RESTORE DATABASE restored FROM DISK = N'$output' WITH CHECKSUM,
            MOVE 'shop' TO '/var/opt/mssql/data/restored.mdf', MOVE 'shop_log' TO '/var/opt/mssql/data/restored_log.ldf';"
        mssql "DBCC CHECKDB(restored) WITH NO_INFOMSGS;
            IF (SELECT COUNT(*) FROM restored.dbo.items WHERE val='custos-marker') <> 1 THROW 51000, 'Wrong data', 1;"
        ;;
    oracle)
        start -e ORACLE_PASSWORD="$password" gvenzl/oracle-free:23
        ready docker exec "$id" healthcheck.sh
        share_with_server
        tool sqlplus -e NLS_LANG "$id" sqlplus
        oracle "CREATE DIRECTORY custos_dir AS '$shared';
            CREATE USER shop IDENTIFIED BY \"$password\" DEFAULT TABLESPACE users QUOTA UNLIMITED ON users;
            GRANT CREATE SESSION, CREATE TABLE TO shop;
            GRANT READ, WRITE ON DIRECTORY custos_dir TO shop;
            CREATE USER restored NO AUTHENTICATION DEFAULT TABLESPACE users QUOTA UNLIMITED ON users;
            CREATE TABLE shop.items (val varchar2(30));
            INSERT INTO shop.items VALUES ('custos-marker');
            COMMIT;"
        roundtrip "1521|SHOP|$password|SHOP|$shared|FREEPDB1|CUSTOS_DIR" dmp
        # impdp's interactive password prompt requires a terminal on some releases.
        # Run the import through the Data Pump API in the isolated PDB instead.
        docker exec -i "$id" sqlplus -S -L /nolog <<SQL
WHENEVER SQLERROR EXIT FAILURE
WHENEVER OSERROR EXIT FAILURE
SET DEFINE OFF
CONNECT system/"$password"@//127.0.0.1:1521/FREEPDB1
DECLARE
    h NUMBER;
    state VARCHAR2(128);
BEGIN
    h := DBMS_DATAPUMP.OPEN('IMPORT', 'SCHEMA');
    DBMS_DATAPUMP.ADD_FILE(h, 'restored.dmp', 'CUSTOS_DIR');
    DBMS_DATAPUMP.METADATA_REMAP(h, 'REMAP_SCHEMA', 'SHOP', 'RESTORED');
    DBMS_DATAPUMP.START_JOB(h);
    DBMS_DATAPUMP.WAIT_FOR_JOB(h, state);
    IF state <> 'COMPLETED' THEN
        RAISE_APPLICATION_ERROR(-20002, 'Incomplete Data Pump import');
    END IF;
END;
/
EXIT
SQL
        oracle "DECLARE n NUMBER;
            BEGIN
                SELECT COUNT(*) INTO n FROM restored.items WHERE val = 'custos-marker';
                IF n <> 1 THEN RAISE_APPLICATION_ERROR(-20001, 'Wrong data'); END IF;
            END;
            /"
        ;;
esac
echo "$provider reimported the marker from the restored CUSTOS set."
