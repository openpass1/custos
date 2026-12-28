"""Two boots of a disposable guest. Never import a database dump or use an installed service."""
from contextlib import contextmanager
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import traceback

sys.path.insert(0, "/probe")
from ipc import Agent
from verify import check, receipt, restore

STATE = Path("/state")
DATA = STATE / "agent"
SITE = STATE / "site"
REVISION = SITE / "wp-content/uploads/revision.txt"
RECORD = STATE / "baseline.json"
CACHE = STATE / "cache-test"
PROGRAM = "/opt/custos/custos"
FOLDERS = ["/first/copies", "/second/copies"]


@contextmanager
def service(gate):
    env = dict(os.environ, CUSTOS_DATA_DIR=str(DATA), CUSTOS_SOCKET=str(gate / "ipc.sock"),
               CUSTOS_POWER_GATE=str(gate), DOTNET_PROCESSOR_COUNT="2")
    with subprocess.Popen([PROGRAM, "agent"], env=env, stdout=subprocess.DEVNULL,
                          stderr=subprocess.DEVNULL) as process:
        try:
            until = time.monotonic() + 180
            while process.poll() is None and time.monotonic() < until:
                try:
                    agent = Agent(env["CUSTOS_SOCKET"], "1.99.0", wait_timeout=240)
                    break
                except (FileNotFoundError, ConnectionRefusedError):
                    time.sleep(.1)
            else:
                raise RuntimeError("Service startup")
            yield agent
        finally:
            process.terminate()
            try:
                process.wait(timeout=60)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
                raise


def create(agent, tools):
    assert not agent.call("agent.snapshot")["tasks"]
    for path in FOLDERS:
        Path(path).mkdir()
    REVISION.parent.mkdir(parents=True)
    (SITE / "wp-config.php").write_text(
        "<?php\ndefine('DB_HOST', '127.0.0.1:3411');\ndefine('DB_NAME', 'shop');\n")
    template = agent.call("tasks.save", task={
        "name": "DB", "enabled": False, "schedule": {"type": "manual"},
        "db_servers": [{"engine": "mariadb", "port": 3411, "bin_dir": str(tools)}],
        "destinations": [{"kind": "local", "path": path} for path in FOLDERS],
    })["task"]
    request = dict(action="plan", task_id=template["id"], revision=template["revision"],
                   kind="wordpress", root=str(SITE), name="Site")
    preview = agent.call("linux.application", **request)
    assert preview["state"] == "preview"
    saved = agent.call("linux.application", **request, accept=preview["plan_id"])
    assert saved["state"] == "saved"
    task = saved["task"]
    assert [d["path"] for d in task["destinations"]] == FOLDERS
    return task


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def intact(folder, record):
    # A durable manifest does not by itself prove that the rest of the set survived.
    if (folder / "custos-unfinished.json").exists():
        return False
    for item in record["files"] + record["databases"]:
        name = item.get("physical_path") or item.get("path") or item["file"]
        path = folder / name
        assert path.resolve() == path and path.is_relative_to(folder)
        if item.get("directory"):
            if not path.is_dir():
                return False
        elif (not path.is_file() or path.stat().st_size != item.get("size", item.get("bytes"))
              or sha(path) != item["sha256"].lower()):
            return False
    return True


def manifest(dest, run_id):
    found = []
    for path in Path(dest["path"]).glob("*/custos-set.json"):
        if path.parent.name.endswith(".partial"):
            continue
        record = json.loads(path.read_bytes())
        if record["run_id"] == run_id:
            assert record["set_name"] == path.parent.name
            found.append(sha(path) if intact(path.parent, record) else "incomplete")
    assert len(found) <= 1
    return found[0] if found else "-"


def vault():
    path, = (DATA / "config/applications").glob("*.bin")
    return sha(path)


def history(task, run_id, *, restarted):
    uri = (DATA / "db/custos.db").as_uri() + "?mode=ro"
    with sqlite3.connect(uri, uri=True) as db:
        row, = db.execute("SELECT started_at, finished_at, status, application_receipts FROM runs "
                          "WHERE task_id=? AND run_id=?", (task["id"], run_id))
        assert row[1:] == ((row[0], "aborted", None) if restarted else (None, None, None))
        assert not db.execute("SELECT 1 FROM set_checks WHERE run_id=?", (run_id,)).fetchone()
        return row[0]


def successful(agent, task, previous=None):
    snapshot = agent.backup(task["id"], previous)
    state, = (s for s in snapshot["states"] if s["task_id"] == task["id"])
    run = state["last_run"]["run_id"]
    status = check(agent, task)
    assert status["last_attempt"]["status"] == "success" and status["last_attempt"]["run_id"] == run
    assert all(s["state"] == "verified" and s["run_id"] == s["verified_run_id"] == run
               for s in status["destinations"])
    digests = []
    for dest in task["destinations"]:
        digest = receipt(agent, task, dest, run)
        assert digest == manifest(dest, run)
        digests.append(digest)
    return {"run": run, "digests": digests}


def before(agent, gate, point, prior, tools):
    task = create(agent, tools)
    REVISION.write_text("old")
    old = successful(agent, task) if prior else None
    RECORD.write_text(json.dumps({"task": task, "old": old}))
    CACHE.write_bytes(b"0")
    REVISION.write_text("interrupted")
    os.sync()  # Persist only the baseline. No flush from the test after arming.
    time.sleep(1.2)
    (gate / point).touch()
    assert agent.call("tasks.run", task_id=task["id"])["ok"]
    cut = gate / "cut"
    until = time.monotonic() + 240
    while time.monotonic() < until:
        if cut.exists() and len(cut.read_text()) == 36:
            break
        time.sleep(.03)
    else:
        raise TimeoutError("Publication checkpoint")
    run = cut.read_text()
    assert re.fullmatch(r"[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}", run)
    digests = [manifest(d, run) for d in task["destinations"]]
    assert digests[0] != "-" and (digests[1] == "-") == (point == "first") and "incomplete" not in digests
    proof = ":".join([run, vault(), *digests])
    # An independent dirty page gives a visible example of loss on this particular boot.
    with CACHE.open("r+b") as test:
        test.write(b"1")
    print("\nCUSTOS POWER CUT", proof, flush=True)
    time.sleep(120)
    raise TimeoutError("The host did not stop the VM")


def after(gate, point, prior, proof):
    saved = json.loads(RECORD.read_text())
    task, old = saved["task"], saved["old"]
    assert bool(old) == prior
    run, frozen_vault, *digests = proof.split(":")
    assert len(digests) == 2 and (digests[1] == "-") == (point == "first")
    started = history(task, run, restarted=False)
    cache = {b"0": "lost", b"1": "kept"}[CACHE.read_bytes()]
    pinned = point == "vault" and vault() == frozen_vault
    present = [manifest(d, run) for d in task["destinations"]]
    for value, expected in zip(present, digests, strict=True):
        assert value == "-" if expected == "-" else value in ("-", "incomplete", expected)
    copies = []
    with service(gate) as agent:
        # The initial hello can precede recovery. A normal request waits for AgentService.Ready.
        snapshot = agent.call("agent.snapshot")
        state, = (s for s in snapshot["states"] if s["task_id"] == task["id"])
        assert state["last_run"]["run_id"] == run and state["last_run"]["status"] == "aborted"
        assert started == history(task, run, restarted=True)
        report = check(agent, task)
        attempt = report["last_attempt"]
        assert attempt["run_id"] == run and attempt["status"] == "aborted"
        assert datetime.fromisoformat(attempt["started_at"]) == datetime.fromisoformat(started)
        for i, dest in enumerate(task["destinations"]):
            state, = (d for d in report["destinations"] if d["destination_id"] == dest["id"])
            if old:
                assert receipt(agent, task, dest, old["run"]) == old["digests"][i]
                copies.append((dest, old["run"], old["digests"][i], "old"))
            current = receipt(agent, task, dest, run, expected=pinned)
            if pinned:
                assert current == digests[i] and state["run_id"] == state["verified_run_id"] == run
                if present[i] in ("-", "incomplete"):
                    assert state["state"] in ("missing", "incomplete")
                else:
                    assert state["state"] == "verified"
                    copies.append((dest, run, current, "interrupted"))
            elif old:
                assert state["state"] == "verified" and state["run_id"] == state["verified_run_id"] == old["run"]
            else:
                assert state["state"] == "unknown" and not state.get("verified_run_id") and not state.get("run_id")

        REVISION.write_text("retry")
        time.sleep(1.2)
        retry = successful(agent, task, run)
        assert retry["run"] != run and (not old or retry["run"] != old["run"])
        for dest, digest in zip(task["destinations"], digests, strict=True):
            assert receipt(agent, task, dest, run, expected=pinned) == (digest if pinned else None)
        for dest, digest in zip(task["destinations"], retry["digests"], strict=True):
            copies.append((dest, retry["run"], digest, "retry"))
        SITE.rename(STATE / "offline")
        for dest, copy_id, digest, marker in copies:
            assert receipt(agent, task, dest, copy_id) == digest
            restore(agent, task, dest, copy_id, digest, marker)
    sets = "".join("1" if len(d) == 64 else "0" for d in present)
    print(f"\nCUSTOS POWER PASS cache={cache} vault={'new' if pinned else 'old'} sets={sets} restores={len(copies)}",
          flush=True)


def main(phase, point, baseline, proof=None):
    assert os.geteuid() == 20000 and [name for _, name in socket.if_nameindex()] == ["lo"]
    assert point in ("first", "both", "vault") and baseline in ("prior", "fresh")
    assert (phase == "before" and not proof) or (phase == "after" and proof)
    os.umask(0o077)
    # Same synthetic MariaDB tools on each boot. No database service, import or application execution.
    tools = STATE / "tools"
    if phase == "before":
        tools.mkdir()
    for name, reply in (("mariadb", "11.4-MariaDB\\tNULL\\t3411\\t0\\nshop\\nmail\\nother\\n"),
                        ("mariadb-dump", "SELECT 1;\\n-- Dump completed on 2026-11-01 10:00:00\\n")):
        path = tools / name
        script = f"#!/bin/sh\nprintf '{reply}'\n"
        if phase == "before":
            path.write_text(script)
            path.chmod(0o700)
        assert path.resolve(strict=True) == path and path.read_text() == script
    with tempfile.TemporaryDirectory() as directory:
        gate = Path(directory)
        if phase == "before":
            with service(gate) as agent:
                before(agent, gate, point, baseline == "prior", tools)
        else:
            after(gate, point, baseline == "prior", proof)


if __name__ == "__main__":
    try:
        main(*sys.argv[1:])
    except Exception as exc:
        for frame in reversed(traceback.extract_tb(exc.__traceback__)):
            if Path(frame.filename).name in ("probe.py", "verify.py", "ipc.py"):
                print("\nCUSTOS POWER FAILED", Path(frame.filename).stem.upper(), frame.lineno, flush=True)
                break
        raise SystemExit(1) from None
