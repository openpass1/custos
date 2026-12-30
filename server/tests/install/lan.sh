#!/usr/bin/env bash
# A second, unmodified Debian or Ubuntu container on the install test's private network.
# Bash's TCP redirection avoids installing curl or exposing any host ports.
set -euo pipefail

for host in panel.test "$1"; do
    exec 3<>"/dev/tcp/$host/80"
    printf 'GET /login HTTP/1.0\r\nHost: %s\r\nConnection: close\r\n\r\n' "$host" >&3
    IFS= read -r status <&3
    page=$(cat <&3)
    exec 3>&-
    [[ "$status" == HTTP/1.*' 200 '* ]] || { echo "LAN login failed for $host" >&2; exit 1; }
    [[ "$page" == *'id="login-http-warning"'*TLS*'name="login"'*'name="password"'* ]] \
        || { echo "Expected HTTP warning before the credentials for $host" >&2; exit 1; }
    [[ "$page" == *"data-version=\"$2\""* ]] || { echo "Wrong Panel version for $host" >&2; exit 1; }
done
