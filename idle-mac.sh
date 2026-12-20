set -euo pipefail
test "$RUNNER_ENVIRONMENT" = github-hosted
test ! -e /Applications/Custos.app
test ! -e "/Library/Application Support/CUSTOS"
test ! -e "$HOME/Library/Application Support/CUSTOS"
test "$(stat -f %u /dev/console)" = "$(id -u)"
curl -fsSL --retry 3 -o Custos-1.7.4.pkg https://github.com/openpass1/custos/releases/download/client-v1.7.4/Custos-1.7.4.pkg
echo '34485b3b80674205635bbd07229fdd91ce6a09f79ddb4ddad4fd2d2af0eb4a41  Custos-1.7.4.pkg' | shasum -a 256 -c
sudo installer -pkg Custos-1.7.4.pkg -target /
codesign --verify --strict --verbose=2 /Applications/Custos.app
/usr/libexec/PlistBuddy -c 'Print CFBundleShortVersionString' /Applications/Custos.app/Contents/Info.plist | grep -qx 1.7.4
sleep 20
menujob="gui/$(id -u)/org.custos.menu"
getgui() { launchctl print "$menujob" | awk '/^[[:space:]]*pid = /{print $3;found=1} END{if(!found) exit 1}'; }
getagent() { sudo launchctl print system/org.custos.agent | awk '/^[[:space:]]*pid = /{print $3;found=1} END{if(!found) exit 1}'; }
gui="$(getgui)"
agent="$(getagent)"
state="$HOME/Library/Application Support/CUSTOS/ui.json"
ps -ww -p "$gui" -o args= | grep -q -- '--tray'
if [ -f "$state" ] && jq -e '.mac_open_window_version == "1.7.4"' "$state" >/dev/null; then echo 'Unexpectedly already open'; exit 1; fi
python3 idle-unix.py menu "$gui" "$agent"
open -a /Applications/Custos.app
sleep 15
jq -e '.mac_open_window_version == "1.7.4"' "$state" >/dev/null
test "$(getgui)" = "$gui"
test "$(getagent)" = "$agent"
python3 idle-unix.py visible "$gui" "$agent"
test "$(getgui)" = "$gui"
test "$(getagent)" = "$agent"
