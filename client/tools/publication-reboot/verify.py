"""Verify the disposable guest's WordPress sets via the agent's local IPC."""
import hashlib
from pathlib import Path
import re
from tempfile import TemporaryDirectory


def receipt(agent, task, dest, run_id, *, expected=True):
    try:
        response = agent.call("linux.application", action="receipt", task_id=task["id"],
                              revision=task["revision"], destination_id=dest["id"], set_run_id=run_id)
    except AssertionError as error:
        # The IPC probe reports service errors as (method, error). A failed transport
        # or an authorization error must never count as a missing receipt.
        detail = error.args[0] if error.args else None
        if (expected or not isinstance(detail, tuple) or len(detail) != 2 or detail[0] != "linux.application"
                or not isinstance(detail[1], dict) or detail[1].get("code") != "not_found"):
            raise
        return None
    assert expected and response["state"] == "receipt"
    digest = response["manifest_sha256"]
    assert re.fullmatch("[0-9a-fA-F]{64}", digest)
    return digest.lower()


def check(agent, task):
    response = agent.call("linux.application", action="check", task_id=task["id"], revision=task["revision"])
    assert response["state"] == "checked"
    status = response["status"]
    assert status["task_id"] == task["id"] and status["task_revision"] == task["revision"]
    assert status["plan_id"] == task["application"]["plan_id"] and status["readiness"] == "ready"
    destinations = {dest["id"] for dest in task["destinations"]}
    assert len(task["destinations"]) == len(destinations) == len(status["destinations"]) == 2
    assert {item["destination_id"] for item in status["destinations"]} == destinations
    return status


def restore(agent, task, dest, run_id, digest, marker):
    # Other runs and incomplete directories may coexist with the selected copy after reboot.
    folder = dest["path"]
    listing = agent.call("restore.application.list", folder=folder)
    selected, = (item for item in listing["sets"] if item["header"]["run_id"] == run_id)
    header = selected["header"]
    assert header["task_id"] == task["id"] and header["application"]["kind"] == "wordpress"
    assert header["application"]["plan_id"] == task["application"]["plan_id"]
    assert Path(selected["location"]).resolve(strict=True).parent == Path(folder)
    with TemporaryDirectory(dir="/tmp", prefix="custos-restore-") as directory:
        job = agent.call("restore.application", folder=folder, location=selected["location"], where=selected["where"],
                         set_run_id=run_id, manifest_sha256=digest, target_folder=directory)
        assert job["ok"] and job["job_id"]
        status = agent.wait("restore.status", lambda s: s.get("job_id") == job["job_id"] and not s["running"])
        result = status["result"]
        assert result["status"] == "success"
        assert result["files_failed"] == result["files_skipped"] == result["warnings"] == 0
        assert result["files_restored"] == header["file_count"] and result["bytes"] == header["set_bytes"]
        root = Path(directory)
        revision, = root.rglob("revision.txt")
        assert revision.resolve(strict=True) == revision and revision.is_file()
        assert revision.read_bytes() == marker.encode()
        # Validate both dumps as data. Never import server grants or execute fixture SQL.
        expected = {"shop": "db/mariadb/shop.sql", None: "db/mariadb/_users.sql"}
        assert {p.relative_to(root).as_posix() for p in root.rglob("*.sql")} == set(expected.values())
        assert len(header["databases"]) == 2
        assert {entry.get("name"): entry["file"] for entry in header["databases"]} == expected
        for entry in header["databases"]:
            assert entry["ok"] and entry["engine"] == "mariadb"
            path = root / entry["file"]
            assert path.resolve(strict=True) == path and path.is_file() and path.stat().st_size == entry["bytes"] > 0
            assert hashlib.sha256(path.read_bytes()).hexdigest() == entry["sha256"].lower()
