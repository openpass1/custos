"""Offline profile validation and independent, isolated application configuration probes."""
import base64
import hashlib
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
FIXTURES = HERE.parents[1] / "tests/fixtures/profiles"
SECRET = secrets.token_hex(24)


def run(args, label, *, body=None, env=None, expected=0, directory=None, signing=False):
    result = subprocess.run(args, input=body, capture_output=True, env=env, cwd=directory, timeout=300)
    # Never print a rejected document or an application exception in a public log.
    # The signer emits the supplied document as base64 by design. Only its
    # diagnostics and both output streams from every consumer must be redacted.
    output = result.stderr if signing else result.stdout + result.stderr
    if SECRET.encode() in output or base64.b64encode(SECRET.encode()) in output:
        raise RuntimeError(f"{label} exposed a secret")
    if result.returncode != expected:
        raise RuntimeError(f"{label}: expected exit {expected}, got {result.returncode}")
    return result


def cli(work, binary):
    key = work / "signing.pem"
    run(["openssl", "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:prime256v1",
         "-out", key], "generate ephemeral key")
    state = work / "uninstalled"
    state.mkdir()
    env = {**os.environ, "CUSTOS_DATA_DIR": str(state / "data"), "CUSTOS_SOCKET": str(state / "socket")}
    source = work / "candidate.json"

    def check(label, raw, expected=None):
        source.write_bytes(raw)
        signed = run([sys.executable, HERE.parent / "sign-profile.py", "--key", key, source], "sign " + label,
                     signing=True)
        for action, body in (("validate", raw), ("inspect", signed.stdout)):
            result = run([binary, "profile", action], label + " " + action, body=body, env=env,
                         directory=state, expected=2 if expected else 0)
            if expected:
                if result.stdout or f"({expected})".encode() not in result.stderr or signed.stdout in result.stderr:
                    raise RuntimeError(f"{label}: unexpected {action} refusal")
            elif hashlib.sha256(raw).hexdigest().upper().encode() not in result.stdout:
                raise RuntimeError(f"{label}: missing profile digest in {action}")
            if list(state.iterdir()):
                raise RuntimeError(f"{label}: {action} created local state")
        print(f"PASS {label}: validate and signed inspect, {expected or 'accepted'}, no local state", flush=True)

    for name in ("gitea", "bookstack"):
        check(name, (FIXTURES / (name + ".json")).read_bytes())

    def candidate(name, op, path, keys, reason):
        # The canary tests the rejection path without putting actual credentials into a profile.
        raw = json.dumps({
            "schema": 1, "id": name, "revision": 1, "name": name,
            "operations": [
                {"op": "database." + op, "version": 1, "path": path, "keys": keys},
                {"op": "include.directory", "version": 1, "path": "data"},
                {"op": "capture.logical", "version": 1},
            ],
            "restore": {"en": SECRET, "ru": SECRET},
        }).encode()
        check(name, raw, reason)

    odoo = {"host": "options.db_host", "port": "options.db_port", "name": "options.db_name"}
    candidate("odoo", "ini", "odoo.conf", odoo, "invalid_profile")
    # A constant is not an engine selector. Odoo does not have a db_engine option.
    candidate("odoo-constant", "ini", "odoo.conf", {**odoo, "engine": "postgresql"}, "invalid_operation")
    paperless = {"engine": "PAPERLESS_DBENGINE", "host": "PAPERLESS_DBHOST",
                 "port": "PAPERLESS_DBPORT", "name": "PAPERLESS_DBNAME"}
    candidate("paperless-ngx", "env", "docker-compose.env", paperless, "invalid_operation")
    candidate("paperless-compose", "env", "docker-compose.env", {"host": "PAPERLESS_DBHOST"}, "invalid_profile")


def native(work):
    # Resolve the original upstream Compose files without starting any services or pulling their images.
    files = {
        "docker-compose.postgres.yml": "f722bfdfd92f868004945193293fbd0e7666a5019ae7d6e0a76ec3e7533b3eac",
        "docker-compose.env": "3e3eaaddb7841363789350934b026c5ec75bbb6c6eaa38be9fdbfca6e839f700",
        ".env": "161eb2b8a342e5abe1d136f915b90eb04550c2a306db9ca092ed0b01b81fc39f",
    }
    for name, digest in files.items():
        path = "https://raw.githubusercontent.com/paperless-ngx/paperless-ngx/v2.20.13/docker/compose/" + name
        raw = run(["curl", "-fsSL", "--retry", "3", path], "fetch " + name).stdout
        if hashlib.sha256(raw).hexdigest() != digest:
            raise RuntimeError("Unexpected upstream content for " + name)
        (work / name).write_bytes(raw)
    compose = run(["docker", "compose", "-f", "docker-compose.postgres.yml", "config", "--format", "json"],
                  "read Compose", directory=work)
    environment = json.loads(compose.stdout)["services"]["webserver"]["environment"]
    db_vars = {k: v for k, v in environment.items() if k.startswith("PAPERLESS_DB")}
    env_file = (work / "docker-compose.env").read_bytes()
    if db_vars != {"PAPERLESS_DBHOST": "db"} or b"PAPERLESS_DB" in env_file:
        raise RuntimeError("Unexpected Compose database configuration")

    probe = (HERE / "refusals/probe.py").read_bytes()
    odoo = "odoo:19.0@sha256:bbd1adfd309c51fe0f37bb5393cd7af7daf4b0618abffefea7809659a33d73a0"
    paperless = "paperlessngx/paperless-ngx:2.20.13@sha256:4b05bcd28e6923768000b5d247cbf2c66fd49bdc3f3b05955bd4f6790a638b01"
    for phase in ("odoo", "paperless-file", "paperless-compose"):
        image = odoo if phase == "odoo" else paperless
        options = [] if phase == "odoo" else [
            "--user", "1000:1000", "-e", "PAPERLESS_LOGGING_DIR=/tmp/log", "-e", "LAB_ENV_FILE",
        ]
        if phase == "paperless-compose":
            options.extend(["-e", "PAPERLESS_DBHOST=" + db_vars["PAPERLESS_DBHOST"]])
        result = run(["docker", "run", "--rm", "--init", "-i", "--network", "none", "--read-only",
                      "--tmpfs", "/tmp:rw,noexec,nosuid,nodev,size=32m,mode=1777", "--cap-drop", "ALL",
                      "--security-opt", "no-new-privileges", "-e", "LAB_SECRET", *options,
                      "--entrypoint", "python3", image, "-B", "-", phase], phase, body=probe,
                     env={**os.environ, "LAB_SECRET": SECRET, "LAB_ENV_FILE": base64.b64encode(env_file).decode()})
        if b"PASS" not in result.stdout.splitlines():
            raise RuntimeError(phase + " did not complete")
        print(f"PASS {phase}: native configuration read with networking disabled", flush=True)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as temp:
        if sys.argv[1:] == ["native"]:
            native(Path(temp))
        elif len(sys.argv) == 3 and sys.argv[1] == "cli":
            cli(Path(temp), Path(sys.argv[2]).resolve(strict=True))
        else:
            raise SystemExit("Use cli <custos> or native")
