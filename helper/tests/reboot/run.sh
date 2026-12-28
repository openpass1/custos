#!/usr/bin/env bash
# The host starts two separate QEMU instances. The guest program is only used inside the image.
set -euo pipefail
[[ ${GITHUB_ACTIONS:-} == true && ${CUSTOS_HELPER_REBOOT_LAB:-} == 1 && $EUID != 0 ]]
case $(uname -m) in
    x86_64)
        arch=x64
        qemu='qemu-system-x86_64'
        machine=q35
        console=ttyS0
        identity=(-smbios 'type=1,product=CUSTOS-REBOOT-LAB')
        ;;
    aarch64)
        arch=arm64
        qemu='qemu-system-aarch64'
        machine=virt
        console=ttyAMA0
        identity=(-fw_cfg 'name=opt/custos/reboot-lab,string=CUSTOS-REBOOT-LAB')
        ;;
    *) exit 1 ;;
esac
[[ $# == 2 && -f $1 && ! -L $1 && -f $2 && ! -L $2 ]]
# Only status 1 confirms that the binaries differ. Changing package metadata alone is not an upgrade.
comparison=0
cmp -s -- "$1" "$2" || comparison=$?
if [[ $comparison != 1 ]]; then
    echo "CUSTOS LAB expected two distinct helper binaries" >&2
    exit 1
fi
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
# The temporary signing key never enters the Docker context, guest or artifacts.
openssl genpkey -algorithm Ed25519 -out "$work/test-signing.pem"
python3 -I -S "$here"/../../v2/package.py "$1" "$work/test-signing.pem" 2.0.0 "$work/input" >"$work/input/test-pin"
python3 -I -S "$here"/../../v2/package.py "$2" "$work/test-signing.pem" 2.0.1 "$work/input" >"$work/update-pin"
cmp "$work/input/test-pin" "$work/update-pin"
# The packager derives the architecture from the ELF header. Require both builds to match this runner.
for version in 2.0.0 2.0.1; do
    [[ -s $work/input/custos-helper-$version-linux-$arch.tar ]]
done
cp -- "$here"/{Dockerfile,guest.sh,custos-reboot-lab.service} "$here"/../../v2/install.py "$work/input/"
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
elif [[ $arch == arm64 ]]; then
    # Ubuntu 24.04 QEMU 8.2 TCG with -cpu max can abort the ARM64 helper
    # during policy preparation. Use a fixed ARMv8 model for emulation only.
    processor=cortex-a72
fi
echo "CUSTOS LAB starting isolated QEMU ($acceleration)"
python3 "$here/boots.py" "$qemu" \
    -no-user-config -nodefaults -display none -monitor none -nic none -no-reboot \
    -sandbox on,obsolete=deny,elevateprivileges=deny,spawn=deny,resourcecontrol=deny \
    -machine "$machine,accel=$acceleration" -cpu "$processor" -smp 2 -m 1536 "${identity[@]}" \
    -kernel boot/kernel -initrd boot/initrd \
    -append "root=/dev/vda rw rootwait console=$console,115200 loglevel=4 systemd.show_status=error custos.rebootlab=1" \
    -drive file=os.img,format=raw,if=none,id=os -device virtio-blk-pci,drive=os,serial=CUSTOSROOT \
    -drive file=data.img,format=raw,if=none,id=data -device virtio-blk-pci,drive=data,serial=CUSTOSDATA
