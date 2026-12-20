"""Encrypted full and incremental restore checks for a disposable Linux agent."""
import importlib.util
import os
from pathlib import Path
import secrets
import shutil
import sys
import zipfile


spec = importlib.util.spec_from_file_location("upgrade", Path(__file__).with_name("lab-linux-upgrade.py"))
upgrade = importlib.util.module_from_spec(spec)
spec.loader.exec_module(upgrade)


def restore(agent, archive, run_id, password, target, expected):
    # Select by folder, as on a new machine with no stored task password. Pin the run ID
    # so replacing an archive after selection cannot restore the wrong generation.
    try:
        job = agent.call("restore.start", folder=str(archive.parent), location=str(archive),
                         set_run_id=run_id, password=password, target_folder=str(target))
    except AssertionError as error:
        # Agent.call raises (method, IPC error) for an explicit service refusal.
        detail = error.args[0] if error.args else None
        if (expected != "not_found" or not isinstance(detail, tuple) or len(detail) != 2
                or detail[0] != "restore.start" or not isinstance(detail[1], dict) or detail[1].get("code") != expected):
            raise
        return
    assert expected != "not_found" and job["ok"], "The agent accepted an unavailable set"
    result = agent.wait("restore.status", lambda s: s.get("job_id") == job["job_id"] and not s["running"])
    assert result["result"]["status"] == expected, "Unexpected restore status"


def main(version, directory):
    os.umask(0o077)
    agent = upgrade.Agent(os.environ.get("CUSTOS_SOCKET", "/var/run/custos.sock"), version)
    assert not agent.call("agent.snapshot")["tasks"], "Run only on the clean recovery runner"
    root = Path(directory).resolve(strict=True) / "negative"
    root.mkdir()
    source, copies, rejected = root / "source", root / "copies", root / "rejected"
    for folder in (source, copies, rejected):
        folder.mkdir()
    password = secrets.token_urlsafe(24)
    credential = agent.call("credentials.save", credential={"kind": "archive_password", "user": "Recovery lab"},
                            password=password)["credential"]
    task = agent.call("tasks.save", task={
        "name": "Encrypted recovery", "backup_type": "incremental", "schedule": {"type": "manual"},
        "sources": [{"kind": "folder", "path": str(source)}],
        "destinations": [{"kind": "local", "path": str(copies)}],
        "archive": {"format": "zip", "encrypt": True, "password_credential_id": credential["id"]},
        "vss": {"enabled": False},
    })["task"]

    original = {"base.txt": b"unchanged", "revision.txt": b"first"}
    for name, data in original.items():
        (source / name).write_bytes(data)
    agent.backup(task["id"])
    full, = agent.call("restore.list", folder=str(copies), password=password)["sets"]
    archive = Path(full["location"])
    full_id = full["header"]["run_id"]
    assert full["header"]["backup_type"] == "full"
    with zipfile.ZipFile(archive) as contents:
        assert all(item.flag_bits & 1 for item in contents.infolist() if not item.is_dir())
    for invalid in (None, secrets.token_urlsafe(24)):
        listing = agent.call("restore.list", folder=str(copies), password=invalid)
        assert not listing["sets"] and listing["problems"]
        restore(agent, archive, full_id, invalid, rejected, "not_found")

    current = {**original, "revision.txt": b"second revision"}
    (source / "revision.txt").write_bytes(current["revision.txt"])
    agent.backup(task["id"], full_id)
    listing = agent.call("restore.list", folder=str(copies), password=password)
    assert not listing["problems"] and len(listing["sets"]) == 2
    delta, = [s for s in listing["sets"] if s["header"]["backup_type"] == "incremental"]
    assert delta["header"]["parent_full_run_id"] == full_id
    assert delta["header"]["set_file_count"] == 1, "The unchanged file must come from the full set"
    delta_id = delta["header"]["run_id"]

    # Damage or replace only a disposable copy. The incremental set also has no base in this folder.
    isolated = root / "isolated"
    isolated.mkdir()
    staged = isolated / archive.name
    staged.write_bytes(archive.read_bytes()[:archive.stat().st_size // 2])
    restore(agent, staged, full_id, password, rejected, "not_found")
    shutil.copyfile(delta["location"], staged)
    restore(agent, staged, full_id, password, rejected, "not_found")
    restore(agent, staged, delta_id, password, rejected, "error")
    assert not any(rejected.rglob("*")), "A refused restore left output behind"

    # This mount is deliberately tiny. Never fill a directory on the runner's ordinary disk.
    volume = root.parent / "tiny"
    usage = shutil.disk_usage(volume)
    assert volume.is_mount() and usage.total == 1024 * 1024 and not any(volume.iterdir())
    filler = volume / "filler"
    filler.write_bytes(b"x" * usage.free)
    assert shutil.disk_usage(volume).free == 0
    restore(agent, archive, full_id, password, volume, "error")
    assert [p for p in volume.rglob("*") if p.is_file()] == [filler], "Incomplete files on a full disk"
    filler.unlink()
    restore(agent, archive, full_id, password, volume, "success")
    assert {p.name: p.read_bytes() for p in volume.rglob("*") if p.is_file()} == original
    print("Full volume left no partial files. Retry on the same volume restored the original bytes.")

    for label, file, run_id, expected in (("early", archive, full_id, original),
                                          ("late", Path(delta["location"]), delta_id, current)):
        target = root / label
        target.mkdir()
        restore(agent, file, run_id, password, target, "success")
        files = [p for p in target.rglob("*") if p.is_file()]
        assert len(files) == len(expected) and {p.name: p.read_bytes() for p in files} == expected
    assert {p.name: p.read_bytes() for p in source.iterdir()} == current
    print("Encrypted ZIP: both generations restored, source unchanged. Missing/wrong password, "
          "truncation, replaced set and missing base refused without writing files.")


if __name__ == "__main__":
    main(*sys.argv[1:])
