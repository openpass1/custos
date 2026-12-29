"""Run only on a fresh macOS runner. Never replace or export a real key."""
import hashlib
import os
import runpy
import secrets
import subprocess
import sys
import tempfile
import time
import zipfile
from pathlib import Path

# Both platforms expose the same local service protocol over a Unix socket.
lab = runpy.run_path(str(Path(__file__).with_name('lab-linux-upgrade.py')))
key = Path('/Library/Application Support/CUSTOS/config/agent.key')
app = Path('/Applications/Custos.app')

version, scenario = sys.argv[1:]
file_key = key.parent / "credentials.key"


def connect(version):
    subprocess.run(['codesign', '--verify', '--strict', app], check=True)
    deadline = time.monotonic() + 60
    while True:
        try:
            agent = lab['Agent']('/var/run/custos.sock', version)
            break
        except (FileNotFoundError, ConnectionRefusedError):
            if time.monotonic() > deadline:
                raise
            time.sleep(1)
    snapshot = agent.call('agent.snapshot')
    fingerprint = snapshot['server']['agent_fingerprint']
    assert fingerprint and key.stat().st_size
    saved = len(list(key.parent.glob('agent.key.damaged-*')))
    print(f'{version}: file-backed credentials={file_key.is_file()}, unreadable key files={saved}', flush=True)
    assert saved == 0 and file_key.exists() == (scenario == "file-key-upgrade")
    return agent, snapshot, (fingerprint, hashlib.sha256(key.read_bytes()).digest())


def install(version):
    subprocess.run(['/usr/sbin/installer', '-pkg', f'Custos-{version}.pkg', '-target', '/'], check=True)
    return connect(version)


def check_preinstall_guard():
    # Exercise the preflight alone with disposable paths and the Mac's real stat/find.
    # The full package, including launchd handling, is checked below.
    script = (Path(__file__).resolve().parents[2] / 'client/mac/scripts/preinstall').read_text()
    guard = script[script.index('has_protected_state() {'):script.index('\nlabel=org.custos.agent')]
    assert 'launchctl' not in guard and '__CUSTOS_SHA256__' in guard
    with tempfile.TemporaryDirectory(dir='/private/var/tmp') as directory:
        root = Path(directory)
        config, program = root / 'Application Support/CUSTOS/config', root / 'program'
        program.write_bytes(b'old')
        target = hashlib.sha256(b'new').hexdigest()
        command = 'config="$1"\nprogram="$2"\n' + guard.replace('__CUSTOS_SHA256__', target)

        def check(reason=None):
            probe = subprocess.run(['/bin/sh', '-c', command, 'preinstall', config, program],
                                   capture_output=True, text=True)
            assert probe.returncode == (1 if reason else 0), (reason, probe.stderr)
            assert not reason or reason in probe.stderr, probe.stderr

        check()
        config.mkdir(parents=True)
        (config / 'server-setup.json').write_text('{}')
        check()
        for marker in ('agent.key.damaged-1', 'credentials.json.bak', 'SERVER.JSON.old',
                       'application-profiles.bin.bak', 'helper-v2/host.connection',
                       'workspace-databases/task.permission', 'application-presets/preset.bin',
                       'applications/plan.bin'):
            entry = config / marker
            entry.parent.mkdir(exist_ok=True)
            entry.touch()
            check('existing System keychain')
            entry.unlink()
        check()  # Empty stores are harmless.
        (config / 'helper-v2').rmdir()
        (config / 'helper-v2').symlink_to(root / 'missing')
        check('existing System keychain')
        (config / 'helper-v2').unlink()
        (config / 'agent.key').touch()
        program.write_bytes(b'new')
        check()  # Identical repair.
        program.write_bytes(b'old')
        candidate = config / 'credentials.key'
        candidate.symlink_to(root / 'missing')
        check('unexpected credentials file')
        candidate.unlink()
        candidate.write_bytes(os.urandom(32))
        for mode in (0o400, 0o600):
            candidate.chmod(mode)
            check()
        candidate.rename(root / 'linked-key')
        candidate.symlink_to(root / 'linked-key')
        check('unexpected credentials file')
        candidate.unlink()
        (root / 'linked-key').rename(candidate)
        candidate.chmod(0o644)
        check('unexpected credentials file')
        candidate.chmod(0o600)
        candidate.write_bytes(b'short')
        check('unexpected credentials file')
        config.rename(root / 'linked-config')
        config.symlink_to(root / 'linked-config')
        check('cannot inspect the existing configuration')


assert sys.platform == "darwin" and os.geteuid() == 0
assert not key.parent.exists() and not app.exists()
assert scenario in ("file-key-upgrade", "keychain-refusal")
if scenario == "keychain-refusal":
    check_preinstall_guard()
if scenario == "file-key-upgrade":
    # Model the supported fallback on a separate blank runner, before the first installation.
    # No System keychain item is ever read, exported or converted for this case.
    key.parent.mkdir(mode=0o700, parents=True)
    with os.fdopen(os.open(file_key, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), 'wb') as stream:
        stream.write(os.urandom(32))
    original_file_key = hashlib.sha256(file_key.read_bytes()).digest()
with tempfile.TemporaryDirectory(dir='/private/var/tmp') as directory:
    root = Path(directory)
    src, dest = root / 'source', root / 'copies'
    src.mkdir()
    dest.mkdir()
    sample = bytes(range(256))
    (src / 'original.bin').write_bytes(sample)
    agent, snapshot, before = install('1.7.4')
    assert not snapshot['tasks']
    # Recovery must still work with the password kept by 1.7.4, without entering it again.
    secret = agent.call('credentials.save', credential={'kind': 'archive_password', 'user': 'Mac lab'},
                        password=secrets.token_urlsafe(24))['credential']
    task = agent.call('tasks.save', task={
        'name': 'macOS upgrade', 'backup_type': 'full', 'schedule': {'type': 'manual'},
        'sources': [{'kind': 'folder', 'path': str(src)}], 'filters': {'include': ['*.bin']},
        'destinations': [{'kind': 'local', 'path': str(dest)}],
        'archive': {'format': 'zip', 'encrypt': True, 'password_credential_id': secret['id']},
        'vss': {'enabled': False},
    })['task']
    original = lab['identity'](agent.backup(task['id']))
    archive, = dest.rglob('*.zip')
    with zipfile.ZipFile(archive) as contents:
        assert all(item.flag_bits & 1 for item in contents.infolist() if not item.is_dir())
    agent.reader.close()
    agent.socket.close()
    (src / 'original.bin').write_bytes(b'changed after backup')
    if scenario == 'keychain-refusal':
        # The installed binary must still be running, on the same socket, after the refusal.
        sock = Path('/var/run/custos.sock')
        old_socket = sock.stat().st_ino
        log = Path('/var/log/install.log')
        offset = log.stat().st_size
        result = subprocess.run(['/usr/sbin/installer', '-dumplog', '-pkg', f'Custos-{version}.pkg', '-target', '/'],
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        assert result.returncode != 0, 'Unattended replacement of a Keychain-bound agent'
        with log.open('rb') as stream:
            stream.seek(offset)
            evidence = result.stdout
            for _ in range(20):
                evidence += stream.read()
                if b'unable to guarantee access to the existing System keychain' in evidence:
                    break
                time.sleep(0.25)
            else:
                raise AssertionError('Unrelated installer failure')
        assert sock.stat().st_ino == old_socket, 'The package stopped the original service'
        agent, snapshot, after = connect('1.7.4')
    else:
        agent, snapshot, after = install(version)
        assert hashlib.sha256(file_key.read_bytes()).digest() == original_file_key
        assert file_key.stat().st_mode & 0o777 == 0o600
    assert before[0] == after[0], 'The public fingerprint changed on upgrade'
    assert before[1] == after[1], 'The protected key file changed on upgrade'
    assert original == lab['identity'](snapshot), 'Task or history changed on upgrade'
    copies = agent.call('restore.list', task_id=task['id'])
    assert not copies['problems']
    copy, = copies['sets']
    assert copy['storage'] == 'zip' and copy['header']['run_id'] == original['run']
    restored = root / 'restored'
    restored.mkdir()
    assert agent.call('restore.start', task_id=task['id'], location=copy['location'], where=copy['where'],
                      set_run_id=original['run'], target_folder=str(restored))['ok']
    result = agent.wait('restore.status', lambda s: not s['running'] and s.get('result'))['result']
    assert result['status'] == 'success'
    recovered, = restored.rglob('original.bin')
    assert recovered.read_bytes() == sample and (src / 'original.bin').read_bytes() == b'changed after backup'
    print(scenario, 'preserved the identity, task and run. Restored the original bytes to a new folder.')
