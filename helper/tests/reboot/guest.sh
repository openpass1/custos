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
    stage=INSTALL
    cd "$state"
    grant=33333333333333333333333333333333
    login=custos2-${grant:0:23}
    ssh-keygen -q -t ed25519 -N '' -f "$state/receiver"
    public=$(cut -d' ' -f2 receiver.pub)
    encoded=$(printf '%s' "$source_dir/site" | base64 -w0)
    install_block() {
        /usr/bin/sudo /usr/bin/env -i PATH="$PATH" LC_ALL=C /usr/bin/python3 -I -S - \
            "$grant" "$public" "$encoded" "$1" 2.0.0 offline "$2" 300 <install.py
    }
    # Existing Bash settings and account must not be touched.
    useradd --system --no-create-home --user-group custos
    echo bash-fixture >/etc/custos/helper.conf
    old_uid=$(id -u custos)
    pin=$(cat test-pin)
    if install_block "$(printf '%064d' 0)" 64; then failed "$LINENO"; fi
    if install_block "$pin" 1024; then failed "$LINENO"; fi
    [[ ! -e $helper && ! -e /etc/custos/helper.d/$grant.json ]]
    if id "$login"; then failed "$LINENO"; fi
    install_block "$pin" 64 >installed
    systemctl is-enabled --quiet "$timer"
    systemctl is-active --quiet "$timer"
    [[ $(id -u custos) == "$old_uid" && $(cat /etc/custos/helper.conf) == bash-fixture ]]
    [[ $(stat -c '%u:%a' "/etc/custos/helper.d/$grant.json") == 0:600 ]]
    [[ $(stat -c '%u:%a' "/etc/sudoers.d/$login") == 0:440 ]]
    [[ $(stat -c '%u:%a' "/var/lib/custos-helper-keys/$grant/.ssh/authorized_keys") == 0:644 ]]
    mark INSTALLED
    stage=ACCESS
    install_block "$pin" 64 >repeated
    # The independent recovery timer can create its own lock on slow boot.
    # Stop it before inspection and leave the enabled timer for the next boot.
    systemctl stop "$timer" "$service"
    cmp installed repeated
    if runuser -u "$login" -- sudo -n /usr/bin/true; then failed "$LINENO"; fi
    if runuser -u "$login" -- sudo -n /opt/custos-helper/launch "$permission"; then failed "$LINENO"; fi
    # Only loopback exists in this VM. No forwarded port on the host.
    ip link set lo up
    install -d -m 0755 /run/sshd
    ssh-keygen -q -t ed25519 -N '' -f "$state/host"
    printf '127.0.0.1 %s\n' "$(cat host.pub)" >known_hosts
    cat >sshd_config <<EOF
ListenAddress 127.0.0.1
HostKey $state/host
PidFile $state/sshd.pid
AllowUsers $login
UsePAM no
UseDNS no
PermitRootLogin no
PasswordAuthentication no
KbdInteractiveAuthentication no
AuthenticationMethods publickey
StrictModes yes
EOF
    /usr/sbin/sshd -f "$state/sshd_config"
    query=(ssh -F /dev/null -i "$state/receiver" -o BatchMode=yes -o IdentitiesOnly=yes -o ConnectionAttempts=5
        -o StrictHostKeyChecking=yes -o "UserKnownHostsFile=$state/known_hosts" -o ConnectTimeout=10 -T -- "$login@127.0.0.1")
    "${query[@]}" snapshot-info-v2 >info.json
    "${query[@]}" snapshot-applications-v2 >applications
    python3 -I -S - "$grant" "$source_dir/site" <<'PY'
import hashlib, json, pathlib, sys
grant, root = sys.argv[1:]
policy = pathlib.Path('/etc/custos/helper.d', grant + '.json').read_bytes()
pin = hashlib.sha256(policy).hexdigest().upper()
assert pin in pathlib.Path('installed').read_text()
# No wp-config.php in this root. The installed launcher passes just the pinned, fixed-size result.
bound = hashlib.sha256(b'CUSTOS-SNAPSHOT-2.1\n' + grant.encode('ascii') + bytes.fromhex(pin)).digest()
assert pathlib.Path('applications').read_bytes() == b'CUSTOS-WORDPRESS-1\n' + bound + bytes(3)
assert json.loads(pathlib.Path('info.json').read_bytes()) == dict(
    Protocol=2, GrantId=grant, Root=root, Mount='/mnt/source', FileSystem='ext4',
    PolicySha256=pin, TimeoutSeconds=300, Extents=16)
PY
    for denied in --recover --prepare-policy 'snapshot-info-v2 /etc' 'snapshot-applications-v2 /etc'; do
        status=0
        "${query[@]}" "$denied" >result || status=$?
        [[ $status == 64 && ! -s result ]]
    done
    [[ -z $(own_snapshots) ]]
    mark INSPECTED
    stage=TRANSFER
    # Check that sudo and the forced command preserve the binary stream without a tty.
    "${query[@]}" snapshot-v2 >stream
    python3 -I -S - "$grant" <<'PY'
import hashlib, io, pathlib, sys, tarfile
grant = sys.argv[1]
policy = pathlib.Path('/etc/custos/helper.d', grant + '.json').read_bytes()
with open('stream', 'rb') as wire:
    magic = b'CUSTOS-SNAPSHOT-2.1\n'
    assert wire.read(len(magic)) == magic
    assert wire.read(32) == hashlib.sha256(magic + grant.encode() + hashlib.sha256(policy).digest()).digest()
    data = bytearray()
    while True:
        count = wire.read(4)
        assert len(count) == 4
        size = int.from_bytes(count, 'big')
        if not size:
            break
        assert size <= 65536 and len(data) < 10 * 1024 * 1024
        data.extend(wire.read(size))
    assert wire.read(8) == len(data).to_bytes(8, 'big')
    assert wire.read(32) == hashlib.sha256(data).digest() and not wire.read(1)
with tarfile.open(fileobj=io.BytesIO(data), mode='r:') as tar:
    assert tar.extractfile('site/marker').read() == b'original\n'
PY
    [[ -z $(own_snapshots) ]]
    cd /
    stage=SETUP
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
    umount "$source_dir"
    sync
    mark ORPHANED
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
for ((i=0; i<100; i++)); do
    if [[ $(systemctl show "$timer" -p LastTriggerUSecMonotonic --value) =~ ^[1-9] \
        && $(systemctl show "$service" -p ExecMainExitTimestampMonotonic --value) =~ ^[1-9] ]]; then
        break
    fi
    sleep 3
done
[[ $i -lt 100 && $(systemctl show "$service" -p Result --value) == success ]]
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
