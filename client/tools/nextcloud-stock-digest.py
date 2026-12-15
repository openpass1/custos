"""Reproduce the stock Nextcloud code digests from a trusted unpacked release.

For maintainers only. Never run this script from an application profile.
"""
import hashlib
import os
from pathlib import Path
import stat
import sys


def stock_digest(folder):
    digest = hashlib.sha256()

    def visit(directory):
        for item in sorted(directory.iterdir(), key=lambda p: p.name.encode("utf-16-be")):
            mode = item.lstat().st_mode
            digest.update(item.relative_to(folder).as_posix().encode() + b"\0")
            if stat.S_ISDIR(mode):
                digest.update(b"D")
                visit(item)
            elif stat.S_ISREG(mode):
                with item.open("rb") as stream:
                    digest.update(b"F" + hashlib.file_digest(stream, "sha256").digest())
            elif stat.S_ISLNK(mode):
                digest.update(b"L" + os.readlink(item).encode() + b"\0")
            else:
                raise ValueError(item)

    visit(folder)
    return digest.hexdigest().upper()


if __name__ == "__main__":
    root = Path(sys.argv[1])
    for name in ("version.php", "occ"):
        print(name, hashlib.sha256((root / name).read_bytes()).hexdigest().upper())
    print("apps", stock_digest(root / "apps"))
