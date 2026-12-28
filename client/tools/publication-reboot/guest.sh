#!/usr/bin/env bash
# Only systemd in the disposable image may invoke this. No disk is initialized by the guest.
set -eEuo pipefail
export LC_ALL=C PATH=/usr/sbin:/usr/bin:/sbin:/bin
[[ $EUID == 0 && $0 == /usr/local/libexec/custos-power-lab && -c /dev/ttyS0 ]]
[[ $(cat /proc/1/comm) == systemd && $(cat /sys/class/dmi/id/product_name) == CUSTOS-POWER-LAB ]]
grep -qw 'custos[.]powerlab=1' /proc/cmdline
stage=GUARD
trap 'printf "\nCUSTOS POWER FAILED %s %s\n" "$stage" "$LINENO" >/dev/ttyS0' ERR
umask 077
devices=(/sys/class/net/*)
[[ ${devices[*]} == /sys/class/net/lo ]]
[[ $(id -u lab) == 20000 && " $(id -Gn lab) " == *" admin "* ]]
[[ -d /tmp && ! -L /tmp && $(stat -c '%a' /tmp) == 1777 ]]
options=$(findmnt -rn -T /tmp -o OPTIONS)
[[ ,$options, != *,noexec,* && ,$options, == *,rw,* ]]
read -ra cmdline </proc/cmdline
args=()
for word in "${cmdline[@]}"; do
    case "$word" in
        custos.phase=*|custos.point=*|custos.history=*|custos.proof=*) args+=("${word#*=}") ;;
    esac
done
[[ ${args[1]} =~ ^(first|both|vault)$ && ${args[2]} =~ ^(prior|fresh)$ ]]
if [[ ${args[0]} == before ]]; then
    [[ ${#args[@]} == 3 ]]
else
    proof='^[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}(:[a-f0-9]{64}){2}:([a-f0-9]{64}|-)$'
    [[ ${args[0]} == after && ${#args[@]} == 4 && ${args[3]} =~ $proof ]]
fi

# Device letters can change across boots. Check every serial and label before the first mount.
stage=DISKS
udevadm settle --timeout=60
declare -A devices_by_label
for disk in os state first second; do
    label="CUSTOS_${disk^^}"
    dev=$(readlink -e "/dev/disk/by-label/$label")
    [[ $dev =~ ^/dev/vd[a-z]$ && -b $dev && $(cat "/sys/class/block/${dev##*/}/serial") == "$label" ]]
    if [[ $disk == os ]]; then
        [[ $(findmnt -rn -M / -o MAJ:MIN) == "$(cat "/sys/class/block/${dev##*/}/dev")" ]]
    else
        [[ $(blockdev --getsize64 "$dev") == 268435456 && -d /$disk && ! -L /$disk ]]
        if findmnt -rn -S "$dev" >/dev/null || findmnt -rn -M "/$disk" >/dev/null; then
            false # Already mounted or target in use.
        fi
        devices_by_label[$disk]=$dev
    fi
done
for disk in state first second; do
    dev=${devices_by_label[$disk]}
    mount -t ext4 -o nodev,nosuid "$dev" "/$disk"
    [[ $(findmnt -rn -M "/$disk" -o MAJ:MIN) == "$(cat "/sys/class/block/${dev##*/}/dev")" ]]
    if [[ ${args[0]} == before ]]; then
        chown lab:lab "/$disk"
        chmod 0700 "/$disk"
    fi
    [[ $(stat -c '%U:%G:%a' "/$disk") == lab:lab:700 ]]
done

# SourceMounts includes mounted device names in the approved application plan.
# A changed mapping tests a different scenario. Report it before starting the agent.
stage=MAPPING
mapping="${devices_by_label[state]} ${devices_by_label[first]} ${devices_by_label[second]}"
if [[ ${args[0]} == before ]]; then
    printf '%s\n' "$mapping" >/var/lib/custos-power-disks
else
    [[ $(cat /var/lib/custos-power-disks) == "$mapping" ]]
fi

stage=PROBE
printf '\nCUSTOS POWER READY\n' >/dev/ttyS0
setpriv --reuid lab --regid lab --init-groups --no-new-privs \
    env -i PATH="$PATH" HOME=/home/lab USER=lab LANG=C.UTF-8 \
    python3 -IB /probe/probe.py "${args[@]}" >/dev/ttyS0
[[ ${args[0]} == after ]]
printf '\nCUSTOS POWER DONE\n' >/dev/ttyS0
