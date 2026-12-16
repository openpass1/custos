"""Pack one self-contained Linux Helper. Never print or bundle the signing key."""
import argparse
import hashlib
from pathlib import Path
import runpy
import subprocess
import tarfile
import tempfile

HERE = Path(__file__).resolve().parent
installer = runpy.run_path(str(HERE / 'install.py'))


def package(binary, key, release, output):
    installer['version'](release)
    with binary.open('rb') as src:
        arch = installer['architecture'](src.read(20))
    prefix = f'custos-helper-{release}-linux-{arch}'
    output.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output) as temp:
        work = Path(temp)
        archive, meta, pub, sig = (work / (prefix + ext) for ext in ('.tar', '.meta', '.pub', '.sig'))
        with tarfile.open(archive, 'x:', format=tarfile.USTAR_FORMAT) as tar:
            for name, limit in installer['FILES'].items():
                is_binary = name == installer['BIN']
                path = binary if is_binary else HERE.parent / 'systemd' / name
                entry = tarfile.TarInfo(name)
                entry.mode = 0o755 if is_binary else 0o644
                entry.size = path.stat().st_size
                if path.is_symlink() or not path.is_file() or not 0 < entry.size <= limit:
                    raise SystemExit('Not a valid package input: ' + name)
                with path.open('rb') as src:
                    tar.addfile(entry, src)
        size = archive.stat().st_size
        checksum = installer['digest'](archive)
        meta.write_bytes(f'CUSTOS-HELPER-SNAPSHOT-V2\n{release}\n{arch}\n{size}\n{checksum}\n'.encode())
        subprocess.run(['/usr/bin/openssl', 'pkey', '-in', key, '-pubout', '-outform', 'DER', '-out', pub], check=True)
        if pub.stat().st_size != 44 or not pub.read_bytes().startswith(bytes.fromhex('302a300506032b6570032100')):
            raise SystemExit('An Ed25519 signing key is required')
        subprocess.run(['/usr/bin/openssl', 'pkeyutl', '-sign', '-inkey', key, '-rawin',
                        '-in', meta, '-out', sig], check=True)
        fingerprint = hashlib.sha256(pub.read_bytes()).hexdigest()
        for asset in (archive, meta, pub, sig):
            if (output / asset.name).exists():
                raise SystemExit('Refusing to overwrite an existing release')
        for asset in (archive, meta, pub, sig):
            asset.replace(output / asset.name)
        return fingerprint


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('binary', type=Path)
    parser.add_argument('key', type=Path)
    parser.add_argument('version')
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    print(package(args.binary, args.key, args.version, args.output))
