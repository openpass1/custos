#!/usr/bin/env bash
# Run from client/. The optional command prefix can run test services in a disposable root namespace.
set -euo pipefail
umask 077
tests=${1:-tests/Custos.Linux.Tests/bin/Release/net11.0/Custos.Linux.Tests.dll}
if (( $# > 0 )); then shift; fi
service=("$@")
if (( ${#service[@]} == 0 )); then service=(sudo); fi
test -s "$tests"
test "$(id -u)" -ne 0
lab=$(mktemp -d /tmp/custos-exchange.XXXXXXXX)
daemon=
cleanup() {
    if [[ -n $daemon ]]; then
        kill "$daemon" 2>/dev/null || true
        wait "$daemon" 2>/dev/null || true
    fi
    "${service[@]}" rm -rf -- "$lab"
}
trap cleanup EXIT
touch "$lab/lab"
account=$(id -un)
port=$(python3 -c 'import socket
with socket.socket() as sock:
    sock.bind(("127.0.0.1", 0))
    print(sock.getsockname()[1])')
for name in host north-key south-key; do
    ssh-keygen -q -t ed25519 -N '' -f "$lab/$name"
done
fingerprint=$(ssh-keygen -lf "$lab/host.pub" | cut -d ' ' -f2)
cat "$lab/north-key.pub" "$lab/south-key.pub" > "$lab/keys"
cat > "$lab/sshd.conf" <<CONF
Port $port
ListenAddress 127.0.0.1
HostKey $lab/host
PidFile $lab/sshd.pid
AuthorizedKeysFile $lab/keys
AllowUsers $account
PasswordAuthentication no
AuthenticationMethods publickey
KbdInteractiveAuthentication no
UsePAM no
StrictModes no
DisableForwarding yes
PermitTTY no
Subsystem sftp internal-sftp
ForceCommand internal-sftp -d $lab
CONF
/usr/sbin/sshd -D -e -f "$lab/sshd.conf" 2>"$lab/ssh.log" &
daemon=$!
for attempt in {1..100}; do
    if ! kill -0 "$daemon" 2>/dev/null; then cat "$lab/ssh.log" >&2; exit 1; fi
    if [[ -s $lab/sshd.pid ]]; then break; fi
    sleep 0.05
done
test -s "$lab/sshd.pid"

# Each invocation has a fresh TestPlace, pipe, protected configuration and database.
exchange() {
    local role=$1 user=${2:-} store=${3:-} version=${4:-}
    local -a prefix=()
    if [[ $role != author ]]; then prefix=("${service[@]}"); fi
    printf 'Template exchange %s %s %s %s\n' "$role" "$user" "$store" "$version"
    "${prefix[@]}" env "PATH=$PATH" "DOTNET_ROOT=${DOTNET_ROOT:-}" \
        "CUSTOS_EXCHANGE_LAB=$role" "CUSTOS_EXCHANGE_ROOT=$lab" "CUSTOS_EXCHANGE_USER=$user" \
        "CUSTOS_EXCHANGE_STORE=$store" "CUSTOS_EXCHANGE_VERSION=$version" \
        "CUSTOS_EXCHANGE_ACCOUNT=$account" "CUSTOS_EXCHANGE_PORT=$port" \
        "CUSTOS_EXCHANGE_FINGERPRINT=$fingerprint" \
        dotnet "$tests" -class Custos.Linux.Tests.TemplateExchangeTests -failSkips
}
exchange author
for user in north south; do
    exchange install "$user"
done
# No package, publisher file or original task is needed for restore.
rm -- "$lab"/v{1,2}.custos-template "$lab/publisher.txt"
for user in north south; do
    for store in local sftp; do
        other=local
        if [[ $store == local ]]; then other=sftp; fi
        mv -- "$lab/$user-$other" "$lab/disconnected"
        for version in 1 2; do
            exchange restore "$user" "$store" "$version"
            test -s "$lab/$user-$version-$store.custos-receipt.ok"
        done
        mv -- "$lab/disconnected" "$lab/$user-$other"
    done
done
