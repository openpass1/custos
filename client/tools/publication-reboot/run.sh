#!/usr/bin/env bash
# One case, two boots. The runner never mounts the images or executes guest programs.
set -euo pipefail
[[ ${GITHUB_ACTIONS:-} == true && ${CUSTOS_POWER_LAB:-} == 1 && $EUID != 0 && $(uname -m) == x86_64 ]]
[[ $# == 3 && $2 =~ ^(first|both|vault)$ && $3 =~ ^(prior|fresh)$ ]]
here=$(cd -- "$(dirname -- "$0")" && pwd)
work=$(mktemp -d /tmp/custos-power.XXXXXXXXXX)
trap 'rm -r -- "$work"' EXIT
mkdir "$work/input" "$work/boot"
for file in custos 7z.so libe_sqlite3.so; do
    [[ -s $1/$file && -f $1/$file && ! -L $1/$file ]]
    cp -- "$1/$file" "$work/input/"
done
cp -- "$here"/{Dockerfile,guest.sh,custos-power-lab.service,probe.py,verify.py} "$work/input/"
cp -- "$here/../../../.github/scripts/lab-linux-upgrade.py" "$work/input/ipc.py"
DOCKER_BUILDKIT=1 docker build --output "type=local,dest=$work/boot" "$work/input"

cd "$work"
for artifact in boot/{kernel,initrd,root.img}; do
    [[ -s $artifact && -f $artifact && ! -L $artifact ]]
done
cp --sparse=always boot/root.img os.img
for disk in state first second; do
    truncate -s 256M "$disk.img"
    mkfs.ext4 -q -m 0 -L "CUSTOS_${disk^^}" "$disk.img"
done
python3 -I -S "$here/boots.py" "$2" "$3"
