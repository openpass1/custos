"""Nextcloud acceptance test. Only this unprivileged fixture invokes occ, never the agent or profile."""
import base64
import hashlib
import json
import os
import secrets
import shutil
import socket
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request

from worker import LAB, RECEIPTS, URL, initialize, serve, sql

SITE = LAB / "www" / "site"
NAME = "custos-evidence.bin"
OWNER = "editor"
READER = "reader"
PHP = ["php", "-d", "memory_limit=512M", "-d", "sendmail_path=/bin/true"]


def occ(*args, env=None):
    return subprocess.check_output([*PHP, "occ", *args], cwd=SITE, env=env, text=True).strip()


def request(user, method, path, body=None, headers=None):
    auth = base64.b64encode(f"{user}:fixture-{user}".encode()).decode()
    req = urllib.request.Request(URL + path, data=body, method=method,
                                 headers={"Authorization": "Basic " + auth, **(headers or {})})
    with urllib.request.urlopen(req, timeout=30) as response:
        return response.read()


def exercise(seed):
    payload = secrets.token_bytes(128 * 1024 + 17) if seed else None
    if seed:
        (RECEIPTS / "sha256").write_text(hashlib.sha256(payload).hexdigest())
    with serve([*PHP, "-S", "127.0.0.1:18080", "-t", SITE], 18080):
        if seed:
            request(OWNER, "PUT", f"/remote.php/dav/files/{OWNER}/{NAME}", payload,
                    {"Content-Type": "application/octet-stream"})
            params = urllib.parse.urlencode({"path": "/" + NAME, "shareType": 0, "shareWith": READER, "permissions": 1})
            result = request(OWNER, "POST", "/ocs/v2.php/apps/files_sharing/api/v1/shares?format=json",
                             params.encode(), {"OCS-APIRequest": "true", "Accept": "application/json"})
            if json.loads(result)["ocs"]["meta"]["status"] != "ok":
                raise RuntimeError("Nextcloud did not create the share")
        try:
            request(READER, "PUT", f"/remote.php/dav/files/{READER}/{NAME}", b"must be denied",
                    {"Content-Type": "application/octet-stream"})
        except urllib.error.HTTPError as error:
            if error.code != 403:
                raise
        else:
            raise RuntimeError("The read-only share allowed overwriting the file")
        for user in (OWNER, READER):
            content = request(user, "GET", f"/remote.php/dav/files/{user}/{NAME}")
            if hashlib.sha256(content).hexdigest() != (RECEIPTS / "sha256").read_text():
                raise RuntimeError("WebDAV content mismatch")
        print("PASS Nextcloud WebDAV, owner and read-only share, write denied, matching SHA-256", flush=True)


def seed_site():
    sql("""
        CREATE USER 'copier'@'127.0.0.1' IDENTIFIED BY 'backup-fixture';
        GRANT SELECT ON mysql.* TO 'copier'@'127.0.0.1';
        GRANT SELECT, SHOW VIEW, EVENT, TRIGGER ON cloud.* TO 'copier'@'127.0.0.1';
    """)
    occ("maintenance:install", "--database=mysql", "--database-host=127.0.0.1", "--database-port=14306",
        "--database-name=cloud", "--database-user=app", "--database-pass=app-fixture",
        "--admin-user=" + OWNER, "--admin-pass=fixture-" + OWNER, "--data-dir=" + str(SITE / "data"))
    occ("config:system:set", "trusted_domains", "1", "--value=127.0.0.1:18080")
    occ("user:add", "--password-from-env", READER, env={**os.environ, "OC_PASS": "fixture-" + READER})
    exercise(True)

    # Quiesce writes before discovery. CUSTOS reads the native installation itself.
    occ("maintenance:mode", "--on")


def restore_site():
    sql("""
        CREATE USER 'loader'@'localhost';
        GRANT ALL ON cloud.* TO 'loader'@'localhost';
    """)
    with (LAB / "cloud.sql").open("rb") as dump:
        subprocess.run(["mariadb", "--no-defaults", "--protocol=SOCKET", "--binary-mode",
                        "--socket=/tmp/fixture/db.sock", "--user=loader", "cloud"], stdin=dump, check=True)
    for name in ("config", "data", "custom_apps", "themes"):
        shutil.rmtree(SITE / name)
        (LAB / name).rename(SITE / name)
    status = json.loads(occ("status", "--output=json"))
    if not status["maintenance"] or not status["installed"] or status["needsDbUpgrade"]:
        raise RuntimeError("Inconsistent recovered Nextcloud instance")
    occ("maintenance:mode", "--off")
    exercise(False)


def check_stock_apps():
    # The test profile does not archive shipped code. Refuse to rely on a clean
    # installation if an app was added, removed or modified under apps/.
    subprocess.run(["diff", "-qr", "--no-dereference", "/nextcloud/apps", SITE / "apps"],
                   check=True, stdout=subprocess.DEVNULL)
    print("PASS Nextcloud apps match the clean distribution", flush=True)


def custos(phase):
    subprocess.run(["/dotnet/dotnet", "/tests/Custos.Linux.Tests.dll", "-noColor", "-failSkips",
                    "-method", "Custos.Linux.Tests.ApplicationRestoreLabTests.Transfer_nextcloud_with_the_test_only_profile"],
                   env={**os.environ, "CUSTOS_NEXTCLOUD_LAB": phase}, check=True)
    if not (LAB / f"{phase}.passed").is_file():
        raise RuntimeError("The Nextcloud test did not run")


def main(phase):
    if os.geteuid() == 0 or [name for _, name in socket.if_nameindex()] != ["lo"]:
        raise RuntimeError("Run as the unprivileged lab user with loopback only")
    if phase not in {"backup", "restore"}:
        raise ValueError(phase)
    print(f"Starting Nextcloud {phase} in a clean container", flush=True)
    os.umask(0o077)
    LAB.mkdir()
    # Take the pristine application code only. The image ships FPM-specific config
    # fragments for its own entrypoint (APCu, /var/www/html, etc.). This CLI lab
    # creates its own installation, then restores the entire saved config directory.
    shutil.copytree("/nextcloud", SITE, symlinks=True,
                    ignore=lambda root, _: ["config"] if root == "/nextcloud" else [])
    (SITE / "config").mkdir()
    (SITE / "config" / "CAN_INSTALL").touch()
    initialize()
    with serve(["mariadbd", "--no-defaults", "--datadir=/tmp/fixture/db", "--socket=/tmp/fixture/db.sock",
                "--user=lab", "--port=14306", "--bind-address=127.0.0.1", "--pid-file=/tmp/fixture/db.pid",
                "--skip-name-resolve", "--innodb-buffer-pool-size=64M", "--log-error=/tmp/fixture/db.log"], 14306):
        sql("""
        CREATE DATABASE cloud CHARACTER SET utf8mb4;
        CREATE USER 'app'@'127.0.0.1' IDENTIFIED BY 'app-fixture';
        GRANT ALL ON cloud.* TO 'app'@'127.0.0.1';
        """)
        if phase == "backup":
            seed_site()
            check_stock_apps()
        custos(phase)
        if phase == "restore":
            restore_site()
            check_stock_apps()
            custos("rediscover")
            print("PASS Nextcloud rediscovered on the live restored site without database.json", flush=True)
        else:
            print("PASS Nextcloud discovered in maintenance mode, five directories and MariaDB, no secrets in report", flush=True)
            print("PASS Nextcloud damaged second copy refused", flush=True)


if __name__ == "__main__":
    main(sys.argv[1])
