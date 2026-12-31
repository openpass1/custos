#!/usr/bin/env bash
# One offline receiver per ZIP in the isolated OpenSSH migration labs.
set -euo pipefail
umask 077
[[ $# == 4 && $EUID == 0 && $$ == 1 && -n ${CUSTOS_HELPER_BASH_LAB:-} ]] || exit 2
root=$1
receiver=$2
client=$3/custos.dll
run=$4
[[ $root =~ ^/tmp/clt-[0-9a-f]{8}$ && $receiver =~ ^$root/migration-restore-[0-9a-f]{6}$ ]] || exit 2
[[ -f $client && ! -L $root && ! -L $receiver && $(stat -c '%u:%a' "$receiver") == 0:700 ]] || exit 2
[[ $(findmnt -n -o PROPAGATION /) == private && $(awk 'NR>2 {print $1}' /proc/net/dev) == lo: ]] || exit 2

# Hide every other archive, the original task, its history and all SSH credentials.
# The receiver starts with one read-only ZIP and an empty destination. Nothing
# from this namespace is kept except the restored files and its own test state.
mount --bind "$receiver" "$root"
cd "$root"
shopt -s dotglob nullglob
contents=(*)
archives=(archive/*)
[[ ${#contents[@]} == 1 && ${contents[0]} == archive && ${#archives[@]} == 1 && ${archives[0]} == *.zip ]] || exit 2
mount --bind archive archive
mount -o remount,bind,ro archive
mkdir restored
socket=$root/agent.sock
custos=(env -i "PATH=$PATH" "DOTNET_ROOT=${DOTNET_ROOT:-}" "HOME=$root" LC_ALL=C.UTF-8
    "CUSTOS_DATA_DIR=$root/state" "CUSTOS_SOCKET=$socket" dotnet "$client")
"${custos[@]}" agent --systemd &
agent=$!
trap 'kill "$agent" 2>/dev/null || true' EXIT
for _ in {1..200}; do
    if [[ -S $socket ]]; then break; fi
    kill -0 "$agent"
    sleep 0.1
done
[[ -S $socket ]]
"${custos[@]}" restore list --from "$root/archive" | grep -F -- "$run"
"${custos[@]}" restore start --from "$root/archive" --set "$run" --to "$root/restored"
kill -TERM "$agent"
wait "$agent"
trap - EXIT
