"""Round-trip the actual runner's published Helper without installing or starting it."""
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile

here = Path(__file__).resolve().parents[1] / 'v2'
build = runpy.run_path(str(here / 'package.py'))
install = build['installer']
binary = Path(sys.argv[1]).resolve(strict=True)
arch = {'x86_64': 'x64', 'aarch64': 'arm64'}[os.uname().machine]
release = '2.0.0'

with tempfile.TemporaryDirectory() as name:
    root = Path(name)
    key = root / 'ephemeral.pem'
    subprocess.run(['/usr/bin/openssl', 'genpkey', '-algorithm', 'Ed25519', '-out', key], check=True)
    assets = root / 'assets'
    pin = build['package'](binary, key, release, assets)
    work = root / 'verify'
    work.mkdir()
    original = Path.cwd()
    try:
        os.chdir(assets)
        archive, _ = install['verified'](work, pin, release, arch, 'offline')
        install['unpack'](work, archive, arch)
    finally:
        os.chdir(original)
    expected = [binary, here.parent / 'systemd' / install['TIMER'], here.parent / 'systemd' / install['SERVICE']]
    for path in expected:
        if install['digest'](work / path.name) != install['digest'](path):
            raise SystemExit('Packaged file mismatch: ' + path.name)
    print(f'CUSTOS Helper signed package verified for linux-{arch}')
