#!/usr/bin/env bash
# Redmine 6.0.13 (GPL-2.0-or-later). Use only the bundled Rails stack, never the
# image entrypoint which can install gems and run migrations on a restored server.
set -euo pipefail
[[ $# == 1 && ( $1 == seed || $1 == verify ) ]] || exit 2
: "$LAB_CONTAINER" "$LAB_VOLUME" "$LAB_TOKEN"
[[ $LAB_CONTAINER =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && $LAB_VOLUME =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]]
[[ $LAB_TOKEN =~ ^[a-zA-Z0-9]+$ ]]
[[ $(docker container inspect -f '{{.HostConfig.NetworkMode}}' "$LAB_CONTAINER") == none ]]
docker volume inspect "$LAB_VOLUME" >/dev/null
image=redmine:6.0.13-bookworm@sha256:5daa97a8d4f1470df4748d8bf40e4898d09904aa8facdc919b06dc35a7110065

exec docker run --rm --init -i --network "container:$LAB_CONTAINER" \
    --user 1000:1000 --cap-drop ALL --security-opt no-new-privileges \
    -v "$LAB_VOLUME:/work" -e LAB_TOKEN -e RAILS_ENV=production -e REDMINE_LANG=en \
    --entrypoint bash "$image" -euc '
        set -o pipefail
        umask 077
        [[ $REDMINE_VERSION == 6.0.13 && -z ${DATABASE_URL:-} ]]
        SECRET_KEY_BASE=$(printf "secret:%s" "$LAB_TOKEN" | sha512sum | cut -d" " -f1)
        export SECRET_KEY_BASE
        if [[ $1 == seed ]]; then
            mkdir /work/site/files
            cat > /work/site/database.yml <<YAML
production:
  adapter: mysql2
  database: custoslab
  host: 127.0.0.1
  port: 14306
  username: custoslab
  password: "Lab-Db-1-local"
  encoding: utf8mb4
  variables:
    tx_isolation: "READ-COMMITTED"
YAML
        fi
        # The site volume contains only the persistent database settings and attachments.
        # The same immutable deployment wiring is used in each fresh application container.
        cp /work/site/database.yml config/database.yml
        printf "production:\n  attachments_storage_path: /work/site/files\n" > config/configuration.yml
        if [[ $1 == seed ]]; then
            bundle exec rake db:migrate redmine:load_default_data </dev/null >/dev/null
        fi
        exec bundle exec ruby - "$1"
    ' lab "$1" < "$(dirname "$0")/redmine.rb"
