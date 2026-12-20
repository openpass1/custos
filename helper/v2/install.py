# CUSTOS Helper 2. Embedded in the executor. Never fetch an installer from a release.
import base64
import fcntl
import hashlib
import json
import os
from pathlib import Path
import pwd
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import urllib.parse
import urllib.request

BIN = 'custos-helper'
TIMER = BIN + '-recover.timer'
SERVICE = BIN + '-recover.service'
FILES = {BIN: 160 << 20, TIMER: 16384, SERVICE: 16384}
APP = Path('/opt/custos-helper')
UNITS = Path('/etc/systemd/system')
POLICIES = Path('/etc/custos/helper.d')
HOMES = Path('/var/lib/custos-helper-keys')
ENV = {'LC_ALL': 'C', 'PATH': '/usr/sbin:/usr/bin:/sbin:/bin'}
LAUNCH = b'''#!/bin/sh
set -eu
case "${SSH_ORIGINAL_COMMAND-}" in
    snapshot-v2|snapshot-info-v2|snapshot-applications-v2) ;;
    snapshot-db-v2:*)
        selection=${SSH_ORIGINAL_COMMAND#snapshot-db-v2:}
        [ "${#selection}" -eq 64 ] || exit 64
        case "$selection" in *[!0-9a-f]*) exit 64 ;; esac ;;
    *) exit 64 ;;
esac
exec /usr/bin/env -i PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C "SSH_ORIGINAL_COMMAND=$SSH_ORIGINAL_COMMAND" /usr/bin/unshare --mount --propagation private /opt/custos-helper/custos-helper "$1"
'''


def require(condition, reason):
    if not condition:
        raise SystemExit('CUSTOS: ' + reason)


def run(*args, env=ENV):
    cp = subprocess.run(args, cwd='/', env=env, stdin=subprocess.DEVNULL,
                        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=180)
    code = cp.returncode
    hint = {66: 'Source changed', 67: 'Unsupported source or missing snapshot tools',
            68: 'Insufficient free LVM extents',
            79: 'Cannot verify the selected databases through a local socket',
            80: 'All selected folders must be on one filesystem. Use separate grants for different volumes'
            }.get(code, 'Command failed')
    require(code == 0, f'{hint} ({Path(args[0]).name}, exit {code})')
    return cp.stdout


def version(value):
    require(re.fullmatch(r'2(?:\.(?:0|[1-9][0-9]{0,4})){2}', value), 'Invalid release')
    return tuple(map(int, value.split('.')))


def architecture(header):
    require(header[:6] == b'\x7fELF\x02\x01', 'Expected a Linux ELF executable')
    machine = {62: 'x64', 183: 'arm64'}.get(int.from_bytes(header[18:20], 'little'))
    require(machine, 'Unsupported CPU')
    return machine


def digest(path):
    h = hashlib.sha256()
    with path.open('rb') as src:
        for chunk in iter(lambda: src.read(1048576), b''):
            h.update(chunk)
    return h.hexdigest()


class ReleaseRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, url):
        parsed = urllib.parse.urlsplit(url)
        require(parsed.scheme == 'https' and parsed.netloc in (
            'github.com', 'release-assets.githubusercontent.com', 'objects.githubusercontent.com'),
            'Unexpected release redirect')
        return super().redirect_request(req, fp, code, msg, headers, url)


def fetch(work, release, mode, name, limit):
    if mode == 'github':
        base = 'https://github.com/openpass1/custos/releases/download/helper-v'
        src = urllib.request.build_opener(ReleaseRedirect()).open(base + release + '/' + name, timeout=45)
    else:
        require(mode == 'offline', 'Unknown source')
        src = os.fdopen(os.open(name, os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW), 'rb')
        require(stat.S_ISREG(os.fstat(src.fileno()).st_mode), 'Expected a regular offline file')
    with src, (work / name).open('xb') as dst:
        while True:
            chunk = src.read(1048576)
            if not chunk:
                break
            limit -= len(chunk)
            require(limit >= 0, 'Release asset too large')
            dst.write(chunk)
    return work / name


def verified(work, pin, release, arch, mode):
    version(release)
    name = f'custos-helper-{release}-linux-{arch}'
    pub = fetch(work, release, mode, name + '.pub', 44)
    require(digest(pub) == pin and pub.stat().st_size == 44
            and pub.read_bytes().startswith(bytes.fromhex('302a300506032b6570032100')),
            'Untrusted Ed25519 signing key')
    meta = fetch(work, release, mode, name + '.meta', 512)
    sig = fetch(work, release, mode, name + '.sig', 64)
    require(sig.stat().st_size == 64, 'Invalid signature size')
    run('/usr/bin/openssl', 'pkeyutl', '-verify', '-pubin', '-inkey', pub, '-keyform', 'DER',
        '-rawin', '-in', meta, '-sigfile', sig)
    fields = re.fullmatch(rb'CUSTOS-HELPER-SNAPSHOT-V2\n([.0-9]+)\n([a-z0-9]+)\n([1-9][0-9]{0,8})\n([0-9a-f]{64})\n',
                          meta.read_bytes())
    require(fields and fields[1] == release.encode() and fields[2] == arch.encode(), 'Wrong release or CPU')
    length = int(fields[3])
    require(length <= 161 << 20, 'Archive too large')
    archive = fetch(work, release, mode, name + '.tar', length)
    require(archive.stat().st_size == length and digest(archive) == fields[4].decode(), 'Archive digest mismatch')
    return archive, (release, pin, fields[4].decode())


def check_update(previous, current):
    if previous:
        require(len(previous) == 3 and previous[1] == current[1], 'Signing key changed')
        require(version(previous[0]) < version(current[0]) or tuple(previous) == current,
                'Older or replaced release')


def unpack(work, archive, arch):
    pending = FILES.copy()
    with tarfile.open(archive, 'r:') as tar:
        for member in tar:
            limit = pending.pop(member.name, 0)
            require(member.type == tarfile.REGTYPE and 0 < member.size <= limit, 'Unexpected archive entry')
            with tar.extractfile(member) as src, (work / member.name).open('xb') as dst:
                shutil.copyfileobj(src, dst)
    require(not pending, 'Incomplete archive')
    with (work / BIN).open('rb') as src:
        require(architecture(src.read(20)) == arch, 'Wrong helper architecture')
    (work / BIN).chmod(0o700)


def trusted(path, directory=False):
    st = path.lstat()
    require(st.st_uid == 0 and not st.st_mode & 0o022 and
            (stat.S_ISDIR(st.st_mode) if directory else stat.S_ISREG(st.st_mode)),
            'Untrusted installation path: ' + str(path))


def exists(path):
    if not os.path.lexists(path):
        return False
    trusted(path)
    return True


def directory(path, mode):
    if not os.path.lexists(path):
        path.mkdir(mode=0o700)
        path.chmod(mode)
    trusted(path, True)


def publish(path, data, mode):
    if exists(path) and stat.S_IMODE(path.stat().st_mode) == mode:
        if isinstance(data, Path):
            if digest(path) == digest(data):
                return
        elif path.read_bytes() == data:
            return
    with tempfile.TemporaryDirectory(dir=path.parent, prefix='.custos-') as name:
        tmp = Path(name) / 'new'
        with tmp.open('xb') as dest:
            if isinstance(data, Path):
                with data.open('rb') as src:
                    shutil.copyfileobj(src, dest)
            else:
                dest.write(data)
            os.fchmod(dest.fileno(), mode)
            os.fsync(dest.fileno())
        tmp.replace(path)
        fd = os.open(path.parent, os.O_DIRECTORY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)


def deploy(work, state, grant, key, policy):
    login = 'custos2-' + grant[:23]
    home = HOMES / grant
    ssh = home / '.ssh'
    authorized = ssh / 'authorized_keys'
    sudoers = Path('/etc/sudoers.d') / login
    binding = POLICIES / (grant + '.binding')
    config = POLICIES / (grant + '.json')
    policy_hash = hashlib.sha256(policy).hexdigest().upper()
    command = f'{APP}/launch {grant}'
    permissions = (f'Defaults:{login} env_reset, env_keep += "SSH_ORIGINAL_COMMAND", !use_pty\n'
                   f'{login} ALL=(root) NOPASSWD: NOSETENV: {command}\n').encode()
    public = f'restrict,command="/usr/bin/sudo -n {command}" ssh-ed25519 {key} CUSTOS-v2.{grant}\n'.encode()
    (work / 'sudoers').write_bytes(permissions)
    run('/usr/sbin/visudo', '-c', '-f', work / 'sudoers')

    directory(HOMES, 0o755)
    directory(POLICIES.parent, 0o755)
    directory(POLICIES, 0o700)
    try:
        account = pwd.getpwnam(login)
    except KeyError:
        account = None
    if not account:
        require(not os.path.lexists(home) and not any(exists(f) for f in (binding, config, sudoers)),
                'Grant conflict or previously revoked permission')
        run('/usr/sbin/useradd', '--system', '--no-create-home', '--user-group', '--home-dir', home,
            '--shell', '/bin/sh', '--password', '*', login)
    user = pwd.getpwnam(login)
    record = f'{grant} {user.pw_uid} {user.pw_gid} {key} {policy_hash}\n'.encode()
    require(user.pw_uid > 0 and user.pw_gid > 0 and user.pw_dir == str(home) and user.pw_shell == '/bin/sh',
            'Conflicting account')
    if account:
        require(exists(binding) and binding.read_bytes() == record, 'Account, key or policy changed')
    else:
        # A retry after a service activation failure may use this exact grant only.
        # No sudo rule or authorized key exists yet for a newly allocated account.
        publish(binding, record, 0o600)
    directory(home, 0o755)
    directory(ssh, 0o755)
    for target, expected in ((config, policy), (sudoers, permissions), (authorized, public)):
        require(not exists(target) or target.read_bytes() == expected, 'Existing permission differs')

    # Persist the release floor before activation. A failed install may be retried
    # with the same verified bytes. Never downgrade to recover from a failure.
    publish(APP / 'release.json', json.dumps(state).encode(), 0o600)
    publish(APP / BIN, work / BIN, 0o755)
    publish(APP / 'launch', LAUNCH, 0o755)
    for unit in (SERVICE, TIMER):
        publish(UNITS / unit, work / unit, 0o644)
    run('/usr/bin/systemctl', 'daemon-reload')
    run('/usr/bin/systemctl', 'enable', '--now', TIMER)
    run('/usr/bin/systemctl', 'is-active', '--quiet', TIMER)
    publish(config, policy, 0o600)
    publish(sudoers, permissions, 0o440)
    response = run('/usr/sbin/runuser', '-u', login, '--', '/usr/bin/sudo', '-n', APP / 'launch', grant,
                   env={**ENV, 'SSH_ORIGINAL_COMMAND': 'snapshot-info-v2'})
    info = json.loads(response)
    require(info['PolicySha256'] == policy_hash and info['GrantId'] == grant, 'Policy readback failed')
    # Grant SSH access last. All parent directories and this file stay owned by root.
    publish(authorized, public, 0o644)
    print('CUSTOS Helper', state[0], login, 'OK')
    print('Grant', grant)
    print('Policy SHA256', policy_hash)
    for pub in Path('/etc/ssh').glob('ssh_host_*_key.pub'):
        if exists(pub):
            fingerprint = run('/usr/bin/ssh-keygen', '-lf', pub, '-E', 'sha256').split()[1]
            if re.fullmatch(rb'SHA256:[a-zA-Z0-9+/]{43}', fingerprint):
                print('SSH host', fingerprint.decode())


def check_policy(policy, encoded):
    """Only enable the exact ordered selection encoded by the trusted installation block."""
    data = base64.b64decode(encoded, validate=True)
    require(len(policy) in range(1, 65537), 'Invalid policy length')
    obj = json.loads(policy)
    if data.startswith(b'/'):
        require(len(policy) <= 16384 and obj['Root'].encode() == data and
                not {'Scope', 'DatabaseIds'}.intersection(obj), 'Single folder policy check failed')
        return
    require(data.startswith(b'CUSTOS-SCOPE-2\n') and len(data) <= 8192, 'Invalid source selection')
    scope = obj['Scope']
    roots, skip, names = scope['Roots'], scope['Excludes'], scope['Databases']
    require(set(scope) == {'Roots', 'Excludes', 'Engine', 'Port', 'Databases'}
            and all(isinstance(a, list) for a in (roots, skip, names))
            and roots and obj['Root'] == roots[0] and isinstance(scope['Port'], int),
            'Invalid source policy')
    fields = ['CUSTOS-SCOPE-2', str(len(roots)), *roots, str(len(skip)), *skip,
              scope['Engine'], str(scope['Port']), *names]
    require(all('\n' not in item for item in fields) and '\n'.join(fields).encode() == data,
            'Source selection changed')
    ids = obj['DatabaseIds']
    require(isinstance(ids, list) and len(ids) == len(set(ids)) == len(names)
            and all(re.fullmatch('[a-f0-9]{64}', value) for value in ids), 'Invalid database selection')


def main(grant, key, root, pin, release, mode, reserve, timeout):
    require(os.geteuid() == 0 and sys.version_info >= (3, 10), 'Need root and Python 3.10+')
    os.umask(0o077)
    require(re.fullmatch('[a-f0-9]{32}', grant) and int(grant, 16) and re.fullmatch('[a-f0-9]{64}', pin),
            'Invalid grant or signing key fingerprint')
    require(len(key) == 68 and base64.b64decode(key, validate=True).startswith(
            b'\0\0\0\x0bssh-ed25519\0\0\0\x20') and '=' not in key, 'Invalid SSH public key')
    arch = {'x86_64': 'x64', 'aarch64': 'arm64'}.get(os.uname().machine)
    require(arch, 'Expected x86_64 or aarch64')
    for path in ('/', '/opt', '/var', '/var/lib', '/etc', '/etc/sudoers.d', '/etc/systemd', UNITS):
        trusted(Path(path), True)
    with tempfile.TemporaryDirectory(dir='/opt', prefix='.custos-') as temp:
        work = Path(temp)
        archive, state = verified(work, pin, release, arch, mode)
        directory(APP, 0o755)
        lock = os.open(APP, os.O_DIRECTORY | os.O_NOFOLLOW)
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        current = APP / 'release.json'
        if exists(current):
            prior = json.loads(current.read_bytes())
            require(isinstance(prior, list) and len(prior) == 3, 'Invalid release state')
            check_update(prior, state)
        else:
            require(not any(exists(f) for f in (APP / BIN, APP / 'launch', UNITS / SERVICE, UNITS / TIMER)),
                    'Unmanaged Helper 2 files exist')
        unpack(work, archive, arch)
        policy = run('/usr/bin/unshare', '--mount', '--propagation', 'private',
                     work / BIN, '--prepare-policy', root, reserve, timeout)
        check_policy(policy, root)
        deploy(work, state, grant, key, policy)


if __name__ == '__main__':
    try:
        main(*sys.argv[1:])
    except Exception as error:
        # Never echo HTTP redirects, arbitrary tool diagnostics, paths from a release or SSH data.
        sys.exit('CUSTOS: installation failed (' + type(error).__name__ + ')')
