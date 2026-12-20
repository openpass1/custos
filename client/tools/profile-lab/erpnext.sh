#!/usr/bin/env bash
# ERPNext/Frappe round trip on the disposable, loopback-only MariaDB lab.
set -euo pipefail

erpnext=frappe/erpnext:v15.96.0@sha256:839f85d06b8676daf4deab624df74e782359b6a2030c28eecbb894894677860a
redis=redis:7.2-alpine@sha256:2f66de68111e64c3927859f158f8e666066dae2b97d9f82770a6f37a5aa1c335
if [[ $# != 1 || ! $1 =~ ^(seed|verify|pull)$ ]]; then
    echo "Usage: bash erpnext.sh seed|verify|pull" >&2
    exit 2
fi
for image in "$erpnext" "$redis"; do
    docker image inspect "$image" >/dev/null 2>&1 || docker pull "$image"
done
if [[ $1 == pull ]]; then exit 0; fi

[[ $LAB_CONTAINER =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && $LAB_VOLUME =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]]
[[ $LAB_TOKEN =~ ^[a-zA-Z0-9]+$ ]]
[[ $(docker container inspect -f '{{.HostConfig.NetworkMode}}' "$LAB_CONTAINER") == none ]]
docker volume inspect "$LAB_VOLUME" >/dev/null

instance=$(cat /proc/sys/kernel/random/uuid)
cache="custos-redis-$instance"
app="custos-erpnext-$instance"
cleanup() {
    docker rm -fv "$app" "$cache" >/dev/null 2>&1 || true
}
trap cleanup EXIT
trap 'exit 130' INT TERM HUP
common=(--pull never --network "container:$LAB_CONTAINER" --user 1000:1000
        --cap-drop ALL --security-opt no-new-privileges)

# Never save or reuse the cache. Only the site and its database cross the restore boundary.
docker run -d --name "$cache" "${common[@]}" --workdir /tmp --entrypoint redis-server "$redis" \
    --bind 127.0.0.1 --port 16379 --appendonly no --save '' >/dev/null
for _ in {1..30}; do
    if docker exec "$cache" redis-cli -p 16379 ping 2>/dev/null | grep -qx PONG; then break; fi
    sleep 0.3
done
docker exec "$cache" redis-cli -p 16379 ping | grep -qx PONG

bench=/home/frappe/frappe-bench
docker run --rm -i --name "$app" "${common[@]}" -v "$LAB_VOLUME:/work" \
    --workdir "$bench/sites" --env LAB_TOKEN \
    --env FRAPPE_REDIS_CACHE=redis://127.0.0.1:16379/0 \
    --env FRAPPE_REDIS_QUEUE=redis://127.0.0.1:16379/1 \
    --entrypoint "$bench/env/bin/python" "$erpnext" -u - "$1" < "$(dirname "$0")/erpnext.py"
