"""Drive the packaged Linux agent in one source and two fresh offline targets, never a developer's existing service."""
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import subprocess
import sys
import time

# Only read-only fixture modules are mounted here.
sys.path.insert(0, "/probe")
from apps import LAB, RECEIPTS, initialize, serve, sql
from ipc import Agent
from revisions import check_files, prepare, verify


CUSTOS = "/opt/custos/custos"
APPS = (("wordpress", "shop", ["site"]), ("dovecot", "mail", ["config", "mail"]))


def check_package(arch):
    machine = {"x64": 62, "arm64": 183}[arch]
    for name in ("custos", "7z.so", "libe_sqlite3.so"):
        with Path(CUSTOS).with_name(name).open("rb") as binary:
            header = binary.read(20)
        if (len(header) != 20 or header[:6] != b"\x7fELF\x02\x01"
                or int.from_bytes(header[18:20], "little") != machine):
            raise RuntimeError(f"Expected Linux {arch} binary: {name}")


@contextmanager
def service(version, phase):
    source = os.environ.get("LAB_SOURCE", "x64")
    target = os.environ.get("LAB_TARGET", "x64")
    assert (source, target) in (("x64", "x64"), ("arm64", "arm64"), ("x64", "arm64"))
    assert os.uname().machine == {"x64": "x86_64", "arm64": "aarch64"}[source]
    arch = source if phase == "backup" else target
    check_package(arch)
    emulated = arch != source
    prefix = ["/usr/local/bin/qemu-aarch64", "-cpu", "cortex-a72"] if emulated else []
    command = [*prefix, CUSTOS]
    env = dict(os.environ, CUSTOS_DATA_DIR="/tmp/agent", CUSTOS_SOCKET="/tmp/agent.sock")
    path = env["CUSTOS_SOCKET"]
    assert subprocess.check_output([*command, "version"], text=True, timeout=60).strip() == version
    with subprocess.Popen([*command, "agent"], env=env, stdout=subprocess.DEVNULL) as process:
        try:
            for _ in range(1200 if emulated else 150):
                if process.poll() is not None:
                    raise RuntimeError("The packaged agent exited during startup")
                try:
                    # Allow a slower WordPress extraction in QEMU, keeping per-request IPC timeouts.
                    agent = Agent(path, version, wait_timeout=300 if emulated else 90)
                    break
                except (FileNotFoundError, ConnectionRefusedError):
                    time.sleep(.1)
            else:
                raise TimeoutError("Agent IPC")
            assert os.path.samefile(f"/proc/{process.pid}/exe", command[0])
            assert_empty(agent)
            print("PASS", phase, "agent", arch, "under QEMU" if emulated else "native", "on", source, flush=True)
            yield agent
        finally:
            process.terminate()
            process.wait(timeout=55)


def assert_empty(agent):
    snapshot = agent.call("agent.snapshot")
    assert not snapshot["tasks"] and not snapshot["credentials"]


def files():
    return {str(p.relative_to(LAB)): hashlib.sha256(p.read_bytes()).hexdigest()
            for _, _, trees in APPS for tree in trees for p in (LAB / tree).rglob("*") if p.is_file()}


def fingerprint(token):
    # Verify the same published WordPress record and SQL mailbox identity before and after the transfer.
    page = int((RECEIPTS / "page").read_text())
    query = f"""
        SELECT post_content FROM shop.wp_posts WHERE ID={page} AND post_type='page' AND post_status='publish';
        SELECT password FROM mail.users WHERE username='reader';
    """
    rows = subprocess.check_output(["mariadb", "--no-defaults", "--protocol=SOCKET", "--skip-column-names",
                                    "--socket=/tmp/fixture/db.sock", "--user=lab"], input=query.encode())
    token = token.encode()
    assert b"page-" + token in rows and b"{PLAIN}" + token in rows, "Missing database marker"
    return {"files": files(), "records": hashlib.sha256(rows).hexdigest()}


def approve(agent):
    tasks = {}
    account = agent.call("credentials.save", credential={"kind": "db", "user": "copier"},
                         password="backup-fixture")["credential"]["id"]
    for kind, database, trees in APPS:
        destination = Path("/sets") / kind
        destination.mkdir()
        preset = agent.call("linux.application-preset", action="add", spec={
            "name": database, "engine": "mariadb", "host": "127.0.0.1", "port": 14306,
            "database": database, "folders": [str(destination)], "account_id": account, "bin_dir": "/usr/bin",
        })
        assert preset["ok"], (kind, preset.get("code"))
        template, = preset["presets"]
        request = dict(action="plan", kind=kind, root=str(LAB / trees[0]), name=kind,
                       preset=True, task_id=template["id"], revision=template["revision"])
        plan = agent.call("linux.application", **request)
        assert plan["state"] == "preview"
        assert [d["path"] for d in plan["task"]["destinations"]] == [str(destination)]
        assert plan["task"]["db_servers"][0]["include"] == [database]
        approved = agent.call("linux.application", **request, accept=plan["plan_id"])
        assert approved["state"] == "saved" and approved["plan_id"] == plan["plan_id"]
        task = approved["task"]
        target, = task["destinations"]
        tasks[kind] = {"task_id": task["id"], "revision": task["revision"], "plan_id": plan["plan_id"],
                       "destination_id": target["id"]}
    return tasks


def receipt(agent, task, run_id):
    response = agent.call("linux.application", action="receipt", task_id=task["task_id"],
                          revision=task["revision"], destination_id=task["destination_id"], set_run_id=run_id)
    assert response["state"] == "receipt" and re.fullmatch("[0-9a-fA-F]{64}", response["manifest_sha256"])
    return response["manifest_sha256"]


def backup(agent, task, prior):
    snapshot = agent.backup(task["task_id"], prior["run_id"] if prior else None)
    state, = (s for s in snapshot["states"] if s["task_id"] == task["task_id"])
    run = state["last_run"]
    destination, = run["destinations"]
    assert destination["destination_id"] == task["destination_id"] and destination["status"] == "success"
    check = agent.call("linux.application", action="check", task_id=task["task_id"], revision=task["revision"])
    assert check["state"] == "checked"
    status = check["status"]
    assert status["readiness"] == "ready" and status["plan_id"] == task["plan_id"]
    assert status["last_attempt"] == {key: run[key] for key in ("run_id", "started_at", "status")}
    verified, = status["destinations"]
    assert verified["destination_id"] == task["destination_id"] and verified["state"] == "verified"
    assert verified["run_id"] == verified["verified_run_id"] == run["run_id"]
    digest = receipt(agent, task, run["run_id"])
    if prior:
        assert prior["started_at"] < run["started_at"] and prior["set_name"] != destination["set_name"]
        assert prior["manifest_sha256"] != digest
        assert receipt(agent, task, prior["run_id"]) == prior["manifest_sha256"]
    return {**task, "run_id": run["run_id"], "set_name": destination["set_name"],
            "started_at": run["started_at"], "manifest_sha256": digest}


def take_both_dates(agent):
    previous = None
    for date in (1, 2):
        token = secrets.token_hex(16)
        prepare(token, previous["token"] if previous else None)
        before = fingerprint(token)
        if previous is None:
            tasks = approve(agent)
        else:
            assert previous["fingerprint"]["records"] != before["records"]
            assert previous["fingerprint"]["files"] != before["files"]
        records = {kind: backup(agent, task, previous["sets"][kind] if previous else None)
                   for kind, task in tasks.items()}
        assert before == fingerprint(token), "Source files or database records changed during backup"
        previous = {"token": token, "fingerprint": before, "sets": records}
        # Only the source agent issues receipts. Keep them separate from the backup volume.
        (RECEIPTS / str(date)).write_text(json.dumps(previous))
        print("PASS captured and verified both applications for date", date, flush=True)


def recover(agent, request, *, cancel=False):
    job = agent.call("restore.application", **request)
    assert job["ok"] and job["job_id"]
    if cancel:
        assert agent.call("restore.stop", job_id=job["job_id"])["ok"], "Could not cancel the selected restore"
    status = agent.wait("restore.status", lambda s: s.get("job_id") == job["job_id"] and not s["running"])
    return status["result"]


def refuse(agent, request, reason):
    result = recover(agent, request)
    assert result["status"] == "error" and reason in result["error_message"]
    assert result["files_restored"] == result["bytes"] == 0


def damaged_mail_copy(agent, request):
    # Alter one byte in a disposable copy. The two original dates and receipts stay mounted read-only.
    folder = LAB / "damaged"
    stored = Path(request["location"])
    assert stored.resolve(strict=True).parent == Path(request["folder"])
    copy = shutil.copytree(stored, folder / stored.name, symlinks=True)
    dump = copy / "db/mariadb/mail.sql"
    assert dump.resolve(strict=True) == dump
    with dump.open("r+b") as output:
        first, = output.read(1)
        output.seek(0)
        output.write(bytes([first ^ 1]))
    listing = agent.call("restore.application.list", folder=str(folder))
    damaged, = listing["sets"]
    assert not listing["problems"] and damaged["header"]["run_id"] == request["set_run_id"]
    control = LAB / "mail-control"
    control.mkdir(mode=0o700)
    probe = dict(request, folder=str(folder), location=damaged["location"], where=damaged["where"],
                 target_folder=str(control))
    refuse(agent, probe, "SHA-256")
    assert not any(control.iterdir())
    # Keep the location and receipt identical to distinguish corruption from a relocation error.
    with dump.open("r+b") as output:
        output.write(bytes([first]))
    result = recover(agent, probe)
    assert result["status"] == "success" and result["files_restored"] == damaged["header"]["file_count"]
    assert (control / "db/mariadb/mail.sql").read_bytes() == dump.read_bytes()
    print("PASS modified SQL dump refused, same copy recovered after repairing one byte", flush=True)


def recover_set(agent, kind, expected, other, target):
    folder = "/sets/" + kind
    listing = agent.call("restore.application.list", folder=folder)
    assert not listing["problems"] and len(listing["sets"]) == 2
    copies = {item["header"]["run_id"]: item for item in listing["sets"]}
    assert len(copies) == 2 and copies.keys() == {expected["run_id"], other["run_id"]}
    selected = copies[expected["run_id"]]
    header = selected["header"]
    for field in ("task_id", "run_id", "set_name", "started_at"):
        assert header[field] == expected[field], (kind, field)
    assert header["application"]["kind"] == kind and header["application"]["plan_id"] == expected["plan_id"]
    request = dict(folder=folder, location=selected["location"], where=selected["where"], target_folder=str(target))

    # A run ID from the other date must never select this folder, even with its own valid receipt.
    try:
        agent.call("restore.application", **request, set_run_id=other["run_id"], manifest_sha256=other["manifest_sha256"])
    except AssertionError as error:
        detail = error.args[0] if error.args else None
        if (not isinstance(detail, tuple) or len(detail) != 2 or detail[0] != "restore.application"
                or not isinstance(detail[1], dict) or detail[1].get("code") != "not_found"):
            raise
    else:
        raise AssertionError("Mismatched run ID accepted")
    assert not any(target.iterdir())

    request.update(set_run_id=expected["run_id"], manifest_sha256=expected["manifest_sha256"])
    refuse(agent, dict(request, manifest_sha256=other["manifest_sha256"]), "SHA-256")
    assert not any(target.iterdir())

    occupied = LAB / ("occupied-" + kind)
    occupied.mkdir(mode=0o700)
    sentinel = occupied / ("site" if kind == "wordpress" else "mail")
    sentinel.write_bytes(b"keep")
    refuse(agent, dict(request, target_folder=str(occupied)), "0700")
    assert list(occupied.iterdir()) == [sentinel] and sentinel.read_bytes() == b"keep"
    if kind == "dovecot":
        damaged_mail_copy(agent, request)
    else:
        # Stop the large WordPress restore by its exact job ID. Leave its work directory alone.
        interrupted = LAB / "cancelled"
        interrupted.mkdir(mode=0o700)
        assert recover(agent, dict(request, target_folder=str(interrupted)), cancel=True)["status"] == "aborted"
        print("PASS cancelled WordPress restore by job ID", flush=True)
    assert not any(target.iterdir())
    result = recover(agent, request)
    assert result["status"] == "success" and result["files_failed"] == result["files_skipped"] == result["warnings"] == 0
    assert result["files_restored"] == header["file_count"] and result["bytes"] == header["set_bytes"]
    print("PASS wrong ID, swapped receipt and occupied target rejected, correct receipt restored", kind, flush=True)
    return header


def import_database(header, database, target):
    # Bind the two file names to their roles. The database name comes from the lab, not from the set.
    expected = {database: f"db/mariadb/{database}.sql", None: "db/mariadb/_users.sql"}
    assert len(header["databases"]) == len(expected)
    assert {d.get("name"): d["file"] for d in header["databases"]} == expected
    for entry in header["databases"]:
        path = target / entry["file"]
        assert entry["engine"] == "mariadb" and entry["ok"] and path.resolve(strict=True) == path
        assert path.stat().st_size == entry["bytes"] > 0
        assert hashlib.sha256(path.read_bytes()).hexdigest() == entry["sha256"].lower()
    # Only the application dump may be imported. Never execute server accounts or grants.
    with (target / expected[database]).open("rb") as stream:
        subprocess.run(["mariadb", "--no-defaults", "--protocol=SOCKET", "--binary-mode", "--local-infile=0",
                        "--socket=/tmp/fixture/db.sock", "--user=loader", database],
                       stdin=stream, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True)


def restore(agent, date):
    expected = json.loads((RECEIPTS / date).read_text())
    other = json.loads((RECEIPTS / ("2" if date == "1" else "1")).read_text())
    for kind, database, trees in APPS:
        target = LAB / ("recovered-" + kind)
        target.mkdir(mode=0o700)
        header = recover_set(agent, kind, expected["sets"][kind], other["sets"][kind], target)
        check_files(target)
        for tree in trees:
            (target / tree).rename(LAB / tree)
        import_database(header, database, target)
    assert_empty(agent)
    token = expected["token"]
    assert fingerprint(token) == expected["fingerprint"], "Application data mismatch"
    print("PASS both SQL dumps checked per application, all files and control records match date", date, flush=True)
    verify(token)


def main(phase, version, date=None):
    assert os.geteuid() and [name for _, name in socket.if_nameindex()] == ["lo"]
    assert (phase == "backup" and date is None) or (phase == "restore" and date in ("1", "2"))
    os.umask(0o077)
    LAB.mkdir()
    initialize()
    with serve(["mariadbd", "--no-defaults", "--datadir=/tmp/fixture/db", "--socket=/tmp/fixture/db.sock",
                "--user=lab", "--port=14306", "--bind-address=127.0.0.1", "--pid-file=/tmp/fixture/db.pid",
                "--skip-name-resolve", "--innodb-buffer-pool-size=32M", "--log-error=/tmp/fixture/db.log"], 14306):
        sql("""
        CREATE DATABASE shop CHARACTER SET utf8mb4;
        CREATE DATABASE mail;
        CREATE USER 'wp'@'127.0.0.1' IDENTIFIED BY 'wp-fixture';
        CREATE USER 'mailbox'@'127.0.0.1' IDENTIFIED BY 'mail-fixture';
        GRANT ALL ON shop.* TO 'wp'@'127.0.0.1';
        GRANT SELECT ON mail.* TO 'mailbox'@'127.0.0.1';
        """)
        if phase == "backup":
            with service(version, phase) as agent:
                take_both_dates(agent)
        else:
            assert not files() and not Path("/wordpress.tar.gz").exists()
            sql("""
            CREATE USER 'loader'@'localhost';
            GRANT ALL ON shop.* TO 'loader'@'localhost';
            GRANT ALL ON mail.* TO 'loader'@'localhost';
            """)
            with service(version, phase) as agent:
                restore(agent, date)


if __name__ == "__main__":
    main(*sys.argv[1:])
