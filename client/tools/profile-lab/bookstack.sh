#!/usr/bin/env bash
# Use the image solely as a fixed distribution. No web server or image entrypoint.
set -euo pipefail
[[ $# == 1 && ( $1 == seed || $1 == verify ) ]] || exit 2
[[ $LAB_CONTAINER =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && $LAB_VOLUME =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]]
[[ $LAB_TOKEN =~ ^[a-zA-Z0-9]+$ ]]
[[ $(docker container inspect -f '{{.HostConfig.NetworkMode}}' "$LAB_CONTAINER") == none ]]
docker volume inspect "$LAB_VOLUME" >/dev/null
image=solidnerd/bookstack:25.11.3@sha256:bd11e759484c3c2a33a507e92e47a2f061fe6619861affc779d25fce60573c92

# Laravel must build its own provider manifests outside the read-only application tree.
exec docker run --rm --init -i --network "container:$LAB_CONTAINER" \
    --user 1000:1000 --cap-drop ALL --security-opt no-new-privileges \
    -v "$LAB_VOLUME:/work" -e LAB_TOKEN -w /var/www/bookstack \
    -e APP_PACKAGES_CACHE=/tmp/packages.php -e APP_SERVICES_CACHE=/tmp/services.php \
    -e APP_CONFIG_CACHE=/tmp/config.php -e APP_ROUTES_CACHE=/tmp/routes.php \
    --entrypoint php "$image" -d memory_limit=512M -- "$1" < "$(dirname "$0")/bookstack.php"
