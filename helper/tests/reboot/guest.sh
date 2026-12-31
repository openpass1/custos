#!/usr/bin/env bash
# Guest-only code. No disk operation, signal or shutdown can run before these checks.
set -euo pipefail
export LC_ALL=C PATH=/usr/sbin:/usr/bin:/sbin:/bin
[[ $EUID == 0 && $0 == /usr/local/libexec/custos-reboot-lab ]]
[[ $(cat /proc/1/comm) == systemd ]]
grep -qw 'custos[.]rebootlab=1' /proc/cmdline
case $(uname -m) in
    x86_64) arch=x64; console=/dev/ttyS0 ;;
    aarch64) arch=arm64; console=/dev/ttyAMA0 ;;
    *) exit 1 ;;
esac
[[ -c $console ]]
mark() { printf '\nCUSTOS LAB %s\n' "$1" >"$console"; }
trap 'mark "FAILED GUARD $LINENO"' ERR
if [[ $arch == x64 ]]; then
    [[ $(cat /sys/class/dmi/id/product_name) == CUSTOS-REBOOT-LAB ]]
else
    # Direct kernel boot on QEMU virt uses the device tree instead of SMBIOS.
    [[ $(tr -d '\0' </sys/firmware/devicetree/base/compatible) == linux,dummy-virt ]]
    marker=/sys/firmware/qemu_fw_cfg/by_name/opt/custos/reboot-lab/raw
    if [[ ! -e $marker ]]; then modprobe qemu_fw_cfg; fi
    [[ $(cat "$marker") == CUSTOS-REBOOT-LAB ]]
fi
mark BOOT
udevadm settle --timeout=60
[[ $(findmnt -rn -o MAJ:MIN /) == "$(cat /sys/class/block/vda/dev)" ]]
[[ $(cat /sys/class/block/vda/serial) == CUSTOSROOT && $(cat /sys/class/block/vdb/serial) == CUSTOSDATA ]]
[[ -b /dev/vdb && $(blockdev --getsize64 /dev/vdb) == 402653184 ]]
[[ -d /var/lib/custos-lab ]]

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
grant=33333333333333333333333333333333
login=custos2-${grant:0:23}
revoked_home=/var/lib/custos-helper-keys/$grant
removed=("$revoked_home/.ssh/authorized_keys" "/etc/sudoers.d/$login" "/etc/custos/helper.d/$grant.json")
check_revoked() {
    local path
    if id "$login"; then failed "$LINENO"; fi
    for path in "${removed[@]}"; do [[ ! -e $path && ! -L $path ]]; done
    [[ -d $revoked_home && ! -L $revoked_home ]]
}
scratch=/var/tmp/custos-helper-sqlite-v1
check_sqlite_cleanup() {
    [[ $(stat -c '%u:%a' "$scratch") == 0:700 && $(cat "$scratch/owner") == CUSTOS-HELPER-SQLITE-2.3 ]]
    [[ ! -e $scratch/work && ! -L $scratch/work ]]
}
boot_id=$(cat /proc/sys/kernel/random/boot_id)
volume_id() { lvs --noheadings -o lv_uuid "custoslab/$1" | tr -d '[:space:]'; }
own_snapshots() {
    lvs --noheadings -o lv_name -S 'lv_tags=custos-helper' custoslab | tr -d '[:blank:]'
}

if [[ ! -e $state/previous-boot ]]; then
    systemd-notify --ready
    mark STARTED
    mkdir "$source_dir" "$control"
    modprobe dm_snapshot
    pvcreate /dev/vdb
    vgcreate custoslab /dev/vdb
    lvcreate -L 128M -n data custoslab
    mkfs.ext4 -q /dev/custoslab/data
    mount /dev/custoslab/data "$source_dir"
    mkdir "$source_dir"/{site,shop,settings} "$source_dir/shop/cache"
    echo original >"$source_dir/site/marker"
    echo approved >"$source_dir/settings/marker"
    echo excluded >"$source_dir/shop/cache/hidden"
    echo excluded >"$source_dir/settings/draft.tmp"
    echo included >"$source_dir/shop/payload"
    python3 -I -S - "$source_dir/shop/state.db" <<'PY'
import sqlite3, sys
db = sqlite3.connect(sys.argv[1])
db.execute('CREATE TABLE inventory (item TEXT, quantity INTEGER)')
db.execute("INSERT INTO inventory VALUES ('lab', 42)")
# The exported image cannot fit in the FIFO. Leave the actual worker's files
# behind on the next transfer and verify their identity across the reboot.
db.execute('CREATE TABLE payload AS SELECT zeroblob(2097152) AS content')
db.commit()
db.close()
PY
    sha256sum "$source_dir/shop/state.db" >"$state/sqlite.sha256"
    sync
    stage=INSTALL
    cd "$state"
    survivor=custos2-${permission:0:23}
    ssh-keygen -q -t ed25519 -N '' -f "$state/receiver"
    ssh-keygen -q -t ed25519 -N '' -f "$state/other"
    public=$(cut -d' ' -f2 receiver.pub)
    other=$(cut -d' ' -f2 other.pub)
    encoded=$(printf '%s' "$source_dir/site" | base64 -w0)
    scope=$(printf 'CUSTOS-SCOPE-2\n2\n%s/shop\n%s/settings\n2\n%s/shop/cache\n%s/settings/*.tmp\nsqlite\n0\n%s/shop/state.db' \
        "$source_dir" "$source_dir" "$source_dir" "$source_dir" "$source_dir" | base64 -w0)
    install_block() {
        local rc=0 reason
        # Only a known failure counts as a refusal. Never log arbitrary guest stderr.
        # The guest's root shell supplies the trusted installer on stdin, like the generated block.
        # shellcheck disable=SC2024
        /usr/bin/sudo /usr/bin/env -i PATH="$PATH" LC_ALL=C /usr/bin/python3 -I -S - \
            "$1" "$2" "$encoded" "$3" "$4" offline "$5" 300 <install.py 2>install.err || rc=$?
        if (( $# == 5 && rc == 0 )); then return 0; fi
        if (( $# == 6 && rc == 1 )) && grep -Fxq "CUSTOS: $6" install.err; then return 0; fi
        case $(<install.err) in
            *'(unshare, exit -4)') reason=SIGILL ;;
            *'(unshare, exit -6)') reason=ABORT ;;
            *'(unshare, exit -11)') reason=SEGV ;;
            *'(unshare, exit 67)') reason=SOURCE ;;
            *'(unshare, exit 68)') reason=SPACE ;;
            *'(unshare, exit 75)') reason=DEADLINE ;;
            *'(unshare, exit '*) reason=PREPARE ;;
            *'(runuser, exit '*) reason=READBACK ;;
            *'(systemctl, exit '*) reason=SYSTEMD ;;
            *'(openssl, exit '*) reason=SIGNATURE ;;
            *'(TimeoutExpired)') reason=TIMEOUT ;;
            *'(FileNotFoundError)') reason=MISSING ;;
            *) reason=UNEXPECTED ;;
        esac
        stage=${stage}_$reason
        failed "${BASH_LINENO[0]}"
    }
    check_release() {
        local archive=custos-helper-$1-linux-$arch.tar
        tar -xOf "$archive" custos-helper | cmp - "$helper"
        python3 -I -S - "$1" "$pin" "$archive" <<'PY'
import hashlib, json, pathlib, sys
version, pin, archive = sys.argv[1:]
with open(archive, 'rb') as package:
    digest = hashlib.file_digest(package, 'sha256').hexdigest()
assert json.loads(pathlib.Path('/opt/custos-helper/release.json').read_bytes()) == [version, pin, digest]
PY
    }
    check_access() {
        local id=$1 account=custos2-${1:0:23} saved uid gid rest
        local home=/var/lib/custos-helper-keys/$id
        read -r saved uid gid rest <"/etc/custos/helper.d/$id.binding"
        [[ $saved == "$id" && $uid == "$(id -u "$account")" && $gid == "$(id -g "$account")" ]]
        [[ $(getent passwd "$account" | cut -d: -f6) == "$home" ]]
        [[ $(stat -c '%u:%a' "/etc/custos/helper.d/$id.json") == 0:600 ]]
        [[ $(stat -c '%u:%a' "/etc/sudoers.d/$account") == 0:440 ]]
        [[ $(stat -c '%u:%a' "$home/.ssh/authorized_keys") == 0:644 ]]
        sha256sum "/etc/custos/helper.d/$id".{binding,json} "/etc/sudoers.d/$account" "$home/.ssh/authorized_keys"
    }
    # Existing Bash settings and account must not be touched.
    useradd --system --no-create-home --user-group custos
    echo bash-fixture >/etc/custos/helper.conf
    old_uid=$(id -u custos)
    pin=$(cat test-pin)
    stage=PIN
    install_block "$grant" "$public" "$(printf '%064d' 0)" 2.0.0 64 'Untrusted Ed25519 signing key' >refused
    [[ ! -s refused ]]
    stage=RESERVE
    install_block "$grant" "$public" "$pin" 2.0.0 1024 'Insufficient free LVM extents (unshare, exit 68)' >refused
    [[ ! -s refused ]]
    [[ ! -e $helper && ! -e /etc/custos/helper.d/$grant.json ]]
    if id "$login"; then failed "$LINENO"; fi
    mark REFUSED
    stage=INSTALL
    install_block "$grant" "$public" "$pin" 2.0.0 64 >installed
    check_release 2.0.0
    systemctl is-enabled --quiet "$timer"
    systemctl is-active --quiet "$timer"
    [[ $(id -u custos) == "$old_uid" && $(cat /etc/custos/helper.conf) == bash-fixture ]]
    check_access "$grant" >first.sha256
    mark GRANTED
    stage=REPEAT
    install_block "$grant" "$public" "$pin" 2.0.0 64 >repeated
    cmp installed repeated
    stage=SECOND
    encoded=$scope install_block "$permission" "$other" "$pin" 2.0.0 64 >second-installed
    check_access "$permission" >second.sha256
    mark INSTALLED
    stage=UPGRADE
    install_block "$grant" "$public" "$pin" 2.0.1 64 >updated
    grep -Fxq "CUSTOS Helper 2.0.1 $login OK" updated
    check_release 2.0.1
    sha256sum "$helper" /opt/custos-helper/release.json "/etc/custos/helper.d/$grant.binding" >upgrade.sha256
    stage=ROLLBACK
    install_block "$grant" "$public" "$pin" 2.0.0 64 'Older or replaced release' >refused
    [[ ! -s refused ]]
    sha256sum --check upgrade.sha256
    check_access "$grant" | cmp first.sha256 -
    check_access "$permission" | cmp second.sha256 -
    systemctl is-enabled --quiet "$timer"
    systemctl is-active --quiet "$timer"
    mark UPDATED
    stage=BINDING
    # A different valid public key or selection cannot replace an existing permission.
    install_block "$grant" "$other" "$pin" 2.0.1 64 'Account, key or policy changed' >refused
    [[ ! -s refused ]]
    install_block "$permission" "$other" "$pin" 2.0.1 64 'Account, key or policy changed' >refused
    [[ ! -s refused ]]
    sha256sum --check upgrade.sha256 first.sha256 second.sha256
    mark BOUND
    stage=ACCESS
    # The independent recovery timer can create its own lock on slow boot.
    # Stop it before inspection and leave the enabled timer for the next boot.
    systemctl stop "$timer" "$service"
    if runuser -u "$login" -- sudo -n /usr/bin/true; then failed "$LINENO"; fi
    inspect=(runuser -u "$login" -- env SSH_ORIGINAL_COMMAND=snapshot-info-v2 sudo -n /opt/custos-helper/launch)
    "${inspect[@]}" "$grant" >direct.json
    status=0
    "${inspect[@]}" "$permission" >result || status=$?
    [[ $status == 1 && ! -s result ]]
    # Only loopback exists in this VM. No forwarded port on the host.
    ip link set lo up
    install -d -m 0755 /run/sshd
    ssh-keygen -q -t ed25519 -N '' -f "$state/host"
    printf '127.0.0.1 %s\n' "$(cat host.pub)" >known_hosts
    cat >sshd_config <<EOF
ListenAddress 127.0.0.1
HostKey $state/host
PidFile $state/sshd.pid
AllowUsers $login $survivor
UsePAM no
UseDNS no
PermitRootLogin no
PasswordAuthentication no
KbdInteractiveAuthentication no
AuthenticationMethods publickey
StrictModes yes
EOF
    /usr/sbin/sshd -f "$state/sshd_config"
    common=(ssh -F /dev/null -o BatchMode=yes -o IdentitiesOnly=yes -o ConnectionAttempts=5
        -o StrictHostKeyChecking=yes -o "UserKnownHostsFile=$state/known_hosts" -o ConnectTimeout=10 -T)
    query=("${common[@]}" -i "$state/receiver" -- "$login@127.0.0.1")
    active=("${common[@]}" -i "$state/other" -- "$survivor@127.0.0.1")
    "${query[@]}" snapshot-info-v2 >info.json
    cmp direct.json info.json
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
    stage=REVOKE
    "${active[@]}" snapshot-info-v2 >other.json
    python3 -I -S - "$permission" "$source_dir" <<'PY'
import hashlib, json, pathlib, re, sys
grant, mount = sys.argv[1:]
policy = pathlib.Path('/etc/custos/helper.d', grant + '.json').read_bytes()
pin = hashlib.sha256(policy).hexdigest().upper()
assert pin in pathlib.Path('second-installed').read_text()
dbid, = json.loads(policy)['DatabaseIds']
assert re.fullmatch('[a-f0-9]{64}', dbid)
shop, settings = mount + '/shop', mount + '/settings'
scope = dict(Roots=[shop, settings], Excludes=[shop + '/cache', settings + '/*.tmp'],
             Engine='sqlite', Port=0, Databases=[shop + '/state.db'])
assert json.loads(pathlib.Path('other.json').read_bytes()) == dict(
    Protocol=3, GrantId=grant, Root=shop, Mount=mount, FileSystem='ext4', PolicySha256=pin,
    TimeoutSeconds=300, Extents=16, Scope=scope, DatabaseIds=[dbid])
pathlib.Path('sqlite-id').write_text(dbid)
PY
    # Even the approved database cannot be read separately from the approved snapshot.
    status=0
    "${active[@]}" "snapshot-db-v2:$(cat sqlite-id)" >result || status=$?
    [[ $status == 64 && ! -s result ]]
    # Follow the server-side revocation procedure, retaining the binding and home.
    check_access "$grant" | cmp first.sha256 -
    rm -- "${removed[@]}"
    userdel "$login"
    check_revoked
    # Replay the current release, otherwise the downgrade check would hide a failed revocation.
    stage=REPLAY
    install_block "$grant" "$public" "$pin" 2.0.1 64 'Grant conflict or previously revoked permission' >refused
    [[ ! -s refused ]]
    stage=REVOKE
    check_revoked
    [[ $(id -u custos) == "$old_uid" && $(cat /etc/custos/helper.conf) == bash-fixture ]]
    sha256sum --check upgrade.sha256
    check_access "$permission" | cmp second.sha256 -
    status=0
    "${query[@]}" snapshot-info-v2 >result || status=$?
    [[ $status == 255 && ! -s result ]]
    "${active[@]}" snapshot-info-v2 | cmp other.json -
    mark REVOKED
    stage=TRANSFER
    # Check that sudo and the forced command preserve the binary stream without a tty.
    "${active[@]}" snapshot-v2 >stream
    python3 -I -S - "$permission" <<'PY'
import hashlib, io, pathlib, sqlite3, sys, tarfile
grant = sys.argv[1]
policy = pathlib.Path('/etc/custos/helper.d', grant + '.json').read_bytes()
magic = b'CUSTOS-SNAPSHOT-2.1\n'
pin = hashlib.sha256(magic + grant.encode() + hashlib.sha256(policy).digest()).digest()
sqlite = b'CUSTOS-SQLITE-2.3\n'
dbid = bytes.fromhex(pathlib.Path('sqlite-id').read_text())

def receive(wire, magic, expected):
    assert wire.read(len(magic)) == magic
    assert wire.read(32) == expected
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
    assert wire.read(32) == hashlib.sha256(data).digest()
    return data

with open('stream', 'rb') as wire:
    image = receive(wire, sqlite, hashlib.sha256(sqlite + pin + dbid).digest())
    data = receive(wire, magic, pin)
    assert not wire.read(1)
db = sqlite3.connect(':memory:')
db.deserialize(image)
assert db.execute('PRAGMA integrity_check').fetchall() == [('ok',)]
assert db.execute('SELECT * FROM inventory').fetchall() == [('lab', 42)]
assert db.execute('SELECT content FROM payload').fetchone() == (bytes(2 << 20),)
db.close()
with tarfile.open(fileobj=io.BytesIO(data), mode='r:') as tar:
    assert sorted(tar.getnames()) == ['settings', 'settings/marker', 'shop', 'shop/payload']
    assert tar.extractfile('settings/marker').read() == b'approved\n'
    assert tar.extractfile('shop/payload').read() == b'included\n'
PY
    check_sqlite_cleanup
    sha256sum --check sqlite.sha256
    [[ -z $(own_snapshots) ]]
    mark SCOPED
    cd /
    stage=SETUP
    # This snapshot deliberately matches the helper's naming convention, but has a different tag.
    lvcreate --snapshot -L 32M --name "$foreign" --addtag unrelated custoslab/data
    volume_id "$foreign" >"$state/control-uuid"
    echo live >"$source_dir/site/marker"
    volume_id data >"$state/source-uuid"
    # Leave the surviving installer's policy in place for the interrupted snapshot.
    sha256sum --check "$state/second.sha256"
    python3 -I -S - "$policy" "$(cat "$state/source-uuid")" <<'PY'
import json, pathlib, sys
assert json.loads(pathlib.Path(sys.argv[1]).read_bytes())['OriginUuid'] == sys.argv[2]
PY

    stage=EXPORT
    # Stop draining the stream immediately after its signature. The SQLite image cannot fit
    # in the FIFO. unshare execs the helper directly, without --fork or a shell wrapper.
    mkfifo /run/custos-lab-stream
    exec 3<>/run/custos-lab-stream
    env -i PATH="$PATH" LC_ALL=C SSH_ORIGINAL_COMMAND=snapshot-v2 \
        /usr/bin/unshare --mount --propagation private "$helper" "$permission" 3>&- >/run/custos-lab-stream &
    exporter=$!
    IFS= read -r -t 180 -u 3 signature
    [[ $signature == CUSTOS-SQLITE-2.3 && $(readlink "/proc/$exporter/exe") == "$helper" ]]
    own=$(own_snapshots)
    [[ $own =~ ^custos-helper-snap-[0-9a-f]{32}$ && $own != "$foreign" ]]
    volume_id "$own" >"$state/orphan-uuid"
    kill -KILL "$exporter"
    status=0
    wait "$exporter" || status=$?
    [[ $status == 137 ]]
    exec 3>&-
    [[ $(own_snapshots) == "$own" && -s $state/orphan-uuid && -s $state/control-uuid ]]
    [[ $(stat -c '%u:%a' "$scratch/work/main") == 65534:600 ]]
    cmp "$source_dir/shop/state.db" "$scratch/work/main"
    sha256sum "$scratch/work/main" >"$state/scratch.sha256"
    printf '%s\n' "$boot_id" >"$state/previous-boot"
    stage=TIMER
    systemctl is-enabled --quiet "$timer"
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
sha256sum --check "$state/scratch.sha256"
mark REBOOTED
systemd-notify --ready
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
sha256sum --check "$state/upgrade.sha256" "$state/second.sha256"
check_revoked
check_sqlite_cleanup
mount -o ro,noload /dev/custoslab/data "$source_dir"
mount -o ro,noload "/dev/custoslab/$foreign" "$control"
sha256sum --check "$state/sqlite.sha256"
[[ $(cat "$source_dir/site/marker") == live && $(cat "$control/site/marker") == original ]]
umount "$control"
umount "$source_dir"
mark PASSED
