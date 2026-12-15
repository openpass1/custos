#!/usr/bin/env bash
# Run on a disposable Ubuntu runner with Docker and .NET 11. Never publish the sets or credentials.
set -euo pipefail
cd "$(dirname "$0")/.."
project=tests/Custos.Linux.Tests
stage=$(mktemp -d)
volumes=()
cleanup() {
    rm -rf -- "$stage"
    if ((${#volumes[@]})); then docker volume rm "${volumes[@]}"; fi
}
trap cleanup EXIT
target=base
worker=/worker.py
build=$PWD
if [[ ${1:-} == nextcloud ]]; then
    # Embed the sample in a throwaway copy. The distributable client has no test profiles.
    target=nextcloud
    worker=/nc.py
    mkdir "$stage/src"
    git -C .. archive HEAD client/{Directory.Build.props,Directory.Packages.props,global.json,src/Custos.Core,src/Custos.Linux,src/Custos.Service,tests/Custos.Linux.Tests,tests/fixtures} helper/custos-helper | tar xf - -C "$stage/src"
    build=$stage/src/client
    cp tests/fixtures/profiles/nextcloud-lab.json "$build/src/Custos.Linux/Profiles/BuiltIn/"
elif (($#)); then
    exit 2
fi
(cd "$build" && dotnet build "$project" -c Release)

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
cp -R "$build/$project/bin/Release/net11.0" "$stage/tests"
cp tools/ci-application-restore.py "$stage/worker.py"
options=(--rm --network none --cap-drop=ALL --security-opt=no-new-privileges
         -v "$stage/dotnet:/dotnet:ro" -v "$stage/tests:/tests:ro" -v "$stage/worker.py:/worker.py:ro")
seed=()
if [[ $target == nextcloud ]]; then
    cp tools/ci-application-restore-nextcloud.py "$stage/nc.py"
    options+=(-v "$stage/nc.py:/nc.py:ro")
else
    curl --fail --silent --show-error --location --retry 3 \
        https://codeload.github.com/WordPress/WordPress/tar.gz/refs/tags/6.8.3 -o "$stage/wordpress.tar.gz"
    echo "0fc5c8f7f95282f4df30b1688468f35332bd806a4791e2e34343b98baa492478  $stage/wordpress.tar.gz" | sha256sum --check
    seed+=(-v "$stage/wordpress.tar.gz:/wordpress.tar.gz:ro")
fi
chmod -R a+rX "$stage"
image=custos-application-lab-$target
docker build --target "$target" --tag "$image" - < tools/ci-application-restore.Dockerfile
docker run "${options[@]}" "${seed[@]}" -v "$sets:/sets" -v "$receipts:/receipts" "$image" python3 "$worker" backup
# New server, new SQL data directory, no original application data.
docker run "${options[@]}" -v "$sets:/sets:ro" -v "$receipts:/receipts:ro" "$image" python3 "$worker" restore
