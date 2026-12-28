"""Install lab probe. Talk to the same Linux service as Desktop via its local IPC."""
import hashlib
import json
import os
from pathlib import Path
import socket
import struct
import sys
import time


class Agent:
    def __init__(self, path, version, *, wait_timeout=90):
        self.wait_timeout = wait_timeout
        self.socket = socket.socket(socket.AF_UNIX)
        self.socket.settimeout(30)
        self.socket.connect(path)
        self.reader = self.socket.makefile("rb")
        self.sequence = 0
        hello = self.call("hello", protocol=1, client_version=version)
        assert hello["service_version"] == version and hello["is_admin"], "Wrong service version or user"

    def call(self, method, **data):
        self.sequence += 1
        frame = json.dumps(dict(kind="request", id=self.sequence, method=method, data=data)).encode()
        self.socket.sendall(struct.pack("<I", len(frame)) + frame)
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            length, = struct.unpack("<I", self.reader.read(4))
            assert 0 < length <= 16 * 1024 * 1024
            response = json.loads(self.reader.read(length))
            if response["kind"] == "event":
                continue
            assert response["kind"] == "response" and response["id"] == self.sequence
            assert not response.get("error"), (method, response.get("error"))
            return response["data"]
        raise TimeoutError(method)

    def wait(self, method, done):
        deadline = time.monotonic() + self.wait_timeout
        while time.monotonic() < deadline:
            result = self.call(method)
            if done(result):
                return result
            time.sleep(0.25)
        raise TimeoutError(method)

    def backup(self, task_id, previous=None):
        def finished(snapshot):
            for state in snapshot["states"]:
                last = state.get("last_run", {})
                if state["task_id"] == task_id and last.get("status") and last["run_id"] != previous:
                    assert last["status"] == "success", last.get("error_message")
                    return True
            return False

        assert self.call("tasks.run", task_id=task_id)["ok"]
        return self.wait("agent.snapshot", finished)


# The clean runner receives the two synthetic ZIPs only. It has neither the
# original state database nor the source directory and cannot use either.
def files(revision):
    return {"a.txt": bytes(range(256)) * revision, "Отчёт.txt": f"Revision {revision}\n".encode()}


def restore(agent, target, source, copy, revision):
    target.mkdir(mode=0o700)
    job = agent.call("restore.start", **source, location=copy["location"], where=copy["where"],
                     set_run_id=copy["header"]["run_id"], target_folder=str(target))
    assert job["ok"]
    status = agent.wait("restore.status", lambda s: not s["running"] and s.get("result"))
    assert status["result"]["status"] == "success", status["result"]
    actual = [p for p in target.rglob("*") if p.is_file()]
    assert len(actual) == 2 and {p.name: p.read_bytes() for p in actual} == files(revision)


def identity(snapshot):
    task, = snapshot["tasks"]
    state, = snapshot["states"]
    assert state["task_id"] == task["id"]
    fields = ("id", "revision", "name", "enabled", "schedule", "filters", "sources", "destinations")
    return dict(task={key: task[key] for key in fields}, run=state["last_run"]["run_id"])


def keys():
    config = Path(os.environ.get("CUSTOS_DATA_DIR", "/var/lib/custos")) / "config"
    return {name: hashlib.sha256((config / name).read_bytes()).hexdigest()
            for name in ("agent.key", "credentials.key")}


def main(phase, version, directory):
    os.umask(0o077)
    root = Path(directory).resolve(strict=True)
    src, dest = root / "source", root / "copies"
    state = root / "before.json"
    agent = Agent(os.environ.get("CUSTOS_SOCKET", "/var/run/custos.sock"), version)
    snapshot = agent.call("agent.snapshot")
    if phase == "prepare":
        assert not snapshot["tasks"], "This probe needs a fresh test installation"
        src.mkdir()
        dest.mkdir()
        for name, data in files(1).items():
            (src / name).write_bytes(data)
        (src / "excluded.csv").write_text("outside the mask")
        task = agent.call("tasks.save", task={
            "name": "Upgrade lab", "backup_type": "full", "schedule": {"type": "manual"},
            "sources": [{"kind": "folder", "path": str(src)}], "filters": {"include": ["*.txt"]},
            "destinations": [{"kind": "local", "path": str(dest)}],
            "archive": {"format": "zip"}, "vss": {"enabled": False},
        })["task"]
        original = identity(agent.backup(task["id"]))
        state.write_text(json.dumps({"identity": original, "keys": keys()}))
        assert len(list(dest.rglob("*.zip"))) == 1
        print("Created the original filtered ZIP on", version)
        return
    if phase in ("upgrade", "rollback"):
        saved = json.loads(state.read_text())
        original = identity(snapshot)
        assert original == saved["identity"], "Task, destinations or last run changed during upgrade"
        assert keys() == saved["keys"], "Local keys changed during upgrade"
        task_id = original["task"]["id"]
        if phase == "rollback":
            found = agent.call("restore.list", task_id=task_id)
            assert not found["problems"]
            copy, = found["sets"]
            assert copy["header"]["run_id"] == original["run"]
            restore(agent, root / "after-rollback", {"task_id": task_id}, copy, 1)
            print("Original service restored the first copy after automatic rollback")
            return
        for name, data in files(2).items():
            (src / name).write_bytes(data)
        agent.backup(task_id, original["run"])
        source = {"task_id": task_id}
    elif phase == "clean":
        assert not snapshot["tasks"] and not src.exists()
        source = {"folder": str(dest)}
    else:
        raise ValueError(phase)
    found = agent.call("restore.list", **source)
    assert not found["problems"] and len(found["sets"]) == 2, found.get("problems")
    # Only the second backup is larger. Do not rely on clock precision or listing order.
    early, late = sorted(found["sets"], key=lambda s: s["header"]["set_bytes"])
    assert all(s["storage"] == "zip" for s in (early, late))
    if phase == "upgrade":
        assert early["header"]["run_id"] == original["run"]
    restore(agent, root / "early", source, early, 1)
    restore(agent, root / "late", source, late, 2)
    if phase == "upgrade":
        assert all((src / name).read_bytes() == data for name, data in files(2).items())
        assert (src / "excluded.csv").read_text() == "outside the mask"
    print(f"{phase} on {version}: both ZIPs restored byte for byte, CSV excluded")


if __name__ == "__main__":
    main(*sys.argv[1:])
