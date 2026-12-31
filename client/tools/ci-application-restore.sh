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
target=agent
worker=/worker.py
build_args=()
if [[ ${1:-} == nextcloud && $# -le 3 ]]; then
    case "${2:-mariadb}" in
        mariadb) target=nextcloud ;;
        pg) target=nextcloud-pg ;;
        *) exit 2 ;;
    esac
    version=${3-32.0.5}
    [[ $version == 32.0.5 || $version == 32.0.15 ]] || exit 2
    build_args+=(--build-arg "NEXTCLOUD_VERSION=$version")
    worker=/nc.py
elif (($#)) && [[ $# != 1 || $1 != signed ]]; then
    exit 2
fi
dotnet build "$project" -c Release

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
options=(--rm --network none --cap-drop=ALL --security-opt=no-new-privileges
         -v "$stage/dotnet:/dotnet:ro" -v "$stage/tests:/tests:ro" -v "$stage/worker.py:/worker.py:ro")
seed=()
if [[ ${1:-} == signed ]]; then
    options+=(-e CUSTOS_SIGNED_PROFILE=1)
fi
if [[ $target == nextcloud* ]]; then
    cp tools/ci-application-restore-nextcloud.py "$stage/nc.py"
    options+=(-v "$stage/nc.py:/nc.py:ro" -e "CUSTOS_NEXTCLOUD_VERSION=$version")
    if [[ $target == nextcloud-pg ]]; then
        options+=(-e CUSTOS_NEXTCLOUD_PG=1)
    fi
else
    curl --fail --silent --show-error --location --retry 3 \
        https://codeload.github.com/WordPress/WordPress/tar.gz/refs/tags/6.8.3 -o "$stage/wordpress.tar.gz"
    echo "0fc5c8f7f95282f4df30b1688468f35332bd806a4791e2e34343b98baa492478  $stage/wordpress.tar.gz" | sha256sum --check
    seed+=(-v "$stage/wordpress.tar.gz:/wordpress.tar.gz:ro")
    # The restore test runs the CLI apphost in the same isolated container as the agent.
    options+=(-e DOTNET_ROOT=/dotnet)
fi
chmod -R a+rX "$stage"
image=custos-application-lab-$target${3:+-$3}
docker build --target "$target" "${build_args[@]}" --tag "$image" - < tools/ci-application-restore.Dockerfile
docker run "${options[@]}" "${seed[@]}" -v "$sets:/sets" -v "$receipts:/receipts" "$image" python3 "$worker" backup
# New server, new SQL data directory, no original application data.
docker run "${options[@]}" -v "$sets:/sets:ro" -v "$receipts:/receipts:ro" "$image" python3 "$worker" restore
