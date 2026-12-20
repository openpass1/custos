"""Private restore and explicitly authorised ZIP pickup on a real HTTPS connection."""
import hashlib
import html
import json
import os
from pathlib import Path
import re
import signal
import ssl
import subprocess
import sys
import time
from urllib import error, parse, request
import zipfile


URL = "https://localhost"
pickup = Path("/srv/custos-restores")
password = sys.stdin.readline().strip()
site = request.build_opener(request.HTTPCookieProcessor(), request.ProxyHandler({}),
                            request.HTTPSHandler(context=ssl.create_default_context(cafile="/etc/nginx/cert.pem")))


def sql(query):
    return subprocess.check_output(["mariadb", "-N", "-B", "custos", "-e", query], text=True).strip()


def wait(probe, reason):
    until = time.monotonic() + 100
    while time.monotonic() < until:
        result = probe()
        if result:
            return result
        time.sleep(1)
    raise TimeoutError(reason)


def get(path):
    with site.open(URL + path, timeout=15) as result:
        return result.read().decode()


def field(page, name):
    return html.unescape(re.search(r'name="' + name + r'" value="([^"]+)"', page)[1])


def post(path, **data):
    data["_csrf"] = field(get("/login" if path == "/login" else "/"), "_csrf")
    with site.open(URL + path, parse.urlencode(data).encode(), timeout=20) as result:
        assert result.status == 200 and result.url != URL + "/login"


def restore():
    page = get(base)
    choices = page.split('<select name="set"', 1)[1]
    post(base + "/start", list_id=field(page, "list_id"), set=re.search(r'<option value="([^"]+)"', choices)[1])
    wait(lambda: base + "/status" in get(base), "restore acceptance")
    job = field(get(base), "job_id")
    private = Path("/var/lib/custos/restores") / job
    wait(lambda: len(list(private.rglob("*.txt"))) == 2, "private files")
    assert private.stat().st_mode & 0o777 == 0o700
    assert as_recipient(next(private.rglob("*.txt"))).returncode != 0
    post(base + "/status", job_id=job)
    wait(lambda: base + "/export" in get(base), "export eligibility")
    page = get(base)
    assert field(page, "job_id") == job and not (pickup / (job + ".zip")).exists()
    return dict(job_id=job, approval=field(page, "approval"))


def as_recipient(path):
    return subprocess.run(["runuser", "-u", "recipient", "--", "sha256sum", str(path)], capture_output=True)


post("/login", login="admin", password=password)
line = html.unescape(re.search(r'id="connection-string"[^>]+value="([^"]+)"', get("/settings"))[1])
connected = subprocess.run(["/opt/custos/custos", "connect", line, "--workspace-root", "/srv/test"], capture_output=True)
assert connected.returncode == 0, "Registration failed"
agent = wait(lambda: sql("SELECT id FROM agents WHERE status='pending'"), "registration")
post(f"/agents/{agent}/approve")
task = wait(lambda: sql("SELECT id FROM tasks"), "signed configuration")
base = f"/agents/{agent}/tasks/{task}/backup-restore"
wait(lambda: sql("SELECT restore_export IS NOT NULL FROM agents") == "1", "local approval")
post(base + "/list")
wait(lambda: base + "/start" in get(base), "backup list")
print("Signed connection, real backup and remote list verified.", flush=True)

form = restore()
assert not list(pickup.iterdir())
try:
    post(base + "/export", current="wrong", **form)
except error.HTTPError as ex:
    assert ex.code == 403
else:
    raise AssertionError("Wrong password accepted")
assert sql("SELECT COUNT(*) FROM commands WHERE kind='restore.export'") == "0"
post(base + "/export", current=password, **form)
archive = pickup / (form["job_id"] + ".zip")
digest = wait(lambda: hashlib.sha256(archive.read_bytes()).hexdigest() if archive.exists() else None, "publish")
wait(lambda: digest in get(base), "receipt")
receipt = json.loads(sql("SELECT result_data FROM commands WHERE kind='restore.export'"))
assert receipt == {"export": {"job_id": form["job_id"], "bytes": archive.stat().st_size, "sha256": digest}}
assert archive.stat().st_mode & 0o777 == 0o640
assert as_recipient(archive).stdout.decode().split()[0] == digest
with zipfile.ZipFile(archive) as z:
    names = [name for name in z.namelist() if not name.endswith("/")]
    assert len(names) == 2 and {n: z.read(n) for n in names} == {
        "source/" + f.name: f.read_bytes() for f in Path("/srv/test/source").glob("*.txt")}
post(base + "/export", current=password, **form)
assert sql("SELECT COUNT(*) FROM commands WHERE kind='restore.export'") == "1"
print("Owner consent, one ZIP, recipient read, matching data and SHA-256 verified.", flush=True)

# Disconnect the agent after a second private restore. Revoke group access while the
# export is still queued. Delivery after the interruption must not publish the result.
form = restore()
pid = int(sys.argv[1])
assert Path("/.dockerenv").exists() and Path(f"/proc/{pid}/exe").resolve() == Path("/opt/custos/custos")
os.kill(pid, signal.SIGSTOP)
try:
    post(base + "/export", current=password, **form)
    assert sql("SELECT COUNT(*) FROM commands WHERE kind='restore.export' AND status='queued'") == "1"
    pickup.chmod(0o700)
    assert as_recipient(archive).returncode != 0
finally:
    os.kill(pid, signal.SIGCONT)
wait(lambda: sql("SELECT restore_export IS NULL FROM agents") == "1", "revocation")
withdrawn = "SELECT COUNT(*) FROM commands WHERE kind='restore.export' AND status IN ('failed','cancelled','rejected')"
wait(lambda: sql(withdrawn) == "1", "rejected pickup")
assert list(pickup.iterdir()) == [archive] and hashlib.sha256(archive.read_bytes()).hexdigest() == digest
print("Revocation denied recipient access and prevented publication after reconnection.")
