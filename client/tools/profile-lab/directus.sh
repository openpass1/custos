#!/usr/bin/env bash
# Directus 11.14.1 (BUSL-1.1), disposable evaluation only. The database container
# supplies an isolated loopback network. No ports, image changes or host bind mounts.
set -euo pipefail
[[ $# == 1 && ( $1 == seed || $1 == verify ) ]] || exit 2
: "$LAB_CONTAINER" "$LAB_VOLUME" "$LAB_TOKEN"
[[ $LAB_CONTAINER =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && $LAB_VOLUME =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]]
[[ $LAB_TOKEN =~ ^[a-zA-Z0-9]+$ ]]
[[ $(docker container inspect -f '{{.HostConfig.NetworkMode}}' "$LAB_CONTAINER") == none ]]
docker volume inspect "$LAB_VOLUME" >/dev/null
image=directus/directus:11.14.1@sha256:ed77e528106e51433ecf513755b13c1be1697daa5c63a264345e778f5f141285

# Run in the foreground. The Directus process is a child of the probe and must
# terminate before CUSTOS can begin its cold backup or remove the fixture.
exec docker run --rm --init -i --network "container:$LAB_CONTAINER" \
    --user 1000:1000 --cap-drop ALL --security-opt no-new-privileges \
    -v "$LAB_VOLUME:/work" -e LAB_TOKEN -e CONFIG_PATH=/work/site/config.json \
    --entrypoint node "$image" --input-type=module - "$1" < "$(dirname "$0")/directus.mjs"
