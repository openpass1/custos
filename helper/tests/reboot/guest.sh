#!/usr/bin/env bash
# Guest-only code. No disk operation, signal or shutdown can run before these checks.
set -euo pipefail
export LC_ALL=C PATH=/usr/sbin:/usr/bin:/sbin:/bin
[[ $EUID == 0 && $0 == /usr/local/libexec/custos-reboot-lab ]]
[[ $(cat /proc/1/comm) == systemd && $(cat /sys/class/dmi/id/product_name) == CUSTOS-REBOOT-LAB ]]
grep -qw 'custos[.]rebootlab=1' /proc/cmdline
trap 'printf "\nCUSTOS LAB FAILED GUARD %s\n" "$LINENO" >/dev/ttyS0' ERR
printf '\nCUSTOS LAB BOOT\n' >/dev/ttyS0
udevadm settle --timeout=60
[[ $(findmnt -rn -o MAJ:MIN /) == "$(cat /sys/class/block/vda/dev)" ]]
[[ $(cat /sys/class/block/vda/serial) == CUSTOSROOT && $(cat /sys/class/block/vdb/serial) == CUSTOSDATA ]]
[[ -b /dev/vdb && $(blockdev --getsize64 /dev/vdb) == 402653184 ]]
[[ -d /var/lib/custos-lab && -c /dev/ttyS0 ]]

mark() { printf '\nCUSTOS LAB %s\n' "$1" >/dev/ttyS0; }
stage=SETUP
failed() {
    trap - ERR
    mark "FAILED $stage $1"
    systemctl --no-block start poweroff.target
    exit 1
}
trap 'failed "$LINENO"' ERR
set -E
umask 077
state=/var/lib/custos-lab
source_dir=/mnt/source
control=/mnt/control
helper=/opt/custos-helper/custos-helper
timer=custos-helper-recover.timer
service=custos-helper-recover.service
foreign=custos-helper-snap-11111111111111111111111111111111
permission=22222222222222222222222222222222
policy=/etc/custos/helper.d/$permission.json
boot_id=$(cat /proc/sys/kernel/random/boot_id)
volume_id() { lvs --noheadings -o lv_uuid "custoslab/$1" | tr -d '[:space:]'; }
own_snapshots() {
    lvs --noheadings -o lv_name -S 'lv_tags=custos-helper' custoslab | tr -d '[:blank:]'
}

if [[ ! -e $state/previous-boot ]]; then
    mark STARTED
    mkdir "$source_dir" "$control"
    modprobe dm_snapshot
    pvcreate /dev/vdb
    vgcreate custoslab /dev/vdb
    lvcreate -L 128M -n data custoslab
    mkfs.ext4 -q /dev/custoslab/data
    mount /dev/custoslab/data "$source_dir"
    mkdir "$source_dir/site"
    echo original >"$source_dir/site/marker"
    truncate -s 8M "$source_dir/site/payload"
    sync
    # This snapshot deliberately matches the helper's naming convention, but has a different tag.
    lvcreate --snapshot -L 32M --name "$foreign" --addtag unrelated custoslab/data
    volume_id "$foreign" >"$state/control-uuid"
    echo live >"$source_dir/site/marker"
    volume_id data >"$state/source-uuid"
    printf '{"Mount":"/mnt/source","Root":"/mnt/source/site","FileSystem":"ext4","OriginUuid":"%s","Extents":16,"TimeoutSeconds":300}\n' \
        "$(cat "$state/source-uuid")" >"$policy"
    sha256sum "$policy" >"$state/policy.sha256"

    stage=EXPORT
    # Stop draining the stream immediately after its signature. The large member cannot fit
    # in the FIFO. unshare execs the helper directly, without --fork or a shell wrapper.
    mkfifo /run/custos-lab-stream
    exec 3<>/run/custos-lab-stream
    env -i PATH="$PATH" LC_ALL=C SSH_ORIGINAL_COMMAND=snapshot-v2 \
        /usr/bin/unshare --mount --propagation private "$helper" "$permission" 3>&- >/run/custos-lab-stream &
    exporter=$!
    IFS= read -r -t 180 -u 3 signature
    [[ $signature == CUSTOS-SNAPSHOT-2.1 && $(readlink "/proc/$exporter/exe") == "$helper" ]]
    own=$(own_snapshots)
    [[ $own =~ ^custos-helper-snap-[0-9a-f]{32}$ && $own != "$foreign" ]]
    volume_id "$own" >"$state/orphan-uuid"
    kill -KILL "$exporter"
    status=0
    wait "$exporter" || status=$?
    [[ $status == 137 ]]
    exec 3>&-
    [[ $(own_snapshots) == "$own" && -s $state/orphan-uuid && -s $state/control-uuid ]]
    printf '%s\n' "$boot_id" >"$state/previous-boot"
    stage=ENABLE
    systemctl enable "$timer"
    sync
    umount "$source_dir"
    mark ORPHANED
    systemctl --no-block start reboot.target
    exit 0
fi

# No direct --recover invocation. Only the installed timer can start the real service.
stage=BOOT
[[ $boot_id != "$(cat "$state/previous-boot")" && ! -e /run/custos-lab-stream ]]
modprobe dm_snapshot
vgchange -ay custoslab
udevadm settle --timeout=60
systemctl is-active --quiet "$timer"
own=$(own_snapshots)
[[ $own =~ ^custos-helper-snap-[0-9a-f]{32}$ && $(volume_id "$own") == "$(cat "$state/orphan-uuid")" ]]
mark REBOOTED
stage=TIMER
for ((i=0; i<300; i++)); do
    if [[ $(systemctl show "$timer" -p LastTriggerUSecMonotonic --value) =~ ^[1-9] \
        && $(systemctl show "$service" -p ExecMainExitTimestampMonotonic --value) =~ ^[1-9] ]]; then
        break
    fi
    sleep 1
done
[[ $i -lt 300 && $(systemctl show "$service" -p Result --value) == success ]]
[[ $(systemctl show "$service" -p ExecMainStatus --value) == 0 ]]
remaining=$(lvs --noheadings -o lv_uuid custoslab | tr -d '[:blank:]')
[[ $(wc -l <<<"$remaining") == 2 && $remaining != *"$(cat "$state/orphan-uuid")"* ]]
[[ $(volume_id data) == "$(cat "$state/source-uuid")" && $(volume_id "$foreign") == "$(cat "$state/control-uuid")" ]]
mark RECOVERED
stage=VERIFY
sha256sum --check "$state/policy.sha256"
mount -o ro,noload /dev/custoslab/data "$source_dir"
mount -o ro,noload "/dev/custoslab/$foreign" "$control"
[[ $(cat "$source_dir/site/marker") == live && $(cat "$control/site/marker") == original ]]
umount "$control"
umount "$source_dir"
mark PASSED
systemctl --no-block start poweroff.target
