#!/usr/bin/env bash
# Run each test against a fresh copy of the exact same distribution image.
set -euo pipefail

if [[ ${1:-} == container ]]; then
    . /etc/os-release
    printf '%s\n' "$PRETTY_NAME" > /results/distribution
    { uname -m; getconf GNU_LIBC_VERSION; } > /results/system 2>&1 || true
    if [[ -d /etc/apt ]]; then
        printf '%s\n' 'Container package repositories' > /results/stage
        cat > /etc/apt/apt.conf.d/99-custos-ci <<'APT'
Acquire::https::CaInfo "/ci-trust";
Acquire::https::Timeout "25";
Acquire::Retries "2";
APT
        # Ubuntu's older base images and Debian archives may still default to HTTP.
        for list in /etc/apt/sources.list /etc/apt/sources.list.d/*.list /etc/apt/sources.list.d/*.sources; do
            [[ -f "$list" ]] || continue
            sed -i -E 's#http://#https://#g' "$list"
        done
        if [[ "$ID" == debian && "$VERSION_ID" == 10 ]]; then
            printf '%s\n' 'deb https://archive.debian.org/debian buster main' \
                          'deb https://archive.debian.org/debian-security buster/updates main' > /etc/apt/sources.list
            rm -f /etc/apt/sources.list.d/debian.sources
            printf '%s\n' 'Acquire::Check-Valid-Until "false";' >> /etc/apt/apt.conf.d/99-custos-ci
        elif [[ "$ID" == debian && "$VERSION_ID" == 11 ]]; then
            # This baseline uses the signed 11.11 archive. The retired security mirror
            # can still advertise files that it no longer serves.
            printf '%s\n' 'deb https://deb.debian.org/debian bullseye main' > /etc/apt/sources.list
            rm -f /etc/apt/sources.list.d/debian.sources
            echo 'Using the signed Debian 11.11 baseline repository.'
        fi
    fi
    shift
    exec bash "/source/.github/scripts/linux-compat-$1.sh" "${@:2}"
fi

mkdir -p "$REPORT"
printf '%s\n' "$IMAGE" > "$REPORT/image"
agent_result='Not run'
package_result='Not run'
archive_result='Not run'
connect_gui=0
write_row() {
    printf '| %s | %s | %s | %s | %s |\n' \
        "$DISTRO" "$ARCH" "$agent_result" "$package_result" "$archive_result" > "$REPORT/row.md"
}
write_row

if ! docker pull "$IMAGE" 2>&1 | tee "$REPORT/pull.log"; then
    agent_result='Image unavailable'
    write_row
    exit 1
fi
docker image inspect --format '{{.Id}} {{json .RepoDigests}}' "$IMAGE" >> "$REPORT/image"

run_case() {
    local test=$1 folder=$2 status stage
    shift 2
    mkdir -p "$REPORT/$folder"
    if docker run --rm --init --env "CUSTOS_COMPAT_GUI_AGENT=$connect_gui" \
        --mount "type=bind,src=$PWD,dst=/source,readonly" \
        --mount "type=bind,src=$RELEASE,dst=/release,readonly" \
        --mount "type=bind,src=$REPORT/$folder,dst=/results" \
        --mount 'type=bind,src=/etc/ssl/certs/ca-certificates.crt,dst=/ci-trust,readonly' \
        "$IMAGE" bash /source/.github/scripts/linux-compat-run.sh container "$test" "$@" \
        2>&1 | tee "$REPORT/$folder/output.log"; then
        result='PASS'
    else
        status=$?
        stage=$(cat "$REPORT/$folder/stage" 2>/dev/null || echo 'container startup')
        stage=${stage//$'\n'/ }
        stage=${stage//|/ }
        result="FAIL · $stage (exit $status)"
    fi
}

run_case agent agent "$VERSION" "$ARCH"
agent_result=$result
if [[ "$agent_result" == PASS ]]; then connect_gui=1; fi
write_row

if [[ "$PACKAGE" != archive ]]; then
    run_case desktop package "$MANAGER" "$PACKAGE" "$VERSION" "$ARCH"
    package_result=$result
    write_row
fi

if [[ "$PACKAGE" == archive || "$package_result" != PASS ]]; then
    run_case desktop archive "$MANAGER" archive "$VERSION" "$ARCH"
    archive_result=$result
else
    archive_result='Covered by package test'
fi
write_row

# Compatibility failures are reported in the table. Preserve results for all distributions.
{
    echo '| Distribution | Architecture | Agent | Desktop package | Desktop window archive |'
    echo '| --- | --- | --- | --- | --- |'
    cat "$REPORT/row.md"
} >> "$GITHUB_STEP_SUMMARY"
