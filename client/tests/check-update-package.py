"""Verify the ZIP that a user of this CI build will upload to Monitor."""
import hashlib
import json
import struct
import sys
import tarfile
import zipfile
from pathlib import Path


def digest(stream):
    sha = hashlib.sha256()
    for block in iter(lambda: stream.read(1024 * 1024), b""):
        sha.update(block)
    return sha.hexdigest()


def check_linux_reader(path):
    # Validate in place: the update script extracts this exact tarball next to the installed agent.
    expected = {"custos-linux-x64.tar.gz": 62, "custos-linux-arm64.tar.gz": 183}[path.name]
    count = 0
    with tarfile.open(path, "r|gz") as archive:
        for member in archive:
            if member.name not in ("./custos-snapshot-parser", "custos-snapshot-parser"):
                continue
            count += 1
            if (not member.isfile() or member.mode != 0o755 or member.uid or member.gid):
                raise ValueError(f"{path}: invalid snapshot reader type, ownership or mode")
            with archive.extractfile(member) as reader:
                header = reader.read(20)
            if (len(header) != 20 or header[:6] != b"\x7fELF\x02\x01"
                    or struct.unpack_from("<H", header, 18)[0] != expected):
                raise ValueError(f"{path}: wrong snapshot reader architecture")
    if count != 1:
        raise ValueError(f"{path}: expected exactly one isolated snapshot reader")


def check(edition, version, path):
    with zipfile.ZipFile(path) as package:
        manifest = json.loads(package.read("manifest.json"))
        wire = None if edition == "standard" else edition
        if (manifest["version"] != version or manifest.get("edition") != wire
                or manifest["min_protocol"] != 1):
            raise ValueError(f"{path}: wrong version, edition or protocol")

        files = {item["path"]: item["sha256"] for item in manifest["files"]}
        if len(files) != len(manifest["files"]) or sorted(package.namelist()) != sorted(["manifest.json", *files]):
            raise ValueError(f"{path}: duplicate, missing or unlisted ZIP entry")
        for name, sha in files.items():
            with package.open(name) as stream:
                if digest(stream) != sha:
                    raise ValueError(f"{path}: wrong digest for {name}")

        if edition in ("standard", "legacy"):
            # A modern runner can hide a dependency on .NET Framework 4's wminet_utils.dll.
            dependencies = json.loads(package.read("CustosService.deps.json"))["libraries"]
            if any(name.startswith("System.Management/") for name in dependencies):
                raise ValueError(f"{path}: the Windows service still requires System.Management")
            # A different installer or ZIP name does not guarantee a different CPU architecture.
            machine = 0x14C if edition == "legacy" else 0x8664
            binaries = ["Custos.exe", "CustosService.exe", "Custos.Updater.exe", "7z.dll"]
            readers = [name for name in files if "custos-snapshot-parser" in name.lower()]
            if readers != (["custos-snapshot-parser.exe"] if edition == "standard" else []):
                raise ValueError(f"{path}: wrong snapshot reader files for {edition}: {readers}")
            for name in binaries + readers:
                with package.open(name) as stream:
                    stream.seek(struct.unpack_from("<I", stream.read(64), 60)[0])
                    signature, arch = struct.unpack("<4sH", stream.read(6))
                    if signature != b"PE\0\0" or arch != machine:
                        raise ValueError(f"{path}: wrong CPU architecture for {name}")
        else:
            # The packaged installers must match the standalone files that passed the install tests.
            installers = {
                "macos": {"Custos.pkg": f"Custos-{version}.pkg"},
                "linux": {f"custos-linux-{arch}.tar.gz": f"custos-linux-{arch}.tar.gz" for arch in ("x64", "arm64")},
            }
            for name, filename in installers[edition].items():
                with (path.parent / filename).open("rb") as installer:
                    if digest(installer) != files[name]:
                        raise ValueError(f"{path}: {name} differs from {filename}")
                if edition == "linux":
                    check_linux_reader(path.parent / filename)
    print(f"{path}: verified {len(files)} files for {edition} {version}")


if __name__ == "__main__":
    check(sys.argv[1], sys.argv[2], Path(sys.argv[3]))
