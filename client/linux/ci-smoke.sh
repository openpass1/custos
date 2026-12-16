#!/bin/bash
# For CI: the program of CUSTOS for Linux on one distribution, in a container without systemd. install.sh installs what
# the program needs (--packages-only), then the service is started by hand and the command custos talks to it, in
# English and in Russian. Not part of the archive.
#
#   bash client/linux/ci-smoke.sh <custos-linux-ARCH.tar.gz>
set -euo pipefail

archive=${1:?"usage: ci-smoke.sh <custos-linux-ARCH.tar.gz>"}
here=$(cd "$(dirname "$0")" && pwd)
# shellcheck disable=SC1091
. /etc/os-release
echo "== $PRETTY_NAME, $(getconf GNU_LIBC_VERSION)"
packages=(bash "$here/install.sh" --packages-only)
# Leap's CDN can stall on deltainfo for backports/SLE. Give each official HTTPS
# endpoint one bounded refresh, before any RPM transaction. Keep the release,
# paths, enabled repositories and install.sh's signature policy on both attempts.
if [ "$ID" = opensuse-leap ]; then
  for host in cdn.opensuse.org download.opensuse.org; do
    for repo in /etc/zypp/repos.d/*.repo; do
      [ -f "$repo" ] || continue
      sed -Ei "s#https?://(download|cdn)\.opensuse\.org/#https://$host/#g" "$repo"
    done
    echo "Refreshing Leap repository metadata via https://$host"
    if timeout -k 10s 180s zypper -n --gpg-auto-import-keys refresh; then
      break
    else
      echo "Leap metadata refresh failed via $host (exit $?)" >&2
      [ "$host" = cdn.opensuse.org ] || exit 1
    fi
  done
  # install.sh also refreshes metadata and downloads packages. Bound that call
  # separately, but never retry a failed or interrupted installation.
  packages=(timeout -k 10s 180s "${packages[@]}")
fi
# Ubuntu 20.04 containers in Actions could not reach the public mirrors on port 80. Use HTTPS
# with the runner's CA bundle. Both mirrors carry signed Ubuntu package indexes.
if [ "$ID" = ubuntu ] && [ -r /run/custos-ci-ca.crt ]; then
  cat > /etc/apt/apt.conf.d/99-custos-ci <<'APT'
Acquire::https::CaInfo "/run/custos-ci-ca.crt";
Acquire::https::Timeout "15";
Acquire::Retries "2";
APT
  sed -Ei 's#http://(archive|security)\.ubuntu\.com/ubuntu#https://azure.archive.ubuntu.com/ubuntu#g' /etc/apt/sources.list
  if ! apt-get -o APT::Update::Error-Mode=any update -qq; then
    echo "Azure mirror unavailable, trying the Ubuntu archive over HTTPS"
    sed -i 's#https://azure.archive.ubuntu.com/ubuntu#https://archive.ubuntu.com/ubuntu#g' /etc/apt/sources.list
    apt-get -o APT::Update::Error-Mode=any update -qq
  fi
fi
if ! "${packages[@]}"; then
  # What the package manager offers for ICU, to see why none was found.
  if command -v zypper > /dev/null; then timeout -k 5s 15s zypper -n --no-refresh search -t package libicu || true; fi
  if command -v apt-cache > /dev/null; then apt-cache pkgnames libicu || true; fi
  if command -v dnf > /dev/null; then dnf -q list available 'libicu*' || true; fi
  ldconfig -p | grep -i icu || true
  echo "FAILED on $PRETTY_NAME: install.sh --packages-only"
  exit 1
fi
mkdir -p /opt/custos
tar -xzf "$archive" -C /opt/custos
test -x /opt/custos/custos-snapshot-parser
/opt/custos/custos version

export CUSTOS_DATA_DIR=/tmp/custos-data CUSTOS_SOCKET=/tmp/custos.sock
/opt/custos/custos agent > /tmp/agent.log 2>&1 &
agent=$!
fail() { echo "FAILED on $PRETTY_NAME: $*"; cat /tmp/agent.log; exit 1; }
for _ in $(seq 1 30); do
  [ -S "$CUSTOS_SOCKET" ] && break
  sleep 1
done
[ -S "$CUSTOS_SOCKET" ] || fail "the service did not start"
/opt/custos/custos status || fail "custos status"
/opt/custos/custos snapshots || fail "custos snapshots"
LANG=ru_RU.UTF-8 /opt/custos/custos help | grep 'Команды' > /dev/null || fail "no Russian with libicu"
grep '7z.dll .* loaded' /tmp/agent.log > /dev/null || fail "7z.so was not loaded"
[ -f "$CUSTOS_DATA_DIR/db/custos.db" ] || fail "no database"
kill "$agent"
wait "$agent" || true
if grep -E ' (ERR|FTL)\] ' /tmp/agent.log; then
  fail "the service logged errors"
fi
echo "OK: $PRETTY_NAME"
