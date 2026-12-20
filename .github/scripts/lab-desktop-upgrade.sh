#!/usr/bin/env bash
# Only for disposable lab runners. The IPC probe creates real backups through the installed service.
set -euo pipefail
packages=$1
stable=$2
version=$3
probe="$(dirname "$0")/lab-linux-upgrade.py"
helper=/usr/local/sbin/custos-helper
config=/etc/custos/helper.conf
[[ $EUID = 0 && ! -e /var/lib/custos && ! -e /usr/bin/custos && ! -e "$helper" && ! -e "$config" ]]
work=$(mktemp -d /var/tmp/custos-desktop.XXXXXX)

# Model a separately installed 1.x Helper, with its own allowed and excluded paths. Exercise its local interface
# without creating an SSH account, granting sudo access or making the machine reachable from the network.
install -Dm755 "$packages/custos-helper" "$helper"
mkdir "$work/legacy"
echo 'allowed content' > "$work/legacy/public"
echo 'excluded content' > "$work/legacy/private"
printf 'root = %s/legacy\nexclude = %s/legacy/private\n' "$work" "$work" > "$work/helper.conf"
install -Dm600 "$work/helper.conf" "$config"
sha256sum "$helper" "$config" > "$work/helper.sha256"
check_helper() {
  sha256sum --strict -c "$work/helper.sha256"
  "$helper" info | python3 -I -c 'import json,sys; d=json.load(sys.stdin); assert d["protocol"] == 1 and d["helper_version"] == "1.0.0"'
  "$helper" tar-since 0 > "$work/legacy.tar"
  test "$(tar -tf "$work/legacy.tar" | sort)" = "$(printf '%s/legacy/\n%s/legacy/public' "${work#/}" "${work#/}")"
  test "$(tar -xOf "$work/legacy.tar" "${work#/}/legacy/public")" = 'allowed content'
}

pid=
stop_agent() {
  if [ -n "$pid" ]; then
    kill "$pid" 2>/dev/null || true
    wait "$pid" || true
    pid=
  fi
}
trap stop_agent EXIT

check_install() {
  local phase=$1 expected=$2
  echo "Checking custos-desktop $expected ($phase)"
  if [[ "$stable" == *.deb ]]; then
    test "$(dpkg-query -W -f='${db:Status-Status} ${Version} ${Architecture}' custos-desktop)" \
      = "installed $expected $(dpkg --print-architecture)"
    systemctl is-enabled custos.service
    systemctl is-active custos.service
  else
    test "$(rpm -q --qf '%{VERSION}-%{RELEASE}.%{ARCH}' custos-desktop)" = "$expected-1.$(uname -m)"
    # Fedora runs without systemd as PID 1. Check the real unit and its enablement, then start the agent ourselves.
    systemctl --root=/ is-enabled custos.service
    /usr/bin/custos agent > "$work/$phase.log" 2>&1 &
    pid=$!
  fi
  grep -Fx "ExecStart=$(readlink -f /usr/bin/custos) agent --systemd" /usr/lib/systemd/system/custos.service
  test "$(custos version)" = "$expected"
  test "$(custos-gui --version)" = "$expected"
  for _ in {1..120}; do
    if [ -S /var/run/custos.sock ] && timeout 5 custos status >/dev/null 2>&1; then break; fi
    sleep 0.25
  done
  timeout 10 custos status
  python3 -I "$probe" "$phase" "$expected" "$work"
  check_helper
  stop_agent
}

new="${stable/1.7.4/$version}"
case "$stable" in
  *.deb)
    export DEBIAN_FRONTEND=noninteractive
    apt-get install -y --no-install-recommends "$packages/$stable"
    check_install prepare 1.7.4
    # The package must restart the running systemd service without manual intervention.
    apt-get install -y --no-install-recommends "$packages/$new"
    ;;
  *.rpm)
    dnf -y --setopt=install_weak_deps=False install python3 tar findutils "$packages/$stable"
    check_install prepare 1.7.4
    dnf -y --setopt=install_weak_deps=False upgrade "$packages/$new"
    ;;
  *) exit 2 ;;
esac
check_install upgrade "$version"
echo "PASS $stable -> $new, backups and legacy Bash Helper"
