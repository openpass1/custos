#!/bin/bash
# Runs as root in a disposable container with the checkout and release mounted read-only.
set -euo pipefail
export LC_ALL=C

version=${1:?usage: linux-compat-agent.sh VERSION ARCH}
arch=${2:?usage: linux-compat-agent.sh VERSION ARCH}
results=/results
archive=/release/custos-linux-$arch.tar.gz
installer=/source/client/linux/install.sh
work=
agent_pid=

mkdir -p "$results"

stage() {
  printf '%s\n' "$1" | tee "$results/stage"
}

fail() {
  printf '%s\n' "$*" >&2
  exit 1
}

cleanup() {
  local status=$?
  if [ -n "$agent_pid" ]; then
    kill "$agent_pid" 2>/dev/null || true
    wait "$agent_pid" 2>/dev/null || true
  fi
  if [ -n "$work" ]; then
    local log
    for log in "$work"/data/logs/runs/*/*.log; do
      [ ! -f "$log" ] || cp -- "$log" "$results/"
    done
    rm -rf -- "$work"
  fi
  if [ "$status" -ne 0 ] && [ -f "$results/agent.log" ]; then
    tail -n 40 "$results/agent.log"
  fi
  exit "$status"
}
trap cleanup EXIT

stage 'agent: prerequisites'
[ "$(id -u)" = 0 ] || fail 'The container must run the agent as root.'
case "$arch:$(uname -m)" in
  x64:x86_64|x64:amd64|arm64:aarch64|arm64:arm64) ;;
  *) fail "The $arch archive does not match the container architecture $(uname -m)." ;;
esac
[ -s "$archive" ] || fail "Release asset is missing or empty: $archive"
[ -r "$installer" ] || fail "The checkout is missing $installer"

stage 'agent: install prerequisites'
# Use the product's distribution checks and dependency selection. Repository setup happens before this script.
if ! bash "$installer" --packages-only > "$results/installer.log" 2>&1; then
  if grep -Eq 'glibc .* is too old|no glibc found|processor .* is not supported' "$results/installer.log"; then
    stage 'agent: unsupported runtime'
  elif grep -Eqi 'failed to fetch|could not resolve|connection timed out|could not connect|download.*failed|404 not found|certificate verification failed' "$results/installer.log"; then
    stage 'agent: package mirror failure'
  fi
  cat "$results/installer.log" >&2
  fail 'The CUSTOS installer rejected this environment or could not install its prerequisites.'
fi
cat "$results/installer.log"

stage 'agent: load release binary'
work=$(mktemp -d /tmp/custos-compat.XXXXXX)
export CUSTOS_DATA_DIR="$work/data" CUSTOS_SOCKET="$work/custos.sock"
mkdir -p "$work/program" "$CUSTOS_DATA_DIR/config" "$work/input/nested" "$work/backup" "$work/restored"
tar -xzf "$archive" -C "$work/program"
program="$work/program/custos"
[ -x "$program" ] || fail 'The release archive has no executable custos.'
if ! "$program" version > "$results/version.log" 2>&1; then
  cat "$results/version.log" >&2
  fail 'The released executable could not start.'
fi
actual_version=$(cat "$results/version.log")
[ "$actual_version" = "$version" ] || fail "Expected CUSTOS $version, found $actual_version."

# The CLI runs existing tasks. Seed its normal local configuration so this smoke test needs no Monitor.
task='Linux compatibility smoke'
cat > "$CUSTOS_DATA_DIR/config/tasks.json" <<TASK
{
  "config_revision": 1,
  "tasks": [{
    "id": "f3ffa093-5d6e-4ab4-9927-016eff4bfa76",
    "name": "$task",
    "revision": 1,
    "enabled": true,
    "backup_type": "full",
    "sources": [{"kind": "folder", "path": "$work/input"}],
    "destinations": [{"kind": "local", "path": "$work/backup"}],
    "schedule": {"type": "manual"},
    "vss": {"enabled": false},
    "layout": {"keep_top_dir": false},
    "archive": {"format": "7z", "level": 5, "seven_zip_threads": 1}
  }]
}
TASK
printf '%s\n' '{"check_updates":false,"debug_logging":true}' > "$CUSTOS_DATA_DIR/config/settings.json"
printf '%s\n' 'CUSTOS release compatibility' 'A second line with spaces.' > "$work/input/message.txt"
printf '\000\001\177\200\377\012' > "$work/input/nested/sample.bin"

stage 'agent: start and connect to socket'
# A normal foreground agent is enough for socket, backup and restore checks in a container without systemd.
"$program" agent > "$results/agent.log" 2>&1 &
agent_pid=$!
for _ in {1..30}; do
  kill -0 "$agent_pid" 2>/dev/null || fail 'The CUSTOS agent exited before opening its socket.'
  [ ! -S "$CUSTOS_SOCKET" ] || break
  sleep 1
done
[ -S "$CUSTOS_SOCKET" ] || fail 'The CUSTOS agent did not open its socket within 30 seconds.'
if ! timeout 20 "$program" status > "$results/status.log" 2>&1; then
  cat "$results/status.log" >&2
  fail 'The CLI could not connect to the running agent.'
fi

stage 'agent: write a 7z backup'
if ! timeout 20 "$program" run "$task" > "$results/backup.log" 2>&1; then
  cat "$results/backup.log" >&2
  fail 'The agent did not accept the backup task.'
fi
shopt -s globstar nullglob
set_id=
deadline=$((SECONDS + 60))
while [ "$SECONDS" -lt "$deadline" ]; do
  kill -0 "$agent_pid" 2>/dev/null || fail 'The CUSTOS agent exited during backup.'
  if timeout 10 "$program" restore list --task "$task" > "$results/restore-list.log" 2>&1; then
    # The first field of a CLI result is the run ID. Ignore messages such as “No backup sets”.
    candidate=$(awk 'NR == 1 {print $1}' "$results/restore-list.log")
    if [[ "$candidate" =~ ^[[:xdigit:]]{8}(-[[:xdigit:]]{4}){3}-[[:xdigit:]]{12}$ ]]; then
      set_id=$candidate
      break
    fi
  fi
  sleep 1
done
if [ -z "$set_id" ]; then
  cat "$results/backup.log" "$results/restore-list.log" >&2
  fail 'The backup did not produce a restorable set within 60 seconds.'
fi
archives=("$work"/backup/**/*.7z)
[ "${#archives[@]}" = 1 ] && [ -s "${archives[0]}" ] || fail 'Expected one non-empty 7z archive in the destination.'

stage 'agent: restore and compare files'
if ! timeout 60 "$program" restore start --task "$task" --set "$set_id" --to "$work/restored" > "$results/restore.log" 2>&1; then
  cat "$results/restore.log" >&2
  fail 'The agent could not restore the backup set.'
fi
for file in message.txt nested/sample.bin; do
  [ -f "$work/restored/$file" ] || fail "Expected restored file is missing: $file"
  original=$(sha256sum < "$work/input/$file")
  restored=$(sha256sum < "$work/restored/$file")
  [ "$original" = "$restored" ] || fail "The restored file differs: $file"
done
cat "$results/restore.log"
stage 'agent: backup and restore passed'
