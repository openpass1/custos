#!/usr/bin/env bash
# HedgeDoc 1.x, local uploads and the native MariaDB dialect.
set -euo pipefail
[[ $# == 1 && ( $1 == seed || $1 == verify ) ]] || exit 2
[[ $LAB_CONTAINER =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && $LAB_VOLUME =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]]
[[ $LAB_TOKEN =~ ^[a-zA-Z0-9]+$ ]]
[[ $(docker container inspect -f '{{.HostConfig.NetworkMode}}' "$LAB_CONTAINER") == none ]]
docker volume inspect "$LAB_VOLUME" >/dev/null
image=quay.io/hedgedoc/hedgedoc:1.12.3@sha256:32f8b20bf88a156b0b45a82943d532ee2b09586bb3b06b49e67d95489caa4335

exec docker run --rm --init -i --network "container:$LAB_CONTAINER" \
    --user 1000:1000 --cap-drop ALL --security-opt no-new-privileges \
    -v "$LAB_VOLUME:/work" -w /hedgedoc -e LAB_TOKEN -e NODE_ENV=production \
    -e CMD_CONFIG_FILE=/work/site/config.json \
    --entrypoint node "$image" --input-type=module - "$1" < "$(dirname "$0")/hedgedoc.mjs"
