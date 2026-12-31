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
from contextlib import contextmanager

from worker import LAB, RECEIPTS, URL, initialize, serve, sql

SITE = LAB / "www" / "site"
DATA = LAB / "storage" / "data"
NAME = "custos-evidence.bin"
MARKER = "custos-marker.bin"
OWNER = "editor"
READER = "reader"
PHP = ["php", "-d", "memory_limit=512M", "-d", "sendmail_path=/bin/true"]
VERSION = os.environ["CUSTOS_NEXTCLOUD_VERSION"]
PG = os.environ.get("CUSTOS_NEXTCLOUD_PG") == "1"
PG_BIN = "/usr/lib/postgresql/15/bin"
PORT = 15432 if PG else 14306
ENGINE = "PostgreSQL 15" if PG else "MariaDB"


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


@contextmanager
def database():
    if PG:
        # A separate cluster per container. Only the fixture owner uses the local socket.
        subprocess.run([f"{PG_BIN}/initdb", "-D", LAB / "db", "--locale=C.UTF-8", "--encoding=UTF8",
                        "--auth-local=peer", "--auth-host=scram-sha-256"], check=True, stdout=subprocess.DEVNULL)
        with serve([f"{PG_BIN}/postgres", "-D", LAB / "db", "-k", LAB, "-h", "127.0.0.1",
                    "-p", str(PORT), "-c", "shared_buffers=32MB"], PORT):
            postgres_admin("""
                CREATE ROLE app LOGIN PASSWORD 'app-fixture';
                CREATE DATABASE cloud OWNER app;
            """)
            yield
    else:
        initialize()
        with serve(["mariadbd", "--no-defaults", "--datadir=/tmp/fixture/db", "--socket=/tmp/fixture/db.sock",
                    "--user=lab", f"--port={PORT}", "--bind-address=127.0.0.1", "--pid-file=/tmp/fixture/db.pid",
                    "--skip-name-resolve", "--innodb-buffer-pool-size=64M", "--log-error=/tmp/fixture/db.log"], PORT):
            sql("""
                CREATE DATABASE cloud CHARACTER SET utf8mb4;
                CREATE USER 'app'@'127.0.0.1' IDENTIFIED BY 'app-fixture';
                GRANT ALL ON cloud.* TO 'app'@'127.0.0.1';
            """)
            yield


def postgres_admin(statement):
    subprocess.run([f"{PG_BIN}/psql", "-Xqw", "-v", "ON_ERROR_STOP=1", "-h", LAB, "-p", str(PORT),
                    "-d", "postgres"], input=statement, text=True, check=True)


def seed_site():
    if PG:
        # The disposable cluster contains only synthetic data. pg_dump reads all tables and
        # sequences, pg_dumpall --globals-only also reads the role catalog in postgres.
        postgres_admin("""
            CREATE ROLE copier LOGIN PASSWORD 'backup-fixture';
            GRANT CONNECT ON DATABASE cloud TO copier;
            GRANT pg_read_all_data TO copier;
            GRANT SELECT ON pg_catalog.pg_authid TO copier;
        """)
    else:
        sql("""
            CREATE USER 'copier'@'127.0.0.1' IDENTIFIED BY 'backup-fixture';
            GRANT SELECT ON mysql.* TO 'copier'@'127.0.0.1';
            GRANT SELECT, SHOW VIEW, EVENT, TRIGGER ON cloud.* TO 'copier'@'127.0.0.1';
        """)
    DATA.mkdir(parents=True)
    occ("maintenance:install", "--database=pgsql" if PG else "--database=mysql",
        "--database-host=127.0.0.1", f"--database-port={PORT}",
        "--database-name=cloud", "--database-user=app", "--database-pass=app-fixture",
        "--admin-user=" + OWNER, "--admin-pass=fixture-" + OWNER, "--data-dir=" + str(DATA))
    occ("config:system:set", "trusted_domains", "1", "--value=127.0.0.1:18080")
    occ("user:add", "--password-from-env", READER, env={**os.environ, "OC_PASS": "fixture-" + READER})
    for folder in ("custom_apps", "themes"):
        payload = secrets.token_bytes(128)
        (SITE / folder / MARKER).write_bytes(payload)
        (RECEIPTS / folder).write_text(hashlib.sha256(payload).hexdigest())
    exercise(True)


def require_status(maintenance):
    status = json.loads(occ("status", "--output=json"))
    if status["versionstring"] != VERSION:
        raise RuntimeError(f"Expected Nextcloud {VERSION}, got {status['versionstring']}")
    if status["maintenance"] != maintenance or not status["installed"] or status["needsDbUpgrade"]:
        raise RuntimeError("Unexpected Nextcloud state")


@contextmanager
def maintenance():
    # The operator owns this window. A refusal must also return the fixture to service.
    require_status(False)
    try:
        occ("maintenance:mode", "--on")
        require_status(True)
        yield
        require_status(True)
    finally:
        occ("maintenance:mode", "--off")
        require_status(False)


def query(statement):
    return subprocess.check_output(
        ["mariadb", "--no-defaults", "--protocol=SOCKET", "--socket=/tmp/fixture/db.sock",
         "--user=lab", "--batch", "--skip-column-names", "cloud"], input=statement, text=True).splitlines()


def refuse_enabled(phase, app, key="enabled", on="yes", off="no"):
    # Exercise an existing row including the case where the feature was previously disabled.
    # This one-use database has no other writers during maintenance.
    where = f"appid='{app}' AND configkey='{key}'"
    read = f"SELECT HEX(configvalue) FROM oc_appconfig WHERE {where}"
    original = query(read)
    if len(original) > 1:
        raise RuntimeError("Duplicate fixture setting")
    try:
        sql(f"""INSERT INTO cloud.oc_appconfig (appid,configkey,configvalue) VALUES ('{app}','{key}','{off}')
                ON DUPLICATE KEY UPDATE configvalue='{off}';
                UPDATE cloud.oc_appconfig SET configvalue='{on}' WHERE {where};""")
        if query(read) != [on.encode().hex().upper()]:
            raise RuntimeError("Could not activate the test setting")
        custos(phase)
    finally:
        if original:
            value = "NULL" if original[0] == "NULL" else f"UNHEX('{original[0]}')"
            sql(f"UPDATE cloud.oc_appconfig SET configvalue={value} WHERE {where}")
        else:
            sql(f"DELETE FROM cloud.oc_appconfig WHERE {where}")
        if query(read) != original:
            raise RuntimeError("Could not restore the test setting")


def verify_refusals():
    with maintenance():
        # A same-size edit must be caught before a backup can rely on clean application code.
        shipped = SITE / "apps" / "files" / "appinfo" / "info.xml"
        original = shipped.read_bytes()
        try:
            shipped.write_bytes(bytes([original[0] ^ 1]) + original[1:])
            custos("apps")
        finally:
            shipped.write_bytes(original)
        check_stock_apps()
        refuse_enabled("external", "files_external")
        refuse_enabled("encryption", "encryption")
        refuse_enabled("core-encryption", "core", "encryption_enabled", "1", "0")

        # Change only the database evidence. Both config.php and the data directory stay intact.
        rows = query(f"SELECT id FROM oc_storages WHERE BINARY id IN ('local::{DATA}', 'local::{DATA}/')")
        if len(rows) != 1:
            raise RuntimeError("Missing or ambiguous local storage row")
        moved = "local::/tmp/fixture/storage/moved/"
        try:
            sql(f"UPDATE cloud.oc_storages SET id='{moved}' WHERE id='{rows[0]}'")
            if query(f"SELECT id FROM oc_storages WHERE id='{moved}'") != [moved]:
                raise RuntimeError("Could not change the local storage row")
            custos("storage")
        finally:
            sql(f"UPDATE cloud.oc_storages SET id='{rows[0]}' WHERE id='{moved}'")
    exercise(False)
    print("PASS Nextcloud back online after rejected plans", flush=True)


def restore_site():
    if (LAB / "version.php").read_bytes() != (SITE / "version.php").read_bytes():
        raise RuntimeError("Nextcloud version does not match the saved copy")
    with (LAB / "cloud.sql").open("rb") as dump:
        if PG:
            # Restore as the newly provisioned app owner, never as the cluster administrator.
            subprocess.run([f"{PG_BIN}/psql", "-Xqw", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1",
                            "-p", str(PORT), "-U", "app", "-d", "cloud"], stdin=dump,
                           env={**os.environ, "PGPASSWORD": "app-fixture"}, check=True, stdout=subprocess.DEVNULL)
        else:
            sql("""
                CREATE USER 'loader'@'localhost';
                GRANT ALL ON cloud.* TO 'loader'@'localhost';
            """)
            subprocess.run(["mariadb", "--no-defaults", "--protocol=SOCKET", "--binary-mode",
                            "--socket=/tmp/fixture/db.sock", "--user=loader", "cloud"], stdin=dump, check=True)
    for name in ("config", "custom_apps", "themes"):
        shutil.rmtree(SITE / name)
        (LAB / name).rename(SITE / name)
    DATA.parent.mkdir()
    (LAB / "data").rename(DATA)
    for folder in ("custom_apps", "themes"):
        restored = (SITE / folder / MARKER).read_bytes()
        if hashlib.sha256(restored).hexdigest() != (RECEIPTS / folder).read_text():
            raise RuntimeError("Custom apps or themes not recovered")
    print("PASS Nextcloud recovered version.php, custom apps and themes", flush=True)
    require_status(True)
    occ("maintenance:mode", "--off")
    require_status(False)
    exercise(False)


def check_stock_apps():
    # The profile does not archive shipped code. Refuse to rely on a clean
    # installation if an app was added, removed or modified under apps/.
    subprocess.run(["diff", "-qr", "--no-dereference", "/nextcloud/apps", SITE / "apps"],
                   check=True, stdout=subprocess.DEVNULL)
    print("PASS Nextcloud apps match the clean distribution", flush=True)


def custos(phase):
    subprocess.run(["/dotnet/dotnet", "/tests/Custos.Linux.Tests.dll", "-noColor", "-failSkips",
                    "-method", "Custos.Linux.Tests.ApplicationRestoreLabTests.Transfer_nextcloud_with_the_builtin_profile"],
                   env={**os.environ, "CUSTOS_NEXTCLOUD_LAB": phase}, check=True)
    if not (LAB / f"{phase}.passed").is_file():
        raise RuntimeError("The Nextcloud test did not run")
    if phase in {"before", "after"}:
        print(f"PASS Nextcloud live site refused ({phase} maintenance)", flush=True)
    elif phase in {"guard", "cancel"}:
        print(f"PASS Nextcloud stopped safely ({phase})", flush=True)
    elif phase in {"apps", "external", "encryption", "core-encryption", "storage"}:
        print(f"PASS Nextcloud refused invalid configuration ({phase})", flush=True)


def main(phase):
    if os.geteuid() == 0 or [name for _, name in socket.if_nameindex()] != ["lo"]:
        raise RuntimeError("Run as the unprivileged lab user with loopback only")
    if phase not in {"backup", "restore"}:
        raise ValueError(phase)
    print(f"Starting Nextcloud {VERSION} {phase} with {ENGINE} in a clean container", flush=True)
    os.umask(0o077)
    LAB.mkdir()
    # Take the pristine application code only. The image ships FPM-specific config
    # fragments for its own entrypoint (APCu, /var/www/html, etc.). This CLI lab
    # creates its own installation, then restores the entire saved config directory.
    shutil.copytree("/nextcloud", SITE, symlinks=True,
                    ignore=lambda root, _: ["config"] if root == "/nextcloud" else [])
    (SITE / "config").mkdir()
    (SITE / "config" / "CAN_INSTALL").touch()
    with database():
        if phase == "backup":
            seed_site()
            check_stock_apps()
            custos("before")
            if not PG:
                verify_refusals()
            with maintenance():
                custos("guard")
                custos("cancel")
                custos("backup")
                print("PASS Nextcloud stale approval refused, service restart, manual run and verification via IPC", flush=True)
            custos("after")
            exercise(False)
            print(f"PASS Nextcloud built-in profile, separate data directory and {ENGINE}, back online", flush=True)
            print("PASS Nextcloud damaged second copy refused", flush=True)
        else:
            custos("restore")
            restore_site()
            check_stock_apps()
            custos("rediscover")
            print("PASS Nextcloud rediscovered on the live restored site without database.json", flush=True)


if __name__ == "__main__":
    main(sys.argv[1])
