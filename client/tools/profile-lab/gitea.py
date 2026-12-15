"""Cross-check a private issue in MariaDB, its uploaded attachment and the Git object."""

import base64
import hashlib
import http.client
import json
import os
from pathlib import Path
import sys
from uuid import UUID


token = os.environ["LAB_TOKEN"]
credentials = base64.b64encode(f"labuser:Lab-Admin-{token}".encode()).decode()
repo = "/repos/labuser/handbook"
file = repo + "/contents/manual.txt"
issue_path = repo + "/issues/1"
payload = f"Handbook revision {token}\n".encode()
digest = hashlib.sha256(payload).hexdigest()
evidence = f"Reviewed manual.txt\nSHA-256 {digest}\n".encode()


def request(path, body=None, content_type="application/json", *, anonymous=False):
    headers = {"Content-Type": content_type}
    if not anonymous:
        headers["Authorization"] = "Basic " + credentials
    conn = http.client.HTTPConnection("127.0.0.1", 18080, timeout=60)
    try:
        conn.request("POST" if body is not None else "GET", path, body, headers)
        response = conn.getresponse()
        if anonymous and response.status in (401, 403, 404):
            return
        if anonymous or response.status not in (200, 201):
            raise RuntimeError(f"Gitea {path} unexpected HTTP {response.status}")
        return response.read()
    finally:
        conn.close()


def api(path, body=None):
    return json.loads(request("/api/v1" + path, json.dumps(body) if body is not None else None))


if sys.argv[1] == "seed":
    api("/user/repos", {"name": "handbook", "private": True, "auto_init": True, "default_branch": "main"})
    api(file, {"content": base64.b64encode(payload).decode(), "message": "Add the handbook", "branch": "main"})
    api(repo + "/issues", {"title": "Check manual.txt", "body": "SHA-256 " + digest})
    form = (b'--custos-lab\r\nContent-Disposition: form-data; name="attachment"; filename="review.txt"\r\n'
            b'Content-Type: text/plain\r\n\r\n' + evidence + b'\r\n--custos-lab--\r\n')
    request("/api/v1" + issue_path + "/assets", form, "multipart/form-data; boundary=custos-lab")

if api("/version")["version"] != "1.24.6" or not api(repo)["private"]:
    raise RuntimeError("Unexpected Gitea version or repository visibility")
issue = api(issue_path)
document = api(file + "?ref=main")
if issue["title"] != "Check manual.txt" or issue["body"] != "SHA-256 " + digest:
    raise RuntimeError("The MariaDB issue does not match the test run")
if document["encoding"] != "base64" or hashlib.sha256(base64.b64decode(document["content"])).hexdigest() != digest:
    raise RuntimeError("The Git file does not match the issue")
if not Path("/work/site/data/repositories/labuser/handbook.git/HEAD").is_file():
    raise RuntimeError("Repository missing from the selected directory")

# Pin the origin even if the returned browser URL is external. Gitea 1.24 stores
# attachments under the first two UUID characters, separately from Git objects.
asset, = issue["assets"]
uid = str(UUID(asset["uuid"]))
download = "/attachments/" + uid
if (asset["name"] != "review.txt" or asset["size"] != len(evidence)
        or asset["browser_download_url"] != "http://127.0.0.1:18080" + download):
    raise RuntimeError("Unexpected issue attachment metadata")
local = Path("/work/site/data/attachments") / uid[0] / uid[1] / uid
if local.read_bytes() != evidence or request(download) != evidence:
    raise RuntimeError("The uploaded issue attachment does not match the Git revision")
request("/api/v1" + file + "?ref=main", anonymous=True)
request(download, anonymous=True)
print("PASS Gitea 1.24.6", sys.argv[1], "private repository, issue attachment, Git blob SHA-256, anonymous access denied")
