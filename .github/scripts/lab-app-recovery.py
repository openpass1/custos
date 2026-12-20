"""Drive the packaged Linux agent in two offline containers, never a developer's existing service."""
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import time

# Only the two read-only fixture modules are mounted here.
sys.path.insert(0, "/probe")
from apps import LAB, RECEIPTS, exercise, initialize, seed, serve, sql
from ipc import Agent


CUSTOS = "/opt/custos/custos"
APPS = (("wordpress", "shop", ["site"]), ("dovecot", "mail", ["config", "mail"]))


@contextmanager
def service(version):
    env = dict(os.environ, CUSTOS_DATA_DIR="/tmp/agent", CUSTOS_SOCKET="/tmp/agent.sock")
    path = env["CUSTOS_SOCKET"]
    assert subprocess.check_output([CUSTOS, "version"], text=True).strip() == version
    with subprocess.Popen([CUSTOS, "agent"], env=env, stdout=subprocess.DEVNULL) as process:
        try:
            for _ in range(150):
                if process.poll() is not None:
                    raise RuntimeError("The packaged agent exited during startup")
                try:
                    agent = Agent(path, version)
                    break
                except (FileNotFoundError, ConnectionRefusedError):
                    time.sleep(.1)
            else:
                raise TimeoutError("Agent IPC")
            assert not agent.call("agent.snapshot")["tasks"]
            yield agent
        finally:
            process.terminate()
            process.wait(timeout=55)


def files():
    return {str(p.relative_to(LAB)): hashlib.sha256(p.read_bytes()).hexdigest()
            for _, _, trees in APPS for tree in trees for p in (LAB / tree).rglob("*") if p.is_file()}


def fingerprint():
    # Verify the same published WordPress record and SQL mailbox identity before and after the transfer.
    page = int((RECEIPTS / "page").read_text())
    query = f"""
        SELECT post_content FROM shop.wp_posts WHERE ID={page} AND post_type='page' AND post_status='publish';
        SELECT password FROM mail.users WHERE username='reader';
    """
    rows = subprocess.check_output(["mariadb", "--no-defaults", "--protocol=SOCKET", "--skip-column-names",
                                    "--socket=/tmp/fixture/db.sock", "--user=lab"], input=query.encode())
    token = (RECEIPTS / "marker").read_bytes()
    assert b"page-" + token in rows and b"{PLAIN}" + token in rows, "Missing database marker"
    return {"files": files(), "records": hashlib.sha256(rows).hexdigest()}


def backup(agent):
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
        task = approved["task"]["id"]
        snapshot = agent.backup(task)
        state, = (s for s in snapshot["states"] if s["task_id"] == task)
        receipt = {"task_id": task, "run_id": state["last_run"]["run_id"], "plan_id": plan["plan_id"]}
        (RECEIPTS / kind).write_text(json.dumps(receipt))
        print("PASS packaged agent backed up", kind, flush=True)


def restore(agent):
    for kind, database, trees in APPS:
        source = {"folder": "/sets/" + kind}
        receipt = json.loads((RECEIPTS / kind).read_text())
        result = agent.call("restore.list", **source)
        assert not result["problems"]
        copy, = result["sets"]
        header = copy["header"]
        assert header["task_id"] == receipt["task_id"] and header["run_id"] == receipt["run_id"]
        assert header["application"]["kind"] == kind and header["application"]["plan_id"] == receipt["plan_id"]
        dump, = (entry for entry in header["databases"] if entry.get("name") is not None)
        assert dump["ok"] and dump["name"] == database and dump["bytes"] > 0
        target = LAB / ("recovered-" + kind)
        target.mkdir()
        job = agent.call("restore.start", **source, location=copy["location"], where=copy["where"],
                         set_run_id=receipt["run_id"], target_folder=str(target))
        assert job["ok"]
        status = agent.wait("restore.status", lambda s: not s["running"] and s.get("result"))
        assert status["result"]["status"] == "success"
        for tree in trees:
            (target / tree).rename(LAB / tree)
        path = (target / dump["file"]).resolve(strict=True)
        assert path.is_relative_to(target)
        assert hashlib.sha256(path.read_bytes()).hexdigest() == dump["sha256"].lower()
        # Never import the server accounts or grants from the set.
        with path.open("rb") as stream:
            subprocess.run(["mariadb", "--no-defaults", "--protocol=SOCKET", "--binary-mode",
                            "--socket=/tmp/fixture/db.sock", "--user=loader", database], stdin=stream, check=True)
        print("PASS restored", kind, "and verified its SQL dump", flush=True)


def main(phase, version):
    assert os.geteuid() and [name for _, name in socket.if_nameindex()] == ["lo"]
    assert phase in ("backup", "restore")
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
            token = secrets.token_hex(16)
            (RECEIPTS / "marker").write_text(token)
            seed(token)
            exercise(token, True)
            before = fingerprint()
            (RECEIPTS / "fingerprint").write_text(json.dumps(before))
            with service(version) as agent:
                backup(agent)
            assert before == fingerprint(), "Source files or database records changed during backup"
        else:
            assert not files() and not Path("/wordpress.tar.gz").exists()
            sql("""
            CREATE USER 'loader'@'localhost';
            GRANT ALL ON shop.* TO 'loader'@'localhost';
            GRANT ALL ON mail.* TO 'loader'@'localhost';
            """)
            with service(version) as agent:
                restore(agent)
            assert json.loads((RECEIPTS / "fingerprint").read_text()) == fingerprint(), "Application data mismatch"
            print("PASS all application files and both control records match the original", flush=True)
            exercise((RECEIPTS / "marker").read_text(), False)


if __name__ == "__main__":
    main(*sys.argv[1:])
