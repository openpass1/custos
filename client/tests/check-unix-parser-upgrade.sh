#!/usr/bin/env bash
# Two local builds of this commit, only on fresh hosted runners. The production
# installers start the service. Its own startup check processes a known tar.
set -euo pipefail
[[ ${GITHUB_ACTIONS:-} == true && ${RUNNER_ENVIRONMENT:-} == github-hosted && $EUID != 0 ]]
version=${1:?expected target CI version}
arch=${2:?expected native architecture}
lab=$(mktemp -d "$RUNNER_TEMP/custos-parser-upgrade.XXXXXXXX")
export CustosCheckInstalledParser=true
case "$(uname -s):$(uname -m):$arch" in
    Linux:x86_64:x64|Linux:aarch64:arm64)
        [[ $version =~ ^0\.7\.[1-9][0-9]*$ ]]
        previous=0.7.0
        out=client/artifacts-linux
        reader=/opt/custos/custos-snapshot-parser
        staged=work-$arch/custos/custos-snapshot-parser
        logs=/var/log/custos
        [[ ! -e /opt/custos && ! -L /opt/custos && ! -S /run/custos.sock ]]
        [[ ! -e /var/lib/custos && ! -L /var/lib/custos && ! -e $logs && ! -L $logs ]]
        cp -R "$out/native-$arch" "$lab/"
        bash client/linux/build-linux.sh "$previous" "$arch" "$lab"
        install_package() {
            sudo bash client/linux/install.sh --archive "$1/custos-linux-$arch.tar.gz"
            systemctl is-active --quiet custos
            systemctl is-enabled --quiet custos
            [[ $(custos version) == "$2" ]]
        }
        ;;
    Darwin:arm64:arm64|Darwin:x86_64:x86_64)
        [[ $version =~ ^0\.6\.[1-9][0-9]*$ ]]
        previous=0.6.0
        out=client/artifacts-mac
        reader=/Applications/Custos.app/Contents/MacOS/custos-snapshot-parser
        staged=work/$arch/root$reader
        logs='/Library/Application Support/CUSTOS/logs'
        [[ ! -e /Applications/Custos.app && ! -L /Applications/Custos.app && ! -S /var/run/custos.sock ]]
        cp -R "$out/7z" "$lab/"
        bash client/mac/build-mac.sh "$previous" "$lab"
        # Same disposable file-key fixture as lab-mac-upgrade.py. Ad-hoc builds with
        # protected System Keychain records deliberately reject a different build.
        # Require a brand-new directory, never read or replace an existing key.
        sudo python3 -I -S - <<'PY'
import os
from pathlib import Path
data = Path('/Library/Application Support/CUSTOS')
data.mkdir(mode=0o755)
config = data / 'config'
config.mkdir(mode=0o700)
with os.fdopen(os.open(config / 'credentials.key', os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), 'wb') as key:
    key.write(os.urandom(32))
PY
        install_package() {
            sudo /usr/sbin/installer -pkg "$1/Custos-$2.pkg" -target /
            codesign --verify --strict /Applications/Custos.app
            [[ $(lipo "$reader" -archs) == "$arch" ]]
        }
        ;;
    *) exit 1 ;;
esac

# The packaged reader itself must change, and the same agent must be running
# the new version. Never accept a stale success line from the previous process.
comparison=0
cmp -s "$lab/$staged" "$out/$staged" || comparison=$?
[[ $comparison == 1 ]]
fingerprint() {
    sudo python3 -I -S - "$1" <<'PY'
import runpy, sys
agent = runpy.run_path('.github/scripts/lab-linux-upgrade.py')['Agent']('/var/run/custos.sock', sys.argv[1])
identity = agent.call('agent.snapshot')['server']['agent_fingerprint']
assert identity
print(identity)
PY
}
install_package "$lab" "$previous"
cmp "$lab/$staged" "$reader"
python3 client/tests/check-installed-parser.py "$previous" "$reader" "$logs"
before=$(fingerprint "$previous")
install_package "$out" "$version"
cmp "$out/$staged" "$reader"
python3 client/tests/check-installed-parser.py "$version" "$reader" "$logs"
after=$(fingerprint "$version")
[[ -n $before && $before == "$after" ]]
echo "Installed service $previous -> $version on $arch kept its identity and verified both isolated readers."
