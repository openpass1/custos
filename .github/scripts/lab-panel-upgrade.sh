#!/usr/bin/env bash
# Runs only on a disposable systemd runner with the official 1.7.4 service already installed.
# The separate Debian container exposes Monitor on loopback only. No registration data leaves the job.
set -euo pipefail
[[ "${GITHUB_ACTIONS:-}" == true && "${RUNNER_ENVIRONMENT:-}" == github-hosted ]]
[[ "$LAB" == /var/tmp/custos-upgrade.* ]]
[[ "$(custos version)" == 1.7.4 ]]
if [[ "$VERSION" == 2.0.0 ]]; then
    mkdir panel packages
    releases=https://github.com/openpass1/custos/releases/download
    curl --proto '=https' --proto-redir '=https' -fsSL --retry 3 \
        "$releases/server-v2.0.0/custos-server-2.0.0.zip" -o panel/custos-server.zip
    curl --proto '=https' --proto-redir '=https' -fsSL --retry 3 \
        "$releases/client-v2.0.0/custos-linux-2.0.0.zip" -o packages/custos-linux-2.0.0.zip
    sha256sum --strict -c <<'EOF'
642c36b9c869a38140575c96e3cf39a07e316fbeca73b461e3136eec8e322375  panel/custos-server.zip
0f47bfdf76c961221a61d2e537d668f7c78d9e1d373ba59169d13a8673a3bb76  packages/custos-linux-2.0.0.zip
EOF
else
    [[ "$VERSION" =~ ^1\.99\.[0-9]+$ ]]
    (cd panel && sha256sum --strict -c SHA256SUMS.txt && test "$(cat COMMIT.txt)" = "$SOURCE_SHA")
fi
zip="packages/custos-linux-$VERSION.zip"
sha=$(sha256sum < "$zip")
sha=${sha%% *}
work=$(mktemp -d)
port=18786
url="http://127.0.0.1:$port"
cookies="$work/cookies"
password=$(openssl rand -hex 24)
unit=/run/systemd/system/custos.service.d/68-lab.conf
box=$(docker run --init --rm -d -p "127.0.0.1:$port:80" -v "$PWD/panel:/opt/packages:ro" debian:13 sleep infinity)
cleanup() {
    if sudo test -e "$unit"; then
        sudo rm -f "$unit"
        sudo systemctl daemon-reload
    fi
    docker stop "$box" >/dev/null
    rm -rf "$work"
}
trap cleanup EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
db() { docker exec "$box" mariadb -N -B custos -e "$1"; }
wait_for() {
    for _ in {1..75}; do
        if [ "$(db "$1")" = "$2" ]; then return; fi
        sleep 2
    done
    db 'SELECT status, agent_version, last_heartbeat_at FROM agents; SELECT kind, status FROM commands'
    fail "$3"
}
post() {
    local csrf code
    csrf=$(sed -nE '/name="_csrf"/ { s/.*name="_csrf" value="([a-f0-9]+)".*/\1/p; q; }' "$work/page")
    [[ "$csrf" =~ ^[a-f0-9]{64}$ ]] || fail 'Missing form token'
    code=$(curl -sS -b "$cookies" -c "$cookies" -o /dev/null -w '%{http_code}' \
        -F "_csrf=$csrf" "$url$1" "${@:2}")
    [ "$code" = 303 ] || fail "POST $1 returned $code"
}
login() {
    curl -fsS -c "$cookies" "$url/login" -o "$work/page"
    post /login -F login=admin -F "password=$password"
    curl -fsS -b "$cookies" "$url/" -o "$work/page"
    grep -qF 'action="/logout"' "$work/page" || fail 'Session not established'
    grep -qF "data-version=\"$1\"" "$work/page" || fail "Expected panel $1"
}
binding() {
    db "SELECT id, machine_guid, public_key FROM agents WHERE status='approved';
        SELECT agent_id, id, revision, enabled, data FROM tasks ORDER BY id" | sha256sum
}

echo 'Installing the published Monitor and registering the published Linux service'
curl --proto '=https' --proto-redir '=https' -fsSL --retry 3 \
    https://github.com/openpass1/custos/releases/download/server-v1.5.6/custos-server-1.5.6.zip -o "$work/monitor.zip"
echo "7bda513117e92f062caf34d877c3e5a84b8b0b6fc7b48bca323a097176e9a328  $work/monitor.zip" | sha256sum --strict -c
unzip -p "$work/monitor.zip" server/install.sh > "$work/install.sh"
docker cp "$work/monitor.zip" "$box:/opt/monitor.zip"
docker cp "$work/install.sh" "$box:/opt/install.sh"
docker exec -e CUSTOS_ADMIN_PASSWORD="$password" "$box" bash /opt/install.sh --yes \
    --package=/opt/monitor.zip --url="$url" --admin=admin --language=en --timezone=UTC > "$work/install"
connection=$(sed -nE 's/^[[:space:]]*Connection string:[[:space:]]+(http[^ ]+).*/\1/p' "$work/install" | tail -n 1)
[[ "$connection" == "$url#"* ]] || fail 'No connection string'
login 1.5.6
db "INSERT INTO settings (name, value) VALUES ('heartbeat_interval_s','10') ON DUPLICATE KEY UPDATE value='10'"
sudo custos connect "$connection" >/dev/null
wait_for "SELECT COUNT(*) FROM agents WHERE status='pending'" 1 'Registration did not arrive'
id=$(db 'SELECT id FROM agents')
[[ "$id" =~ ^[0-9a-f-]{36}$ ]]
post "/agents/$id/approve"
wait_for "SELECT COUNT(*) FROM agents WHERE status='approved' AND last_heartbeat_at IS NOT NULL AND agent_version='1.7.4'" 1 'No heartbeat from 1.7.4'
sudo python3 -I .github/scripts/lab-linux-upgrade.py prepare 1.7.4 "$LAB"
wait_for "SELECT COUNT(*) FROM runs WHERE agent_id='$id' AND status='success'" 1 'No original backup report'
wait_for "SELECT COUNT(*) FROM tasks WHERE agent_id='$id'" 1 'No original task'
before=$(binding)
run=$(db 'SELECT id FROM runs')
[[ "$run" =~ ^[0-9a-f-]{36}$ ]]
site=/var/www/custos/server
echo "Upgrading Monitor 1.5.6 to Control Panel $VERSION with the original updater"
docker exec -w "$site" "$box" bash install.sh --update --package=/opt/packages/custos-server.zip > "$work/upgrade"
login "$VERSION"
[[ "$(binding)" == "$before" ]]
[[ "$(db "SELECT COUNT(*) FROM agents WHERE workspace_managed=0 AND task_tests IS NULL AND restore_export IS NULL")" == 1 ]]
heartbeat=$(db 'SELECT last_heartbeat_at FROM agents')
wait_for "SELECT COUNT(*) FROM agents WHERE last_heartbeat_at > '$heartbeat' AND agent_version='1.7.4'" 1 'The old agent stopped reporting'

# Monitor 1.5.6 used 100 MiB. Site updates preserve the administrator's FPM and nginx files.
# Only this clean lab instance has known stock values. Apply the documented limits explicitly.
docker exec "$box" bash -ec '
    php=$(sed -n "s/^PHP=//p" /etc/custos/install.conf)
    pool="/etc/php/$php/fpm/pool.d/custos.conf"
    sed -i "/upload_max_filesize/s/100M/256M/; /post_max_size/s/100M/260M/" "$pool"
    sed -i "s/client_max_body_size 100m;/client_max_body_size 260m;/" /etc/nginx/sites-available/custos
    nginx -t
    # A graceful reload can still serve the next request with the old 100 MiB limit.
    service "php$php-fpm" restart
    service nginx restart
'
post /updates/upload -F "package=@$zip"
[[ "$(db "SELECT sha256 FROM agent_updates WHERE kind='linux' AND version='$VERSION' AND LENGTH(signature)>0")" == "$sha" ]] || fail 'ZIP not signed and stored'
post "/updates/linux/$VERSION/current"
[[ "$(db "SELECT version FROM agent_updates WHERE kind='linux' AND is_current=1")" == "$VERSION" ]]
send_update() { post /updates/install -F kind=custos -F target=selected -F "agent_ids[]=$id"; }
updates="SELECT COUNT(*) FROM commands WHERE kind='update.install' AND agent_id='$id'"

# A one-time startup refusal on the new binary tests the shipping updater's own fallback.
# The original service can start normally. Never change the package or bypass its signature check.
echo 'Simulating a startup failure after a signed update'
sudo mkdir -p "$(dirname "$unit")"
printf '%s\n' "test \"\$(/opt/custos/custos version)\" != \"$VERSION\"" | sudo tee "$LAB/start-check.sh" >/dev/null
printf '%s\n' '[Service]' "ExecStartPre=/bin/sh $LAB/start-check.sh" | sudo tee "$unit" >/dev/null
sudo systemctl daemon-reload
send_update
wait_for "$updates AND status='failed'" 1 'No failure receipt from the original service'
sudo grep -qF 'result: ok=false rolled_back=true' /var/log/custos/update.log || fail 'No agent rollback'
systemctl is-active custos
[[ "$(custos version)" == 1.7.4 && "$(binding)" == "$before" ]]
sudo python3 -I .github/scripts/lab-linux-upgrade.py rollback 1.7.4 "$LAB"
sudo rm -f "$unit"
sudo systemctl daemon-reload
echo 'Retrying the same assigned package through the panel'
send_update
wait_for "$updates AND status='done'" 1 'No successful update receipt'
wait_for "SELECT COUNT(*) FROM agents WHERE id='$id' AND agent_version='$VERSION' AND workspace_managed=0" 1 'Agent identity or version changed unexpectedly'
[[ "$(db "SELECT COUNT(*) FROM runs WHERE id='$run' AND status='success'")" == 1 ]]
[[ "$(db 'SELECT COUNT(*) FROM workspace_access')" == 0 ]]
[[ "$(custos version)" == "$VERSION" ]]
send_update
[[ "$(db "$updates")" == 2 ]] || fail 'Repeated assignment queued another update'
echo "Reverting the panel only, retaining the updated service $VERSION"
docker exec -w "$site" "$box" bash -ec '
    php=$(sed -n "s/^PHP=//p" /etc/custos/install.conf)
    runuser -u custos -- "php$php" bin/update.php --rollback --yes
    service "php$php-fpm" restart
'
login 1.5.6
heartbeat=$(db 'SELECT last_heartbeat_at FROM agents')
wait_for "SELECT COUNT(*) FROM agents WHERE id='$id' AND agent_version='$VERSION' AND last_heartbeat_at > '$heartbeat'" 1 'New agent could not report to 1.5.6'
sudo python3 -I .github/scripts/lab-linux-upgrade.py upgrade "$VERSION" "$LAB"
wait_for "SELECT COUNT(*) FROM runs WHERE agent_id='$id' AND status='success'" 2 'Missing new backup report on Monitor 1.5.6'
echo 'Monitor 1.5.6 accepted the new backup report under the same identity.'
