#!/usr/bin/env bash
# Grafana OSS 11.6.11 (AGPLv3). Keep the image's writable paths inside the isolated lab.
set -euo pipefail
[[ $# == 1 && ( $1 == seed || $1 == verify ) ]] || exit 2
[[ $LAB_CONTAINER =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && $LAB_VOLUME =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]]
[[ $LAB_TOKEN =~ ^[a-zA-Z0-9]+$ ]]
[[ $(docker container inspect -f '{{.HostConfig.NetworkMode}}' "$LAB_CONTAINER") == none ]]
docker volume inspect "$LAB_VOLUME" >/dev/null
image=grafana/grafana:11.6.11@sha256:ef40abf9a6465c5ec7564bcdf3aa11969a192e494f24b761c671c4ee0c08a665
probe=$(dirname "$0")/grafana.py
worker=(docker exec -i -u 1000:1000 -e LAB_TOKEN "$LAB_CONTAINER" python3 -)
if [[ $1 == seed ]]; then
    "${worker[@]}" prepare < "$probe"
fi

app=$(docker run -d --init --network "container:$LAB_CONTAINER" --user 1000:1000 \
    --cap-drop ALL --security-opt no-new-privileges -v "$LAB_VOLUME:/work" \
    -e HOME=/tmp --entrypoint /bin/sh "$image" -ec '
    unset GF_PATHS_DATA GF_PATHS_PLUGINS GF_PATHS_PROVISIONING GF_PATHS_LOGS GF_PATHS_CONFIG
    exec /usr/share/grafana/bin/grafana server --homepath=/usr/share/grafana --config=/work/site/grafana.ini
')
cleanup() {
    if (( $? != 0 )); then docker logs --tail 30 "$app" >&2 || true; fi
    docker rm -fv "$app" >/dev/null
}
trap cleanup EXIT
trap 'exit 130' INT TERM HUP
for _ in {1..180}; do
    if docker exec "$app" curl -fs --max-time 2 http://127.0.0.1:18080/api/health >/dev/null; then break; fi
    [[ $(docker inspect -f '{{.State.Running}}' "$app") == true ]]
    sleep 1
done
"${worker[@]}" "$1" < "$probe"
docker stop -t 45 "$app" >/dev/null
[[ $(docker inspect -f '{{.State.ExitCode}}' "$app") == 0 ]]
special=$(docker exec "$LAB_CONTAINER" find /work/site ! -type f ! -type d -print -quit)
[[ -z $special ]]
