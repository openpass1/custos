"""Use Gitea's HTTP API to cross-check the MariaDB issue and the actual Git object."""

import base64
import hashlib
import http.client
import json
import os
from pathlib import Path
import sys


token = os.environ["LAB_TOKEN"]
credentials = base64.b64encode(f"labuser:Lab-Admin-{token}".encode()).decode()
repo = "/repos/labuser/handbook"
file = repo + "/contents/manual.txt"
payload = f"Handbook revision {token}\n".encode()
digest = hashlib.sha256(payload).hexdigest()


def api(path, body=None, anonymous=False):
    headers = {"Content-Type": "application/json"}
    if not anonymous:
        headers["Authorization"] = "Basic " + credentials
    conn = http.client.HTTPConnection("127.0.0.1", 18080, timeout=60)
    try:
        conn.request("POST" if body else "GET", "/api/v1" + path, json.dumps(body) if body else None, headers)
        response = conn.getresponse()
        if anonymous and response.status in (401, 403, 404):
            return
        if anonymous or response.status not in (200, 201):
            raise RuntimeError(f"Gitea {path} unexpected HTTP {response.status}")
        return json.load(response)
    finally:
        conn.close()


if sys.argv[1] == "seed":
    api("/user/repos", {"name": "handbook", "private": True, "auto_init": True, "default_branch": "main"})
    api(file, {"content": base64.b64encode(payload).decode(), "message": "Add the handbook", "branch": "main"})
    api(repo + "/issues", {"title": "Check manual.txt", "body": "SHA-256 " + digest})

if api("/version")["version"] != "1.24.6" or not api(repo)["private"]:
    raise RuntimeError("Unexpected Gitea version or repository visibility")
issue = api(repo + "/issues/1")
document = api(file + "?ref=main")
if issue["title"] != "Check manual.txt" or issue["body"] != "SHA-256 " + digest:
    raise RuntimeError("The MariaDB issue does not match the test run")
if document["encoding"] != "base64" or hashlib.sha256(base64.b64decode(document["content"])).hexdigest() != digest:
    raise RuntimeError("The Git file does not match the issue")
if not Path("/work/site/data/repositories/labuser/handbook.git/HEAD").is_file():
    raise RuntimeError("Repository missing from the selected directory")
api(file + "?ref=main", anonymous=True)
print("PASS Gitea 1.24.6", sys.argv[1], "private repository, issue, Git blob SHA-256, anonymous access denied")
