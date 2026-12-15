"""Offline test fixture. All service accounts and data exist only inside this lab."""
import os
from pathlib import Path
import subprocess
import sys
import time


ROOT = Path("/set")
PG = "/usr/lib/postgresql/15/bin/"
PGSQL = [PG + "psql", "-XqAt", "-h", "/tmp", "-d", "postgres", "-v", "ON_ERROR_STOP=1"]
MYSQL = ["mariadb", "--no-defaults", "--socket=/tmp/maria.sock", "--user=lab", "-BN"]
LDAP = ["-x", "-H", "ldapi://%2Ftmp%2Fdirectory.sock"]
ADMIN = [*LDAP, "-D", "cn=manager,dc=fixture", "-w", "fixture-only"]
READER = "cn=reader,dc=fixture"


def run(args, data=None):
    cmd = subprocess.run(args, input=data, capture_output=True, text=True, timeout=30)
    if cmd.returncode:
        raise RuntimeError(f"{args[0]} failed: {cmd.stderr[-2000:]}")
    return cmd.stdout.strip()


def launch(name, args, probe):
    # The test invokes each phase via docker exec. Services stay online until the
    # container is discarded and use no files outside /set for persistent data.
    log = Path("/tmp", name + ".log")
    with log.open("w") as out:
        proc = subprocess.Popen(args, start_new_session=True, stdin=subprocess.DEVNULL,
                                stdout=out, stderr=subprocess.STDOUT)
    for _ in range(150):
        if proc.poll() is not None:
            break
        if subprocess.run(probe, capture_output=True, timeout=5).returncode == 0:
            return log.read_text()
        time.sleep(0.1)
    raise RuntimeError(f"{name} did not start: {log.read_text()[-2000:]}")


def initialize():
    run(["mariadb-install-db", "--no-defaults", "--basedir=/usr", "--datadir=/set/maria",
         "--skip-test-db", "--auth-root-authentication-method=socket", "--auth-root-socket-user=lab"])
    run([PG + "initdb", "-D", "/set/pg", "--auth-local=trust", "--auth-host=reject", "--no-locale", "-E", "UTF8"])
    (ROOT / "ldap").mkdir()
    (ROOT / "slapd.conf").write_text("""include /etc/ldap/schema/core.schema
pidfile /tmp/slapd.pid
argsfile /tmp/slapd.args
modulepath /usr/lib/ldap
moduleload back_mdb
database mdb
maxsize 16777216
suffix "dc=fixture"
rootdn "cn=manager,dc=fixture"
rootpw fixture-only
directory /set/ldap
""")


def start(recover):
    if recover:
        # Only the disposable restore has a stale pid. A clean shutdown would
        # invalidate the test of PostgreSQL replay after an online snapshot.
        state = run([PG + "pg_controldata", "/set/pg"])
        if "in production" not in state:
            raise RuntimeError("Not a live PostgreSQL physical image")
        (ROOT / "pg/postmaster.pid").unlink()
    pg = launch("postgres", [PG + "postgres", "-D", "/set/pg", "-k", "/tmp",
                             "-c", "listen_addresses=", "-c", "shared_buffers=16MB"],
                [*PGSQL, "-c", "SELECT 1"])
    maria = launch("maria", ["mariadbd", "--no-defaults", "--datadir=/set/maria",
                             "--socket=/tmp/maria.sock", "--pid-file=/tmp/maria.pid",
                             "--skip-networking", "--skip-name-resolve", "--innodb-buffer-pool-size=32M",
                             "--innodb-flush-log-at-trx-commit=1"], [*MYSQL, "-e", "SELECT 1"])
    launch("ldap", ["slapd", "-f", "/set/slapd.conf", "-h", LDAP[-1], "-d", "0"],
           ["ldapwhoami", *ADMIN])
    if recover and ("redo starts at" not in pg or "Starting crash recovery" not in maria):
        raise RuntimeError(f"Missing crash recovery evidence: {pg[-1800:]}\n{maria[-1800:]}")


def write(value):
    if value == "before":
        run(MYSQL, "CREATE DATABASE fixture; CREATE TABLE fixture.mail (id INT PRIMARY KEY, message TEXT) ENGINE=InnoDB;")
        run(PGSQL, "CREATE TABLE mail (id INT PRIMARY KEY, message TEXT);")
        run(["ldapadd", *ADMIN], f"""dn: dc=fixture
objectClass: organization
objectClass: dcObject
o: fixture
dc: fixture

dn: {READER}
objectClass: person
cn: reader
sn: reader
userPassword: fixture-{value}
""")
    else:
        run(["ldapmodify", *ADMIN], f"""dn: {READER}
changetype: modify
replace: userPassword
userPassword: fixture-{value}
""")
    row = 1 if value == "before" else 2
    run(MYSQL, f"INSERT INTO fixture.mail VALUES ({row}, '{value}');")
    run(PGSQL, f"INSERT INTO mail VALUES ({row}, '{value}');")
    (ROOT / "mail").write_text(value)


def verify(value):
    expected = "before" if value == "before" else "before\nafter"
    for client, table in [(MYSQL, "fixture.mail"), (PGSQL, "mail")]:
        if run(client, f"SELECT message FROM {table} ORDER BY id;") != expected:
            raise RuntimeError(f"Unexpected data in {client[0]}")
    if (ROOT / "mail").read_text() != value:
        raise RuntimeError("Wrong mail file")
    bind = ["ldapwhoami", *LDAP, "-D", READER, "-w"]
    if run([*bind, "fixture-" + value]) != "dn:" + READER:
        raise RuntimeError("Unexpected LDAP identity")
    other = "after" if value == "before" else "before"
    if subprocess.run([*bind, "fixture-" + other], capture_output=True, timeout=5).returncode != 49:
        raise RuntimeError("Expected LDAP invalidCredentials for the other password")


if __name__ == "__main__":
    if os.getuid() != 20000 or set(os.listdir("/sys/class/net")) != {"lo"}:
        raise RuntimeError("Run as the isolated fixture user with --network none")
    os.umask(0o077)
    os.environ["LC_ALL"] = "C"
    phase = sys.argv[1]
    if phase == "seed":
        initialize()
        start(recover=False)
        write("before")
    elif phase == "advance":
        write("after")
    elif phase == "restore":
        start(recover=True)
    else:
        raise ValueError(phase)
    verify("after" if phase == "advance" else "before")
    print("verified " + phase)
