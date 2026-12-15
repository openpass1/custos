#!/usr/bin/env bash
# Only this script runs on the runner. The guest executable is data for the Docker build.
set -euo pipefail
[[ ${GITHUB_ACTIONS:-} == true && ${CUSTOS_HELPER_REBOOT_LAB:-} == 1 && $EUID != 0 && $(uname -m) == x86_64 ]]
[[ $# == 1 && -f $1 && ! -L $1 ]]
here=$(cd -- "$(dirname -- "$0")" && pwd)
work=$(mktemp -d /tmp/custos-reboot.XXXXXXXXXX)
trap 'rm -r -- "$work"' EXIT
mkdir "$work/input" "$work/boot"
diagnostics() {
    local nonce
    nonce=$(cat /proc/sys/kernel/random/uuid)
    printf '::stop-commands::%s\n' "$nonce"
    tail -n 20 "$1" | LC_ALL=C tr -cd '[:print:]\n' | cut -c1-400 | sed 's/^/CUSTOS LAB LOG /'
    printf '\n::%s::\n' "$nonce"
}
cp -- "$1" "$work/input/custos-helper"
cp -- "$here"/{Dockerfile,guest.sh,custos-reboot-lab.service} \
    "$here"/../../systemd/custos-helper-recover.{service,timer} "$work/input/"
echo "CUSTOS LAB building disposable Ubuntu guest"
if ! DOCKER_BUILDKIT=1 docker build --output "type=local,dest=$work/boot" "$work/input" >"$work/build.log" 2>&1; then
    echo "CUSTOS LAB image build failed"
    diagnostics "$work/build.log"
    exit 1
fi
cd "$work"
for artifact in boot/{kernel,initrd,root.img}; do
    [[ -s $artifact && -f $artifact && ! -L $artifact ]]
done
cp --sparse=always boot/root.img os.img
truncate -s 384M data.img
# Prefer hardware virtualization only if already available to this runner user.
# No change to host permissions, networking or the guest's disk mapping.
acceleration=tcg
processor=max
if [[ -c /dev/kvm && -r /dev/kvm && -w /dev/kvm ]]; then
    acceleration=kvm
    processor=host
fi
echo "CUSTOS LAB starting isolated QEMU ($acceleration)"
result=0
timeout --kill-after=20s 13m qemu-system-x86_64 \
    -no-user-config -nodefaults -display none -monitor none -nic none -serial file:serial.log \
    -sandbox on,obsolete=deny,elevateprivileges=deny,spawn=deny,resourcecontrol=deny \
    -machine "q35,accel=$acceleration" -cpu "$processor" -smp 2 -m 1536 -smbios type=1,product=CUSTOS-REBOOT-LAB \
    -kernel boot/kernel -initrd boot/initrd \
    -append 'root=/dev/vda rw rootwait console=ttyS0,115200 loglevel=4 systemd.show_status=error custos.rebootlab=1' \
    -drive file=os.img,format=raw,if=none,id=os -device virtio-blk-pci,drive=os,serial=CUSTOSROOT \
    -drive file=data.img,format=raw,if=none,id=data -device virtio-blk-pci,drive=data,serial=CUSTOSDATA \
    </dev/null >qemu.log 2>&1 || result=$?

# Do not print or execute guest-controlled text, including Actions workflow commands.
[[ -f serial.log ]] || { echo "CUSTOS LAB no console"; diagnostics qemu.log; exit 1; }
tr -d '\r' <serial.log >console
LC_ALL=C grep -aEx 'CUSTOS LAB FAILED [A-Z_]{1,24} [0-9]{1,4}' console | head -n 4 || true
for stage in STARTED ORPHANED REBOOTED RECOVERED PASSED; do
    if ! grep -axq "CUSTOS LAB $stage" console; then
        echo "CUSTOS LAB missing $stage (QEMU exit $result)"
        if [[ -s qemu.log ]]; then diagnostics qemu.log; fi
        # Only fixed diagnostics. No console lines are copied from the guest into Actions.
        for word in 'Kernel panic' 'ALERT!' '(initramfs)' 'Failed to start' 'Emergency Mode' 'Timed out waiting for device' 'CUSTOS LAB BOOT'; do
            if grep -aFq "$word" console; then echo "CUSTOS LAB observed $word"; fi
        done
        exit 1
    fi
    echo "CUSTOS LAB $stage"
done
[[ $result == 0 ]] && ! grep -aq '^CUSTOS LAB FAILED' console
