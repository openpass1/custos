#!/usr/bin/env bash
# Runs only inside the disposable migration lab, with its private account and mount tables.
set -euo pipefail
export LC_ALL=C.UTF-8
umask 077
engine=${CUSTOS_HELPER_SSH_MYSQL_LAB:?}
lab=/run/custos-migration
socket=/run/mysqld/mysqld.sock
[[ $EUID == 0 && $(stat -c '%u:%a' "$lab") == 0:700 && -f $lab/ready ]] || exit 2
for mountpoint in "$lab" /var/lib/mysql /run/mysqld; do
    mountpoint -q "$mountpoint" && [[ $(stat -f -c %T "$mountpoint") == tmpfs ]] || exit 2
done
cd "$lab"
# shellcheck source=helper-mysql-lab.sh
source "$lab/helper-mysql-lab.sh"
# shellcheck source=helper-migration-tables.sh
source "$lab/helper-migration-tables.sh"

case "$1" in
    before|after) verify_source "$1" ;;
    change) change_source ;;
    stop)
        expect_result 'source data directory' /var/lib/mysql/source/ admin -e 'SELECT @@datadir'
        admin -e 'SHUTDOWN'
        for _ in {1..150}; do
            if [[ ! -e $socket && ! -e $pid_file ]]; then break; fi
            sleep 0.2
        done
        [[ ! -e $socket && ! -e $pid_file ]] || fail 'source did not stop'
        # Hide the source files from the entire test process before opening either ZIP.
        mount -t tmpfs -o nodev,nosuid,noexec,size=1G,mode=0755 tmpfs /var/lib/mysql
        [[ ! -e /var/lib/mysql/source ]] || fail 'source still visible'
        ;;
    restore-before-[12]|restore-after-[12])
        [[ ! -e /var/lib/mysql/source && $2 == /tmp/clt-*/migration-restore-*/restored/db/"$engine" && ! -e $lab/$1.ok ]] || exit 2
        # A fresh data volume for every date and medium, scoped to this child mount namespace.
        mount -t tmpfs -o nodev,nosuid,noexec,size=1G,mode=0755 tmpfs /var/lib/mysql
        start "$1"
        phase=${1#restore-}
        restore_tables "${phase%-*}" "$2"
        stop
        touch "$lab/$1.ok"
        ;;
    *) exit 2 ;;
esac
