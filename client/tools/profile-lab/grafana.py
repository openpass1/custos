"""Verify a MariaDB-backed dashboard linked to a local, file-provisioned data source."""

import base64
import hashlib
import http.client
import json
import os
from pathlib import Path
import secrets
import sys


root = Path("/work/site")
token = os.environ["LAB_TOKEN"]
password = "Lab-Admin-" + token
source = root / "data/provisioning/datasources/custos.yaml"
source_name = "Measurements " + token
source_type = "grafana-testdata-datasource"
source_uid = "custos-source"
definitions = f"""apiVersion: 1
datasources:
  - name: {source_name}
    uid: {source_uid}
    type: {source_type}
    access: proxy
    editable: false
""".encode()


def prepare():
    if any(root.iterdir()):
        raise RuntimeError("The seed site must be empty")
    os.umask(0o077)
    for folder in ("datasources", "dashboards", "plugins", "alerting"):
        (root / "data/provisioning" / folder).mkdir(parents=True)
    source.write_bytes(definitions)
    (root / "grafana.ini").write_text(f"""[database]
type = mysql
host = 127.0.0.1:14306
name = custoslab
user = custoslab
password = Lab-Db-1-local
ssl_mode = false

[paths]
data = /work/site/data
plugins = /work/site/data/plugins
provisioning = /work/site/data/provisioning
logs = /tmp/grafana-logs

[server]
http_addr = 127.0.0.1
http_port = 18080
root_url = http://127.0.0.1:18080/

[security]
admin_user = labuser
admin_password = {password}
secret_key = {secrets.token_hex(32)}
disable_gravatar = true

[analytics]
reporting_enabled = false
check_for_updates = false
check_for_plugin_updates = false

[plugins]
preinstall_disabled = true
public_key_retrieval_disabled = true

[log]
mode = console
level = warn
""")


def api(path, body=None, anonymous=False):
    headers = {"Content-Type": "application/json"}
    if not anonymous:
        headers["Authorization"] = "Basic " + base64.b64encode(f"labuser:{password}".encode()).decode()
    conn = http.client.HTTPConnection("127.0.0.1", 18080, timeout=30)
    try:
        conn.request("POST" if body else "GET", "/api" + path, json.dumps(body) if body else None, headers)
        response = conn.getresponse()
        if anonymous and response.status in (401, 403):
            return
        if anonymous or response.status not in (200, 201):
            raise RuntimeError(f"Grafana {path} unexpected HTTP {response.status}")
        return json.load(response)
    finally:
        conn.close()


def exercise(phase):
    if hashlib.sha256(source.read_bytes()).digest() != hashlib.sha256(definitions).digest():
        raise RuntimeError("Provisioning file SHA-256 mismatch")
    health = api("/health")
    if health["version"] != "11.6.11" or health["database"] != "ok":
        raise RuntimeError("Unexpected Grafana version or unavailable database")
    ds = api("/datasources/uid/" + source_uid)
    if ds["type"] != source_type or ds["name"] != source_name or not ds["readOnly"]:
        raise RuntimeError("The provisioned data source did not load")
    folder = "custos-lab"
    dashboard = "custos-overview"
    title = "Status " + token
    if phase == "seed":
        # Only the data source is provisioned. Neither the folder nor the dashboard
        # can be reconstructed by starting Grafana with the files but an empty DB.
        api("/folders", {"uid": folder, "title": "Operations " + token})
        panel = {"id": 1, "type": "timeseries", "title": "Backups",
                 "gridPos": {"x": 0, "y": 0, "w": 12, "h": 8},
                 "datasource": {"type": source_type, "uid": source_uid},
                 "targets": [{"refId": "A", "scenarioId": "random_walk"}]}
        api("/dashboards/db", {"folderUid": folder, "dashboard": {
            "uid": dashboard, "title": title, "schemaVersion": 39, "panels": [panel]}})
    path = "/dashboards/uid/" + dashboard
    result = api(path)
    value = result["dashboard"]
    if value["title"] != title or result["meta"]["folderUid"] != folder:
        raise RuntimeError("Dashboard or folder mismatch")
    panel, = value["panels"]
    if panel["datasource"]["uid"] != ds["uid"] or panel["targets"][0]["scenarioId"] != "random_walk":
        raise RuntimeError("Broken data source reference")
    api(path, anonymous=True)
    print("PASS Grafana OSS 11.6.11", phase, "provisioning SHA-256, folder, panel, source, anonymous access denied")


if sys.argv[1] == "prepare":
    prepare()
else:
    exercise(sys.argv[1])
