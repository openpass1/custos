#!/usr/bin/env bash
# ClassicPress 2.8.0, GPL. Only the source host fetches the distribution.
set -euo pipefail
[[ $# == 1 && ( $1 == seed || $1 == verify ) ]] || exit 2
[[ $LAB_CONTAINER =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && $LAB_TOKEN =~ ^[a-zA-Z0-9]+$ ]]
[[ $(docker container inspect -f '{{.HostConfig.NetworkMode}}' "$LAB_CONTAINER") == none ]]
worker=(docker exec -i -u 1000:1000 -w /work/site -e LAB_TOKEN "$LAB_CONTAINER")
probe=$(dirname "$0")/classicpress.php

if [[ $1 == seed ]]; then
    release=ddd5539d87ca9fa375a5678f36a9004230f17a05
    archive=$(mktemp)
    trap 'rm -f -- "$archive"' EXIT
    curl -fsSL --retry 3 --max-time 120 \
        "https://codeload.github.com/ClassicPress/ClassicPress-release/tar.gz/$release" -o "$archive"
    printf '%s  %s\n' d2c359d5e05ea36a1ec01571bc47ef1068175132ed547b9457ca4f92f55f9b01 "$archive" | sha256sum --check --status
    "${worker[@]}" sh -ec 'test -z "$(ls -A)" && exec tar xzf - --strip-components=1 --no-same-owner' < "$archive"
    "${worker[@]}" php -d sendmail_path=/bin/true -- seed < "$probe"
fi

# Load a fresh PHP process without installation flags, on both hosts.
page=$("${worker[@]}" php -d sendmail_path=/bin/true -- verify < "$probe")
[[ $page =~ ^[1-9][0-9]*$ ]]
"${worker[@]}" python3 - "$page" <<'PY'
import hashlib
import http.client
import os
import re
import socket
import subprocess
import sys
import time

token = os.environ["LAB_TOKEN"]
address = ("127.0.0.1", 18080)


def get(path):
    conn = http.client.HTTPConnection(*address, timeout=15)
    try:
        conn.request("GET", path)
        response = conn.getresponse()
        if response.status != 200:
            raise RuntimeError(f"ClassicPress returned HTTP {response.status}")
        return response.read()
    finally:
        conn.close()


server = subprocess.Popen(["php", "-d", "sendmail_path=/bin/true", "-S", "127.0.0.1:18080"],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
try:
    for _ in range(100):
        if server.poll() is not None:
            raise RuntimeError("ClassicPress server exited")
        try:
            with socket.create_connection(address, timeout=1):
                break
        except OSError:
            time.sleep(0.1)
    else:
        raise RuntimeError("ClassicPress server did not start")

    html = get("/?page_id=" + sys.argv[1]).decode("utf-8")
    link = re.search(r'href="http://127\.0\.0\.1:18080(/wp-content/uploads/[0-9/]*evidence\.txt)"', html)
    if not link or "page-" + token not in html:
        raise RuntimeError("ClassicPress page or attachment link missing")
    if hashlib.sha256(get(link[1])).digest() != hashlib.sha256(("file-" + token).encode()).digest():
        raise RuntimeError("ClassicPress attachment differs")
    print("PASS ClassicPress 2.8.0 page, media library and file SHA-256 via HTTP")
finally:
    server.terminate()
    server.wait(timeout=10)
PY
