#!/usr/bin/env bash
# Only for the disposable Debian container in server-install.yml. Start with the installer, site and simulated
# Linux agent from the pinned Monitor release. Use the same agent state and the original updater across the upgrade.
set -euo pipefail

version=$1
[[ "$version" =~ ^1\.99\.[0-9]+$ ]]
[[ -f /.dockerenv && ! -e /var/www/custos ]] || { echo "Use a clean Docker container." >&2; exit 1; }
packages=/opt/packages
old="$packages/custos-server-1.5.6.zip"
new="$packages/custos-server-$version.zip"
url=http://localhost
password=Test-password-1
work=$(mktemp -d)
cookies="$work/cookies"

fail() { printf '[FAIL] %s\n' "$*" >&2; exit 1; }
db() { mariadb --batch --skip-column-names custos -e "$1"; }
site() { runuser -u custos -- "$php" "$@"; }
agent() { site /home/custos/old/server/tools/fake-agent.php --linux --once --result=success "$@"; }

post() {
    local token code
    token=$(sed -nE '/name="_csrf"/ { s/.*name="_csrf" value="([a-f0-9]+)".*/\1/p; q; }' "$work/page")
    [ -n "$token" ] || fail "Missing CSRF token for $1."
    code=$(curl -sS -b "$cookies" -c "$cookies" -o /dev/null -w '%{http_code}' \
        -d "_csrf=$token" "$url$1" "${@:2}")
    [ "$code" = 303 ] || fail "POST $1 returned $code."
}
# A fresh session for each login. Check a protected page without following redirects back to the login form.
login() {
    curl -fsS -c "$cookies" "$url/login" -o "$work/page"
    post /login -d "login=admin&password=$password"
    curl -fsS -b "$cookies" "$url/" -o "$work/page"
    grep -q 'action="/logout"' "$work/page" || fail "Admin cannot open the dashboard."
    grep -qF "data-version=\"$1\"" "$work/page" || fail "Web server is not running $1."
    for asset in app.css app.js; do
        curl -fsS "$url/assets/$asset" | cmp - "public/assets/$asset" || fail "$asset not served correctly on $1."
    done
    curl -fsS "$url/api/health" -o "$work/health"
    grep -q '"status":"ok"' "$work/health" || fail "Health check failed on $1."
}

successful_runs() { db "SELECT COUNT(*) FROM runs WHERE agent_id='$id' AND status='success'"; }

# Include the task JSON (schedule, destinations and sources), the user's original password hash, and the original
# run IDs. Exclude timestamps refreshed by login or heartbeat. No secrets from the installed site go to the log.
snapshot() {
    db "SELECT id, login, password_hash, disabled FROM users ORDER BY id;
        SELECT id, status, public_key, machine_guid, settings FROM agents ORDER BY id;
        SELECT agent_id, id, revision, enabled, data FROM tasks ORDER BY agent_id, id;
        SELECT agent_id, task_id, id, status, started_at FROM runs ORDER BY id;" | sha256sum
}

echo 'Installing Monitor 1.5.6 and preparing two users, an approved agent, tasks and run history'
CUSTOS_ADMIN_PASSWORD="$password" bash "$packages/install.sh" --yes --package="$old" --url="$url" \
    --admin=admin --language=en --timezone=Europe/Berlin > "$work/install"
connection=$(sed -nE 's/^[[:space:]]*Connection string:[[:space:]]+(http[^ ]+).*/\1/p' "$work/install" | tail -n 1)
[ -n "$connection" ] || fail "No registration string."
cd /var/www/custos/server
php="php$(sed -n 's/^PHP=//p' /etc/custos/install.conf)"
login 1.5.6
post /users -d 'login=operator&password=Other-password-2'
[ "$(db 'SELECT COUNT(*) FROM users')" = 2 ] || fail "Second administrator was not created."
runuser -u custos -- unzip -q "$old" -d /home/custos/old
agent --connect="$connection"
id=$(db "SELECT id FROM agents WHERE status='pending'")
[[ "$id" =~ ^[0-9a-f-]{36}$ ]] || fail "No pending agent."
post "/agents/$id/approve"
agent --url="$url"
[ "$(db 'SELECT COUNT(*) FROM tasks')" -gt 0 ] || fail "No tasks."
runs=$(successful_runs)
[ "$runs" -gt 0 ] || fail "No successful run."
schema=$(db 'SELECT version FROM schema_migrations ORDER BY version')
[ "${schema##*$'\n'}" = 020_linux_client.sql ] || fail "Unexpected Monitor schema."
before=$(snapshot)
sha256sum config/config.php config/keys/server.key config/keys/server.pub > "$work/files"

echo "Updating Monitor 1.5.6 to Control Panel $version using the installed updater"
bash install.sh --update --package="$new" | tee "$work/update"
grep -qF "The site is updated: 1.5.6 -> $version" "$work/update" || fail "bin/update.php did not finish."
sha256sum -c "$work/files"
[ "$(snapshot)" = "$before" ] || fail "Accounts, agent, tasks or history changed during the upgrade."
[ "$(db 'SELECT version FROM schema_migrations ORDER BY version')" = "$(cd migrations && printf '%s\n' *.sql)" ] \
    || fail "Not all shipped migrations ran."
[ "$(db 'SELECT login FROM users WHERE workspace_owner=1')" = admin ] || fail "Only the first admin should be owner."
[ "$(db 'SELECT COUNT(*) FROM workspace_access')" = 0 ] || fail "Unexpected new workspace grants."
[ "$(db 'SELECT COUNT(*) FROM agents WHERE workspace_managed=0 AND restore_export IS NULL AND task_tests IS NULL')" = 1 ] \
    || fail "New capabilities enabled for an old agent."
code=$(curl -sS -b "$cookies" -o /dev/null -w '%{http_code}' "$url/")
[ "$code" = 303 ] || fail "The pre-upgrade session has no auth_epoch and must sign in again."
login "$version"
agent --url="$url"
[ "$(successful_runs)" -gt "$runs" ] || fail "The old agent could not report another run with its original keys."

# Capture the installed page and its next poll on the disposable runner only. Neither sessions nor
# HTML are published with the installer. Exercise a machine with expandable reasons and a changed run.
if [ -d /opt/browser ]; then
    agent --url="$url" --result=error
    curl -fsS -b "$cookies" "$url/" -o /opt/browser/dashboard.html
    curl -fsS -b "$cookies" "$url/agents/$id" -o /opt/browser/machine.html
    curl -fsS -b "$cookies" "$url/updates" -o /opt/browser/updates.html
    agent --url="$url" --result=error
    curl -fsS -b "$cookies" -H 'Accept: application/json' "$url/dashboard/live" -o /opt/browser/live.json
    cp public/assets/app.{css,js} public/assets/vendor/chart.umd.min.js /opt/browser/

    # A second task has no runs yet. Capture the same page across the two-point chart threshold.
    task=$(db "SELECT id FROM tasks t WHERE agent_id='$id' AND NOT EXISTS
        (SELECT 1 FROM runs r WHERE r.agent_id=t.agent_id AND r.task_id=t.id) LIMIT 1")
    [[ "$task" =~ ^[0-9a-f-]{36}$ ]] || fail "No unused task for the live chart test."
    for n in 1 2 3; do
        db "INSERT INTO runs (id,agent_id,task_id,started_at,finished_at,duration_s,source_bytes,bytes_written,status,received_at)
            VALUES (UUID(),'$id','$task',UTC_TIMESTAMP()-INTERVAL $((4-n)) MINUTE,UTC_TIMESTAMP(),$n,$n*100,$n*10,'success',UTC_TIMESTAMP())"
        curl -fsS -b "$cookies" "$url/agents/$id/tasks/$task" -o "/opt/browser/task-$n.html"
    done

    # Replay the same installation under two accounts and a fresh session of the first.
    curl -fsS -c "$cookies" "$url/login" -o "$work/page"
    post /login -d 'login=operator&password=Other-password-2'
    curl -fsS -b "$cookies" "$url/" -o /opt/browser/operator.html
    login "$version"
    cp "$work/page" /opt/browser/signed-in-again.html
fi

echo 'Checking rollback to Monitor 1.5.6'
runs=$(successful_runs)
before=$(snapshot)
site bin/update.php --rollback --yes
service "$php-fpm" reload
sha256sum -c "$work/files"
[ "$(snapshot)" = "$before" ] || fail "Accounts, agent, tasks or history changed during rollback."
[ "$(db 'SELECT version FROM schema_migrations ORDER BY version')" = "$schema" ] || fail "Old schema not restored."
[ "$(db "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema='custos' AND table_name='workspace_access'")" = 0 ] \
    || fail "New workspace table left after rollback."
login 1.5.6
agent --url="$url"
[ "$(successful_runs)" -gt "$runs" ] || fail "The old agent could not report a run after rollback."
echo "[PASS] Monitor 1.5.6 -> Control Panel $version -> Monitor 1.5.6"
