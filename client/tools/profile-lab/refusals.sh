#!/usr/bin/env bash
# No CUSTOS service, networked applications, database or backup targets required.
set -euo pipefail
umask 077
cd "$(dirname "$0")/../.."
dotnet build src/Custos.Linux -c Release
python3 tools/profile-lab/refusals.py cli src/Custos.Linux/bin/Release/net11.0/custos
python3 tools/profile-lab/refusals.py native
