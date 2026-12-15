#!/usr/bin/env bash
# Run only on a disposable machine with a freshly installed CUSTOS service.
# The workflow purges this agent and both synthetic revisions after this check.
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
id=office-example

expect_refusal() {
    local status=0
    "$@" > "$work/refusal" 2>&1 || status=$?
    if [[ $status != 1 && $status != 2 ]]; then
        echo "Expected a refusal from $* (exit $status)." >&2
        cat "$work/refusal" >&2
        exit 1
    fi
}

create_key() {
    openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:prime256v1 -out "$work/$1.pem"
    openssl pkey -in "$work/$1.pem" -pubout -outform DER | sha256sum | cut -d' ' -f1 | tr 'a-f' 'A-F'
}

sign() {
    local key=$1 revision=$2 fingerprint=$3
    python3 tools/sign-profile.py --key "$work/$key.pem" "$work/$revision.json" \
        > "$work/$revision.package" 2> "$work/fingerprint"
    test "$(cat "$work/fingerprint")" = "$fingerprint"
}

preview() {
    sudo custos profile install --trust "$trust" < "$work/$1.package" > "$work/preview" || return 1
    local approval
    approval=$(sed -nE 's/^.*--accept[[:blank:]]+([A-F0-9]{64})[[:blank:]]*$/\1/p' "$work/preview")
    if [[ ! $approval =~ ^[A-F0-9]{64}$ ]]; then
        echo "Expected exactly one approval code for revision $1." >&2
        exit 1
    fi
    printf '%s\n' "$approval"
}

check_revisions() {
    sudo custos profile installed "$id" | cmp - "$work/2.json"
    sudo custos profile installed "$id" --revision 1 | cmp - "$work/1.json"
    sudo custos profile installed "$id" --revision 2 | cmp - "$work/2.json"
}

trust=$(create_key publisher)
other=$(create_key stranger)
cp tests/fixtures/profiles/office.json "$work/1.json"
sed 's/"revision": 1/"revision": 2/; s/office\.ini/updated.ini/' "$work/1.json" > "$work/2.json"
sed 's/updated\.ini/replaced.ini/' "$work/2.json" > "$work/rewrite.json"
sed 's/"revision": 2/"revision": 3/' "$work/2.json" > "$work/3.json"
for revision in 1 2 rewrite; do sign publisher "$revision" "$trust"; done
sign stranger 3 "$other"

# Inspect and preview are read-only, even for an authenticated local administrator.
custos profile inspect < "$work/1.package" | grep -F "$trust"
# Keep a valid signature and public key but swap the signed document.
python3 - "$work" <<'PY'
import json
from pathlib import Path
import sys

work = Path(sys.argv[1])
package = json.loads((work / "1.package").read_bytes())
package["profile"] = json.loads((work / "2.package").read_bytes())["profile"]
(work / "tampered.package").write_text(json.dumps(package))
PY
expect_refusal custos profile inspect < "$work/tampered.package"
expect_refusal sudo custos profile install --trust "$other" < "$work/1.package"
first=$(preview 1)
expect_refusal sudo custos profile install --trust "$trust" --accept "$first" < "$work/2.package"
expect_refusal sudo custos profile installed "$id"
sudo custos profile install --trust "$trust" --accept "$first" < "$work/1.package"
sudo custos profile installed "$id" | cmp - "$work/1.json"

second=$(preview 2)
test "$first" != "$second"
sudo custos profile installed "$id" | cmp - "$work/1.json"
expect_refusal sudo custos profile installed "$id" --revision 2
sudo custos profile install --trust "$trust" --accept "$second" < "$work/2.package"
check_revisions
# Signing the very same content again must not create another edition or require a new approval.
sign publisher 2 "$trust"
sudo custos profile install --trust "$trust" < "$work/2.package" > "$work/unchanged"
if grep -q -- '--accept ' "$work/unchanged"; then exit 1; fi

# The publisher cannot overwrite or roll back a revision, and trusting another
# publisher's key is insufficient to take over the existing profile id.
expect_refusal sudo custos profile install --trust "$trust" < "$work/rewrite.package"
expect_refusal sudo custos profile install --trust "$trust" < "$work/1.package"
expect_refusal sudo custos profile install --trust "$other" < "$work/3.package"
expect_refusal sudo custos profile installed "$id" --revision 3
check_revisions

sudo systemctl restart custos
# Type=exec reports systemd startup before the new IPC socket necessarily exists.
for attempt in {1..20}; do
    if sudo custos profile installed > "$work/installed"; then break; fi
    if [[ $attempt == 20 ]]; then exit 1; fi
    sleep 1
done
for revision in 1 2; do
    digest=$(sha256sum "$work/$revision.json" | cut -d' ' -f1 | tr 'a-f' 'A-F')
    awk -F '\t' -v id="$id" -v n="$revision" -v hash="$digest" -v key="$trust" \
        '$1 == id && $2 == n && $4 == hash && $5 == key { found++ } END { exit found != 1 }' "$work/installed"
done
check_revisions
expect_refusal custos profile show "$id"
echo "PASS signed profile approval, update, substitution refusals and restart"
