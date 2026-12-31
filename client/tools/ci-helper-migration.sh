#!/usr/bin/env bash
# Entry point for the isolated, single-engine GitHub runner. Its PID namespace
# also disposes of the database process if a test times out or crashes.
set -euo pipefail
export LC_ALL=C.UTF-8
engine=${CUSTOS_HELPER_SSH_MYSQL_LAB:?}
lab=/run/custos-migration
socket=/run/mysqld/mysqld.sock
[[ $EUID == 0 && $$ == 1 && ${RUNNER_ENVIRONMENT:-} == github-hosted && ! -e /etc/custos ]] || exit 2
[[ $engine == mysql || $engine == mariadb ]] || exit 2
[[ $(findmnt -n -o PROPAGATION /) == private ]] || exit 2
ip link set lo up
[[ $(ip -o link show | wc -l) == 1 ]] || exit 2
mkdir -m 0700 "$lab" /etc/custos
mount -t tmpfs -o nodev,nosuid,size=512M,mode=0700 tmpfs "$lab"
mount -t tmpfs -o nodev,nosuid,noexec,size=1M,mode=0700 tmpfs /etc/custos
mkdir -m 0700 /etc/custos/helper.d

# Overlay only the Ubuntu files from the download-only transaction. No service
# packages are installed and no existing databases or socket directories are used.
mkdir "$lab/packages"
for deb in "$1"/*.deb; do dpkg-deb -x "$deb" "$lab/packages"; done
mount -t overlay overlay -o "ro,lowerdir=$lab/packages/usr:/usr" /usr
if [[ ! -x /usr/sbin/sshd || ! -x /usr/bin/$engine ]]; then exit 2; fi
if ! id mysql >/dev/null 2>&1; then
    # Only the namespace sees these two entries. Leave existing memberships alone.
    if getent passwd 64055 || getent group 64055 || getent group mysql; then exit 2; fi
    cp /etc/passwd /etc/group "$lab/"
    echo 'mysql:x:64055:64055:lab:/nonexistent:/usr/sbin/nologin' >> "$lab/passwd"
    echo 'mysql:x:64055:' >> "$lab/group"
    mount --bind "$lab/passwd" /etc/passwd
    mount --bind "$lab/group" /etc/group
fi
uid=$(id -u mysql)
gid=$(id -g mysql)
[[ $uid -gt 0 && $gid -gt 0 ]] || exit 2
for path in /run/sshd /run/mysqld /var/lib/mysql /run/mariadb /etc/mysql; do
    [[ ! -L $path ]] || exit 2
    if [[ ! -d $path ]]; then mkdir -m 0755 "$path"; fi
    size=1M
    if [[ $path == /var/lib/mysql ]]; then size=1G; fi
    mount -t tmpfs -o "nodev,nosuid,noexec,mode=0755,size=$size" tmpfs "$path"
done
chown "$uid:$gid" /run/mysqld
install -m 0600 tools/helper-mysql-lab.sh tools/helper-migration-tables.sh "$lab/"
install -m 0600 tools/helper-migration-phase.sh "$lab/phase.sh"
tests="$PWD/tests/Custos.Linux.Tests/bin/Release/net11.0/Custos.Linux.Tests.dll"
cd "$lab"
umask 077
# shellcheck source=helper-mysql-lab.sh
source "$lab/helper-mysql-lab.sh"
# shellcheck source=helper-migration-tables.sh
source "$lab/helper-migration-tables.sh"
start source
seed_source
printf '[client]\nprotocol=SOCKET\nsocket=%s\nuser=root\n' "$socket" > client.cnf
touch ready
# Separate the test and all restoration mounts from the namespace of PID 1.
unshare --mount --propagation private dotnet "$tests" -noColor -failSkips \
    -class Custos.Linux.Tests.HelperMysqlMigrationTests </dev/null
for phase in {before,after}-{1,2}; do
    [[ -f $lab/restore-$phase.ok ]] || fail "did not restore $phase"
    echo "PASS $engine SSH $phase: clean service, 3 roots, 5 databases, SHA-256, restricted import, application grants and denials"
done
wait "$server_pid"
