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


def disconnect(agent):
    agent.reader.close()
    agent.socket.close()


def agent_pid():
    processes = subprocess.check_output(['/bin/ps', '-axww', '-o', 'pid=,uid=,args='], text=True)
    pid, = (int(p[0]) for line in processes.splitlines() if len(p := line.split()) >= 4
            and p[1:4] == ['0', str(app / 'Contents/MacOS/Custos'), 'agent'])
    return pid


def verify_recovery(session, restored):
    agent, snapshot, after = session
    assert before[0] == after[0], 'The public fingerprint changed'
    assert before[1] == after[1], 'The protected key file changed'
    if scenario == 'file-key-upgrade':
        assert not file_key.is_symlink() and file_key.stat().st_uid == 0
        assert hashlib.sha256(file_key.read_bytes()).digest() == original_file_key
        assert file_key.stat().st_mode & 0o777 == 0o600
    assert original == lab['identity'](snapshot), 'Task or history changed'
    runs = agent.call('history.get', task_id=task['id'])['runs']
    assert len(runs) == 2 and {r['run_id'] for r in runs if r['status'] == 'success'} == expected.keys()
    assert len({r['started_at'] for r in runs}) == 2
    copies = agent.call('restore.list', task_id=task['id'])
    assert not copies['problems']
    assert len(copies['sets']) == 2 and {c['header']['run_id'] for c in copies['sets']} == expected.keys()
    for index, copy in enumerate(copies['sets']):
        assert copy['storage'] == 'zip'
        run = copy['header']['run_id']
        target = restored / str(index)
        target.mkdir(parents=True)
        assert agent.call('restore.start', task_id=task['id'], location=copy['location'], where=copy['where'],
                          set_run_id=run, target_folder=str(target))['ok']
        result = agent.wait('restore.status', lambda s: not s['running'] and s.get('result'))['result']
        assert result['status'] == 'success'
        recovered, = target.rglob('original.bin')
        assert recovered.read_bytes() == expected[run]
        assert (src / 'original.bin').read_bytes() == b'changed after backup'
    disconnect(agent)
    print(scenario, restored.name, 'preserved the identity and history, recovered both encrypted ZIPs.', flush=True)


def check_preinstall_guard():
    # Exercise the preflight alone with disposable paths and the Mac's real stat/find.
    # The full package, including launchd handling, is checked below.
    script = (Path(__file__).resolve().parents[2] / 'client/mac/scripts/preinstall').read_text()
    guard = script[script.index('has_protected_state() {'):script.index('\nlabel=org.custos.agent')]
    assert 'launchctl' not in guard and '__CUSTOS_SHA256__' in guard
    with tempfile.TemporaryDirectory(dir='/private/var/tmp') as directory:
        root = Path(directory)
        config, program = root / 'Application Support/CUSTOS/config', root / 'Custos.app/Contents/MacOS/Custos'
        program.parent.mkdir(parents=True)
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
        for path in (program, root / 'Custos.app'):
            path.rename(root / 'moved')
            path.symlink_to(root / 'moved')
            check('symbolic link')
            path.unlink()
            (root / 'moved').rename(path)
        program.write_bytes(b'old')
        candidate = config / 'credentials.key'
        candidate.symlink_to(root / 'missing')
        check('unexpected credentials file')
        candidate.unlink()
        candidate.write_bytes(os.urandom(32))
        for mode in (0o400, 0o600):
            candidate.chmod(mode)
            check()
        for directory in (config, config.parent):
            directory.chmod(0o770)
            check('cannot inspect the existing configuration')
            directory.chmod(0o700)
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

    # Never touch the real job while injecting an inspection or stop failure.
    stop = script[script.index('label=org.custos.agent'):script.index('# The programs of the users')]
    stop = stop.replace('/bin/launchctl', 'launch').replace('/Library/LaunchDaemons/$label.plist', '/dev/null')
    for code, reason in [(0, 'cannot stop'), (1, 'cannot verify'), (113, None)]:
        stub = 'launch() { case "$1:$2" in print:system) return 0;; print:*) return "$statusCode";; bootout:*) return 1;; esac; }\n'
        probe = subprocess.run(['/bin/sh', '-c', f'statusCode={code}\n' + stub + stop], capture_output=True, text=True)
        assert probe.returncode == (1 if reason else 0), probe.stderr
        assert not reason or reason in probe.stderr

    script = (Path(__file__).resolve().parents[2] / 'client/mac/scripts/postinstall').read_text()
    start = script[script.index('start_service() {'):script.index('user=$(')].replace('/bin/launchctl', 'launch')
    for failure in ('enable', 'bootstrap', 'kickstart', 'print', 'pid', ''):
        stub = """launch() {
          [ "$1" != "$failure" ] || return 1
          if [ "$1" = kickstart ]; then
            if [ "$failure" = pid ]; then echo 0; else echo "$$"; fi
          fi
        }
        """
        probe = subprocess.run(['/bin/sh', '-c', f'failure={failure}\n' + stub + start], capture_output=True, text=True)
        assert probe.returncode == (1 if failure else 0), (failure, probe.stderr)
        assert not failure or 'did not confirm the service start' in probe.stderr


assert sys.platform == "darwin" and os.geteuid() == 0
assert not key.parent.exists() and not app.exists()
assert scenario in ("file-key-upgrade", "keychain-refusal", "keychain-repair")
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
    agent, snapshot, before = install(version if scenario == 'keychain-repair' else '1.7.4')
    assert not snapshot['tasks']
    # Recovery must still work with the previously saved password, without entering it again.
    secret = agent.call('credentials.save', credential={'kind': 'archive_password', 'user': 'Mac lab'},
                        password=secrets.token_urlsafe(24))['credential']
    task = agent.call('tasks.save', task={
        'name': 'macOS upgrade', 'backup_type': 'full', 'schedule': {'type': 'manual'},
        'sources': [{'kind': 'folder', 'path': str(src)}], 'filters': {'include': ['*.bin']},
        'destinations': [{'kind': 'local', 'path': str(dest)}],
        'archive': {'format': 'zip', 'encrypt': True, 'password_credential_id': secret['id']},
        'vss': {'enabled': False},
    })['task']
    first = lab['identity'](agent.backup(task['id']))
    # 1.7.4 orders the latest run solely by started_at, stored to the second.
    time.sleep(1.1)
    (src / 'original.bin').write_bytes(sample * 2)
    original = lab['identity'](agent.backup(task['id'], first['run']))
    expected = {first['run']: sample, original['run']: sample * 2}
    archives = list(dest.rglob('*.zip'))
    assert len(archives) == 2
    for archive in archives:
        with zipfile.ZipFile(archive) as contents:
            files = [item for item in contents.infolist() if not item.is_dir()]
            assert files and all(item.flag_bits & 1 for item in files)
    if scenario == 'keychain-repair':
        # A current agent refuses a different ad-hoc build before contacting GitHub.
        # The same session must remain usable, without pending updates or blocked runs.
        refused = agent.call('program.update')
        assert not refused['ok'] and any(s in refused['message'] for s in ('System keychain', 'связке ключей'))
        assert not agent.call('agent.snapshot')['program_update']['installing']
        assert not (key.parent / 'update-pending.json').exists()
    disconnect(agent)
    old_pid = agent_pid()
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
        assert agent_pid() == old_pid and sock.stat().st_ino == old_socket, 'The package stopped the original service'
        verify_recovery(connect('1.7.4'), root / 'after-refusal')
        # A cached key could conceal loss of access. Force the original process to
        # load the item again via launchd, without supplying the password.
        subprocess.run(['/bin/launchctl', 'kickstart', '-k', 'system/org.custos.agent'], check=True)
        verify_recovery(connect('1.7.4'), root / 'after-restart')
        assert agent_pid() != old_pid, 'The original process may still have the key cached'
    elif scenario == 'keychain-repair':
        verify_recovery(install(version), root / 'after-identical-repair')
        assert agent_pid() != old_pid, 'The repair did not replace the running process'
    else:
        verify_recovery(install(version), root / 'after-upgrade')
        # A lower CFBundleVersion can leave the newer app installed. Use CUSTOS's
        # program-only uninstall on the disposable file-key runner. No --all, no
        # export and no test snapshot of the configuration or database.
        subprocess.run([app / 'Contents/Resources/uninstall.sh'], check=True)
        for path in (app, Path('/Library/LaunchDaemons/org.custos.agent.plist'), Path('/var/run/custos.sock')):
            assert not os.path.lexists(path), 'The lab program was not fully removed'
        assert key.is_file() and file_key.is_file()
        assert hashlib.sha256(file_key.read_bytes()).digest() == original_file_key
        assert hashlib.sha256(key.read_bytes()).digest() == before[1]
        verify_recovery(install('1.7.4'), root / 'after-rollback')
