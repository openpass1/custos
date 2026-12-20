#!/usr/bin/env bash
# Only on an ephemeral GitHub-hosted runner. CUSTOS creates an actual loop-backed VG.
set -euo pipefail
cd "$(dirname "$0")/.."
project=tests/Custos.Linux.Tests
dotnet build "$project" -c Release
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cp tools/ci-strict-restore.py "$work/worker.py"
docker build -t custos-strict-restore -f tools/ci-strict-restore.Dockerfile "$work"

# Run only the compiled, opt-in class with elevated privileges and a clean environment.
sudo -n env -i PATH=/usr/sbin:/usr/bin:/sbin:/bin HOME=/root \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 CUSTOS_STRICT_LAB=1 \
    "$(command -v dotnet)" "$project/bin/Release/net11.0/Custos.Linux.Tests.dll" \
    -class Custos.Linux.Tests.StrictRestoreLabTests -failSkips -noColor -noLogo | tee "$work/results.log"
grep -Eq 'Total: +1, Errors: +0, Failed: +0, Skipped: +0, Not Run: +0,' "$work/results.log"
echo "Verified recovery of files, MariaDB, PostgreSQL and an LDAP bind from one online LVM snapshot."
