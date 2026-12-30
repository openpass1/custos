#!/usr/bin/env bash
# Tests server/install.sh in a clean container of one system: a new installation without questions, the site and
# its health check, a fake agent that registers, a second run of the script and an update.
#
#   server/tests/install/run.sh debian:12 /path/to/custos-server.zip
#
# Needs Docker. The package is the zip the Release workflow (or the Server workflow) makes: the folder server/ with
# vendor/. Containers have no systemd, so the script starts the services with their init scripts.

set -euo pipefail

base=$1
package=$(realpath "$2")
root=$(cd "$(dirname "$0")/../../.." && pwd)
password='Test-password-1'
work=$(mktemp -d)
name="custos-install-${work##*/}"
network=
url=http://localhost

cleanup() {
    docker rm -f "$name" > /dev/null 2>&1 || true
    if [ -n "$network" ]; then docker network rm "$network" > /dev/null || true; fi
    rm -rf "$work"
}
trap cleanup EXIT

step() { printf '\n### %s\n' "$*"; }
fail() { printf '\n[FAIL] %s\n' "$*" >&2; exit 1; }
in_box() { docker exec "$name" bash -c "$1"; }
check_lan() {
    [ -n "$network" ] || return 0
    step "Check the HTTP login from another machine on the private network ($1)"
    docker run --rm -i --pull never --network "$network" "$base" \
        timeout 30 bash -s -- "$address" "$1" < "$root/server/tests/install/lan.sh"
}

step "Container $base"
# --init: a small init process reaps the processes that the init scripts stop. Without it a stopped php-fpm stays
# a zombie, its init script waits for it to go and gives up, as no real server with systemd would.
docker run -d --init --name "$name" \
    -v "$root/server/install.sh:/opt/install.sh:ro" \
    -v "$package:/opt/custos-server.zip:ro" \
    "$base" sleep infinity > /dev/null

# Cover a LAN name and a LAN IP in the existing matrix. Keep the two localhost installations.
# Only the installer needs the default bridge for system packages. The peer has no external route.
if [ "$base" = debian:13 ] || [ "$base" = ubuntu:24.04 ]; then
    network=$(docker network create --internal "$name-lan")
    docker network connect --alias panel.test "$network" "$name"
    address=$(docker inspect -f "{{(index .NetworkSettings.Networks \"$name-lan\").IPAddress}}" "$name")
    if [ "$base" = debian:13 ]; then url=http://panel.test; else url="http://$address"; fi
fi

step "Install without questions"
docker exec -e CUSTOS_ADMIN_PASSWORD="$password" "$name" \
    bash /opt/install.sh --yes --package=/opt/custos-server.zip --url="$url" --admin=admin \
        --language=en --timezone=Europe/Berlin | tee "$work"/install.txt | sed '/Connection string:/d'
connection=$(sed -nE 's/^[[:space:]]*Connection string:[[:space:]]+(http[^ ]+).*/\1/p' "$work"/install.txt | tail -n 1)
[ -n "$connection" ] || fail "The script printed no connection string."
[[ "$connection" == "$url#"* ]] || fail "The connection string did not keep the requested HTTP address."
grep -qE "^  Connection string:  $connection\$" "$work"/install.txt \
    || fail "The summary at the end does not show the connection string."
grep -q 'Add a cron job' "$work"/install.txt && fail "The output asks to add the cron job that the script has added."
echo "The installer printed the connection string."
php=$(in_box 'sed -n "s/^PHP=//p" /etc/custos/install.conf')
[ -n "$php" ] || fail "/etc/custos/install.conf has no PHP version."
in_box "grep -qFx 'php_admin_value[upload_max_filesize] = 256M' /etc/php/$php/fpm/pool.d/custos.conf"
in_box "grep -qFx 'php_admin_value[post_max_size] = 260M' /etc/php/$php/fpm/pool.d/custos.conf"
in_box "grep -q 'client_max_body_size 260m;' /etc/nginx/sites-available/custos"

step "The site answers"
code=$(in_box 'curl -s -o /dev/null -w "%{http_code}" http://localhost/login')
[ "$code" = 200 ] || fail "GET /login answered $code instead of 200."
# Outputs go into variables before grep -q: with pipefail, grep -q that stops reading early can fail the writer.
login=$(in_box 'curl -s http://localhost/login')
[[ "$login" == *CUSTOS* ]] || fail "The login page does not mention CUSTOS."
[[ "$login" == *'id="login-http-warning"'* ]] || fail "No warning before sign-in over HTTP."
# Include credentials in every place an ordinary nginx access log might record them.
in_box 'curl -sS -o /dev/null -e http://localhost/wall?token=sample-secret-ref -A sample-secret-agent "http://localhost/install/linux/sample-secret-path?token=sample-secret-query"'
in_box 'grep -q -E "\"GET\" [0-9]{3} [0-9]+$" /var/log/nginx/custos-access.log' || fail "No sanitized access log."
in_box 'if grep -Fq sample-secret- /var/log/nginx/*access*.log; then exit 1; fi' || fail "A URL or header leaked to an access log."

# Styles, fonts and icons are kept by the browser (location /assets/ of the nginx site).
assets=$(in_box 'curl -s -o /dev/null -D - http://localhost/assets/app.css')
[[ "${assets,,}" == *'cache-control: max-age=2592000'* ]] || fail "/assets/app.css comes without Cache-Control: max-age=2592000: $assets"
health=$(in_box 'curl -s http://localhost/api/health')
echo "$health"
[[ "$health" == *'"status":"ok"'* ]] || fail "/api/health is not ok: $health"
in_box 'grep -q "cron.php" /etc/cron.d/custos' || fail "No cron job."
[ "$(in_box 'stat -c "%U %a" /var/www/custos/server/config/config.php')" = 'custos 600' ] \
    || fail "config.php must belong to custos with mode 600."
old=$(unzip -p "$package" server/src/App.php | sed -nE "s/.*const VERSION = '([^']+)'.*/\1/p")
[ -n "$old" ] || fail "No version in the package."
in_box 'cd /var/www/custos/server && sha256sum config/config.php config/keys/server.{key,pub} > /tmp/installed.sha256'
check_lan "$old"

step "A fake agent registers"
in_box "cd /var/www/custos/server && runuser -u custos -- php$php tools/fake-agent.php --connect='$connection' --once" \
    | tee "$work"/agent.txt
grep -q 'every answer was signed and accepted' "$work"/agent.txt || fail "The fake agent was not accepted."

step "Run the script again: nothing is lost"
docker exec "$name" bash /opt/install.sh --yes --package=/opt/custos-server.zip | tee "$work"/again.txt | sed '/Connection string:/d'
grep -q 'Users already exist' "$work"/again.txt || fail "The second run did not keep the users."
grep -q 'Server key pair already exists' "$work"/again.txt || fail "The second run did not keep the key."
grep -qF "$connection" "$work"/again.txt || fail "The connection string changed after the second run."

step "Update to the same version: nothing to do; with --force: installed again by bin/update.php"
docker exec "$name" bash /opt/install.sh --update --package=/opt/custos-server.zip | tee "$work"/update.txt
grep -q 'is already installed' "$work"/update.txt || fail "--update did not see that the version is installed."
# The copy inside the site: the update replaces the install.sh that is running.
docker exec "$name" bash /var/www/custos/server/install.sh --update --force --package=/opt/custos-server.zip \
    | tee "$work"/force.txt
grep -q 'Updating with bin/update.php' "$work"/force.txt || fail "--update --force did not use bin/update.php."
grep -q 'The site is updated' "$work"/force.txt || fail "bin/update.php did not install the package again."
grep -q '^==> Done: CUSTOS Control Panel' "$work"/force.txt || fail "--update --force did not finish."
health=$(in_box 'curl -s http://localhost/api/health')
[[ "$health" == *'"status":"ok"'* ]] || fail "/api/health is not ok after the update: $health"

step "Update to a newer version, then an older package is refused"
# The same package with the version X.Y.Z.1, zipped the way the Release workflow zips it.
newer="$old.1"
(cd "$work" && unzip -q "$package" \
    && sed -i "s/const VERSION = '[^']*'/const VERSION = '$newer'/" server/src/App.php \
    && zip -q -r -X "custos-server-$newer.zip" server)
docker cp "$work/custos-server-$newer.zip" "$name:/opt/custos-server-$newer.zip"
docker exec "$name" bash /opt/install.sh --update --package="/opt/custos-server-$newer.zip" | tee "$work"/newer.txt
grep -qF "The site is updated: $old -> $newer" "$work"/newer.txt || fail "The site was not updated to $newer."
grep -qF "==> Done: CUSTOS Control Panel $old -> $newer" "$work"/newer.txt || fail "--update to $newer did not finish."
[ "$(in_box "sed -nE \"s/.*const VERSION = '([^']+)'.*/\\1/p\" /var/www/custos/server/src/App.php")" = "$newer" ] \
    || fail "The files of the site are not $newer."
health=$(in_box 'curl -s http://localhost/api/health')
[[ "$health" == *'"status":"ok"'* ]] || fail "/api/health is not ok after the update to $newer: $health"
in_box 'cd /var/www/custos/server && sha256sum --quiet -c /tmp/installed.sha256'
check_lan "$newer"
docker exec "$name" bash /opt/install.sh --update --package=/opt/custos-server.zip | tee "$work"/older.txt
grep -q 'is older than the installed version' "$work"/older.txt || fail "An older package was not refused."

printf '\n[PASS] %s\n' "$base"
