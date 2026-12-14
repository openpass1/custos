#!/usr/bin/env bash
# Run on a disposable Ubuntu runner with Docker and .NET 11. Never publish the sets or credentials.
set -euo pipefail
cd "$(dirname "$0")/.."
project=tests/Custos.Linux.Tests
dotnet build "$project" -c Release
stage=$(mktemp -d)
volumes=()
cleanup() {
    rm -rf -- "$stage"
    if ((${#volumes[@]})); then docker volume rm "${volumes[@]}"; fi
}
trap cleanup EXIT
sets=$(docker volume create)
volumes+=("$sets")
receipts=$(docker volume create)
volumes+=("$receipts")

# Pass only a read-only runtime and the compiled test suite, never the checkout or runner home.
runtime=$(dirname "$(readlink -f "$(command -v dotnet)")")
mkdir -p "$stage/dotnet/host/fxr" "$stage/dotnet/shared/Microsoft.NETCore.App"
cp "$runtime/dotnet" "$stage/dotnet/"
cp -R "$runtime"/host/fxr/11.* "$stage/dotnet/host/fxr/"
cp -R "$runtime"/shared/Microsoft.NETCore.App/11.* "$stage/dotnet/shared/Microsoft.NETCore.App/"
cp -R "$project/bin/Release/net11.0" "$stage/tests"
cp tools/ci-application-restore.py "$stage/worker.py"
curl --fail --silent --show-error --location --retry 3 \
    https://codeload.github.com/WordPress/WordPress/tar.gz/refs/tags/6.8.3 -o "$stage/wordpress.tar.gz"
echo "0fc5c8f7f95282f4df30b1688468f35332bd806a4791e2e34343b98baa492478  $stage/wordpress.tar.gz" | sha256sum --check
chmod -R a+rX "$stage"
docker build --tag custos-application-lab - < tools/ci-application-restore.Dockerfile
options=(--rm --network none --cap-drop=ALL --security-opt=no-new-privileges
         -v "$stage/dotnet:/dotnet:ro" -v "$stage/tests:/tests:ro" -v "$stage/worker.py:/worker.py:ro")
docker run "${options[@]}" -v "$stage/wordpress.tar.gz:/wordpress.tar.gz:ro" \
    -v "$sets:/sets" -v "$receipts:/receipts" custos-application-lab python3 /worker.py backup
# New server, new SQL data directory, no WordPress tarball or original application files.
docker run "${options[@]}" -v "$sets:/sets:ro" -v "$receipts:/receipts:ro" \
    custos-application-lab python3 /worker.py restore
