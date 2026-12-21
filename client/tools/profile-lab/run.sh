#!/usr/bin/env bash
# Disposable Docker runner. Everything except the archive and receipts is new on restore.
set -euo pipefail
cd "$(dirname "$0")/../.."
[[ $# == 1 && $1 =~ ^(directus|erpnext|classicpress|gitea|gitea-pg|grafana|bookstack|snipeit|ghost|ghost-mysql8|wikijs|redmine|hedgedoc|firefly|invoice|kuma)$ ]] || exit 2
app=$1
# The default applications use the mysql driver with the MariaDB fixture.
export LAB_ENGINE=mysql
build_target=profiles
if [[ $app == gitea-pg ]]; then
    app=gitea
    LAB_ENGINE=postgres
    build_target=profiles-pg
elif [[ $app == ghost-mysql8 ]]; then
    app=ghost
    LAB_ENGINE=mysql8
    build_target=profiles-mysql8
fi
lab=tools/profile-lab
project=tests/Custos.Linux.Tests
stage=$(mktemp -d)
volumes=()
LAB_CONTAINER=
cleanup() {
    if [[ -n $LAB_CONTAINER ]]; then docker rm -fv "$LAB_CONTAINER" >/dev/null || true; fi
    if ((${#volumes[@]})); then docker volume rm "${volumes[@]}" >/dev/null || true; fi
    rm -rf -- "$stage"
}
trap cleanup EXIT
trap 'exit 130' INT TERM HUP

dotnet build "$project" -c Release
runtime=$(dirname "$(readlink -f "$(command -v dotnet)")")
mkdir -p "$stage/dotnet/host/fxr" "$stage/dotnet/shared/Microsoft.NETCore.App"
cp "$runtime/dotnet" "$stage/dotnet/"
cp -R "$runtime"/host/fxr/11.* "$stage/dotnet/host/fxr/"
cp -R "$runtime"/shared/Microsoft.NETCore.App/11.* "$stage/dotnet/shared/Microsoft.NETCore.App/"
cp -R "$project/bin/Release/net11.0" "$stage/tests"
cp "tests/fixtures/profiles/$app.json" "$stage/profile.json"
cp "$lab/database.sh" "$stage/"
chmod -R a+rX "$stage"
# Concurrent runs on the same host must use their own database image for both phases.
docker build --target "$build_target" --iidfile "$stage/image-id" - < tools/ci-application-restore.Dockerfile
image=$(<"$stage/image-id")
LAB_TOKEN=$(openssl rand -hex 16)
export LAB_TOKEN LAB_CONTAINER LAB_VOLUME
sets=$(docker volume create)
volumes+=("$sets")
receipts=$(docker volume create)
volumes+=("$receipts")

start_server() {
    local mode=ro options=()
    if [[ $1 == backup ]]; then
        mode=rw
        options+=(-v "$stage/profile.json:/profile.json:ro")
    fi
    LAB_VOLUME=$(docker volume create)
    volumes+=("$LAB_VOLUME")
    LAB_CONTAINER=$(docker run -d --init --network none --cap-drop ALL --security-opt no-new-privileges \
        -v "$stage/dotnet:/dotnet:ro" -v "$stage/tests:/tests:ro" -v "$stage/database.sh:/database.sh:ro" \
        -v "$LAB_VOLUME:/work" -v "$sets:/sets:$mode" -v "$receipts:/receipts:$mode" "${options[@]}" \
        "$image" bash /database.sh "$LAB_ENGINE" "$1")
    for _ in {1..240}; do
        if docker exec "$LAB_CONTAINER" test -f /tmp/ready 2>/dev/null; then
            if [[ $app == ghost ]]; then
                printf 'PASS Ghost %s database server ' "$1"
                docker exec "$LAB_CONTAINER" cat /tmp/version
            fi
            return
        fi
        if [[ $(docker inspect -f '{{.State.Running}}' "$LAB_CONTAINER") != true ]]; then break; fi
        sleep 0.25
    done
    docker logs "$LAB_CONTAINER"
    exit 1
}

transfer() {
    docker exec -e LAB_ENGINE -e CUSTOS_EXTERNAL_LAB="$app" -e CUSTOS_EXTERNAL_PHASE="$1" "$LAB_CONTAINER" \
        /dotnet/dotnet /tests/Custos.Linux.Tests.dll -noColor -class Custos.Linux.Tests.ExternalProfileLabTests -failSkips
    docker exec "$LAB_CONTAINER" grep -Fxq "$app" "/tmp/$1.passed"
}

fingerprint() {
    local files=(.)
    case "$app" in
        directus|hedgedoc) files=(config.json uploads) ;;
        erpnext) files=(site_config.json public private) ;;
        gitea) files=(app.ini data) ;;
        grafana) files=(grafana.ini data) ;;
        bookstack|snipeit) files=(.env public storage) ;;
        ghost) files=(config.production.json content) ;;
        wikijs) files=(config.yml content) ;;
        redmine) files=(database.yml files) ;;
        firefly|invoice) files=(.env storage) ;;
        kuma) files=(db-config.json upload) ;;
    esac
    docker exec -w /work/site "$LAB_CONTAINER" bash -ec \
        'set -o pipefail; find "$@" -type f -print0 | LC_ALL=C sort -z | xargs -0 sha256sum | sha256sum' \
        bash "${files[@]}" | cut -d' ' -f1
}

start_server backup
bash "$lab/$app.sh" seed
echo "PASS $app source application and database"
# The application and all writers have stopped. The database is the sole running service.
before=$(fingerprint)
transfer backup
case "$app" in
    gitea|bookstack|invoice)
        echo "PASS $app config replaced during copy, no set published. Changed settings blocked a new run, both earlier copies verified."
        ;;
esac
echo "PASS $app discovery, missing input or disallowed database refused, two targets, damaged copy detected"
docker rm -fv "$LAB_CONTAINER" >/dev/null
LAB_CONTAINER=
docker volume rm "$LAB_VOLUME" >/dev/null
volumes=("$sets" "$receipts")
echo "PASS $app original site and database removed"

start_server restore
transfer restore
[[ $(fingerprint) == "$before" ]]
echo "PASS $app all selected file paths and SHA-256 match before application startup"
docker exec "$LAB_CONTAINER" bash -ec '
    if [[ $1 == postgres ]]; then
        PGPASSWORD=Lab-Db-1-local /usr/lib/postgresql/15/bin/psql -Xqw -v ON_ERROR_STOP=1 \
            -h 127.0.0.1 -p 15432 -U custoslab -d custoslab < /work/custoslab.sql
    else
        client=mariadb
        if [[ $1 == mysql8 ]]; then client=mysql; fi
        "$client" --no-defaults --protocol=SOCKET --socket=/tmp/db.sock --user=loader \
            --binary-mode custoslab < /work/custoslab.sql
    fi
    rm -- /work/custoslab.sql
' load "$LAB_ENGINE"
bash "$lab/$app.sh" verify
echo "PASS $app restored on a new server without an installed profile"
