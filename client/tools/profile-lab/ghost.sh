#!/usr/bin/env bash
# Ghost 5.130.6. Test the MySQL driver on the disposable MariaDB fixture.
# Ghost recommends MySQL 8 for production.
set -euo pipefail
[[ $# == 1 && ( $1 == seed || $1 == verify ) ]] || exit 2
[[ $LAB_CONTAINER =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && $LAB_VOLUME =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]]
[[ $LAB_TOKEN =~ ^[a-zA-Z0-9]+$ ]]
[[ $(docker container inspect -f '{{.HostConfig.NetworkMode}}' "$LAB_CONTAINER") == none ]]
docker volume inspect "$LAB_VOLUME" >/dev/null
image=ghost:5.130.6-alpine@sha256:a0506f3f05f5bdc6c950c5113cdcdb1e1f96fbf15f6dc0a39fc093c25348bdb5

# Seed the content directory only on the source. Ghost uses the exact local
# production configuration from the site on both servers.
exec docker run --rm --init -i --network "container:$LAB_CONTAINER" \
    --user 1000:1000 --cap-drop ALL --security-opt no-new-privileges \
    -v "$LAB_VOLUME:/work" -w /work/site -e LAB_TOKEN -e NODE_ENV=production \
    --entrypoint node "$image" --input-type=module - "$1" < "$(dirname "$0")/ghost.mjs"
