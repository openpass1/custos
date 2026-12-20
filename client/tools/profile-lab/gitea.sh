#!/usr/bin/env bash
# Gitea 1.24.6 (MIT). Use the stock rootless binary and only the disposable lab's loopback.
set -euo pipefail
[[ $# == 1 && ( $1 == seed || $1 == verify ) ]] || exit 2
[[ $LAB_CONTAINER =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && $LAB_VOLUME =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]]
[[ $LAB_TOKEN =~ ^[a-zA-Z0-9]+$ ]]
[[ $(docker container inspect -f '{{.HostConfig.NetworkMode}}' "$LAB_CONTAINER") == none ]]
docker volume inspect "$LAB_VOLUME" >/dev/null
image=gitea/gitea:1.24.6-rootless@sha256:91f2b27e080739f0d19dba716c3214f17257c632cf762e545b44ca577e37052c

app=$(docker run -d --init --network "container:$LAB_CONTAINER" --user 1000:1000 \
    --cap-drop ALL --security-opt no-new-privileges -v "$LAB_VOLUME:/work" \
    -e USER=git -e LAB_TOKEN -e GITEA_APP_INI=/work/site/app.ini --entrypoint /bin/sh "$image" -ec '
    gitea=/app/gitea/gitea
    mkdir -p "$TMPDIR" "$HOME"
    if [ "$1" = seed ]; then
        umask 077
        test -z "$(ls -A /work/site)"
        mkdir /work/site/data
        port=14306
        if [ "$2" = postgres ]; then port=15432; fi
        cat > "$GITEA_APP_INI" <<INI
RUN_MODE = prod
RUN_USER = git

[database]
DB_TYPE = $2
HOST = 127.0.0.1:$port
SSL_MODE = disable
NAME = custoslab
USER = custoslab
PASSWD = Lab-Db-1-local

[server]
APP_DATA_PATH = /work/site/data
HTTP_ADDR = 127.0.0.1
HTTP_PORT = 18080
ROOT_URL = http://127.0.0.1:18080/
OFFLINE_MODE = true
DISABLE_SSH = true

[repository]
ROOT = /work/site/data/repositories
DEFAULT_BRANCH = main

[security]
INSTALL_LOCK = true
SECRET_KEY = $("$gitea" generate secret SECRET_KEY)
INTERNAL_TOKEN = $("$gitea" generate secret INTERNAL_TOKEN)

[oauth2]
JWT_SECRET = $("$gitea" generate secret JWT_SECRET)

[service]
DISABLE_REGISTRATION = true

[actions]
ENABLED = false

[indexer]
ISSUE_INDEXER_TYPE = db

[queue]
TYPE = channel

[log]
MODE = console
LEVEL = warn
INI
        "$gitea" --config "$GITEA_APP_INI" migrate
        "$gitea" --config "$GITEA_APP_INI" admin user create --username labuser --email lab@example.invalid \
            --admin --must-change-password=false --password "Lab-Admin-$LAB_TOKEN"
    fi
    unset LAB_TOKEN
    exec "$gitea" --config "$GITEA_APP_INI" web
' lab "$1" "$LAB_ENGINE")
cleanup() {
    if (( $? != 0 )); then docker logs --tail 30 "$app" >&2 || true; fi
    docker rm -fv "$app" >/dev/null
}
trap cleanup EXIT
trap 'exit 130' INT TERM HUP
for _ in {1..180}; do
    if docker exec "$app" curl -fs --max-time 2 http://127.0.0.1:18080/api/v1/version >/dev/null; then break; fi
    [[ $(docker inspect -f '{{.State.Running}}' "$app") == true ]]
    sleep 1
done
docker exec -i -u 1000:1000 -e LAB_TOKEN "$LAB_CONTAINER" python3 - "$1" < "$(dirname "$0")/gitea.py"
docker stop -t 45 "$app" >/dev/null
[[ $(docker inspect -f '{{.State.ExitCode}}' "$app") == 0 ]]
special=$(docker exec "$LAB_CONTAINER" find /work/site ! -type f ! -type d -print -quit)
[[ -z $special ]]
